using System;
using System.Collections.Generic;
using System.Linq;
using UnitySync.Clients;

namespace UnitySync.Sync;

/// <summary>
/// Keeps the clients' auto-pause limits the same. While shared limits are on, every few seconds each attached client's
/// values are compared with UnitySync's and any that differ are written back (so a change made in a client's own
/// settings is undone: the shared ones are changed in UnitySync). Each client then saves them in its own way.
/// </summary>
internal sealed class PerformanceSync(SyncHub hub, Configuration config, ActivityLog log)
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);

    /// <summary>After an edit, wait this long for the next one before writing to the clients (no half-typed numbers).</summary>
    private static readonly TimeSpan ChangeSettle = TimeSpan.FromSeconds(1.5);

    private DateTime nextCheck = DateTime.MinValue;

    /// <summary>The last values read from each client (for the comparison on the Settings page).</summary>
    public Dictionary<SyncClientKind, Dictionary<PerfSetting, object>> Current { get; } = [];

    /// <summary>Framework thread, after the clients were refreshed.</summary>
    public void Tick(DateTime now, bool force = false)
    {
        if (!force && now < nextCheck)
            return;
        nextCheck = now + CheckEvery;

        // Read first: new settings are copied from the clients before anything is written.
        foreach (var client in hub.Clients)
            Read(client);
        if (config.Performance.Enabled && SeedUnknown())
            Plugin.SaveConfig();

        foreach (var client in hub.Clients)
        {
            try
            {
                if (config.Performance.Enabled && client.Can(ClientFeature.Performance))
                {
                    var changed = client.WritePerformance(config.Performance);
                    if (changed.Count > 0)
                        log.Add(ActivityKind.Info, client.Kind.DisplayName(),
                                $"Set {string.Join(", ", changed.Select(PerformanceFields.Label))} to the shared limits.", client.Kind);
                }
                Read(client);
            }
            catch (Exception ex)
            {
                Current.Remove(client.Kind);
                Plugin.Log.Warning(ex, $"[UnitySync] Performance settings of {client.Kind.DisplayName()}");
            }
        }
    }

    private void Read(Clients.SyncClient client)
    {
        try
        {
            if (client.ReadPerformance() is { } values)
                Current[client.Kind] = values;
            else
                Current.Remove(client.Kind);
        }
        catch (Exception ex)
        {
            Current.Remove(client.Kind);
            Plugin.Log.Warning(ex, $"[UnitySync] Reading performance settings of {client.Kind.DisplayName()}");
        }
    }

    /// <summary>
    /// Copies every setting UnitySync hasn't taken over yet from the first client (in order) that has it, so turning
    /// shared limits on, or a UnitySync update adding a setting, starts from what the clients already do.
    /// </summary>
    private bool SeedUnknown()
    {
        var shared = config.Performance;
        var seeded = false;
        foreach (var setting in Enum.GetValues<PerfSetting>())
        {
            if (shared.Known.Contains(setting))
                continue;
            foreach (var kind in config.Priority)
            {
                if (!Current.TryGetValue(kind, out var values) || !values.TryGetValue(setting, out var value))
                    continue;
                shared.Set(setting, value);
                shared.Known.Add(setting);
                seeded = true;
                break;
            }
        }
        return seeded;
    }

    /// <summary>Turns shared limits on, starting from the first client's own (in client order) so nothing jumps.</summary>
    public void Enable()
    {
        config.Performance.Known.Clear();
        config.Performance.Enabled = true;
        Plugin.SaveConfig();
        Tick(DateTime.UtcNow, force: true);
    }

    /// <summary>A shared setting was edited: saved with the config, and written to the clients once edits settle.</summary>
    public void Changed()
    {
        hub.MarkDirty();
        if (config.Performance.Enabled)
            nextCheck = DateTime.UtcNow + ChangeSettle;
    }
}
