using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using phys1ksUI;
using UnitySync.Clients;
using UnitySync.Sync;

namespace UnitySync.Windows;

/// <summary>
/// People: everyone from all three clients, one slim row each: a dot, the client badges (click one to pause or unpause
/// there), the name, and a menu. A solid badge is the client loading them right now.
/// </summary>
internal sealed partial class MainWindow
{
    private static readonly string[] PeopleFilters = ["All", "Online", "Nearby", "Multi", "Paused"];
    private const int PausedFilter = 4;
    private static readonly string[] ClientFilters = ["All", .. SyncClients.DefaultPriority.Select(k => k.DisplayName())];

    private string peopleSearch = string.Empty;
    private int peopleFilter;
    private int clientFilter; // 0 = all, else 1 + index in the client order
    private List<Person> shownPeople = [];
    private (int Version, string Search, int Filter, int Client) shownKey = (-1, string.Empty, -1, -1);
    private string? menuPersonKey;
    private bool openMenu;

    private void DrawPeople()
    {
        DrawIdentities();
        var plusW = ImGui.GetFrameHeight();
        W.SearchBox("##peoplesearch", ref peopleSearch, "Search...", W.Avail() - plusW - ImGui.GetStyle().ItemSpacing.X);
        ImGui.SameLine();
        if (W.IconButton(FontAwesomeIcon.UserPlus, "##addpair", "Add a pair"))
            OpenAddPair();
        var stuckOnline = 0;
        foreach (var p in hub.People)
        {
            if (p.Stuck && p.Online)
                stuckOnline++;
        }
        PeopleFilters[PausedFilter] = stuckOnline > 0 ? $"Paused ({stuckOnline})" : "Paused";
        W.Segmented("peoplefilter", PeopleFilters, ref peopleFilter, -1f);
        if (ImGui.IsItemHovered())
            W.Tooltip("Paused: people paused on every client they're on (by you, by UnitySync, or a client's performance auto-pause). " +
                      "The number counts the ones online now.");
        W.Segmented("clientfilter", ClientFilters, ref clientFilter, -1f);
        W.Spacer();

        if (!config.AutoManage)
            DrawDoubleLoadBanner();
        DrawCacheBanner();

        RebuildShownPeople();
        if (shownPeople.Count == 0)
        {
            W.TextWrapped(hub.People.Count == 0 ? "No pairs yet. Connect Lightless, PlayerSync or Snowcloak and they'll show up here." : "Nobody matches.", Theme.Faint);
            return;
        }

        var rowH = Theme.S(28f);
        using (new Theme.StyleScope().Var(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 0f)))
        {
            if (ImGui.BeginChild("##peoplelist", new Vector2(0, 0), false))
            {
                var clipper = ImGui.ImGuiListClipper();
                try
                {
                    clipper.Begin(shownPeople.Count, rowH);
                    while (clipper.Step())
                    {
                        var start = Math.Max(0, clipper.DisplayStart);
                        var end = Math.Min(shownPeople.Count, clipper.DisplayEnd);
                        for (var i = start; i < end; i++)
                        {
                            ImGui.PushID(i);
                            DrawPersonRow(shownPeople[i], rowH);
                            ImGui.PopID();
                        }
                    }
                    clipper.End();
                }
                finally
                {
                    clipper.Destroy();
                }
            }
            ImGui.EndChild();
        }

        if (openMenu)
        {
            openMenu = false;
            ImGui.OpenPopup("##personmenu");
        }
        DrawPersonMenu();
    }

    private void DrawDoubleLoadBanner()
    {
        var doubled = 0;
        foreach (var p in hub.People)
        {
            if (p.LoadedBy.Count > 1)
                doubled++;
        }
        if (doubled > 0)
            W.Banner(doubled == 1
                         ? "1 person is being loaded by two clients. Turn on automatic in Settings, or pause one."
                         : $"{doubled} people are being loaded by two clients. Turn on automatic in Settings, or pause one.",
                     Theme.Warning, icon: FontAwesomeIcon.ExclamationTriangle, id: "doubled");
    }

    private int dismissedCacheVersion = -1;

    /// <summary>Cache folder problems, pointing at the Clients page (dismissed until the problems change).</summary>
    private void DrawCacheBanner()
    {
        var cache = hub.Cache;
        if (cache.Issues.Count == 0 || dismissedCacheVersion == cache.Version)
            return;
        var text = cache.Issues.Count == 1 ? $"{cache.Issues[0].Text} (Clients page)" : $"{cache.Issues.Count} cache folder problems. See the Clients page.";
        if (W.Banner(text, cache.HasErrors ? Theme.Negative : Theme.Warning, dismissable: true, FontAwesomeIcon.ExclamationTriangle, "cachebanner"))
            dismissedCacheVersion = cache.Version;
    }

    private void RebuildShownPeople()
    {
        var key = (hub.Version, peopleSearch, peopleFilter, clientFilter);
        if (key == shownKey)
            return;
        shownKey = key;
        var search = peopleSearch.Trim().ToLowerInvariant();
        shownPeople = [];
        foreach (var p in hub.People)
        {
            var keep = peopleFilter switch
            {
                1 => p.Online,
                2 => p.InRange || p.Visible,
                3 => p.Entries.Count > 1,
                PausedFilter => p.Stuck,
                _ => true,
            };
            if (keep && clientFilter > 0)
            {
                var kind = SyncClients.DefaultPriority[clientFilter - 1];
                keep = p.Entries.ContainsKey(kind);
            }
            if (keep && (search.Length == 0 || p.SearchText.Contains(search, StringComparison.Ordinal)))
                shownPeople.Add(p);
        }
    }

    // ---------------------------------------------------------------- one row

    private enum BadgeState { Loading, Syncing, PausedByYou, TooHeavy, PausedByThem, Offline }

    private static BadgeState StateOf(Person person, SyncClientKind kind, PairView e) =>
        person.LoadedBy.Contains(kind) ? BadgeState.Loading
        : e.TheyPaused ? BadgeState.PausedByThem
        : e.PerfPaused ? BadgeState.TooHeavy
        : e.WePaused ? BadgeState.PausedByYou
        : e.Online ? BadgeState.Syncing
        : BadgeState.Offline;

    private void DrawPersonRow(Person person, float rowH)
    {
        var dl = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var max = min + new Vector2(width, rowH);
        var cy = min.Y + rowH * 0.5f;
        var rowHovered = ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(min, max);
        if (rowHovered)
            dl.AddRectFilled(min, max, Theme.U32(Theme.Wash(0.04f)), Theme.Radius.Small);

        // Status dot: green while their character is around, gray online, faint offline.
        var dotColor = person.InRange || person.Visible ? Theme.Positive : person.Online ? Theme.Dim : Theme.Fade(Theme.Faint, 0.6f);
        W.StatusDot(dl, new Vector2(min.X + Theme.S(6f), cy), dotColor, false, Theme.S(3f));

        // Badges, each a pause toggle for that client.
        var x = min.X + Theme.S(16f);
        foreach (var kind in config.Priority)
        {
            if (!person.Entries.TryGetValue(kind, out var e))
                continue;
            var state = StateOf(person, kind, e);
            var color = ClientColor(kind);
            float w;
            if (state == BadgeState.Loading)
                w = W.DrawPill(dl, new Vector2(x, cy), kind.Letter(), color, Theme.Ground);
            else
                w = W.DrawChip(dl, new Vector2(x, cy), kind.Letter(),
                               state == BadgeState.Syncing ? color : Theme.Fade(color, state is BadgeState.PausedByYou or BadgeState.TooHeavy ? 0.45f : 0.25f));
            if (hub.IsPending(kind, e.Uid))
                dl.AddRect(new Vector2(x - 1, cy - rowH * 0.3f), new Vector2(x + w + 1, cy + rowH * 0.3f), Theme.U32(Theme.Accent), Theme.Radius.Chip);

            ImGui.SetCursorScreenPos(new Vector2(x, min.Y + rowH * 0.15f));
            if (ImGui.InvisibleButton($"##badge{kind.Letter()}", new Vector2(w, rowH * 0.7f)) && hub.Get(kind).CanAct && !hub.IsPending(kind, e.Uid))
                hub.SetPausedByHand(person, kind, !e.WePaused);
            if (ImGui.IsItemHovered())
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                W.Tooltip(BadgeTooltip(person, kind, e, state));
            }
            x += w + Theme.S(3f);
        }

        // Menu button on the right, then the name between.
        var menuSize = Theme.S(22f);
        var menuX = max.X - menuSize - Theme.S(2f);
        ImGui.SetCursorScreenPos(new Vector2(menuX, cy - menuSize * 0.5f));
        if (W.IconButton(FontAwesomeIcon.EllipsisV, "##menu", null, size: menuSize))
            OpenPersonMenu(person);

        // Paused everywhere: a one-click unpause on the best client, left of the menu.
        if (person.Stuck)
        {
            menuX -= menuSize + Theme.S(2f);
            ImGui.SetCursorScreenPos(new Vector2(menuX, cy - menuSize * 0.5f));
            var target = hub.UnpauseTarget(person);
            if (W.IconButton(FontAwesomeIcon.Play, "##unpause", UnpauseTooltip(person, target), enabled: target != null, size: menuSize))
                hub.Unpause(person);
        }

        var nameX = x + Theme.S(6f);
        var flagsW = 0f;
        if (person.Manual || hub.Autopilot.IsFrozen(person.Key))
        {
            flagsW = Theme.S(16f);
            var icon = person.Manual ? FontAwesomeIcon.HandPaper : FontAwesomeIcon.ExclamationTriangle;
            var glyphColor = person.Manual ? Theme.Faint : Theme.Warning;
            W.DrawGlyphCentered(dl, icon, new Vector2(menuX - flagsW - Theme.S(4f), min.Y), new Vector2(flagsW, rowH), glyphColor);
        }
        var nameColor = person.InRange || person.Visible ? Theme.Ink : person.Online ? Theme.Dim : Theme.Faint;
        var nameRoom = menuX - flagsW - Theme.S(8f) - nameX;
        if (peopleFilter == PausedFilter && nameRoom > Theme.S(120f))
        {
            // In the Paused view, why, after the name: "L too heavy · P you".
            var nameW = Math.Min(ImGui.CalcTextSize(person.DisplayName).X, nameRoom * 0.55f);
            RowText(dl, min, rowH, nameX, person.DisplayName, nameColor, nameW);
            var reasonX = nameX + nameW + Theme.S(8f);
            RowText(dl, min, rowH, reasonX, PauseReasons(person), Theme.Faint, nameX + nameRoom - reasonX);
        }
        else
            RowText(dl, min, rowH, nameX, person.DisplayName, nameColor, nameRoom);

        // The name area: hover for details, right-click for the menu.
        if (rowHovered && ImGui.IsMouseHoveringRect(new Vector2(nameX, min.Y), new Vector2(menuX - Theme.S(2f), max.Y)))
        {
            W.Tooltip(PersonTooltip(person));
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                OpenPersonMenu(person);
        }

        ImGui.SetCursorScreenPos(min);
        ImGui.Dummy(new Vector2(width, rowH));
    }

    private string BadgeTooltip(Person person, SyncClientKind kind, PairView e, BadgeState state)
    {
        var name = kind.DisplayName();
        var sb = new StringBuilder();
        sb.Append(name).Append(": ").Append(e.AliasOrUid);
        if (e.Alias != null)
            sb.Append(" (").Append(e.Uid).Append(')');
        sb.Append('\n').Append(state switch
        {
            BadgeState.Loading => "Loading them right now.",
            BadgeState.Syncing => "Syncing.",
            BadgeState.PausedByYou => config.ManagedPauses.Contains(Configuration.PairKey(kind, e.Uid))
                ? "Paused by UnitySync (another client has them)."
                : "Paused by you.",
            BadgeState.TooHeavy => $"Paused by {name} itself for going over its performance limits (VRAM, triangles or height).",
            BadgeState.PausedByThem => "They paused you here, so nothing syncs on this client.",
            _ => "Offline here.",
        });
        sb.Append(e.Direct ? "\nDirect pair." : "\nThrough syncshells only.");
        if (!hub.Get(kind).CanAct)
            sb.Append('\n').Append(name).Append(" isn't connected.");
        else if (hub.IsPending(kind, e.Uid))
            sb.Append("\nWaiting for ").Append(name).Append("'s server...");
        else
            sb.Append("\n\nClick to ").Append(e.WePaused ? "unpause" : "pause").Append(" on ").Append(name).Append('.');
        if (person.Entries.Count > 1 && !person.Manual && person.KeyKnown)
            sb.Append(" UnitySync will then leave this person to you.");
        return sb.ToString();
    }

    /// <summary>Why each client isn't syncing them, shortest form: "L too heavy · P you · S they paused".</summary>
    private string PauseReasons(Person person)
    {
        var parts = new List<string>();
        foreach (var kind in config.Priority)
        {
            if (person.Entries.TryGetValue(kind, out var e))
                parts.Add($"{kind.Letter()} {PauseReason(kind, e)}");
        }
        return string.Join(" · ", parts);
    }

    private string PauseReason(SyncClientKind kind, PairView e) =>
        e.TheyPaused ? "they paused"
        : e.PerfPaused ? "too heavy"
        : e.WePaused ? config.ManagedPauses.Contains(Configuration.PairKey(kind, e.Uid)) ? "UnitySync" : "you"
        : "open";

    private string UnpauseTooltip(Person person, SyncClientKind? target)
    {
        var sb = new StringBuilder("Paused on every client:\n");
        foreach (var kind in config.Priority)
        {
            if (!person.Entries.TryGetValue(kind, out var e))
                continue;
            var why = PauseReason(kind, e) switch
            {
                "too heavy" => "auto-paused for being too heavy",
                "UnitySync" => "paused by UnitySync",
                "you" => "paused by you",
                "they paused" => "they paused you",
                var other => other,
            };
            sb.Append("  ").Append(kind.DisplayName()).Append(": ").Append(why).Append('\n');
        }
        if (target is not { } t)
        {
            sb.Append("\nNothing to unpause from here: ");
            sb.Append(person.Entries.Values.Any(e => e.PerfPaused && !e.WePaused)
                ? "Snowcloak holds heavy characters itself. Raise its limits (Settings, Performance limits) or whitelist them in Snowcloak."
                : "the clients that could sync them aren't connected.");
            return sb.ToString();
        }
        sb.Append("\nClick to unpause on ").Append(t.DisplayName()).Append('.');
        if (person.Entries[t].PerfPaused)
            sb.Append(' ').Append(t.DisplayName()).Append(" auto-paused them for being too heavy, so it may pause them again unless the limit is raised.");
        return sb.ToString();
    }

    private string PersonTooltip(Person person)
    {
        var sb = new StringBuilder(person.DisplayName);
        sb.Append('\n').Append(person.Subtitle);
        if (person.InRange)
            sb.Append("\nNearby");
        else if (person.Online)
            sb.Append("\nOnline");
        if (!person.KeyKnown && person.Entries.Count == 1)
            sb.Append("\nNot seen yet, so UnitySync can't tell if they're also on another client.");
        if (person.Manual)
            sb.Append("\nYou manage this person by hand.");
        if (hub.Autopilot.IsFrozen(person.Key))
            sb.Append("\nUnitySync stopped managing them: they kept switching clients. See Activity.");
        if (hub.PinOf(person) is { } pin)
            sb.Append("\nPrefers ").Append(pin.DisplayName()).Append('.');
        if (hub.IsAlwaysAllowed(person))
            sb.Append("\nAlways allowed: no performance auto-pause.");
        if (person.CharacterName is { } character && character != person.DisplayName)
            sb.Append("\nCharacter: ").Append(character).Append(person.Online ? string.Empty : " (last seen)");
        if (hub.NoteOf(person) is { } note && note != person.DisplayName)
            sb.Append("\nNote: ").Append(note);
        sb.Append("\n\nRight-click for more.");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- the person menu

    private void OpenPersonMenu(Person person)
    {
        menuPersonKey = person.Key;
        openMenu = true;
    }

    private void DrawPersonMenu()
    {
        if (!ImGui.BeginPopup("##personmenu"))
            return;
        try
        {
            var person = menuPersonKey == null ? null : hub.People.FirstOrDefault(p => p.Key == menuPersonKey);
            if (person == null)
            {
                ImGui.CloseCurrentPopup();
                return;
            }
            ImGui.TextColored(Theme.Ink, person.DisplayName);
            ImGui.Separator();

            if (person.Stuck && hub.UnpauseTarget(person) is { } target)
            {
                if (ImGui.MenuItem($"Unpause on {target.DisplayName()}"))
                    hub.Unpause(person);
                if (!hub.IsAlwaysAllowed(person) && ImGui.MenuItem($"Unpause on {target.DisplayName()} and always allow"))
                {
                    hub.SetAlwaysAllowed(person, true);
                    hub.Unpause(person);
                }
                ImGui.Separator();
            }

            foreach (var kind in config.Priority)
            {
                if (!person.Entries.TryGetValue(kind, out var e))
                    continue;
                var label = $"{(e.WePaused ? "Unpause" : "Pause")} on {kind.DisplayName()}";
                if (ImGui.MenuItem(label, string.Empty, false, hub.Get(kind).CanAct && !hub.IsPending(kind, e.Uid)))
                    hub.SetPausedByHand(person, kind, !e.WePaused);
            }

            if (person.Entries.Count > 1 && person.KeyKnown)
            {
                ImGui.Separator();
                if (ImGui.MenuItem("Let UnitySync pick the client", string.Empty, !person.Manual, config.AutoManage))
                    hub.SetManaged(person, person.Manual);
                if (hub.Autopilot.IsFrozen(person.Key) && ImGui.MenuItem("Start managing them again"))
                    hub.SetManaged(person, true);
                if (ImGui.BeginMenu("Preferred client", config.AutoManage))
                {
                    var pin = hub.PinOf(person);
                    if (ImGui.MenuItem("The usual order", string.Empty, pin == null))
                        hub.SetPin(person, null);
                    foreach (var kind in config.Priority)
                    {
                        if (person.Entries.ContainsKey(kind) && ImGui.MenuItem(kind.DisplayName(), string.Empty, pin == kind))
                            hub.SetPin(person, kind);
                    }
                    ImGui.EndMenu();
                }
            }

            ImGui.Separator();
            var reload = hub.ReloadTargets(person);
            if (ImGui.MenuItem(reload.Count > 0 ? $"Reload their appearance ({Letters(reload)})" : "Reload their appearance",
                               string.Empty, false, reload.Count > 0))
                hub.Reload(person);
            if (ImGui.MenuItem("Note...", string.Empty, false, person.Entries.Keys.Any(k => hub.Get(k).Can(ClientFeature.Notes))))
                OpenNote(person);
            var allowed = hub.IsAlwaysAllowed(person);
            if (ImGui.MenuItem("Always allow (no performance auto-pause)", string.Empty, allowed,
                               allowed || person.Entries.Keys.Any(k => hub.Get(k).Can(ClientFeature.AlwaysAllow))))
                hub.SetAlwaysAllowed(person, !allowed);

            var canPair = hub.CanPairDirectly(person);
            var direct = hub.DirectOn(person);
            if (canPair.Count > 0 || direct.Count > 0)
                ImGui.Separator();
            if (canPair.Count > 0 && ImGui.MenuItem($"Pair directly on {Letters(canPair)}"))
                hub.PairEverywhere(person);
            if (direct.Count > 0 && ImGui.MenuItem($"Remove pair ({Letters(direct)})..."))
                OpenRemove(person);
        }
        finally
        {
            // Unwinding to a kit catch site: its recovery ends the popup.
            if (!KitRecovery.Unwinding)
                ImGui.EndPopup();
        }
    }

    private static string Letters(IEnumerable<SyncClientKind> kinds) => string.Join(", ", kinds.Select(k => k.DisplayName()));
}
