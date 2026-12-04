using System;
using System.Collections.Generic;
using System.IO;

namespace UnitySync.Health;

/// <summary>What the duplicate scan knows about one cache file, valid while its listed size and write time are unchanged.</summary>
/// <param name="Size">Size, as the folder listing showed it.</param>
/// <param name="WriteTicks">Last write time (UTC ticks), as the folder listing showed it.</param>
/// <param name="Id">The file behind the name (hard links share it).</param>
/// <param name="Sample">Hash of the file's first and last 32 KiB; null until needed.</param>
/// <param name="Full">SHA-256 of the whole file; null until needed.</param>
internal sealed record ScanEntry(long Size, long WriteTicks, FileId Id, byte[]? Sample, byte[]? Full);

/// <summary>
/// The duplicate scan's memory, by path: a later scan opens nothing whose listing (size, write time) is unchanged.
/// The clients never rewrite a cache file in place (they write a temp file and move it in, which shows up as a new
/// write time), so an unchanged listing means unchanged content. Saved next to the plugin config.
/// </summary>
internal sealed class HashCache
{
    private const int Magic = 0x48535955; // "UYSH"
    private const int FormatVersion = 2;

    private readonly string path;
    private Dictionary<string, ScanEntry> entries = new(StringComparer.OrdinalIgnoreCase);

    public HashCache(string path)
    {
        this.path = path;
        Load();
    }

    /// <summary>The entry for this path, if the listing still matches it.</summary>
    public ScanEntry? Get(string file, long size, long writeTicks) =>
        entries.TryGetValue(file, out var e) && e.Size == size && e.WriteTicks == writeTicks ? e : null;

    public void Set(string file, ScanEntry entry) => entries[file] = entry;

    /// <summary>Drops every path not in <paramref name="listed"/> (deleted files). Only after a complete listing.</summary>
    public void KeepOnly(HashSet<string> listed)
    {
        var kept = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, e) in entries)
        {
            if (listed.Contains(file))
                kept[file] = e;
        }
        entries = kept;
    }

    /// <summary>Writes the cache. Never throws: a lost cache only costs a slower scan.</summary>
    public void Save()
    {
        try
        {
            var temp = path + ".tmp";
            using (var w = new BinaryWriter(new BufferedStream(File.Create(temp), 1 << 16)))
            {
                w.Write(Magic);
                w.Write(FormatVersion);
                w.Write(entries.Count);
                foreach (var (file, e) in entries)
                {
                    w.Write(file);
                    w.Write(e.Size);
                    w.Write(e.WriteTicks);
                    w.Write(e.Id.Volume);
                    w.Write(e.Id.Index);
                    WriteHash(w, e.Sample);
                    WriteHash(w, e.Full);
                }
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Plugin.Log.Warning($"[UnitySync] Couldn't save the duplicate scan's memory: {ex.Message}");
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(path))
                return;
            using var r = new BinaryReader(new BufferedStream(File.OpenRead(path), 1 << 16));
            if (r.ReadInt32() != Magic || r.ReadInt32() != FormatVersion)
                return;
            var count = r.ReadInt32();
            for (var i = 0; i < count; i++)
            {
                var file = r.ReadString();
                var size = r.ReadInt64();
                var ticks = r.ReadInt64();
                var id = new FileId(r.ReadUInt32(), r.ReadUInt64());
                entries[file] = new ScanEntry(size, ticks, id, ReadHash(r), ReadHash(r));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            entries.Clear(); // damaged: start over
        }
    }

    private static void WriteHash(BinaryWriter w, byte[]? hash)
    {
        w.Write((byte)(hash?.Length ?? 0));
        if (hash != null)
            w.Write(hash);
    }

    private static byte[]? ReadHash(BinaryReader r)
    {
        var length = r.ReadByte();
        return length == 0 ? null : r.ReadBytes(length);
    }
}
