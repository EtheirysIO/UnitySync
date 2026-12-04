using System;
using System.Collections.Generic;
using System.Globalization;

namespace UnitySync.Clients;

/// <summary>A performance setting all (or some) of the clients have, under their own names.</summary>
public enum PerfSetting
{
    AutoPause,
    VramMiB,
    TrisThousands,
    PausePreferred,
    Warn,
    WarnVramMiB,
    WarnTrisThousands,
    HeightPause,
    HeightFixed,
    HeightPercent,
    HeightCm,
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

    /// <summary>Too-tall characters: PlayerSync and Lightless pause them, Snowcloak strips the height change instead.</summary>
    public bool HeightPause { get; set; }

    /// <summary>Use <see cref="HeightCm"/> (a fixed height) instead of <see cref="HeightPercent"/> (of the tallest normal).</summary>
    public bool HeightFixed { get; set; }

    public int HeightPercent { get; set; } = 200;
    public int HeightCm { get; set; } = 300;

    /// <summary>
    /// Settings already taken over from the clients. A setting added in a later UnitySync version is first copied from
    /// the clients (so turning it on, or updating, never changes what a client already does).
    /// </summary>
    public HashSet<PerfSetting> Known { get; set; } = [];

    internal object Get(PerfSetting s) => s switch
    {
        PerfSetting.AutoPause => AutoPause,
        PerfSetting.VramMiB => VramMiB,
        PerfSetting.TrisThousands => TrisThousands,
        PerfSetting.PausePreferred => PausePreferred,
        PerfSetting.Warn => Warn,
        PerfSetting.WarnVramMiB => WarnVramMiB,
        PerfSetting.WarnTrisThousands => WarnTrisThousands,
        PerfSetting.HeightPause => HeightPause,
        PerfSetting.HeightFixed => HeightFixed,
        PerfSetting.HeightPercent => HeightPercent,
        _ => HeightCm,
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
            case PerfSetting.HeightPause: HeightPause = (bool)value; break;
            case PerfSetting.HeightFixed: HeightFixed = (bool)value; break;
            case PerfSetting.HeightPercent: HeightPercent = (int)value; break;
            case PerfSetting.HeightCm: HeightCm = (int)value; break;
        }
    }
}

/// <summary>One member written into a client's performance config, and the shared setting it comes from.</summary>
internal sealed record PerfWrite(PerfSetting Setting, string Member, Func<SharedPerformance, object> Want);

/// <summary>How one client stores the shared settings: what to write, and how to read each setting back.</summary>
internal sealed class PerfMap
{
    public List<PerfWrite> Writes { get; } = [];

    /// <summary>Per setting: read it from a member getter (bool or int, null when missing).</summary>
    public Dictionary<PerfSetting, Func<Func<string, object?>, object?>> Reads { get; } = [];

    /// <summary>A setting stored as one member of the same meaning (numbers converted to the member's type).</summary>
    public PerfMap Direct(PerfSetting setting, string member)
    {
        Writes.Add(new PerfWrite(setting, member, s => s.Get(setting)));
        Reads[setting] = get => PerformanceFields.Normalize(get(member));
        return this;
    }
}

internal static class PerformanceFields
{
    private static readonly PerfMap Mare = new PerfMap()
        .Direct(PerfSetting.AutoPause, "AutoPausePlayersExceedingThresholds")
        .Direct(PerfSetting.VramMiB, "VRAMSizeAutoPauseThresholdMiB")
        .Direct(PerfSetting.TrisThousands, "TrisAutoPauseThresholdThousands")
        .Direct(PerfSetting.PausePreferred, "AutoPausePlayersWithPreferredPermissionsExceedingThresholds")
        .Direct(PerfSetting.Warn, "WarnOnExceedingThresholds")
        .Direct(PerfSetting.WarnVramMiB, "VRAMSizeWarningThresholdMiB")
        .Direct(PerfSetting.WarnTrisThousands, "TrisWarningThresholdThousands")
        .Direct(PerfSetting.HeightPause, "AutoPausePlayersExceedingHeightThresholds");

    // PlayerSync: height as "manual" cm or a multiplier (% of the tallest vanilla height, a float).
    private static readonly PerfMap PlayerSync = Copy(Mare)
        .Direct(PerfSetting.HeightFixed, "MaxHeightManual")
        .Direct(PerfSetting.HeightPercent, "MaxHeightMultiplier")
        .Direct(PerfSetting.HeightCm, "MaxHeightAbsolute");

    // Lightless: the same idea under its own names (V2 = the current units: percent, centimeters).
    private static readonly PerfMap Lightless = Copy(Mare)
        .Direct(PerfSetting.HeightFixed, "HeightAutoPauseUseFixedHeightThreshold")
        .Direct(PerfSetting.HeightPercent, "HeightAutoPauseThresholdPercentV2")
        .Direct(PerfSetting.HeightCm, "HeightAutoPauseFixedHeightCentimetersV2");

    // Snowcloak: no warnings, no preferred-permissions exception ("ignore direct pairs" is left alone), and height is
    // stripped rather than paused: two switches, one per kind of limit.
    private static readonly PerfMap Snowcloak = BuildSnowcloak();

    private const string SnowPercentSwitch = "NullifyHeightAboveNormalMaxPercent";
    private const string SnowCmSwitch = "NullifyHeightAboveEstimatedCentimeters";

    private static PerfMap BuildSnowcloak()
    {
        var map = new PerfMap()
            .Direct(PerfSetting.AutoPause, "AutoPausePlayersExceedingThresholds")
            .Direct(PerfSetting.VramMiB, "VRAMSizeAutoPauseThresholdMiB")
            .Direct(PerfSetting.TrisThousands, "TrisAutoPauseThresholdThousands")
            .Direct(PerfSetting.HeightPercent, "HeightNormalMaxPercent")
            .Direct(PerfSetting.HeightCm, "HeightEstimatedCentimeters");
        map.Writes.Add(new PerfWrite(PerfSetting.HeightPause, SnowPercentSwitch, s => s.HeightPause && !s.HeightFixed));
        map.Writes.Add(new PerfWrite(PerfSetting.HeightPause, SnowCmSwitch, s => s.HeightPause && s.HeightFixed));
        map.Reads[PerfSetting.HeightPause] = get => get(SnowPercentSwitch) is true || get(SnowCmSwitch) is true;
        map.Reads[PerfSetting.HeightFixed] = get => get(SnowCmSwitch) is true && get(SnowPercentSwitch) is not true;
        return map;
    }

    private static PerfMap Copy(PerfMap source)
    {
        var map = new PerfMap();
        map.Writes.AddRange(source.Writes);
        foreach (var (k, v) in source.Reads)
            map.Reads[k] = v;
        return map;
    }

    public static PerfMap For(SyncClientKind kind) => kind switch
    {
        SyncClientKind.PlayerSync => PlayerSync,
        SyncClientKind.Lightless => Lightless,
        _ => Snowcloak,
    };

    /// <summary>bool stays bool; any number becomes a rounded int; anything else is null.</summary>
    public static object? Normalize(object? value) => value switch
    {
        bool b => b,
        int i => i,
        float or double or long or short or decimal => (int)Math.Round(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        _ => null,
    };

    /// <summary><paramref name="want"/> converted to the member's own type (int → float etc.).</summary>
    public static object? ConvertTo(object want, Type type)
    {
        try
        {
            return type == want.GetType() ? want : Convert.ChangeType(want, type, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    public static string Label(PerfSetting s) => s switch
    {
        PerfSetting.AutoPause => "Auto-pause",
        PerfSetting.VramMiB => "VRAM limit",
        PerfSetting.TrisThousands => "Triangle limit",
        PerfSetting.PausePreferred => "Pause preferred",
        PerfSetting.Warn => "Warn",
        PerfSetting.WarnVramMiB => "Warn VRAM",
        PerfSetting.WarnTrisThousands => "Warn triangles",
        PerfSetting.HeightPause => "Height limit",
        PerfSetting.HeightFixed => "Height by cm",
        PerfSetting.HeightPercent => "Height %",
        _ => "Height cm",
    };

    public static string Format(PerfSetting s, object? value) => value switch
    {
        null => "–",
        bool b => b ? "on" : "off",
        int i when s is PerfSetting.VramMiB or PerfSetting.WarnVramMiB => $"{i} MiB",
        int i when s is PerfSetting.HeightPercent => $"{i}%",
        int i when s is PerfSetting.HeightCm => $"{i} cm",
        int i => $"{i}k",
        _ => value.ToString() ?? "–",
    };
}
