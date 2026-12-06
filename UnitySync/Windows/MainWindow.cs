using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using phys1ksUI;
using UnitySync.Clients;
using UnitySync.Sync;

namespace UnitySync.Windows;

/// <summary>
/// The main window: the phys1ksUI shell in its slim rail layout, sized like the sync clients' own windows. Pages:
/// People and Syncshells (every client merged, marked L / P / S / Sp), Sounds, Activity, Clients and Settings.
/// </summary>
internal sealed partial class MainWindow : KitWindow
{
    private enum Page { People, Syncshells, Sounds, Activity, Clients, Settings }

    private readonly SyncHub hub;
    private readonly Configuration config;
    private Page page = Page.People;

    public MainWindow(SyncHub hub, Configuration config)
        : base("UnitySync###UnitySyncMain", "UnitySync", FontAwesomeIcon.Link, new Vector2(330, 400))
    {
        this.hub = hub;
        this.config = config;
        Size = new Vector2(380, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    /// <summary>Opens the window on People (the installer's Open, /unitysync), or closes it if it's showing.</summary>
    internal void ToggleMain() => Toggle(Page.People);

    /// <summary>Opens the window on Settings (the installer's gear, /unitysync config), or closes it if it's showing.</summary>
    internal void ToggleSettings() => Toggle(Page.Settings);

    /// <summary>Opens the window on Sounds (/unitysync sounds).</summary>
    internal void ShowSounds()
    {
        IsOpen = true;
        page = Page.Sounds;
        Expand();
    }

    /// <summary>Opens the window on Activity (where the startup report is).</summary>
    internal void ShowActivity()
    {
        IsOpen = true;
        page = Page.Activity;
        Expand();
    }

    private void Toggle(Page target)
    {
        var showingTarget = target == Page.Settings ? page == Page.Settings : page != Page.Settings;
        if (IsOpen && !Compact && showingTarget)
        {
            IsOpen = false;
            return;
        }
        IsOpen = true;
        if (!showingTarget)
            page = target;
        Expand();
    }

    // ---------------------------------------------------------------- shell

    protected override bool Rail => true;

    protected override AccentColor Accent => config.Accent;

    protected override bool Colorblind => config.Colorblind;

    // The home page carries the plugin's name, like the clients' own windows; the others say where you are.
    protected override string PageTitle => page == Page.People ? "UnitySync" : page.ToString();

    protected override void DrawSidebarNav()
    {
        Nav(Page.People, FontAwesomeIcon.User, PeopleNavTooltip());
        Nav(Page.Syncshells, FontAwesomeIcon.Users, "Syncshells");
        Nav(Page.Sounds, FontAwesomeIcon.VolumeUp, "Sounds: who played custom sounds near you");
        Nav(Page.Activity, FontAwesomeIcon.History, "Activity: what UnitySync did");
        Nav(Page.Clients, FontAwesomeIcon.Plug, "Clients");
        W.Spacer();
        Nav(Page.Settings, FontAwesomeIcon.Cog, "Settings");
    }

    private string PeopleNavTooltip()
    {
        return $"People\n{hub.Counts.Online} online · {hub.People.Count} total";
    }

    private void Nav(Page target, FontAwesomeIcon icon, string tooltip)
    {
        if (W.NavIcon(target.ToString(), icon, page == target, tooltip))
            page = target;
    }

    /// <summary>Each client's connection, as dots at the foot of the rail (text on hover).</summary>
    protected override IReadOnlyList<StatusLine> GetStatusLines()
    {
        var lines = new List<StatusLine>(3);
        foreach (var kind in config.Priority)
        {
            var s = hub.Get(kind).Snapshot;
            lines.Add(new StatusLine($"{kind.DisplayName()} · {StateLabel(s)}", StateColor(s), Tooltip: StateTooltip(s),
                                     Badge: kind.Letter(), BadgeColor: ClientColor(kind)));
        }
        return lines;
    }

    protected override void DrawBody()
    {
        if (hub.LastError is { } error && W.Banner(error, Theme.Negative, dismissable: true, FontAwesomeIcon.ExclamationTriangle, "lasterror"))
            hub.LastError = null;

        switch (page)
        {
            case Page.People:
                DrawPeople();
                break;
            case Page.Syncshells:
                DrawSyncshells();
                break;
            case Page.Sounds:
                DrawSounds();
                break;
            case Page.Activity:
                DrawActivity();
                break;
            case Page.Clients:
                DrawClients();
                break;
            case Page.Settings:
                DrawSettings();
                break;
        }
    }

    protected override void DrawOverlays()
    {
        DrawAddPairModal();
        DrawRemoveModal();
        DrawNoteModal();
        DrawDeleteBackupModal();
        DrawCompressAllModal();
    }

    // ---------------------------------------------------------------- client look

    /// <summary>Each client's badge color (identity, not status: never Positive/Negative).</summary>
    internal static Vector4 ClientColor(SyncClientKind kind) => kind switch
    {
        SyncClientKind.PlayerSync => Theme.Hex(0x64d2ff),  // cyan
        SyncClientKind.Lightless => Theme.Hex(0xbf5af2),   // purple
        SyncClientKind.Snowcloak => Theme.Hex(0xc7c7cc),   // frost
        SyncClientKind.Sphene => Theme.Hex(0xffd60a),      // gold
        _ => Theme.Dim,
    };

    private static string StateLabel(ClientSnapshot s) => s.Link switch
    {
        ClientLink.Attached => s.Connected ? "Connected" : Spaced(s.ServerState),
        ClientLink.NotInstalled => "Not installed",
        ClientLink.NotLoaded => "Not loaded",
        ClientLink.Starting => "Starting",
        _ => "Error",
    };

    private static Vector4 StateColor(ClientSnapshot s) => s.Link switch
    {
        ClientLink.Attached when s.Connected => Theme.Positive,
        ClientLink.Attached or ClientLink.Starting => Theme.Warning,
        ClientLink.Error => Theme.Negative,
        _ => Theme.Faint,
    };

    private static string StateTooltip(ClientSnapshot s) => s.Link switch
    {
        ClientLink.Attached when s.Connected => $"Connected as {s.DisplayName ?? s.Uid}. {s.Pairs.Count} pairs, {s.Groups.Count} syncshells.",
        ClientLink.Attached => $"Loaded, but not connected to its server ({Spaced(s.ServerState)}).",
        ClientLink.NotInstalled => "Not installed.",
        ClientLink.NotLoaded => "Installed but not loaded (disabled in the plugin installer).",
        ClientLink.Starting => "Loaded and still starting up.",
        _ => $"UnitySync couldn't read it: {s.Error}",
    };

    /// <summary>"VersionMisMatch" → "Version mis match".</summary>
    private static string Spaced(string pascal)
    {
        if (pascal.Length < 2)
            return pascal;
        var sb = new System.Text.StringBuilder(pascal.Length + 4);
        sb.Append(pascal[0]);
        for (var i = 1; i < pascal.Length; i++)
        {
            if (char.IsUpper(pascal[i]) && !char.IsUpper(pascal[i - 1]))
                sb.Append(' ').Append(char.ToLowerInvariant(pascal[i]));
            else
                sb.Append(pascal[i]);
        }
        return sb.ToString();
    }

    /// <summary>A plain text line vertically centered in a row, drawn on the window's draw list.</summary>
    private static void RowText(ImDrawListPtr dl, Vector2 rowMin, float rowH, float x, string text, Vector4 color, float maxW)
    {
        var h = ImGui.GetTextLineHeight();
        dl.AddText(new Vector2(x, MathF.Round(rowMin.Y + (rowH - h) * 0.5f)), Theme.U32(color), W.Fit(text, MathF.Max(1f, maxW)));
    }
}
