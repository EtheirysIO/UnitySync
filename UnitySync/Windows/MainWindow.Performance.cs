using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using phys1ksUI;
using UnitySync.Clients;

namespace UnitySync.Windows;

/// <summary>Settings → Performance limits: one set of auto-pause limits for every client, and what each has now.</summary>
internal sealed partial class MainWindow
{
    private static readonly PerfSetting[] AllPerfSettings = System.Enum.GetValues<PerfSetting>();

    private void DrawPerformanceCard()
    {
        var shared = config.Performance;
        var perf = hub.Performance;
        using var card = W.Card("perf", "Performance", shared.Enabled ? "shared" : null);

        var enabled = shared.Enabled;
        if (W.Toggle("Same limits on every client##perfshared", ref enabled))
        {
            if (enabled)
                perf.Enable();
            else
            {
                shared.Enabled = false;
                perf.Changed();
            }
        }
        W.TextWrapped(shared.Enabled
                          ? "UnitySync keeps these in Lightless, PlayerSync and Snowcloak. Change them here: a change made in a client's own settings is put back."
                          : "Each client auto-pauses heavy characters by its own limits, so the same person can be paused on one and loaded on another. " +
                            "Turning this on starts from Lightless's limits.",
                      Theme.Faint);

        if (shared.Enabled)
        {
            W.Spacer();
            var changed = false;
            var autoPause = shared.AutoPause;
            if (W.Toggle("Auto-pause heavy characters##perfauto", ref autoPause))
            {
                shared.AutoPause = autoPause;
                changed = true;
            }
            changed |= NumberRow("VRAM limit", "##perfvram", shared.VramMiB, 0, 16384, 50, "MiB", v => shared.VramMiB = v,
                                 shared.AutoPause);
            changed |= NumberRow("Triangle limit", "##perftris", shared.TrisThousands, 0, 10000, 25, "k", v => shared.TrisThousands = v,
                                 shared.AutoPause);
            var preferred = shared.PausePreferred;
            if (W.Toggle("Also pause pairs with preferred permissions##perfpref", ref preferred, enabled: shared.AutoPause,
                         tooltip: "PlayerSync and Lightless normally spare pairs you gave preferred permissions. Snowcloak has its own \"ignore direct pairs\" instead, left as it is."))
            {
                shared.PausePreferred = preferred;
                changed = true;
            }
            W.Spacer();
            var warn = shared.Warn;
            if (W.Toggle("Warn about heavy characters##perfwarn", ref warn, tooltip: "PlayerSync and Lightless only: Snowcloak doesn't warn."))
            {
                shared.Warn = warn;
                changed = true;
            }
            changed |= NumberRow("Warn above VRAM", "##perfwvram", shared.WarnVramMiB, 0, 16384, 50, "MiB", v => shared.WarnVramMiB = v,
                                 shared.Warn);
            changed |= NumberRow("Warn above triangles", "##perfwtris", shared.WarnTrisThousands, 0, 10000, 25, "k",
                                 v => shared.WarnTrisThousands = v, shared.Warn);
            W.Spacer();
            var height = shared.HeightPause;
            if (W.Toggle("Limit height##perfheight", ref height,
                         tooltip: "PlayerSync and Lightless pause characters taller than this. Snowcloak removes their height change instead."))
            {
                shared.HeightPause = height;
                changed = true;
            }
            var fixedHeight = shared.HeightFixed;
            if (W.Toggle("By a fixed height in cm##perfheightcm", ref fixedHeight, enabled: shared.HeightPause,
                         tooltip: "Off: a percentage of the tallest normal height for their race. On: one height for everyone."))
            {
                shared.HeightFixed = fixedHeight;
                changed = true;
            }
            if (shared.HeightFixed)
                changed |= NumberRow("Taller than", "##perfcm", shared.HeightCm, 50, 2000, 10, "cm", v => shared.HeightCm = v,
                                     shared.HeightPause);
            else
                changed |= NumberRow("Above normal max", "##perfpct", shared.HeightPercent, 100, 1000, 10, "%",
                                     v => shared.HeightPercent = v, shared.HeightPause);
            W.Spacer();
            var reduce = shared.ReduceTextures;
            if (W.Toggle("Lighter textures for other people##perfreduce", ref reduce,
                         tooltip: "PlayerSync: use the server's compressed versions.\nLightless: downscale big textures to 2048 and compress uncompressed ones.\n" +
                                  "Snowcloak: shrink downloaded textures.\nLess VRAM and faster loading in crowds; textures are a little less sharp."))
            {
                shared.ReduceTextures = reduce;
                changed = true;
            }
            var compact = shared.CompactCache;
            if (W.Toggle("Compress the cache on disk##perfcompact", ref compact,
                         tooltip: "Each client's file compactor: Windows stores the cache files compressed. Saves disk space for a little CPU. " +
                                  "Applies to files downloaded from now on. Not for Linux/Wine."))
            {
                shared.CompactCache = compact;
                changed = true;
            }
            if (changed)
                perf.Changed();
        }

        W.Spacer();
        DrawPerformanceTable();
    }

    private static bool NumberRow(string label, string id, int value, int min, int max, int step, string suffix,
                                  System.Action<int> set, bool enabled)
    {
        // The kit draws the suffix after the input's width: reserve the widest suffix so every input lines up and the
        // row stays inside the card.
        var inputW = Theme.S(120f);
        var suffixW = ImGui.CalcTextSize("MiB").X + Theme.Space.Tight;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(enabled ? Theme.Ink : Theme.Faint, label);
        ImGui.SameLine();
        W.RightAlign(inputW + suffixW + Theme.S(2f));
        ImGui.BeginDisabled(!enabled);
        var v = value;
        var changed = W.NumberInput(id, ref v, min, max, step, inputW, suffix);
        ImGui.EndDisabled();
        if (changed)
            set(v);
        return changed;
    }

    /// <summary>What each client has right now, side by side; values that differ between clients stand out.</summary>
    private void DrawPerformanceTable()
    {
        var current = hub.Performance.Current;
        var kinds = config.Priority.Where(current.ContainsKey).ToList();
        if (kinds.Count == 0)
        {
            W.TextWrapped("No client is attached, so their limits can't be read.", Theme.Faint);
            return;
        }

        using var table = W.Table("perftable", kinds.Count + 1, ImGuiTableFlags.SizingStretchProp);
        if (!table.Open)
            return;
        ImGui.TableSetupColumn("##setting", ImGuiTableColumnFlags.WidthStretch, 1.4f);
        foreach (var kind in kinds)
            ImGui.TableSetupColumn(kind.DisplayName(), ImGuiTableColumnFlags.WidthStretch, 1f);
        W.TableHeaders();

        foreach (var setting in AllPerfSettings)
        {
            var values = kinds.Select(k => current[k].TryGetValue(setting, out var v) ? v : null).ToList();
            var present = values.Where(v => v != null).ToList();
            var differs = present.Distinct().Count() > 1;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(Theme.Dim, PerformanceFields.Label(setting));
            foreach (var value in values)
            {
                ImGui.TableNextColumn();
                ImGui.TextColored(value == null ? Theme.Faint : differs ? Theme.Warning : Theme.Ink, PerformanceFields.Format(setting, value));
            }
        }
    }
}
