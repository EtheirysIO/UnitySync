using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using UnitySync.Common;

namespace UnitySync.Textures;

/// <summary>A set of originals saved before a conversion, restorable as a whole.</summary>
internal sealed record TextureBackup(string Folder, DateTime When, int Count, long Bytes);

/// <summary>
/// Texture backups: one folder per conversion under UnitySync's config folder, holding the originals at their paths
/// relative to Penumbra's mod folder, and a manifest listing them (rewritten after every file, so a crash mid-way still
/// restores everything that was changed).
/// </summary>
internal static class TextureBackups
{
    private const string ManifestName = "unitysync-backup.json";

    public static string Root => Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "texture-backups");

    private sealed record Manifest(string ModDirectory, List<string> Files);

    /// <summary>A new, empty backup folder for a conversion starting now.</summary>
    public static string NewFolder() => Path.Combine(Root, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss"));

    /// <summary>Copies the original into the backup and records it. Throws if it couldn't be saved.</summary>
    public static string Save(string folder, string modDirectory, List<string> saved, OwnTexture texture)
    {
        var backup = Path.Combine(folder, texture.Relative);
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.Copy(texture.Path, backup, overwrite: true);
        saved.Add(texture.Relative);
        File.WriteAllText(Path.Combine(folder, ManifestName), JsonSerializer.Serialize(new Manifest(modDirectory, saved)));
        return backup;
    }

    public static IReadOnlyList<TextureBackup> List()
    {
        var list = new List<TextureBackup>();
        try
        {
            if (Directory.Exists(Root))
            {
                foreach (var dir in new DirectoryInfo(Root).GetDirectories())
                {
                    if (Read(dir.FullName) is not { } manifest)
                        continue;
                    var bytes = manifest.Files.Sum(f => new FileInfo(Path.Combine(dir.FullName, f)) is { Exists: true } fi ? fi.Length : 0);
                    list.Add(new TextureBackup(dir.FullName, dir.CreationTime, manifest.Files.Count, bytes));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Plugin.Log.Warning(ex, "[UnitySync] Reading texture backups");
        }
        return list.OrderByDescending(b => b.When).ToList();
    }

    /// <summary>
    /// (backup copy, file to restore) for every original in the backup. Targets are resolved against
    /// <paramref name="modDirectory"/> (null: the folder recorded at the time) and must stay inside it.
    /// </summary>
    public static List<(string Source, string Target)>? Files(TextureBackup backup, string? modDirectory)
    {
        if (Read(backup.Folder) is not { } manifest)
            return null;
        var mods = SharedFiles.NormalizeFolder(modDirectory ?? manifest.ModDirectory);
        var result = new List<(string, string)>();
        foreach (var relative in manifest.Files)
        {
            var source = Path.GetFullPath(Path.Combine(backup.Folder, relative));
            var target = Path.GetFullPath(Path.Combine(mods, relative));
            if (SharedFiles.IsInside(source, backup.Folder) && SharedFiles.IsInside(target, mods))
                result.Add((source, target));
        }
        return result;
    }

    /// <summary>Deletes a backup folder (only ever one under <see cref="Root"/>).</summary>
    public static void Delete(TextureBackup backup)
    {
        try
        {
            if (SharedFiles.IsInside(backup.Folder, Root) && !SharedFiles.NormalizeFolder(backup.Folder).Equals(SharedFiles.NormalizeFolder(Root), StringComparison.OrdinalIgnoreCase))
                Directory.Delete(backup.Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Plugin.Log.Warning(ex, "[UnitySync] Deleting a texture backup");
        }
    }

    private static Manifest? Read(string folder)
    {
        try
        {
            var path = Path.Combine(folder, ManifestName);
            return File.Exists(path) ? JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
