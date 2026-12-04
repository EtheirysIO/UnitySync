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
                ImGui.TextColored(Theme.Faint, e.Client is { } client ? $"{e.Time:t} · {client.DisplayName()}" : e.Time.ToString("t"));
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
                W.TextWrapped(report.Text(), Theme.Ink);
        }
        W.Spacer();
    }
}
