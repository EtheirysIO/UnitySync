using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using phys1ksUI;

namespace UnitySync.Windows;

/// <summary>Small settings controls shared by the Settings cards.</summary>
internal sealed partial class MainWindow
{
    /// <summary>A switch bound to a setting: calls <paramref name="set"/> with the new value and returns true when flipped.</summary>
    private static bool ToggleRow(string label, bool value, Action<bool> set, bool enabled = true, string? tooltip = null)
    {
        var v = value;
        if (!W.Toggle(label, ref v, enabled: enabled, tooltip: tooltip))
            return false;
        set(v);
        return true;
    }

    /// <summary>A labelled number input, right-aligned in the card; true when the value changed.</summary>
    private static bool NumberRow(string label, string id, int value, int min, int max, int step, string suffix,
                                  Action<int> set, bool enabled)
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

    /// <summary>"Doing something... 12 of 340" and a thin bar under it.</summary>
    private static void ProgressRow(string label, int done, int total)
    {
        ImGui.TextColored(Theme.Dim, total > 0 ? $"{label}... {done:N0} of {total:N0}" : $"{label}...");
        var h = Theme.S(6f);
        W.ProgressBar(ImGui.GetWindowDrawList(), ImGui.GetCursorScreenPos(), W.Avail(), h, total > 0 ? (float)done / total : 0f);
        ImGui.Dummy(new Vector2(W.Avail(), h));
    }
}
