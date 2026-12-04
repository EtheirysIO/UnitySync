using System;
using System.Buffers.Binary;
using System.IO;

namespace UnitySync.Audio;

/// <summary>
/// Makes a silent copy of a sound file (.scd): every sound in it replaced, in place, by a moment of silence. Nothing
/// moves: same size, same offsets, the sound, track and layout tables the game looks sounds up by untouched. Only the
/// bytes of each audio entry change.
/// <para>
/// Each audio entry becomes MS-ADPCM (codec 12, the game's usual one for effects) with one block of zero data, which
/// decodes to silence; same channels and sample rate, no loop. It's written over the start of the original entry (the
/// original sound data is far bigger) and the rest of the original data is zeroed. Entries too small to hold it (a sound
/// of a few milliseconds) are left as they are.
/// </para>
/// </summary>
internal static class SilentSound
{
    private const int CodecMsAdpcm = 12;
    private const int EntryHeader = 0x20;
    private const int AdpcmInfo = 0x5C;       // WAVEFORMATEX with the ADPCM coefficients, padded
    private const int BlockPerChannel = 256;
    private const int SamplesPerBlock = 500;  // (256 - 7) * 2 + 2

    private static readonly short[] Coefficients = [256, 0, 512, -256, 0, 0, 192, 64, 240, 0, 460, -208, 392, -232];

    /// <summary>Writes the silent copy of <paramref name="source"/> to <paramref name="target"/>. False when it can't be made.</summary>
    public static bool Write(string source, string target)
    {
        try
        {
            if (Make(File.ReadAllBytes(source)) is not { } silent)
                return false;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temp = target + ".tmp";
            File.WriteAllBytes(temp, silent);
            File.Move(temp, target, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The silent copy, or null when this isn't a sound file or nothing in it could be silenced.</summary>
    public static byte[]? Make(byte[] original)
    {
        if (original.Length < 0x44 || !original.AsSpan(0, 8).SequenceEqual("SEDBSSCF"u8))
            return null;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(0x32));
        var table = (long)BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(0x3C));
        if (count == 0 || table + 4L * count > original.Length)
            return null;

        var d = (byte[])original.Clone();
        var silenced = 0;
        for (var i = 0; i < count; i++)
        {
            var at = (long)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)table + 4 * i));
            if (at == 0 || at + EntryHeader > d.Length)
                continue;
            var size = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan((int)at));
            var channels = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan((int)at + 4));
            var rate = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan((int)at + 8));
            if (size <= 0 || channels is < 1 or > 8 || rate is < 8000 or > 192000)
                continue; // an empty slot
            // The entry spans at least its header and its data; the silent one has to fit in that.
            var room = Math.Min(d.Length - at, EntryHeader + (long)size);
            var silent = SilentEntry(channels, rate);
            if (silent.Length > room)
                continue;
            d.AsSpan((int)at, (int)room).Clear();
            silent.CopyTo(d.AsSpan((int)at));
            silenced++;
        }
        return silenced > 0 ? d : null;
    }

    private static byte[] SilentEntry(int channels, int rate)
    {
        var blockAlign = BlockPerChannel * channels;
        var entry = new byte[EntryHeader + AdpcmInfo + blockAlign]; // the data block stays all zero: silence
        var s = entry.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(s, blockAlign);           // data size
        BinaryPrimitives.WriteInt32LittleEndian(s[4..], channels);
        BinaryPrimitives.WriteInt32LittleEndian(s[8..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(s[12..], CodecMsAdpcm);
        // loop start / end stay 0: no loop
        BinaryPrimitives.WriteInt32LittleEndian(s[24..], AdpcmInfo);

        var w = s[EntryHeader..];
        BinaryPrimitives.WriteInt16LittleEndian(w, 2);                     // WAVE_FORMAT_ADPCM
        BinaryPrimitives.WriteInt16LittleEndian(w[2..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(w[4..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(w[8..], (int)((long)rate * blockAlign / SamplesPerBlock));
        BinaryPrimitives.WriteInt16LittleEndian(w[12..], (short)blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(w[14..], 4);               // bits per sample
        BinaryPrimitives.WriteInt16LittleEndian(w[16..], 32);              // extra bytes
        BinaryPrimitives.WriteInt16LittleEndian(w[18..], SamplesPerBlock);
        BinaryPrimitives.WriteInt16LittleEndian(w[20..], 7);               // coefficient pairs
        for (var i = 0; i < Coefficients.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(w[(22 + 2 * i)..], Coefficients[i]);
        return entry;
    }
}
