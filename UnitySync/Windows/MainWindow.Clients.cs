using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using System.Linq;
using phys1ksUI;
using UnitySync.Common;
using UnitySync.Clients;
using UnitySync.Health;

namespace UnitySync.Windows;

/// <summary>Clients: one compact card per sync client: whether UnitySync can reach it, its connection, and its counts.</summary>
internal sealed partial class MainWindow
{
    private void DrawClients()
    {
        // Problems between clients (shared folders) first; each client's own are on its card.
        foreach (var issue in hub.Cache.Issues)
        {
            if (issue.Client == null)
                W.Banner(issue.Text, issue.Level == IssueLevel.Error ? Theme.Negative : Theme.Warning,
                         icon: FontAwesomeIcon.ExclamationTriangle, id: issue.Text);
        }

        foreach (var kind in config.Priority)
        {
            var s = hub.Get(kind).Snapshot;
            using (W.Card("client" + kind.Letter(), kind.DisplayName(), s.Version is { } v ? $"v{v}" : null))
            {
                var color = StateColor(s);
                W.StatusDot(color, s.Link == ClientLink.Starting);
                ImGui.SameLine();
                ImGui.TextColored(color == Theme.Faint ? Theme.Dim : Theme.Ink, StateLabel(s));
                if (s.Link == ClientLink.Attached && (s.DisplayName ?? s.Uid) is { } who)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(Theme.Faint, $"as {who}");
                }

                switch (s.Link)
                {
                    case ClientLink.Attached:
                        DrawClientCounts(s);
                        break;
                    case ClientLink.Error:
                        W.TextWrapped($"UnitySync couldn't read it: {s.Error}", Theme.Negative);
                        W.TextWrapped("Usually the client updated and changed how it works inside. UnitySync leaves it alone until that's fixed.", Theme.Faint);
                        break;
                    default:
                        W.TextWrapped(StateTooltip(s), Theme.Faint);
                        break;
                }
                DrawCacheLine(kind);
                var missing = hub.Get(kind).Missing;
                if (missing.Count > 0)
                {
                    W.TextWrapped($"Not available with this version: {string.Join(", ", missing.Keys.Select(f => f.Label()))}. " +
                                  "Everything else works; this usually comes back with a UnitySync update.", Theme.Warning);
                    if (ImGui.IsItemHovered())
                        W.Tooltip(string.Join('\n', missing.Select(m => $"{m.Key.Label()}: {m.Value} not found")));
                }
            }
            W.Spacer();
        }
        DrawDedupeCard();
    }

    private static void DrawClientCounts(ClientSnapshot s)
    {
        int online = 0, paused = 0, pausedByThem = 0;
        foreach (var p in s.Pairs)
        {
            if (p.Online)
                online++;
            if (p.WePaused)
                paused++;
            if (p.TheyPaused)
                pausedByThem++;
        }
        W.TextWrapped($"{s.Pairs.Count} pairs · {online} online · {paused} paused · {s.Groups.Count} syncshells", Theme.Dim);
        var loading = s.Handled.Count;
        W.TextWrapped($"Loading {loading} {(loading == 1 ? "character" : "characters")} right now." +
                      (pausedByThem > 0 ? $" {pausedByThem} paused you." : string.Empty), Theme.Faint);
    }

    private void DrawCacheLine(SyncClientKind kind)
    {
        ClientCache? cache = null;
        foreach (var c in hub.Cache.Caches)
        {
            if (c.Client == kind)
                cache = c;
        }
        if (cache == null)
            return;
        var drive = cache.Drive switch
        {
            DriveKind.Ssd => " · SSD",
            DriveKind.Hdd => " · hard drive",
            DriveKind.Network => " · network drive",
            DriveKind.Removable => " · removable drive",
            _ => string.Empty,
        };
        W.TextWrapped($"Cache: {cache.Folder ?? "not set"}{drive}", Theme.Faint);
        foreach (var issue in hub.Cache.Issues)
        {
            if (issue.Client == kind)
                W.TextWrapped(issue.Text, issue.Level == IssueLevel.Error ? Theme.Negative : Theme.Warning);
        }
    }
}
