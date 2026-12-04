using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using phys1ksUI;
using UnitySync.Clients;
using UnitySync.Sync;

namespace UnitySync.Windows;

/// <summary>Activity: the startup report, then everything UnitySync did this session, newest first.</summary>
internal sealed partial class MainWindow
{
    private void DrawActivity()
    {
        DrawStartupReport();

        var entries = hub.Activity.Entries;
        if (entries.Count == 0)
        {
            W.TextWrapped("Nothing yet this session.", Theme.Faint);
            return;
        }
        foreach (var e in entries)
        {
            var (icon, color) = e.Kind switch
            {
                ActivityKind.Deduped => (FontAwesomeIcon.Compress, Theme.Accent),
                ActivityKind.FailedOver => (FontAwesomeIcon.ExchangeAlt, Theme.Accent),
                ActivityKind.Problem => (FontAwesomeIcon.ExclamationTriangle, Theme.Warning),
                ActivityKind.Manual => (FontAwesomeIcon.HandPaper, Theme.Dim),
                _ => (FontAwesomeIcon.InfoCircle, Theme.Dim),
            };
            var p = ImGui.GetCursorScreenPos();
            var lineH = ImGui.GetTextLineHeight();
            W.DrawGlyphCentered(ImGui.GetWindowDrawList(), icon, p, new Vector2(Theme.S(16f), lineH), color);
            ImGui.SetCursorScreenPos(p + new Vector2(Theme.S(22f), 0f));
            ImGui.BeginGroup();
            ImGui.TextColored(Theme.Ink, e.Person);
            ImGui.SameLine();
            using (Fonts.Small.Push())
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Theme.Faint, e.Time.ToString("t"));
            }
            W.TextWrapped(e.Text, Theme.Dim);
            ImGui.EndGroup();
            ImGui.Dummy(new Vector2(0f, Theme.S(4f)));
        }
    }

    private void DrawStartupReport()
    {
        var report = hub.Autopilot.Report;
        if (report == null)
        {
            if (config.AutoManage)
            {
                W.Banner("Waiting for the clients to connect before the first check...", Theme.Dim, icon: FontAwesomeIcon.Hourglass, id: "waiting");
                W.Spacer();
            }
            return;
        }
        using (W.FoldCard("startup", "Startup check", report.Time.ToString("t"), out var open))
        {
            if (open)
                W.TextWrapped(ReportText(report), Theme.Ink);
        }
        W.Spacer();
    }

    /// <summary>The startup report in words (also what's printed to chat, minus the details).</summary>
    internal static string ReportText(StartupReport r, bool details = true)
    {
        var sb = new System.Text.StringBuilder();
        if (r.AutoManageOff)
            sb.Append($"Automatic is off. {r.MultiClient} {People(r.MultiClient)} on more than one client.");
        else if (r.Deduped.Count == 0 && r.FailedOver.Count == 0)
            sb.Append($"Checked {r.MultiClient} {People(r.MultiClient)} on more than one client: everyone was already on just one.");
        else
        {
            sb.Append($"Checked {r.MultiClient} {People(r.MultiClient)} on more than one client.");
            if (r.Deduped.Count > 0)
            {
                var byClient = r.Deduped.SelectMany(d => d.Paused).GroupBy(k => k)
                                .Select(g => $"{g.Count()} on {g.Key.DisplayName()}");
                sb.Append($" {r.Deduped.Count} {People(r.Deduped.Count)} were syncing twice; paused {r.PausedCount} ({string.Join(", ", byClient)}).");
            }
            if (r.FailedOver.Count > 0)
                sb.Append($" Switched {r.FailedOver.Count} nearby {People(r.FailedOver.Count)} with nothing syncing to another client.");
        }
        if (r.Missing.Count > 0)
            sb.Append($" Not connected: {string.Join(", ", r.Missing.Select(k => k.DisplayName()))}.");
        if (details)
        {
            foreach (var (person, kept, paused) in r.Deduped)
                sb.Append($"\n• {person}: kept {kept.DisplayName()}, paused {string.Join(", ", paused.Select(k => k.DisplayName()))}");
            foreach (var (person, to) in r.FailedOver)
                sb.Append($"\n• {person}: switched to {to.DisplayName()}");
        }
        return sb.ToString();
    }

    private static string People(int n) => n == 1 ? "person" : "people";
}
