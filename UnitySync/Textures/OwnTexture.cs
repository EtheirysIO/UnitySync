using System;
using System.IO;
using Lumina.Data.Files;
using UnitySync.Common;

namespace UnitySync.Textures;

/// <summary>One uncompressed texture in one of your Penumbra mods.</summary>
internal sealed record OwnTexture(string Path, string Relative, TexFile.TextureFormat Format, int Width, int Height, long Size, long Saving)
{
    /// <summary>
    /// Likely holds exact values rather than colors (dye ID maps, small lookup tables): lossy BC7 could break it, so it
    /// starts unticked.
    /// </summary>
    public bool Risky => IdMap || Small;

    /// <summary>A Dawntrail dye ID map: exact values per pixel, which lossy compression would change.</summary>
    public bool IdMap
    {
        get
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(Path);
            return name.EndsWith("_id", StringComparison.OrdinalIgnoreCase) || name.Contains("_id_", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Under 1024x1024: little to gain, and small textures are often lookup tables.</summary>
    public bool Small => (long)Width * Height < 1024L * 1024L;

    /// <summary>The mod's folder name (first part of the path inside Penumbra's mod folder).</summary>
    public string Mod => Relative.Split(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)[0];

    /// <summary>The texture at <paramref name="path"/> if it's worth converting, else null. <paramref name="root"/> ends with a separator.</summary>
    public static OwnTexture? Read(string path, string root)
    {
        if (ReadHeader(path) is not var (format, width, height) || SavingShare(format) is not { } share)
            return null;
        var size = new FileInfo(path).Length;
        return new OwnTexture(path, path[root.Length..], format, width, height, size, (long)(size * share));
    }

    /// <summary>Format and size from the .tex header (Lumina's TexHeader layout), or null when it isn't one.</summary>
    public static (TexFile.TextureFormat Format, int Width, int Height)? ReadHeader(string path)
    {
        try
        {
            using var stream = SharedFiles.OpenRead(path);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 80)
                return null;
            reader.ReadUInt32(); // attributes
            var format = (TexFile.TextureFormat)reader.ReadUInt32();
            return (format, reader.ReadUInt16(), reader.ReadUInt16());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The share of the file BC7 saves, for formats worth converting (8-bit color only; not HDR or single-channel).</summary>
    private static double? SavingShare(TexFile.TextureFormat format) => format switch
    {
        TexFile.TextureFormat.B8G8R8A8 or TexFile.TextureFormat.B8G8R8X8 => 0.75, // 4 bytes a pixel → 1
        TexFile.TextureFormat.B4G4R4A4 or TexFile.TextureFormat.B5G5R5A1 => 0.5,  // 2 → 1
        _ => null,
    };
}
