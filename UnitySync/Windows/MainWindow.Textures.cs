using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using phys1ksUI;
using UnitySync.Textures;

namespace UnitySync.Windows;

/// <summary>Settings → Your textures: compress the uncompressed textures you wear, with backups to undo it.</summary>
internal sealed partial class MainWindow
{
    private bool texturesListOpen;
    private TextureBackup? deleteBackup;
    private bool deleteBackupOpen;

    private void DrawTexturesCard()
    {
        var tc = hub.Textures;
        using var card = W.Card("textures", "Your textures");
        W.TextWrapped("Uncompressed textures in your own mods cost everyone who syncs you four times the download and VRAM. " +
                      "UnitySync can convert the ones you're wearing to BC7 with Penumbra's converter. The originals are " +
                      "backed up first, and you can restore them below.", Theme.Faint);
        W.Spacer();

        switch (tc.State)
        {
            case CompressState.Scanning:
                ImGui.TextColored(Theme.Dim, "Looking at your textures...");
                break;
            case CompressState.Converting or CompressState.Restoring:
            {
                var label = tc.State == CompressState.Converting ? "Converting" : "Restoring";
                ImGui.TextColored(Theme.Dim, $"{label}... {tc.Done} of {tc.Total}");
                var p = ImGui.GetCursorScreenPos();
                var h = Theme.S(6f);
                W.ProgressBar(ImGui.GetWindowDrawList(), p, W.Avail(), h, tc.Total > 0 ? (float)tc.Done / tc.Total : 0f);
                ImGui.Dummy(new Vector2(W.Avail(), h));
                break;
            }
            case CompressState.Scanned:
                DrawTextureResult(tc);
                break;
            case CompressState.Converted:
                W.TextWrapped($"Converted {tc.ConvertedCount} {(tc.ConvertedCount == 1 ? "texture" : "textures")}, about " +
                              $"{Bytes(tc.ConvertedSaving)} lighter." +
                              (tc.FailedCount > 0 ? $" {tc.FailedCount} couldn't be converted and were left as they were." : string.Empty) +
                              " The sync clients send the new files the next time your appearance updates.", Theme.Positive);
                W.Spacer();
                break;
            case CompressState.Failed:
                W.TextWrapped(tc.Error ?? "Something went wrong.", Theme.Negative);
                W.Spacer();
                break;
        }

        if (tc.State is not (CompressState.Scanned or CompressState.Scanning or CompressState.Converting or CompressState.Restoring) &&
            W.SecondaryButton("Check what I'm wearing##texscan"))
            tc.Scan();

        DrawBackups(tc);
    }

    private void DrawTextureResult(TextureCompressor tc)
    {
        if (tc.Found.Count == 0)
        {
            W.TextWrapped("Nothing to do: every texture you're wearing from your mods is already compressed.", Theme.Positive);
            W.Spacer();
            if (W.SecondaryButton("Check again##texscan2"))
                tc.Scan();
            return;
        }

        var selected = tc.Selected.ToList();
        var total = tc.Found.Sum(t => t.Size);
        W.TextWrapped($"{tc.Found.Count} uncompressed {(tc.Found.Count == 1 ? "texture" : "textures")} ({Bytes(total)}) in " +
                      $"{tc.Found.Select(t => t.Mod).Distinct().Count()} of your mods.", Theme.Ink);
        using (W.FoldCard("texlist", "Textures", $"{selected.Count} of {tc.Found.Count}", out texturesListOpen, defaultOpen: false))
        {
            if (texturesListOpen)
            {
                foreach (var t in tc.Found)
                {
                    var on = !tc.Skipped.Contains(t.Path);
                    if (W.Checkbox("##tex" + t.Path, ref on))
                    {
                        if (on)
                            tc.Skipped.Remove(t.Path);
                        else
                            tc.Skipped.Add(t.Path);
                    }
                    ImGui.SameLine();
                    ImGui.TextColored(t.Risky ? Theme.Warning : Theme.Ink, System.IO.Path.GetFileName(t.Path));
                    if (ImGui.IsItemHovered())
                        W.Tooltip($"{t.Relative}\n{t.Width}x{t.Height} {t.Format}, {Bytes(t.Size)}\nSaves about {Bytes(t.Saving)}" +
                                  (t.Risky ? "\n\nUnticked: small or an ID map, which may hold exact values that compression would change." : string.Empty));
                    ImGui.SameLine();
                    ImGui.TextColored(Theme.Faint, $"{t.Mod} · {Bytes(t.Saving)}");
                }
            }
        }
        W.Spacer();
        var saving = selected.Sum(t => t.Saving);
        if (W.PrimaryButton($"Compress {selected.Count} (saves {Bytes(saving)})##texgo", enabled: selected.Count > 0))
            tc.Convert();
        ImGui.SameLine();
        if (W.SecondaryButton("Check again##texscan3"))
            tc.Scan();
        W.TextWrapped("This changes the files in your mods (not just for syncing). Textures used by other characters' outfits " +
                      "from the same mods change too. Normal maps and masks can look slightly different; restore if anything does.",
                      Theme.Faint);
    }

    private void DrawBackups(TextureCompressor tc)
    {
        if (tc.Backups.Count == 0)
            return;
        W.Spacer();
        W.Heading("Backups");
        foreach (var backup in tc.Backups)
        {
            ImGui.PushID(backup.Folder);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Dim, $"{backup.When:g} · {backup.Count} {(backup.Count == 1 ? "texture" : "textures")} · {Bytes(backup.Bytes)}");
            var buttons = ImGui.CalcTextSize("Restore").X + ImGui.CalcTextSize("Delete").X + ImGui.GetStyle().FramePadding.X * 4 +
                          ImGui.GetStyle().ItemSpacing.X;
            ImGui.SameLine();
            W.RightAlign(buttons);
            if (W.SecondaryButton("Restore", enabled: !tc.Busy))
                tc.Restore(backup);
            ImGui.SameLine();
            if (W.SecondaryButton("Delete", enabled: !tc.Busy))
            {
                deleteBackup = backup;
                deleteBackupOpen = true;
            }
            ImGui.PopID();
        }
    }

    private void DrawDeleteBackupModal()
    {
        if (!deleteBackupOpen || deleteBackup is not { } backup)
            return;
        if (Modal.Confirm("Delete backup", ref deleteBackupOpen,
                          $"Delete the backup from {backup.When:g}? Its {backup.Count} original textures are gone for good.", "Delete",
                          danger: true))
            hub.Textures.Delete(backup);
    }
}
