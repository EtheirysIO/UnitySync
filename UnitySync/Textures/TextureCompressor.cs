using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Ipc;
using Lumina.Data.Files;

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

/// <summary>One uncompressed texture your character uses, from one of your Penumbra mods.</summary>
internal sealed record OwnTexture(string Path, string Relative, TexFile.TextureFormat Format, int Width, int Height, long Size, long Saving)
{
    /// <summary>
    /// Likely holds exact values rather than colors (Dawntrail's dye ID maps, small lookup tables): lossy BC7 could
    /// break it, so it starts unticked.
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
}

/// <summary>A set of originals saved before a conversion, restorable as a whole.</summary>
internal sealed record TextureBackup(string Folder, DateTime When, int Count, long Bytes);

/// <summary>
/// Compresses the uncompressed textures your own character wears to BC7, with Penumbra's own converter (the same call
/// the sync clients' "convert textures" buttons use). Only files inside Penumbra's mod folder are touched, and every
/// original is copied to a backup first (UnitySync's config folder), so a set can be restored. Everyone who syncs you
/// downloads less and spends a quarter of the VRAM on those textures.
/// </summary>
internal sealed class TextureCompressor : IDisposable
{
    private const int Bc7Tex = 7; // Penumbra.Api.Enums.TextureType.Bc7Tex
    private const int RedrawNormal = 0; // Penumbra.Api.Enums.RedrawType.Redraw
    private const string ManifestName = "unitysync-backup.json";

    private readonly ICallGateSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]> resourcePaths =
        Plugin.PluginInterface.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5");
    private readonly ICallGateSubscriber<string> modDirectory =
        Plugin.PluginInterface.GetIpcSubscriber<string>("Penumbra.GetModDirectory");
    private readonly ICallGateSubscriber<string, string, int, bool, Task> convert =
        Plugin.PluginInterface.GetIpcSubscriber<string, string, int, bool, Task>("Penumbra.ConvertTextureFile");
    private readonly ICallGateSubscriber<int, int, object> redraw =
        Plugin.PluginInterface.GetIpcSubscriber<int, int, object>("Penumbra.RedrawObject.V5");

    private readonly CancellationTokenSource cts = new();
    private CancellationTokenSource? runCts;
    private int done;

    public CompressState State { get; private set; }
    public int Done => done;
    public int Total { get; private set; }
    public string? Error { get; private set; }

    /// <summary>What the last scan found, biggest saving first.</summary>
    public IReadOnlyList<OwnTexture> Found { get; private set; } = [];

    /// <summary>Paths unticked in the list: left as they are.</summary>
    public HashSet<string> Skipped { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int ConvertedCount { get; private set; }
    public long ConvertedSaving { get; private set; }
    public int FailedCount { get; private set; }

    public IReadOnlyList<TextureBackup> Backups { get; private set; } = [];

    public bool Busy => State is CompressState.Scanning or CompressState.Converting or CompressState.Restoring;

    private static string BackupRoot => Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "texture-backups");

    public TextureCompressor() => LoadBackups();

    // ---------------------------------------------------------------- scan

    /// <summary>The last scan looked at every installed mod (not only what you wear).</summary>
    public bool ScannedEverything { get; private set; }

    /// <summary>
    /// Looks at what your character wears right now, or with <paramref name="everything"/> at every .tex in every
    /// installed mod. Framework thread (Penumbra's IPC); the files are read in the background.
    /// </summary>
    public void Scan(bool everything = false)
    {
        if (Busy)
            return;
        string mods;
        Dictionary<string, HashSet<string>>? paths = null;
        try
        {
            mods = modDirectory.InvokeFunc();
            if (!everything)
                paths = resourcePaths.InvokeFunc([0])?.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Fail("Penumbra isn't available: " + ex.Message);
            return;
        }
        if (string.IsNullOrEmpty(mods) || !Directory.Exists(mods) || (!everything && paths == null))
        {
            Fail(everything ? "Penumbra's mod folder couldn't be found." : "Penumbra didn't return your character's files. Are you logged in, with Penumbra on?");
            return;
        }

        var root = Path.GetFullPath(mods).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        State = CompressState.Scanning;
        ScannedEverything = everything;
        Error = null;
        Skipped.Clear();
        done = 0;
        Total = 0;
        Run(() =>
        {
            var files = everything
                ? EnumerateTextures(root)
                : paths!.Keys
                        .Where(p => p.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(p))
                        .Select(Path.GetFullPath)
                        .Where(p => p.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
            Total = files.Count;
            var found = new List<OwnTexture>();
            foreach (var file in files)
            {
                Interlocked.Increment(ref done);
                if (ReadHeader(file) is not var (format, width, height) || Saving(format) is not { } fraction)
                    continue;
                var size = new FileInfo(file).Length;
                found.Add(new OwnTexture(file, file[root.Length..], format, width, height, size, (long)(size * fraction)));
            }
            Found = found.OrderByDescending(t => t.Saving).ToList();
            foreach (var risky in found.Where(t => t.Risky))
                Skipped.Add(risky.Path);
            State = CompressState.Scanned;
        });
    }

    /// <summary>Every .tex below the mod folder, skipping dot folders (Penumbra's and tools' own data).</summary>
    private static List<string> EnumerateTextures(string root)
    {
        var result = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (!Path.GetFileName(sub).StartsWith('.'))
                        pending.Push(sub);
                }
                result.AddRange(Directory.EnumerateFiles(dir, "*.tex"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // unreadable folder: skip it
            }
        }
        return result;
    }

    /// <summary>Bytes the backup of the ticked textures needs, and what's free where backups go.</summary>
    public (long Needed, long Free) BackupSpace()
    {
        long free;
        try
        {
            free = new DriveInfo(Path.GetPathRoot(Plugin.PluginInterface.ConfigDirectory.FullName)!).AvailableFreeSpace;
        }
        catch
        {
            free = -1;
        }
        return (Selected.Sum(t => t.Size), free);
    }

    /// <summary>Stops a running conversion after the current texture (what's done stays done and backed up).</summary>
    public void Cancel() => runCts?.Cancel();

    public bool Cancelled { get; private set; }

    /// <summary>Format and size from the .tex header (Lumina's TexHeader layout), or null when it isn't one.</summary>
    private static (TexFile.TextureFormat, int, int)? ReadHeader(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 80)
                return null;
            reader.ReadUInt32(); // attributes
            var format = (TexFile.TextureFormat)reader.ReadUInt32();
            var width = reader.ReadUInt16();
            var height = reader.ReadUInt16();
            return (format, width, height);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The share of the file BC7 saves, for formats worth converting (8-bit color only; not HDR or single-channel).</summary>
    private static double? Saving(TexFile.TextureFormat format) => format switch
    {
        TexFile.TextureFormat.B8G8R8A8 or TexFile.TextureFormat.B8G8R8X8 => 0.75, // 4 bytes a pixel → 1
        TexFile.TextureFormat.B4G4R4A4 or TexFile.TextureFormat.B5G5R5A1 => 0.5,  // 2 → 1
        _ => null,
    };

    public IEnumerable<OwnTexture> Selected => Found.Where(t => !Skipped.Contains(t.Path));

    // ---------------------------------------------------------------- convert

    /// <summary>Backs up and converts every ticked texture, then redraws you. Framework thread.</summary>
    public void Convert()
    {
        var targets = Selected.ToList();
        if (Busy || targets.Count == 0)
            return;
        string mods;
        try
        {
            mods = Path.GetFullPath(modDirectory.InvokeFunc());
        }
        catch (Exception ex)
        {
            Fail("Penumbra isn't available: " + ex.Message);
            return;
        }

        State = CompressState.Converting;
        done = 0;
        Total = targets.Count;
        Cancelled = false;
        runCts?.Dispose();
        runCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        var token = runCts.Token;
        Run(() =>
        {
            var folder = Path.Combine(BackupRoot, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss"));
            var saved = new List<string>();
            int converted = 0, failed = 0;
            long saving = 0;
            foreach (var texture in targets)
            {
                if (token.IsCancellationRequested)
                {
                    Cancelled = !cts.IsCancellationRequested;
                    break;
                }
                Interlocked.Increment(ref done);
                var backup = Path.Combine(folder, texture.Relative);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(texture.Path, backup, overwrite: true);
                    saved.Add(texture.Relative);
                    WriteManifest(folder, mods, saved); // kept current: a crash mid-way still restores what was changed

                    convert.InvokeFunc(texture.Path, texture.Path, Bc7Tex, true).GetAwaiter().GetResult();
                    if (ReadHeader(texture.Path) is (TexFile.TextureFormat.BC7, _, _))
                    {
                        converted++;
                        saving += texture.Saving;
                    }
                    else
                    {
                        File.Copy(backup, texture.Path, overwrite: true); // didn't come out as BC7: put the original back
                        failed++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Plugin.Log.Warning(ex, $"[UnitySync] Converting {texture.Relative}");
                    try
                    {
                        if (File.Exists(backup))
                            File.Copy(backup, texture.Path, overwrite: true);
                    }
                    catch
                    {
                        // the backup stays; Restore can still bring it back
                    }
                    failed++;
                }
            }
            ConvertedCount = converted;
            ConvertedSaving = saving;
            FailedCount = failed;
            Found = [];
            LoadBackups();
            State = CompressState.Converted;
            RedrawSelf();
        });
    }

    // ---------------------------------------------------------------- backups

    private sealed record Manifest(string ModDirectory, List<string> Files);

    private static void WriteManifest(string folder, string mods, List<string> files) =>
        File.WriteAllText(Path.Combine(folder, ManifestName), JsonSerializer.Serialize(new Manifest(mods, files)));

    private void LoadBackups()
    {
        var list = new List<TextureBackup>();
        try
        {
            if (Directory.Exists(BackupRoot))
            {
                foreach (var dir in new DirectoryInfo(BackupRoot).GetDirectories())
                {
                    if (ReadManifest(dir.FullName) is not { } manifest)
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
        Backups = list.OrderByDescending(b => b.When).ToList();
    }

    private static Manifest? ReadManifest(string folder)
    {
        try
        {
            var path = Path.Combine(folder, ManifestName);
            return File.Exists(path) ? JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Copies a backup's originals back over the converted files, then redraws you.</summary>
    public void Restore(TextureBackup backup)
    {
        if (Busy || ReadManifest(backup.Folder) is not { } manifest)
            return;
        string mods;
        try
        {
            mods = Path.GetFullPath(modDirectory.InvokeFunc());
        }
        catch
        {
            mods = manifest.ModDirectory; // Penumbra off: the folder it had then
        }
        State = CompressState.Restoring;
        done = 0;
        Total = manifest.Files.Count;
        Run(() =>
        {
            foreach (var relative in manifest.Files)
            {
                Interlocked.Increment(ref done);
                var source = Path.Combine(backup.Folder, relative);
                var target = Path.Combine(mods, relative);
                if (File.Exists(source) && Directory.Exists(Path.GetDirectoryName(target)))
                    File.Copy(source, target, overwrite: true);
            }
            State = CompressState.Idle;
            RedrawSelf();
        });
    }

    /// <summary>Deletes a backup (its originals are gone for good).</summary>
    public void Delete(TextureBackup backup)
    {
        if (Busy)
            return;
        try
        {
            if (backup.Folder.StartsWith(BackupRoot, StringComparison.OrdinalIgnoreCase))
                Directory.Delete(backup.Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Plugin.Log.Warning(ex, "[UnitySync] Deleting a texture backup");
        }
        LoadBackups();
    }

    // ---------------------------------------------------------------- helpers

    private void RedrawSelf() => Plugin.Framework.RunOnFrameworkThread(() =>
    {
        try
        {
            redraw.InvokeAction(0, RedrawNormal);
        }
        catch
        {
            // Penumbra gone: the change shows on the next redraw
        }
    });

    private void Fail(string message)
    {
        Error = message;
        State = CompressState.Failed;
    }

    private void Run(Action action) => Task.Run(() =>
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
            Plugin.Log.Error(ex, "[UnitySync] Texture compression");
            Fail(ex.Message);
        }
    });

    public void Dispose()
    {
        cts.Cancel();
        runCts?.Dispose();
        cts.Dispose();
    }
}
