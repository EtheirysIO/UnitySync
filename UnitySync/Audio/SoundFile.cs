using System;
using System.Buffers.Binary;
using System.IO;
using UnitySync.Common;

namespace UnitySync.Audio;

/// <summary>What a sound file (.scd) holds: its longest sound, and whether any sound loops (music usually does).</summary>
internal readonly record struct SoundInfo(TimeSpan Length, bool Loops);

/// <summary>
/// Reads the length of a game sound file (.scd) from its headers, without decoding anything.
/// <para>
/// Layout: a 0x30-byte header, then counts and table offsets; the u16 at 0x32 is the number of audio entries and the u32
/// at 0x3C the offset of their offset table. Each entry starts with: data size, channels, sample rate, codec, loop
/// start, loop end, extra header size. Length per codec: Ogg Vorbis (6) from the last Ogg page's sample position;
/// MS-ADPCM (12) at 4 bits per sample; PCM (1) at 16 bits per sample. Empty slots (size 0) are skipped.
/// </para>
/// </summary>
internal static class SoundFile
{
    private const int CodecPcm = 1;
    private const int CodecVorbis = 6;
    private const int CodecMsAdpcm = 12;
    private const int EntryHeader = 0x20;

    /// <summary>Reads the length of the longest sound in the file. Null when it isn't a sound file or can't be read.</summary>
    public static SoundInfo? Read(string path)
    {
        try
        {
            using var stream = SharedFiles.OpenRead(path, 1, FileOptions.RandomAccess);
            var head = new byte[0x44];
            if (stream.Read(head, 0, head.Length) < head.Length || !head.AsSpan(0, 8).SequenceEqual("SEDBSSCF"u8))
                return null;
            var count = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(0x32));
            var table = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0x3C));
            if (count == 0 || count > 4096 || table + 4L * count > stream.Length)
                return null;

            var offsets = ReadAt(stream, table, 4 * count);
            var longest = TimeSpan.Zero;
            var loops = false;
            for (var i = 0; i < count; i++)
            {
                var at = BinaryPrimitives.ReadUInt32LittleEndian(offsets.AsSpan(4 * i));
                if (at == 0 || at + EntryHeader > stream.Length)
                    continue;
                var entry = ReadAt(stream, at, EntryHeader);
                var size = BinaryPrimitives.ReadInt32LittleEndian(entry);
                var channels = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(4));
                var rate = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(8));
                var codec = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(12));
                var loopEnd = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(20));
                var extra = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(24));
                if (size <= 0 || channels is < 1 or > 8 || rate is < 8000 or > 192000)
                    continue; // an empty slot
                var dataEnd = Math.Min(stream.Length, at + EntryHeader + (long)Math.Max(0, extra) + size);
                var seconds = codec switch
                {
                    CodecVorbis => VorbisSamples(stream, at + EntryHeader, dataEnd) / (double)rate,
                    CodecMsAdpcm => size * 2.0 / channels / rate,
                    CodecPcm => size / 2.0 / channels / rate,
                    _ => 0,
                };
                if (seconds > longest.TotalSeconds)
                    longest = TimeSpan.FromSeconds(seconds);
                loops |= loopEnd > 0;
            }
            return new SoundInfo(longest, loops);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The sample count of an Ogg Vorbis stream: the granule position of its last page, found in the stream's last 64 KiB
    /// (an Ogg page is at most 65,307 bytes). 0 when there's no plain Ogg page (an encrypted stream).
    /// </summary>
    private static long VorbisSamples(Stream stream, long start, long end)
    {
        var from = Math.Max(start, end - 65536);
        var tail = ReadAt(stream, from, (int)(end - from));
        var search = tail.AsSpan();
        while (search.LastIndexOf("OggS"u8) is var page and >= 0)
        {
            // A real page header: version 0, and room for the granule position. Audio bytes can spell "OggS" too.
            if (page + 14 <= tail.Length && tail[page + 4] == 0)
                return Math.Max(0, BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(page + 6)));
            search = search[..page];
        }
        return 0;
    }

    private static byte[] ReadAt(Stream stream, long offset, int length)
    {
        var buffer = new byte[length];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        return buffer;
    }
}
