using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using phys1ksUI;
using UnitySync.Clients;

namespace UnitySync.Windows;

/// <summary>Syncshells: every client's syncshells in one slim list, with the syncshell-wide pause.</summary>
internal sealed partial class MainWindow
{
    private sealed record ShellRow(GroupView Group, int Online, int Total);

    private string shellSearch = string.Empty;
    private List<ShellRow> shownShells = [];
    private (int Version, string Search) shellsKey = (-1, string.Empty);

    private void DrawSyncshells()
    {
        W.SearchBox("##shellsearch", ref shellSearch, "Search syncshells...", W.Avail());
        W.Spacer();

        RebuildShownShells();
        if (shownShells.Count == 0)
        {
            W.TextWrapped(shellSearch.Length == 0 ? "No syncshells on any connected client." : "No syncshell matches.", Theme.Faint);
            return;
        }

        var rowH = Theme.S(28f);
        using (new Theme.StyleScope().Var(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 0f)))
        {
            if (ImGui.BeginChild("##shelllist", new Vector2(0, 0), false))
            {
                for (var i = 0; i < shownShells.Count; i++)
                {
                    ImGui.PushID(i);
                    DrawShellRow(shownShells[i], rowH);
                    ImGui.PopID();
                }
            }
            ImGui.EndChild();
        }
    }

    private void RebuildShownShells()
    {
        var key = (hub.Version, shellSearch);
        if (key == shellsKey)
            return;
        shellsKey = key;
        var search = shellSearch.Trim();
        var rows = new List<ShellRow>();
        foreach (var kind in config.Priority)
        {
            var snapshot = hub.Get(kind).Snapshot;
            var online = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in snapshot.Pairs)
            {
                if (p.Online)
                    online.Add(p.Uid);
            }
            var start = rows.Count;
            foreach (var g in snapshot.Groups)
            {
                if (search.Length > 0 &&
                    !g.AliasOrGid.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                    !g.Gid.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                    !(g.Owner?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
                    continue;
                var count = 0;
                foreach (var uid in g.MemberUids)
                {
                    if (online.Contains(uid))
                        count++;
                }
                rows.Add(new ShellRow(g, count, g.MemberUids.Count));
            }
            // Client priority (the loop), then by name inside each client.
            rows.Sort(start, rows.Count - start, Comparer<ShellRow>.Create((a, b) =>
                string.Compare(a.Group.AliasOrGid, b.Group.AliasOrGid, StringComparison.OrdinalIgnoreCase)));
        }
        shownShells = rows;
    }

    private void DrawShellRow(ShellRow row, float rowH)
    {
        var g = row.Group;
        var dl = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var max = min + new Vector2(width, rowH);
        var cy = min.Y + rowH * 0.5f;
        var hovered = ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(min, max);
        if (hovered)
            dl.AddRectFilled(min, max, Theme.U32(Theme.Wash(0.04f)), Theme.Radius.Small);

        var color = ClientColor(g.Client);
        var x = min.X + Theme.S(4f);
        x += W.DrawChip(dl, new Vector2(x, cy), g.Client.Letter(), g.WePaused ? Theme.Fade(color, 0.35f) : color) + Theme.S(8f);

        // Pause button, then the member count, then the name in what's left.
        var buttonSize = Theme.S(22f);
        var buttonX = max.X - buttonSize - Theme.S(2f);
        var client = hub.Get(g.Client);
        var pending = hub.IsGroupPending(g.Client, g.Gid);
        var name = g.Client.DisplayName();
        var tooltip = !client.CanAct ? $"{name} isn't connected."
                    : pending ? $"Waiting for {name}'s server..."
                    : g.WePaused ? $"Paused on {name}. Click to unpause the whole syncshell."
                    : $"Pause the whole syncshell on {name}. Members you also pair with directly, or paused as sticky, aren't affected.";
        ImGui.SetCursorScreenPos(new Vector2(buttonX, cy - buttonSize * 0.5f));
        var icon = pending ? FontAwesomeIcon.Hourglass : g.WePaused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause;
        if (W.IconButton(icon, "##shellpause", tooltip, enabled: client.CanDo(ClientFeature.SyncshellPause) && !pending, size: buttonSize))
            hub.SetGroupPaused(g.Client, g, !g.WePaused);

        var count = $"{row.Online}/{row.Total}";
        var countW = ImGui.CalcTextSize(count).X;
        var countX = buttonX - Theme.S(8f) - countW;
        RowText(dl, min, rowH, countX, count, row.Online > 0 ? Theme.Dim : Theme.Faint, countW + 1f);
        RowText(dl, min, rowH, x, g.AliasOrGid, g.WePaused ? Theme.Faint : Theme.Ink, countX - Theme.S(8f) - x);

        if (hovered && ImGui.IsMouseHoveringRect(min, new Vector2(buttonX - Theme.S(2f), max.Y)))
            W.Tooltip($"{g.AliasOrGid} on {name}\n{g.Gid}{(g.Owner != null ? $"\nOwned by {g.Owner}" : string.Empty)}\n" +
                      $"{row.Online} of {row.Total} members online{(g.WePaused ? "\nPaused" : string.Empty)}");

        ImGui.SetCursorScreenPos(min);
        ImGui.Dummy(new Vector2(width, rowH));
    }
}
