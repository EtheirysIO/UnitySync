using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Lumina.Data.Files;
using UnitySync.Common;
using UnitySync.Interop;

namespace UnitySync.Textures;

internal enum CompressState
{
    Idle,
    Scanning,
    Scanned,
    Converting,
    Converted,
    Restoring,
    Failed,
}

/// <summary>
/// Compresses uncompressed textures in your own mods to BC7 with Penumbra's converter (the same call the sync clients'
/// "convert textures" buttons use): the ones your character wears, or every texture in every installed mod. Only files
/// inside Penumbra's mod folder are touched, and every original is backed up first (<see cref="TextureBackups"/>).
/// Everyone who syncs you downloads less and spends a quarter of the VRAM on those textures.
/// </summary>
internal sealed class TextureCompressor : BackgroundJob
{
    private volatile CompressState state;

    public CompressState State => state;

    /// <summary>The last scan looked at every installed mod (not only what you wear).</summary>
    public bool ScannedEverything { get; private set; }

    /// <summary>What the last scan found, biggest saving first.</summary>
    public IReadOnlyList<OwnTexture> Found { get; private set; } = [];

    /// <summary>Paths unticked in the list: left as they are. Replaced as a whole by each scan; UI thread only after.</summary>
    public HashSet<string> Skipped { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    public int ConvertedCount { get; private set; }
    public long ConvertedSaving { get; private set; }
    public int FailedCount { get; private set; }

    public IReadOnlyList<TextureBackup> Backups { get; private set; } = TextureBackups.List();

    public IEnumerable<OwnTexture> Selected => Found.Where(t => !Skipped.Contains(t.Path));

    protected override string Name => "texture compression";

    protected override void OnFailed() => state = CompressState.Failed;

    // ---------------------------------------------------------------- scan

    /// <summary>
    /// Looks at what your character wears right now, or with <paramref name="everything"/> at every .tex in every
    /// installed mod. Framework thread (Penumbra's IPC); the files are read in the background.
    /// </summary>
    public void Scan(bool everything = false)
    {
        if (Busy)
            return;
        var mods = PenumbraIpc.ModDirectory();
        var paths = everything ? null : PenumbraIpc.OwnResourcePaths();
        if (mods == null || !Directory.Exists(mods) || (!everything && paths == null))
        {
            Fail(everything ? "Penumbra's mod folder couldn't be found. Is Penumbra on?"
                            : "Penumbra didn't return your character's files. Are you logged in, with Penumbra on?");
            return;
        }

        var root = SharedFiles.NormalizeFolder(mods) + Path.DirectorySeparatorChar;
        Start(token =>
        {
            var files = everything
                ? SharedFiles.Walk(root, pattern: "*.tex").Select(f => f.FullName).ToList()
                : paths!.Keys
                        .Where(p => p.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(p))
                        .Select(Path.GetFullPath)
                        .Where(p => p.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
            SetTotal(files.Count);
            var found = new List<OwnTexture>();
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                Step();
                if (OwnTexture.Read(file, root) is { } texture)
                    found.Add(texture);
            }
            Found = found.OrderByDescending(t => t.Saving).ToList();
            Skipped = new HashSet<string>(found.Where(t => t.Risky).Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
            state = CompressState.Scanned;
        }, () =>
        {
            state = CompressState.Scanning;
            ScannedEverything = everything;
        });
    }

    /// <summary>Bytes the backup of the ticked textures needs, and what's free where backups go (-1: unknown).</summary>
    public (long Needed, long Free) BackupSpace() =>
        (Selected.Sum(t => t.Size), SharedFiles.FreeSpace(Plugin.PluginInterface.ConfigDirectory.FullName));

    // ---------------------------------------------------------------- convert

    /// <summary>Backs up and converts every ticked texture, then redraws you. Framework thread.</summary>
    public void Convert()
    {
        var targets = Selected.ToList();
        if (Busy || targets.Count == 0)
            return;
        if (PenumbraIpc.ModDirectory() is not { } mods)
        {
            Fail("Penumbra isn't available.");
            return;
        }

        Start(token =>
        {
            var folder = TextureBackups.NewFolder();
            var saved = new List<string>();
            int converted = 0, failed = 0;
            long saving = 0;
            try
            {
                foreach (var texture in targets)
                {
                    token.ThrowIfCancellationRequested();
                    Step();
                    if (ConvertOne(texture, folder, mods, saved))
                    {
                        converted++;
                        saving += texture.Saving;
                    }
                    else
                    {
                        failed++;
                    }
                }
            }
            finally
            {
                // Stopped or not, report what was done and show it.
                ConvertedCount = converted;
                ConvertedSaving = saving;
                FailedCount = failed;
                Found = [];
                Backups = TextureBackups.List();
                state = CompressState.Converted;
                PenumbraIpc.RedrawSelf();
            }
        }, () =>
        {
            state = CompressState.Converting;
            SetTotal(targets.Count);
        });
    }

    /// <summary>Backs up one texture and converts it; puts the original back if it didn't come out as BC7.</summary>
    private static bool ConvertOne(OwnTexture texture, string folder, string mods, List<string> saved)
    {
        string? backup = null;
        try
        {
            backup = TextureBackups.Save(folder, mods, saved, texture);
            PenumbraIpc.ConvertTexture(texture.Path).GetAwaiter().GetResult();
            if (OwnTexture.ReadHeader(texture.Path) is (TexFile.TextureFormat.BC7, _, _))
                return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[UnitySync] Converting {texture.Relative}");
        }
        try
        {
            if (backup != null && File.Exists(backup))
                File.Copy(backup, texture.Path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Plugin.Log.Warning(ex, $"[UnitySync] Putting back {texture.Relative}; it's still in the backup");
        }
        return false;
    }

    // ---------------------------------------------------------------- backups

    /// <summary>Copies a backup's originals back over the converted files, then redraws you. Framework thread.</summary>
    public void Restore(TextureBackup backup)
    {
        if (Busy || TextureBackups.Files(backup, PenumbraIpc.ModDirectory()) is not { } files)
            return;
        Start(token =>
        {
            try
            {
                foreach (var (source, target) in files)
                {
                    token.ThrowIfCancellationRequested();
                    Step();
                    if (File.Exists(source) && Directory.Exists(Path.GetDirectoryName(target)))
                        File.Copy(source, target, overwrite: true);
                }
            }
            finally
            {
                state = CompressState.Idle;
                PenumbraIpc.RedrawSelf();
            }
        }, () =>
        {
            state = CompressState.Restoring;
            SetTotal(files.Count);
        });
    }

    /// <summary>Deletes a backup (its originals are gone for good).</summary>
    public void Delete(TextureBackup backup)
    {
        if (Busy)
            return;
        TextureBackups.Delete(backup);
        Backups = TextureBackups.List();
    }
}
