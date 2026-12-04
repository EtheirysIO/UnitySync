using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using UnitySync.Clients;
using UnitySync.Common;

namespace UnitySync.Health;

internal enum DedupeState
{
    Idle,
    Scanning,
    Scanned,
    Linking,
    Linked,
    Failed,
}

/// <summary>One cache file name: which client, where, and which file is behind it.</summary>
internal sealed record DuplicateCopy(SyncClientKind Client, string Path, FileId Id, long WriteTicks);

/// <summary>One file content stored by more than one client: the copy kept, and the copies to turn into links to it.</summary>
internal sealed record DuplicateSet(long Size, DuplicateCopy Master, ScanEntry MasterEntry, List<DuplicateCopy> Copies);

/// <summary>
/// Finds files with identical content across the clients' cache folders and frees the space by replacing the copies in
/// lower-priority clients with hard links to the highest-priority client's copy. Every client keeps a valid file at the
/// same path, so nothing is downloaded again. Safe because the clients never write into an existing cache file: they
/// write a temp file and move it into place, which replaces just that client's name.
/// <para>
/// Reads as little as possible: a file whose listing (size, write time) is unchanged since an earlier scan isn't opened
/// (<see cref="HashCache"/>); hard links are one file and read once; files that can't have a twin (no same-size file in
/// another client, or a different start and end) are never read whole. A rescan with nothing new only lists the folders.
/// The file names don't help: Lightless renames nothing it rewrites, so a name is no proof of content.
/// </para>
/// </summary>
internal sealed class CacheDedupe : BackgroundJob
{
    /// <summary>Files changed this recently may still be downloading: left alone.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromMinutes(2);

    /// <summary>Files up to this size are hashed whole straight away; bigger ones are sampled first.</summary>
    private const int SampleHalf = 32 * 1024;

    private volatile DedupeState state;
    private volatile string stage = string.Empty;
    private HashCache? memory;

    public DedupeState State => state;

    /// <summary>What the running scan is doing ("Listing files", "Comparing files"...).</summary>
    public string Stage => stage;

    public DateTime? FinishedAt { get; private set; }

    public IReadOnlyList<DuplicateSet> Sets { get; private set; } = [];

    /// <summary>Bytes the copies take (what linking frees).</summary>
    public long DuplicateBytes { get; private set; }

    public int DuplicateFiles { get; private set; }

    /// <summary>Copies already sharing one file (linked before).</summary>
    public long AlreadySharedBytes { get; private set; }

    /// <summary>Duplicates that can't be linked: on a different drive than the kept copy.</summary>
    public long OtherDriveBytes { get; private set; }

    /// <summary>Per client: bytes its copies take.</summary>
    public Dictionary<SyncClientKind, long> BytesByClient { get; private set; } = [];

    /// <summary>Last scan: files listed, files that could have a twin, and what it had to read (the rest was remembered).</summary>
    public int ListedFiles { get; private set; }

    /// <summary>Last scan: files listed per client's cache folder.</summary>
    public Dictionary<SyncClientKind, int> ListedByClient { get; private set; } = [];

    public int ComparedFiles { get; private set; }
    /// <summary>Files new or changed since the last scan (looked at again).</summary>
    public int NewFiles { get; private set; }
    public long ReadBytes { get; private set; }
    public TimeSpan ScanTime { get; private set; }

    public long LinkedBytes { get; private set; }
    public int LinkedFiles { get; private set; }
    public int SkippedFiles { get; private set; }

    protected override string Name => "cache dedupe";

    protected override void OnFailed() => state = DedupeState.Failed;

    /// <summary>
    /// Starts a scan of these folders, given best client first. <paramref name="threads"/>: files read at once (more than
    /// one only for SSDs; on a hard drive, one at a time in path order is fastest). Framework thread.
    /// </summary>
    public void Scan(IReadOnlyList<(SyncClientKind Client, string Folder)> folders, int threads) =>
        Start(token => DoScan(folders, Math.Max(1, threads), token), () =>
        {
            state = DedupeState.Scanning;
            stage = "Listing files";
        });

    /// <summary>Links every copy found by the last scan. Framework thread.</summary>
    public void Link()
    {
        if (Busy || State != DedupeState.Scanned || Sets.Count == 0)
            return;
        var total = Sets.Sum(s => s.Copies.Count);
        Start(DoLink, () =>
        {
            state = DedupeState.Linking;
            stage = "Linking";
            SetTotal(total);
        });
    }

    private HashCache Memory =>
        memory ??= new HashCache(Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "dedupe-hashes.bin"));

    // ---------------------------------------------------------------- scan

    /// <summary>A file name from the listing.</summary>
    private sealed record Listed(SyncClientKind Client, int Rank, string Path, long Size, long WriteTicks);

    /// <summary>One file on disk (all its names), with whatever is known of its content.</summary>
    private sealed class Physical(FileId id, long size)
    {
        public FileId Id { get; } = id;
        public long Size { get; } = size;
        public List<Listed> Names { get; } = [];
        public byte[]? Sample { get; set; }
        public byte[]? Full { get; set; }
        public string ReadPath => Names[0].Path;
    }

    private void DoScan(IReadOnlyList<(SyncClientKind Client, string Folder)> folders, int threads, CancellationToken token)
    {
        var started = DateTime.UtcNow;
        var cache = Memory;
        long readBytes = 0;

        // 1. List: name, size and write time straight from the directory listing.
        var cutoff = (DateTime.UtcNow - Settled).Ticks;
        var listed = new List<Listed>();
        var allPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var listedByClient = new Dictionary<SyncClientKind, int>();
        for (var rank = 0; rank < folders.Count; rank++)
        {
            var (client, folder) = folders[rank];
            foreach (var (path, size, ticks) in List(folder))
            {
                token.ThrowIfCancellationRequested();
                if (!allPaths.Add(path))
                    continue; // two clients pointed at one folder: CacheHealth reports that
                listedByClient[client] = listedByClient.GetValueOrDefault(client) + 1;
                if (size > 0 && ticks <= cutoff)
                    listed.Add(new Listed(client, rank, path, size, ticks));
            }
        }

        // 2. Only sizes stored by two or more clients can be duplicates across clients.
        var candidates = listed.GroupBy(l => l.Size)
                               .Where(g => g.Select(l => l.Client).Distinct().Skip(1).Any())
                               .SelectMany(g => g)
                               .ToList();

        // 3. Which file is behind each name: remembered, or one open for new and changed names.
        stage = "Checking new files";
        var known = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<Listed>();
        foreach (var name in candidates)
        {
            if (cache.Get(name.Path, name.Size, name.WriteTicks) is { } e)
                known[name.Path] = e;
            else
                unknown.Add(name);
        }
        unknown = Ordered(unknown, threads, n => n.Path);
        SetTotal(unknown.Count);
        var identified = RunEach(unknown, threads, token, name =>
        {
            Step();
            // Attributes only: no contents opened. Changed since it was listed (still being written): next scan.
            return FileId.Of(name.Path, out var size, out _) is { } id && size == name.Size ? id : (FileId?)null;
        });
        for (var i = 0; i < unknown.Count; i++)
        {
            if (identified[i] is { } id)
                known[unknown[i].Path] = new ScanEntry(unknown[i].Size, unknown[i].WriteTicks, id, null, null);
        }

        // 4. Group names into files (hard links are one file), and files by size. A file several clients name is already
        // shared: counted here, whether or not it has anything left to compare against.
        var groups = new List<List<Physical>>();
        long sharedBytes = 0;
        foreach (var bySize in candidates.Where(n => known.ContainsKey(n.Path)).GroupBy(n => n.Size))
        {
            var files = new Dictionary<FileId, Physical>();
            foreach (var name in bySize)
            {
                var e = known[name.Path];
                if (!files.TryGetValue(e.Id, out var file))
                    files[e.Id] = file = new Physical(e.Id, name.Size);
                file.Names.Add(name);
                file.Sample ??= e.Sample;
                file.Full ??= e.Full;
            }
            foreach (var file in files.Values)
                sharedBytes += file.Size * (file.Names.Select(n => n.Client).Distinct().Count() - 1);
            if (Linkable(files.Values))
                groups.Add(files.Values.ToList());
        }

        // 5. Big files: hash first and last 32 KiB; only files whose sample matches another file's get read whole.
        stage = "Comparing files";
        var toSample = Ordered(groups.SelectMany(g => g).Where(f => f.Size > 2 * SampleHalf && f.Sample == null).ToList(),
                               threads, f => f.ReadPath);
        var toHash = groups.SelectMany(g => g).Where(f => f.Size <= 2 * SampleHalf && f.Full == null).ToList();
        SetTotal(unknown.Count + toSample.Count + toHash.Count);
        RunEach(toSample, threads, token, file =>
        {
            Step();
            file.Sample = Sample(file.ReadPath, file.Size);
            Interlocked.Add(ref readBytes, 2 * SampleHalf);
            return true;
        });
        foreach (var group in groups.Where(g => g[0].Size > 2 * SampleHalf))
        {
            // Read whole only files that start and end like another file some other client has.
            foreach (var same in group.Where(f => f.Sample != null).GroupBy(f => Convert.ToHexString(f.Sample!)))
            {
                if (Linkable(same))
                    toHash.AddRange(same.Where(f => f.Full == null));
            }
        }

        // 6. Full hashes, only for what's left.
        toHash = Ordered(toHash, threads, f => f.ReadPath);
        SetTotal(unknown.Count + toSample.Count + toHash.Count);
        RunEach(toHash, threads, token, file =>
        {
            Step();
            file.Full = FullHash(file.ReadPath);
            Interlocked.Add(ref readBytes, file.Size);
            return true;
        });

        // 7. Remember everything learned, per name; forget files that are gone.
        foreach (var file in groups.SelectMany(g => g))
        {
            foreach (var name in file.Names)
                known[name.Path] = known[name.Path] with { Sample = file.Sample, Full = file.Full };
        }
        foreach (var (path, e) in known)
            cache.Set(path, e);
        cache.KeepOnly(allPaths);
        cache.Save();

        // 8. The sets: per content, the best client's copy is kept; other clients' copies link to it.
        var sets = new List<DuplicateSet>();
        long dupBytes = 0, otherDrive = 0;
        var dupFiles = 0;
        var byClient = new Dictionary<SyncClientKind, long>();
        foreach (var group in groups)
        {
            foreach (var same in group.Where(f => f.Full != null).GroupBy(f => Convert.ToHexString(f.Full!)))
            {
                var names = same.SelectMany(f => f.Names.Select(n => (File: f, Name: n))).OrderBy(x => x.Name.Rank).ToList();
                if (names.Select(x => x.Name.Client).Distinct().Count() < 2)
                    continue;
                var (masterFile, masterName) = names[0];
                var copies = new List<DuplicateCopy>();
                foreach (var (file, name) in names.Skip(1))
                {
                    if (name.Client == masterName.Client)
                        continue; // a client's own duplicates are its business
                    if (file.Id.SameFile(masterFile.Id))
                        continue; // already shared
                    if (file.Id.Volume != masterFile.Id.Volume)
                        otherDrive += file.Size;
                    else
                    {
                        copies.Add(new DuplicateCopy(name.Client, name.Path, file.Id, name.WriteTicks));
                        dupBytes += file.Size;
                        dupFiles++;
                        byClient[name.Client] = byClient.GetValueOrDefault(name.Client) + file.Size;
                    }
                }
                if (copies.Count > 0)
                {
                    sets.Add(new DuplicateSet(masterFile.Size,
                                              new DuplicateCopy(masterName.Client, masterName.Path, masterFile.Id, masterName.WriteTicks),
                                              known[masterName.Path], copies));
                }
            }
        }

        Sets = sets;
        DuplicateBytes = dupBytes;
        DuplicateFiles = dupFiles;
        AlreadySharedBytes = sharedBytes;
        OtherDriveBytes = otherDrive;
        BytesByClient = byClient;
        ListedFiles = allPaths.Count;
        ListedByClient = listedByClient;
        ComparedFiles = candidates.Count;
        NewFiles = unknown.Count;
        ReadBytes = readBytes;
        ScanTime = DateTime.UtcNow - started;
        LinkedBytes = 0;
        LinkedFiles = 0;
        SkippedFiles = 0;
        FinishedAt = DateTime.Now;
        state = DedupeState.Scanned;
    }

    /// <summary>
    /// Whether these files (same size, or same sample) could give something to link: two or more files, named by two or
    /// more clients between them. Then some client's name is on a different file than another client's.
    /// </summary>
    private static bool Linkable(IEnumerable<Physical> files)
    {
        var count = 0;
        SyncClientKind? first = null;
        var clients = false;
        foreach (var file in files)
        {
            count++;
            foreach (var name in file.Names)
            {
                first ??= name.Client;
                clients |= name.Client != first;
            }
        }
        return count > 1 && clients;
    }

    /// <summary>
    /// The cache's files: full path, size and write time, straight from the directory listing (no per-file objects).
    /// Skips temp files, dot folders (the clients' bookkeeping), "downloads" folders and links to other folders.
    /// </summary>
    private static IEnumerable<(string Path, long Size, long Ticks)> List(string folder)
    {
        if (!Directory.Exists(folder))
            return [];
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };
        return new FileSystemEnumerable<(string, long, long)>(folder,
            (ref FileSystemEntry e) => (e.ToFullPath(), e.Length, e.LastWriteTimeUtc.UtcTicks), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
                !e.IsDirectory && !e.FileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase),
            ShouldRecursePredicate = (ref FileSystemEntry e) =>
                !e.FileName.StartsWith('.') && !e.FileName.Equals("downloads", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>On a hard drive (one thread), read in path order: the files sit together on disk.</summary>
    private static List<T> Ordered<T>(List<T> items, int threads, Func<T, string> path) =>
        threads > 1 ? items : items.OrderBy(path, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Runs <paramref name="work"/> for each item, <paramref name="threads"/> at a time. A file that can't be opened (deleted,
    /// locked) gives default. Results are in item order.
    /// </summary>
    private static TResult?[] RunEach<T, TResult>(List<T> items, int threads, CancellationToken token, Func<T, TResult> work)
    {
        var results = new TResult?[items.Count];
        void One(int i)
        {
            try
            {
                results[i] = work(items[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // deleted or locked meanwhile: left out
            }
        }
        if (threads <= 1)
        {
            for (var i = 0; i < items.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                One(i);
            }
        }
        else
            Parallel.For(0, items.Count, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = token }, One);
        return results;
    }

    /// <summary>Hash of the first and last 32 KiB (the size is compared separately).</summary>
    private static byte[] Sample(string path, long size)
    {
        using var stream = SharedFiles.OpenRead(path, 1, FileOptions.RandomAccess);
        var buffer = new byte[2 * SampleHalf];
        stream.ReadExactly(buffer, 0, SampleHalf);
        stream.Position = size - SampleHalf;
        stream.ReadExactly(buffer, SampleHalf, SampleHalf);
        return SHA256.HashData(buffer);
    }

    private static byte[] FullHash(string path)
    {
        using var stream = SharedFiles.OpenRead(path, 1 << 20, FileOptions.SequentialScan);
        return SHA256.HashData(stream);
    }

    // ---------------------------------------------------------------- link

    private void DoLink(CancellationToken token)
    {
        var cache = Memory;
        long linkedBytes = 0;
        int linked = 0, skipped = 0;
        try
        {
            foreach (var set in Sets)
            {
                foreach (var copy in set.Copies)
                {
                    token.ThrowIfCancellationRequested();
                    Step();
                    if (LinkOne(set, copy) is { } listedTicks)
                    {
                        linked++;
                        linkedBytes += set.Size;
                        // The copy is now the kept file: remembered as such, so the next scan doesn't read it.
                        cache.Set(copy.Path, set.MasterEntry with { WriteTicks = listedTicks });
                    }
                    else
                        skipped++;
                }
            }
        }
        finally
        {
            cache.Save();
        }
        LinkedBytes = linkedBytes;
        LinkedFiles = linked;
        SkippedFiles = skipped;
        Sets = [];
        FinishedAt = DateTime.Now;
        state = DedupeState.Linked;
    }

    /// <summary>
    /// Replaces one copy with a hard link to the kept file, if neither changed since the scan: same file behind the name
    /// (a client replacing a file gives the name a new one), same size and write time (a write in place changes the
    /// time). The link is made under a temp name next to the copy, then moved over it in one step. Anything off leaves
    /// the copy as it was. Returns the new name's listed write time, or null when skipped.
    /// </summary>
    private static long? LinkOne(DuplicateSet set, DuplicateCopy copy)
    {
        var temp = copy.Path + ".usync-link.tmp";
        try
        {
            if (!Unchanged(set.Master, set.Size) || !Unchanged(copy, set.Size))
                return null;
            if (File.Exists(temp))
                File.Delete(temp);
            if (!NativeFiles.CreateHardLink(temp, set.Master.Path))
                return null;
            File.Move(temp, copy.Path, overwrite: true);
            return new FileInfo(copy.Path).LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // best effort
            }
        }
    }

    private static bool Unchanged(DuplicateCopy file, long size)
    {
        return FileId.Of(file.Path, out var nowSize, out var nowWrite) is { } id && id.SameFile(file.Id) && nowSize == size &&
               nowWrite.Ticks == file.WriteTicks;
    }
}
