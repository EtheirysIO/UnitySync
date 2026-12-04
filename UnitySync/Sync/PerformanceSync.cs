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

    private DateTime nextCheck = DateTime.MinValue;

    /// <summary>The last values read from each client (for the comparison on the Settings page).</summary>
    public Dictionary<SyncClientKind, Dictionary<PerfSetting, object>> Current { get; } = [];

    /// <summary>Framework thread, after the clients were refreshed.</summary>
    public void Tick(DateTime now, bool force = false)
    {
        if (!force && now < nextCheck)
            return;
        nextCheck = now + CheckEvery;

        foreach (var client in hub.Clients)
        {
            try
            {
                if (config.Performance.Enabled)
                {
                    var changed = client.WritePerformance(config.Performance);
                    if (changed.Count > 0)
                        log.Add(ActivityKind.Info, client.Kind.DisplayName(),
                                $"Set {string.Join(", ", changed.Select(PerformanceFields.Label))} to the shared limits.", client.Kind);
                }
                if (client.ReadPerformance() is { } values)
                    Current[client.Kind] = values;
                else
                    Current.Remove(client.Kind);
            }
            catch (Exception ex)
            {
                Current.Remove(client.Kind);
                Plugin.Log.Warning(ex, $"[UnitySync] Performance settings of {client.Kind.DisplayName()}");
            }
        }
    }

    /// <summary>Turns shared limits on, starting from the first client's own (in client order) so nothing jumps.</summary>
    public void Enable()
    {
        Tick(DateTime.UtcNow, force: true);
        foreach (var kind in config.Priority)
        {
            if (!Current.TryGetValue(kind, out var values))
                continue;
            foreach (var (setting, value) in values)
                config.Performance.Set(setting, value);
            break;
        }
        config.Performance.Enabled = true;
        Plugin.SaveConfig();
        Tick(DateTime.UtcNow, force: true);
    }

    public void Changed()
    {
        Plugin.SaveConfig();
        if (config.Performance.Enabled)
            nextCheck = DateTime.MinValue;
    }
}
