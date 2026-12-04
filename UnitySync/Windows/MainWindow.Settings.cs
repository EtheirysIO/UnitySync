using Dalamud.Bindings.ImGui;
using phys1ksUI;

namespace UnitySync.Windows;

/// <summary>Settings: automatic management and appearance. The client order is fixed (Lightless, PlayerSync, Snowcloak).</summary>
internal sealed partial class MainWindow
{
    private void DrawSettings()
    {
        using (W.Card("auto", "Automatic"))
        {
            var auto = config.AutoManage;
            if (W.Toggle("One client per person##auto", ref auto))
            {
                config.AutoManage = auto;
                Plugin.SaveConfig();
                hub.RefreshSoon();
            }
            W.TextWrapped("When someone syncs on more than one client, UnitySync pauses the extras. If the client loading them " +
                          "drops while they're nearby, another one takes over, and the preferred one gets them back when it can.",
                          Theme.Faint);
            W.Spacer();
            var report = config.StartupReport;
            if (W.Toggle("Report after loading##report", ref report))
            {
                config.StartupReport = report;
                Plugin.SaveConfig();
            }
            W.TextWrapped("A line in chat with what the first check did. The details are always on the Activity page.", Theme.Faint);
            W.Spacer();
            var copyNotes = config.CopyNotes;
            if (W.Toggle("Copy notes between clients##copynotes", ref copyNotes))
            {
                config.CopyNotes = copyNotes;
                Plugin.SaveConfig();
            }
            W.TextWrapped("A note you set on one client is copied to the person's other clients where they have none.", Theme.Faint);
        }
        W.Spacer();
        DrawPerformanceCard();
        W.Spacer();
        DrawTexturesCard();
        W.Spacer();

        var accent = config.Accent;
        var textScale = config.TextScale;
        var colorblind = config.Colorblind;
        if (Appearance.DrawCard(ref accent, ref textScale, ref colorblind))
        {
            config.Accent = accent;
            config.TextScale = textScale;
            config.Colorblind = colorblind;
            Plugin.SaveConfig();
        }
    }
}
