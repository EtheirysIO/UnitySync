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
    ReduceTextures,
    CompactCache,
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
    /// Lighter textures for other people: PlayerSync's server-compressed versions, Lightless's downscale and compression
    /// of uncompressed textures, Snowcloak's texture shrinking. Less VRAM and faster loading; a bit less sharp.
    /// </summary>
    public bool ReduceTextures { get; set; }

    /// <summary>Have Windows compress the cache files on disk (each client's "file compactor"). Applies to new files.</summary>
    public bool CompactCache { get; set; }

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
        PerfSetting.HeightCm => HeightCm,
        PerfSetting.ReduceTextures => ReduceTextures,
        _ => CompactCache,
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
            case PerfSetting.ReduceTextures: ReduceTextures = (bool)value; break;
            case PerfSetting.CompactCache: CompactCache = (bool)value; break;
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

    /// <summary>
    /// A setting stored its own way: <paramref name="want"/> gives the member's value, <paramref name="read"/> turns the
    /// member's value back into the setting (null: this member isn't the one read).
    /// </summary>
    public PerfMap Custom(PerfSetting setting, string member, Func<SharedPerformance, object> want, Func<object?, object>? read)
    {
        Writes.Add(new PerfWrite(setting, member, want));
        if (read != null)
            Reads[setting] = get => read(get(member));
        return this;
    }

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
    // The limits every Mare descendant but Snowcloak keeps under the same names.
    private static readonly PerfMap MareLimits = new PerfMap()
        .Direct(PerfSetting.AutoPause, "AutoPausePlayersExceedingThresholds")
        .Direct(PerfSetting.VramMiB, "VRAMSizeAutoPauseThresholdMiB")
        .Direct(PerfSetting.TrisThousands, "TrisAutoPauseThresholdThousands")
        .Direct(PerfSetting.PausePreferred, "AutoPausePlayersWithPreferredPermissionsExceedingThresholds")
        .Direct(PerfSetting.Warn, "WarnOnExceedingThresholds")
        .Direct(PerfSetting.WarnVramMiB, "VRAMSizeWarningThresholdMiB")
        .Direct(PerfSetting.WarnTrisThousands, "TrisWarningThresholdThousands");

    private static readonly PerfMap Mare = Copy(MareLimits)
        .Direct(PerfSetting.HeightPause, "AutoPausePlayersExceedingHeightThresholds");

    // Sphene: the Mare limits and the compactor; no height limit and no texture options.
    private static readonly PerfMap Sphene = Copy(MareLimits)
        .Direct(PerfSetting.CompactCache, MainPrefix + "UseCompactor");

    // PlayerSync: height as "manual" cm or a multiplier (% of the tallest vanilla height, a float).
    private static readonly PerfMap PlayerSync = Copy(Mare)
        .Direct(PerfSetting.HeightFixed, "MaxHeightManual")
        .Direct(PerfSetting.HeightPercent, "MaxHeightMultiplier")
        .Direct(PerfSetting.HeightCm, "MaxHeightAbsolute")
        .Direct(PerfSetting.CompactCache, MainPrefix + "UseCompactor")
        .Custom(PerfSetting.ReduceTextures, "TextureCompressionMode", s => s.ReduceTextures ? 3 : 0, // AlwaysCompressed : AlwaysSourceQuality
                // Unset means its default, AlwaysCompressed.
                v => v == null || Convert.ToInt32(v, CultureInfo.InvariantCulture) != 0);

    // Lightless: the same idea under its own names (V2 = the current units: percent, centimeters).
    private static readonly PerfMap Lightless = Copy(Mare)
        .Direct(PerfSetting.HeightFixed, "HeightAutoPauseUseFixedHeightThreshold")
        .Direct(PerfSetting.HeightPercent, "HeightAutoPauseThresholdPercentV2")
        .Direct(PerfSetting.HeightCm, "HeightAutoPauseFixedHeightCentimetersV2")
        .Direct(PerfSetting.CompactCache, MainPrefix + "UseCompactor")
        .Custom(PerfSetting.ReduceTextures, "EnableTextureDownscale", s => s.ReduceTextures, v => v is true)
        .Custom(PerfSetting.ReduceTextures, "EnableUncompressedTextureCompression", s => s.ReduceTextures, null);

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
            .Direct(PerfSetting.HeightCm, "HeightEstimatedCentimeters")
            .Direct(PerfSetting.CompactCache, MainPrefix + "UseCompactor")
            // TextureShrinkMode: Never 0, Default 1 (= off), DefaultHiRes 2, Always 3, AlwaysHiRes 4. Its own UI uses Never/Always.
            .Custom(PerfSetting.ReduceTextures, "TextureShrinkMode", s => s.ReduceTextures ? 3 : 0,
                    v => v != null && Convert.ToInt32(v, CultureInfo.InvariantCulture) >= 3);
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

    /// <summary>Members of the client's main settings (not its performance settings) are written "main:Name".</summary>
    public const string MainPrefix = "main:";

    public static bool IsMain(string member, out string name)
    {
        var main = member.StartsWith(MainPrefix, StringComparison.Ordinal);
        name = main ? member[MainPrefix.Length..] : member;
        return main;
    }

    /// <summary>The client's main settings service.</summary>
    public static string MainService(SyncClientKind kind) => kind switch
    {
        SyncClientKind.PlayerSync => "MareConfigService",
        SyncClientKind.Lightless => "LightlessConfigService",
        SyncClientKind.Sphene => "SpheneConfigService",
        _ => "SnowcloakConfigService",
    };

    public static PerfMap For(SyncClientKind kind) => kind switch
    {
        SyncClientKind.PlayerSync => PlayerSync,
        SyncClientKind.Lightless => Lightless,
        SyncClientKind.Sphene => Sphene,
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
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type.IsEnum)
                return Enum.ToObject(type, Convert.ToInt64(want, CultureInfo.InvariantCulture));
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
        PerfSetting.HeightCm => "Height cm",
        PerfSetting.ReduceTextures => "Lighter textures",
        _ => "Compress cache",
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
