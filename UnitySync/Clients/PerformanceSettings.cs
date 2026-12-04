using System.Collections.Generic;

namespace UnitySync.Clients;

/// <summary>A performance setting all (or some) of the clients have, under their own names.</summary>
internal enum PerfSetting
{
    AutoPause,
    VramMiB,
    TrisThousands,
    PausePreferred,
    Warn,
    WarnVramMiB,
    WarnTrisThousands,
}

/// <summary>
/// The limits UnitySync keeps the same on every client. Saved in UnitySync's config; pushed into each client's
/// playerperformance.json through its running config service.
/// </summary>
public sealed class SharedPerformance
{
    /// <summary>Off until the user turns it on: then UnitySync owns these settings in every client.</summary>
    public bool Enabled { get; set; }

    public bool AutoPause { get; set; } = true;
    public int VramMiB { get; set; } = 800;
    public int TrisThousands { get; set; } = 750;

    /// <summary>Also auto-pause pairs you gave preferred (sticky) permissions. PlayerSync and Lightless only.</summary>
    public bool PausePreferred { get; set; }

    public bool Warn { get; set; } = true;
    public int WarnVramMiB { get; set; } = 600;
    public int WarnTrisThousands { get; set; } = 500;

    internal object Get(PerfSetting s) => s switch
    {
        PerfSetting.AutoPause => AutoPause,
        PerfSetting.VramMiB => VramMiB,
        PerfSetting.TrisThousands => TrisThousands,
        PerfSetting.PausePreferred => PausePreferred,
        PerfSetting.Warn => Warn,
        PerfSetting.WarnVramMiB => WarnVramMiB,
        _ => WarnTrisThousands,
    };

    internal void Set(PerfSetting s, object value)
    {
        switch (s)
        {
            case PerfSetting.AutoPause: AutoPause = (bool)value; break;
            case PerfSetting.VramMiB: VramMiB = (int)value; break;
            case PerfSetting.TrisThousands: TrisThousands = (int)value; break;
            case PerfSetting.PausePreferred: PausePreferred = (bool)value; break;
            case PerfSetting.Warn: Warn = (bool)value; break;
            case PerfSetting.WarnVramMiB: WarnVramMiB = (int)value; break;
            case PerfSetting.WarnTrisThousands: WarnTrisThousands = (int)value; break;
        }
    }
}

internal static class PerformanceFields
{
    private static readonly Dictionary<PerfSetting, string> Mare = new()
    {
        [PerfSetting.AutoPause] = "AutoPausePlayersExceedingThresholds",
        [PerfSetting.VramMiB] = "VRAMSizeAutoPauseThresholdMiB",
        [PerfSetting.TrisThousands] = "TrisAutoPauseThresholdThousands",
        [PerfSetting.PausePreferred] = "AutoPausePlayersWithPreferredPermissionsExceedingThresholds",
        [PerfSetting.Warn] = "WarnOnExceedingThresholds",
        [PerfSetting.WarnVramMiB] = "VRAMSizeWarningThresholdMiB",
        [PerfSetting.WarnTrisThousands] = "TrisWarningThresholdThousands",
    };

    // Snowcloak has no warnings and no preferred-permissions exception (it has "ignore direct pairs" instead, left alone).
    private static readonly Dictionary<PerfSetting, string> Snow = new()
    {
        [PerfSetting.AutoPause] = "AutoPausePlayersExceedingThresholds",
        [PerfSetting.VramMiB] = "VRAMSizeAutoPauseThresholdMiB",
        [PerfSetting.TrisThousands] = "TrisAutoPauseThresholdThousands",
    };

    /// <summary>The client's property name for each setting it has (PlayerSync and Lightless share Mare's names).</summary>
    public static IReadOnlyDictionary<PerfSetting, string> For(SyncClientKind kind) =>
        kind == SyncClientKind.Snowcloak ? Snow : Mare;

    public static string Label(PerfSetting s) => s switch
    {
        PerfSetting.AutoPause => "Auto-pause",
        PerfSetting.VramMiB => "VRAM limit",
        PerfSetting.TrisThousands => "Triangle limit",
        PerfSetting.PausePreferred => "Pause preferred",
        PerfSetting.Warn => "Warn",
        PerfSetting.WarnVramMiB => "Warn VRAM",
        _ => "Warn triangles",
    };

    public static string Format(PerfSetting s, object? value) => value switch
    {
        null => "–",
        bool b => b ? "on" : "off",
        int i when s is PerfSetting.VramMiB or PerfSetting.WarnVramMiB => $"{i} MiB",
        int i => $"{i}k",
        _ => value.ToString() ?? "–",
    };
}
