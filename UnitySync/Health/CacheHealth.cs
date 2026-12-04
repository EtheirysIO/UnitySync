using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using UnitySync.Clients;

namespace UnitySync.Health;

internal enum IssueLevel { Warning, Error }

internal sealed record CacheIssue(IssueLevel Level, string Text, SyncClientKind? Client = null);

/// <summary>One client's cache folder, as its own config.json has it.</summary>
internal sealed record ClientCache(SyncClientKind Client, string? Folder, bool Exists, DriveKind Drive);

/// <summary>
/// Checks the clients' cache folders: each set and existing, none shared with another client or nested in one, none
/// inside Penumbra's mod folder (or the other way round), and none on a hard drive or a network share.
/// The folders are read from each client's config.json on disk, so this works even while a client is unloaded.
/// </summary>
internal sealed class CacheHealth
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);

    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<string> penumbraModDirectory =
        Plugin.PluginInterface.GetIpcSubscriber<string>("Penumbra.GetModDirectory");

    private DateTime nextCheck = DateTime.MinValue;

    public IReadOnlyList<ClientCache> Caches { get; private set; } = [];

    public IReadOnlyList<CacheIssue> Issues { get; private set; } = [];

    public string? PenumbraFolder { get; private set; }

    /// <summary>Bumped when the issues change.</summary>
    public int Version { get; private set; }

    public bool HasErrors => Issues.Any(i => i.Level == IssueLevel.Error);

    /// <summary>Checks again if it's time (framework thread: the Penumbra IPC wants it).</summary>
    public void Tick(DateTime now, bool force = false)
    {
        if (!force && now < nextCheck)
            return;
        nextCheck = now + CheckEvery;
        Check();
    }

    private void Check()
    {
        try
        {
            PenumbraFolder = penumbraModDirectory.InvokeFunc() is { Length: > 0 } dir ? dir : null;
        }
        catch
        {
            PenumbraFolder = null; // Penumbra not loaded
        }

        var caches = new List<ClientCache>();
        var issues = new List<CacheIssue>();
        foreach (var kind in SyncClients.DefaultPriority)
        {
            var (installed, _, _) = Interop.LoadedPlugins.Status(Plugin.PluginInterface, kind.InternalName());
            if (!installed)
                continue;
            var folder = ReadCacheFolder(kind);
            var exists = folder != null && Directory.Exists(folder);
            var drive = folder != null ? StorageProbe.KindOf(folder) : DriveKind.Unknown;
            caches.Add(new ClientCache(kind, folder, exists, drive));
            var name = kind.DisplayName();

            if (folder == null)
            {
                issues.Add(new CacheIssue(IssueLevel.Warning, $"{name} has no cache folder set yet.", kind));
                continue;
            }
            if (!exists)
                issues.Add(new CacheIssue(IssueLevel.Warning, $"{name}'s cache folder doesn't exist: {folder}", kind));
            if (PenumbraFolder != null && (Inside(folder, PenumbraFolder) || Inside(PenumbraFolder, folder)))
                issues.Add(new CacheIssue(IssueLevel.Error,
                    $"{name}'s cache folder is {(Same(folder, PenumbraFolder) ? "Penumbra's mod folder" : Inside(folder, PenumbraFolder) ? "inside Penumbra's mod folder" : "around Penumbra's mod folder")}. " +
                    "The client deletes old cache files on its own and can take your mods with them. Give it its own folder outside Penumbra's.", kind));
            switch (drive)
            {
                case DriveKind.Hdd:
                    issues.Add(new CacheIssue(IssueLevel.Warning,
                        $"{name}'s cache is on a hard drive ({Path.GetPathRoot(folder)}). Characters will load slowly; an SSD is strongly recommended.", kind));
                    break;
                case DriveKind.Network:
                    issues.Add(new CacheIssue(IssueLevel.Warning,
                        $"{name}'s cache is on a network drive. Characters will load slowly and the client may lose files; use a local SSD.", kind));
                    break;
                case DriveKind.Removable:
                    issues.Add(new CacheIssue(IssueLevel.Warning,
                        $"{name}'s cache is on a removable drive. If it's unplugged the client loses its cache; a local SSD is better.", kind));
                    break;
            }
        }

        // Shared or nested between clients: each client cleans its cache on its own and deletes the others' files.
        for (var i = 0; i < caches.Count; i++)
        {
            for (var j = i + 1; j < caches.Count; j++)
            {
                var (a, b) = (caches[i], caches[j]);
                if (a.Folder == null || b.Folder == null)
                    continue;
                string? how = Same(a.Folder, b.Folder) ? "share the same cache folder"
                            : Inside(a.Folder, b.Folder) ? $"overlap: {a.Client.DisplayName()}'s cache is inside {b.Client.DisplayName()}'s"
                            : Inside(b.Folder, a.Folder) ? $"overlap: {b.Client.DisplayName()}'s cache is inside {a.Client.DisplayName()}'s"
                            : null;
                if (how != null)
                    issues.Add(new CacheIssue(IssueLevel.Error,
                        $"{a.Client.DisplayName()} and {b.Client.DisplayName()} {how}. Each one cleans up its cache on its own and deletes " +
                        "the other's files, so both keep re-downloading. Give each client its own folder."));
            }
        }

        Caches = caches;
        if (!issues.Select(x => x.Text).SequenceEqual(Issues.Select(x => x.Text)))
        {
            Issues = issues;
            Version++;
        }
    }

    /// <summary>The CacheFolder setting from the client's config.json (null when unset or unreadable).</summary>
    private static string? ReadCacheFolder(SyncClientKind kind)
    {
        try
        {
            var configs = Plugin.PluginInterface.ConfigDirectory.Parent?.FullName;
            if (configs == null)
                return null;
            var path = Path.Combine(configs, kind.InternalName(), "config.json");
            if (!File.Exists(path))
                return null;
            // The clients write it while running: open shared.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return doc.RootElement.TryGetProperty("CacheFolder", out var value) && value.GetString() is { Length: > 0 } folder ? folder : null;
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug(ex, $"[UnitySync] Couldn't read {kind.DisplayName()}'s config.json");
            return null;
        }
    }

    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\', '/');
        }
        catch
        {
            return path.TrimEnd('\\', '/');
        }
    }

    private static bool Same(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="inner"/> is <paramref name="outer"/> or a folder below it.</summary>
    private static bool Inside(string inner, string outer)
    {
        var i = Normalize(inner);
        var o = Normalize(outer);
        return string.Equals(i, o, StringComparison.OrdinalIgnoreCase) ||
               i.StartsWith(o + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
