using Dalamud.Bindings.ImGui;
using phys1ksUI;

namespace UnitySync.Windows;

/// <summary>
/// Settings: automatic management, performance, your textures and appearance. The client order is fixed (Lightless,
/// PlayerSync, Snowcloak), so it isn't here.
/// </summary>
internal sealed partial class MainWindow
{
    private void DrawSettings()
    {
        using (W.Card("auto", "Automatic"))
        {
            if (ToggleRow("One client per person##auto", config.AutoManage, v => config.AutoManage = v))
            {
                hub.MarkDirty();
                hub.RefreshSoon();
            }
            W.TextWrapped("When someone syncs on more than one client, UnitySync pauses the extras. If the client loading them " +
                          "drops while they're nearby, another one takes over, and the preferred one gets them back when it can.",
                          Theme.Faint);
            W.Spacer();
            if (ToggleRow("Report after loading##report", config.StartupReport, v => config.StartupReport = v))
                hub.MarkDirty();
            W.TextWrapped("A line in chat with what the first check did. The details are always on the Activity page.", Theme.Faint);
            W.Spacer();
            if (ToggleRow("Copy notes between clients##copynotes", config.CopyNotes, v => config.CopyNotes = v))
                hub.MarkDirty();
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
            hub.MarkDirty();
        }
    }
}
