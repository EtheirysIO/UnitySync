using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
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

/// <summary>One file content stored by more than one client: the copy kept, and the copies to turn into links to it.</summary>
internal sealed record DuplicateSet(long Size, SyncClientKind MasterClient, string Master, List<(SyncClientKind Client, string Path)> Copies);

/// <summary>
/// Finds files with identical content across the clients' cache folders and frees the space by replacing the copies in
/// lower-priority clients with hard links to the highest-priority client's copy. Every client keeps a valid file at the
/// same path, so nothing is downloaded again; names don't matter (PlayerSync names files by SHA-1, Lightless by
/// SHA-256). Safe because the clients never write into an existing cache file: they write a temp file and move it into
/// place, which replaces just that client's name. A client deleting its copy only removes its name.
/// </summary>
internal sealed class CacheDedupe : BackgroundJob
{
    /// <summary>Files changed this recently may still be downloading: left alone.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromMinutes(2);

    private volatile DedupeState state;

    public DedupeState State => state;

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

    protected override string Name => "cache dedupe";

    protected override void OnFailed() => state = DedupeState.Failed;

    /// <summary>Starts a scan of these folders, given best client first. Framework thread.</summary>
    public void Scan(IReadOnlyList<(SyncClientKind Client, string Folder)> folders) =>
        Start(token => DoScan(folders, token), () => state = DedupeState.Scanning);

    /// <summary>Links every copy found by the last scan. Framework thread.</summary>
    public void Link()
    {
        if (Busy || State != DedupeState.Scanned || Sets.Count == 0)
            return;
        var total = Sets.Sum(s => s.Copies.Count);
        Start(DoLink, () =>
        {
            state = DedupeState.Linking;
            SetTotal(total);
        });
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
        SetTotal(groups.Sum(g => g.Count));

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
                Step();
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
        state = DedupeState.Scanned;
    }

    /// <summary>The cache's files, without temp and download folders (dot folders, the clients' own bookkeeping, are skipped too).</summary>
    private static IEnumerable<FileInfo> EnumerateCache(string folder) =>
        SharedFiles.Walk(folder, dir => dir.Name.Equals("downloads", StringComparison.OrdinalIgnoreCase));

    private static string? Hash(string path)
    {
        try
        {
            using var stream = SharedFiles.OpenRead(path, 1 << 20, FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // deleted or locked meanwhile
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
                Step();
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
        state = DedupeState.Linked;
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
            if (!NativeFiles.CreateHardLink(temp, set.Master))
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
        using var fa = SharedFiles.OpenRead(a, size, FileOptions.SequentialScan);
        using var fb = SharedFiles.OpenRead(b, size, FileOptions.SequentialScan);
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
}
