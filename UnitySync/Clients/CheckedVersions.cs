using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace UnitySync.Clients;

/// <summary>
/// The client versions the nightly client watcher had checked when this build was made (.github/client-versions.json,
/// embedded), so the Clients page can say when a client is newer than anything UnitySync was checked against.
/// </summary>
internal static class CheckedVersions
{
    private static readonly Dictionary<SyncClientKind, Version> Newest = Load();

    /// <summary>True when this client version is newer than every version checked for this build.</summary>
    public static bool IsNewer(SyncClientKind kind, Version? version) =>
        version != null && Newest.TryGetValue(kind, out var newest) && version > newest;

    public static Version? NewestChecked(SyncClientKind kind) => Newest.GetValueOrDefault(kind);

    private static Dictionary<SyncClientKind, Version> Load()
    {
        var newest = new Dictionary<SyncClientKind, Version>();
        try
        {
            using var stream = typeof(CheckedVersions).Assembly.GetManifestResourceStream("UnitySync.client-versions.json");
            if (stream == null)
                return newest;
            var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
            foreach (var (key, result) in entries)
            {
                // "Lightless 3.3.3.1": "ok" (or "broken", also a version that was checked).
                var parts = key.Split(' ');
                if (parts.Length != 2 || !Enum.TryParse<SyncClientKind>(parts[0], out var kind) || !Version.TryParse(parts[1], out var v))
                    continue;
                if (!newest.TryGetValue(kind, out var current) || v > current)
                    newest[kind] = v;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[UnitySync] Couldn't read the checked client versions: {ex.Message}");
        }
        return newest;
    }
}
