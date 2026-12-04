using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using UnitySync.Clients;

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

/// <summary>One file content stored by more than one client: the copy kept, and the copies to turn into links to it.</summary>
internal sealed record DuplicateSet(long Size, SyncClientKind MasterClient, string Master, List<(SyncClientKind Client, string Path)> Copies);

/// <summary>
/// Finds files with identical content across the clients' cache folders and frees the space by replacing the copies in
/// lower-priority clients with hard links to the highest-priority client's copy. Every client keeps a valid file at the
/// same path, so nothing is downloaded again; names don't matter (PlayerSync names files by SHA-1, Lightless by
/// SHA-256). Safe because the clients never write into an existing cache file: they write a temp file and move it into
/// place, which replaces just that client's name. A client deleting its copy only removes its name.
/// </summary>
internal sealed class CacheDedupe : IDisposable
{
    /// <summary>Files changed this recently may still be downloading: left alone.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromMinutes(2);

    private readonly CancellationTokenSource cts = new();
    private readonly object gate = new();
    private Task? work;

    public DedupeState State { get; private set; }

    /// <summary>Files looked at (scanning) or copies handled (linking), and the total, for the progress bar.</summary>
    public int Done => done;
    public int Total { get; private set; }
    private int done;

    public string? Error { get; private set; }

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

    public long LinkedBytes { get; private set; }
    public int LinkedFiles { get; private set; }
    public int SkippedFiles { get; private set; }

    public bool Busy => State is DedupeState.Scanning or DedupeState.Linking;

    /// <summary>Starts a scan of these folders, given best client first. Framework thread.</summary>
    public void Scan(IReadOnlyList<(SyncClientKind Client, string Folder)> folders)
    {
        lock (gate)
        {
            if (Busy)
                return;
            State = DedupeState.Scanning;
            Error = null;
            done = 0;
            Total = 0;
            work = RunLowPriority(() => DoScan(folders, cts.Token));
        }
    }

    /// <summary>Links every copy found by the last scan. Framework thread.</summary>
    public void Link()
    {
        lock (gate)
        {
            if (Busy || State != DedupeState.Scanned || Sets.Count == 0)
                return;
            State = DedupeState.Linking;
            done = 0;
            Total = Sets.Sum(s => s.Copies.Count);
            work = RunLowPriority(() => DoLink(cts.Token));
        }
    }

    private Task RunLowPriority(Action action)
    {
        var tcs = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                State = DedupeState.Failed;
                Plugin.Log.Error(ex, "[UnitySync] Cache dedupe failed");
            }
            tcs.TrySetResult();
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "UnitySync cache dedupe",
        };
        thread.Start();
        return tcs.Task;
    }

    // ---------------------------------------------------------------- scan

    private sealed record Candidate(SyncClientKind Client, string Path, long Size, int Rank);

    private void DoScan(IReadOnlyList<(SyncClientKind Client, string Folder)> folders, CancellationToken token)
    {
        var bySize = new Dictionary<long, List<Candidate>>();
        var cutoff = DateTime.UtcNow - Settled;
        for (var rank = 0; rank < folders.Count; rank++)
        {
            var (client, folder) = folders[rank];
            foreach (var file in EnumerateCache(folder))
            {
                token.ThrowIfCancellationRequested();
                if (file.Length <= 0 || file.LastWriteTimeUtc > cutoff || file.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!bySize.TryGetValue(file.Length, out var list))
                    bySize[file.Length] = list = [];
                list.Add(new Candidate(client, file.FullName, file.Length, rank));
            }
        }

        // Only sizes stored by two or more clients can be duplicates across clients.
        var groups = bySize.Values.Where(g => g.Select(c => c.Client).Distinct().Count() > 1).ToList();
        Total = groups.Sum(g => g.Count);

        var sets = new List<DuplicateSet>();
        long dupBytes = 0, sharedBytes = 0, otherDrive = 0;
        var dupFiles = 0;
        var byClient = new Dictionary<SyncClientKind, long>();
        foreach (var group in groups)
        {
            var byHash = new Dictionary<string, List<(Candidate File, FileId Id)>>(StringComparer.Ordinal);
            foreach (var file in group)
            {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref done);
                if (FileId.Of(file.Path) is not { } id || Hash(file.Path) is not { } hash)
                    continue;
                if (!byHash.TryGetValue(hash, out var same))
                    byHash[hash] = same = [];
                same.Add((file, id));
            }
            foreach (var same in byHash.Values)
            {
                if (same.Select(s => s.File.Client).Distinct().Count() < 2)
                    continue;
                var ordered = same.OrderBy(s => s.File.Rank).ToList();
                var master = ordered[0];
                var copies = new List<(SyncClientKind, string)>();
                foreach (var (file, id) in ordered.Skip(1))
                {
                    if (file.Client == master.File.Client)
                        continue; // a client's own duplicates are its business
                    if (id.SameFile(master.Id))
                        sharedBytes += file.Size;
                    else if (id.Volume != master.Id.Volume)
                        otherDrive += file.Size;
                    else
                    {
                        copies.Add((file.Client, file.Path));
                        dupBytes += file.Size;
                        dupFiles++;
                        byClient[file.Client] = byClient.GetValueOrDefault(file.Client) + file.Size;
                    }
                }
                if (copies.Count > 0)
                    sets.Add(new DuplicateSet(master.File.Size, master.File.Client, master.File.Path, copies));
            }
        }

        Sets = sets;
        DuplicateBytes = dupBytes;
        DuplicateFiles = dupFiles;
        AlreadySharedBytes = sharedBytes;
        OtherDriveBytes = otherDrive;
        BytesByClient = byClient;
        LinkedBytes = 0;
        LinkedFiles = 0;
        SkippedFiles = 0;
        FinishedAt = DateTime.Now;
        State = DedupeState.Scanned;
    }

    /// <summary>The cache's files: everything below the folder except dot folders (the clients' own bookkeeping) and temp/download folders.</summary>
    private static IEnumerable<FileInfo> EnumerateCache(string folder)
    {
        var root = new DirectoryInfo(folder);
        if (!root.Exists)
            yield break;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            FileSystemInfo[] entries;
            try
            {
                entries = dir.GetFileSystemInfos();
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo sub)
                {
                    if (!sub.Name.StartsWith('.') && !sub.Name.Equals("downloads", StringComparison.OrdinalIgnoreCase) &&
                        (sub.Attributes & FileAttributes.ReparsePoint) == 0)
                        pending.Push(sub);
                }
                else if (entry is FileInfo file)
                    yield return file;
            }
        }
    }

    private static string? Hash(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20,
                                              FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (IOException)
        {
            return null; // deleted or locked meanwhile
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- link

    private void DoLink(CancellationToken token)
    {
        long linkedBytes = 0;
        int linked = 0, skipped = 0;
        foreach (var set in Sets)
        {
            foreach (var (_, copy) in set.Copies)
            {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref done);
                if (LinkOne(set, copy))
                {
                    linked++;
                    linkedBytes += set.Size;
                }
                else
                    skipped++;
            }
        }
        LinkedBytes = linkedBytes;
        LinkedFiles = linked;
        SkippedFiles = skipped;
        Sets = [];
        FinishedAt = DateTime.Now;
        State = DedupeState.Linked;
    }

    /// <summary>
    /// Replaces one copy with a hard link to the master: checks both are still the same content, makes the link under a
    /// temp name next to the copy, then moves it over the copy in one step. Anything off (changed, gone, open in another
    /// program) leaves the copy as it was.
    /// </summary>
    private static bool LinkOne(DuplicateSet set, string copy)
    {
        var temp = copy + ".usync-link.tmp";
        try
        {
            var master = new FileInfo(set.Master);
            var dup = new FileInfo(copy);
            if (!master.Exists || !dup.Exists || master.Length != set.Size || dup.Length != set.Size)
                return false;
            if (FileId.Of(set.Master) is not { } mid || FileId.Of(copy) is not { } did || mid.SameFile(did) || mid.Volume != did.Volume)
                return false;
            if (!SameBytes(set.Master, copy))
                return false;

            if (File.Exists(temp))
                File.Delete(temp);
            if (!CreateHardLinkW(temp, set.Master, IntPtr.Zero))
                return false;
            File.Move(temp, copy, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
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

    /// <summary>Byte for byte (the scan's hashes are a few minutes old by now).</summary>
    private static bool SameBytes(string a, string b)
    {
        const int size = 1 << 20;
        using var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, size, FileOptions.SequentialScan);
        using var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, size, FileOptions.SequentialScan);
        if (fa.Length != fb.Length)
            return false;
        var ba = new byte[size];
        var bb = new byte[size];
        while (true)
        {
            var ra = fa.ReadAtLeast(ba, size, throwOnEndOfStream: false);
            var rb = fb.ReadAtLeast(bb, size, throwOnEndOfStream: false);
            if (ra != rb || !ba.AsSpan(0, ra).SequenceEqual(bb.AsSpan(0, rb)))
                return false;
            if (ra < size)
                return true;
        }
    }

    public void Dispose()
    {
        cts.Cancel();
        try
        {
            work?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // shutting down
        }
        cts.Dispose();
    }

    // ---------------------------------------------------------------- Win32

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);

    // FILETIMEs are two 4-byte halves: Pack = 4 keeps the longs from being padded to 8.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

    /// <summary>Which file on which volume a path is (two hard links to one file share it).</summary>
    private readonly record struct FileId(uint Volume, ulong Index)
    {
        public bool SameFile(FileId other) => Volume == other.Volume && Index == other.Index;

        public static FileId? Of(string path)
        {
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (!GetFileInformationByHandle(handle, out var info))
                    return null;
                return new FileId(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
