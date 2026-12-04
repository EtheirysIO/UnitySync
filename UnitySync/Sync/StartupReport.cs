using System;
using System.Collections.Generic;
using System.Linq;
using UnitySync.Clients;

namespace UnitySync.Sync;

/// <summary>What the first check after loading found and did.</summary>
internal sealed class StartupReport
{
    public DateTime Time { get; } = DateTime.Now;

    /// <summary>People seen on two or more clients (the ones UnitySync looks after).</summary>
    public int MultiClient { get; set; }

    /// <summary>People that were syncing on more than one client at once, and what was done.</summary>
    public List<(string Person, SyncClientKind Kept, List<SyncClientKind> Paused)> Deduped { get; } = [];

    /// <summary>People nearby with nothing syncing, handed to another client.</summary>
    public List<(string Person, SyncClientKind To)> FailedOver { get; } = [];

    /// <summary>Clients that weren't connected when the check ran.</summary>
    public List<SyncClientKind> Missing { get; } = [];

    public bool AutoManageOff { get; set; }

    public int PausedCount => Deduped.Sum(d => d.Paused.Count);

    /// <summary>The report in words (also what's printed to chat, minus the details).</summary>
    public string Text(bool details = true)
    {
        var sb = new System.Text.StringBuilder();
        if (AutoManageOff)
            sb.Append($"Automatic is off. {MultiClient} {People(MultiClient)} on more than one client.");
        else if (Deduped.Count == 0 && FailedOver.Count == 0)
            sb.Append($"Checked {MultiClient} {People(MultiClient)} on more than one client: everyone was already on just one.");
        else
        {
            sb.Append($"Checked {MultiClient} {People(MultiClient)} on more than one client.");
            if (Deduped.Count > 0)
            {
                var byClient = Deduped.SelectMany(d => d.Paused).GroupBy(k => k)
                                .Select(g => $"{g.Count()} on {g.Key.DisplayName()}");
                sb.Append($" {Deduped.Count} {People(Deduped.Count)} were syncing twice; paused {PausedCount} ({string.Join(", ", byClient)}).");
            }
            if (FailedOver.Count > 0)
                sb.Append($" Switched {FailedOver.Count} nearby {People(FailedOver.Count)} with nothing syncing to another client.");
        }
        if (Missing.Count > 0)
            sb.Append($" Not connected: {SyncClients.Names(Missing)}.");
        if (details)
        {
            foreach (var (person, kept, paused) in Deduped)
                sb.Append($"\n• {person}: kept {kept.DisplayName()}, paused {SyncClients.Names(paused)}");
            foreach (var (person, to) in FailedOver)
                sb.Append($"\n• {person}: switched to {to.DisplayName()}");
        }
        return sb.ToString();
    }

    private static string People(int n) => n == 1 ? "person" : "people";
}
