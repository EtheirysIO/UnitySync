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

    // Compressing after "check all my mods" asks three times (0 = not asking).
    private int compressAllStep;
    private bool compressAllOpen;

    private void DrawTexturesCard()
    {
        var tc = hub.Textures;
        using var card = W.Card("textures", "Your textures");
        W.TextWrapped("Uncompressed textures in your own mods cost everyone who syncs you four times the download and VRAM. " +
                      "UnitySync can convert them to BC7 with Penumbra's converter, for what you're wearing or across all your mods. The originals are " +
                      "backed up first, and you can restore them below.", Theme.Faint);
        W.Spacer();

        switch (tc.State)
        {
            case CompressState.Scanning or CompressState.Converting or CompressState.Restoring:
            {
                var label = tc.State switch
                {
                    CompressState.Scanning => tc.ScannedEverything ? "Reading every texture in your mods" : "Looking at your textures",
                    CompressState.Converting => "Converting",
                    _ => "Restoring",
                };
                ImGui.TextColored(Theme.Dim, $"{label}... {tc.Done} of {tc.Total}");
                var p = ImGui.GetCursorScreenPos();
                var h = Theme.S(6f);
                W.ProgressBar(ImGui.GetWindowDrawList(), p, W.Avail(), h, tc.Total > 0 ? (float)tc.Done / tc.Total : 0f);
                ImGui.Dummy(new Vector2(W.Avail(), h));
                if (tc.State == CompressState.Converting)
                {
                    if (W.SecondaryButton("Stop after this texture##texcancel"))
                        tc.Cancel();
                    W.TextWrapped("Everything converted so far stays converted and backed up.", Theme.Faint);
                }
                break;
            }
            case CompressState.Scanned:
                DrawTextureResult(tc);
                break;
            case CompressState.Converted:
                W.TextWrapped($"Converted {tc.ConvertedCount} {(tc.ConvertedCount == 1 ? "texture" : "textures")}, about " +
                              $"{Bytes(tc.ConvertedSaving)} lighter." +
                              (tc.FailedCount > 0 ? $" {tc.FailedCount} couldn't be converted and were left as they were." : string.Empty) +
                              (tc.Cancelled ? " Stopped before the rest; check again to continue." : string.Empty) +
                              " The sync clients send the new files the next time your appearance updates.", Theme.Positive);
                W.Spacer();
                break;
            case CompressState.Failed:
                W.TextWrapped(tc.Error ?? "Something went wrong.", Theme.Negative);
                W.Spacer();
                break;
        }

        if (tc.State is not (CompressState.Scanned or CompressState.Scanning or CompressState.Converting or CompressState.Restoring))
            DrawScanButtons(tc);

        DrawBackups(tc);
    }

    private void DrawScanButtons(TextureCompressor tc)
    {
        if (W.SecondaryButton("Check what I'm wearing##texscan"))
            tc.Scan();
        ImGui.SameLine();
        if (W.SecondaryButton("Check all my mods##texscanall"))
            tc.Scan(everything: true);
        if (ImGui.IsItemHovered())
            W.Tooltip("Reads every texture in every installed mod and shows what compressing them could save.\nOnly reads; nothing changes until you confirm.");
    }

    private void DrawTextureResult(TextureCompressor tc)
    {
        var where = tc.ScannedEverything ? "installed mods" : "mods you're wearing";
        if (tc.Found.Count == 0)
        {
            W.TextWrapped($"Nothing to do: every texture in your {where} is already compressed.", Theme.Positive);
            W.Spacer();
            DrawScanButtons(tc);
            return;
        }

        var selected = tc.Selected.ToList();
        var total = tc.Found.Sum(t => t.Size);
        var possible = tc.Found.Sum(t => t.Saving);
        var small = tc.Found.Where(t => t.Small && !t.IdMap).ToList();
        var idMaps = tc.Found.Count(t => t.IdMap);
        W.TextWrapped($"{tc.Found.Count:N0} uncompressed {(tc.Found.Count == 1 ? "texture" : "textures")} ({Bytes(total)}) in " +
                      $"{tc.Found.Select(t => t.Mod).Distinct().Count():N0} of your {where}. Compressing all of them could save up to {Bytes(possible)}.",
                      Theme.Ink);
        if (small.Count > 0 || idMaps > 0)
            W.TextWrapped("Left unticked (recommended): " +
                          string.Join(", ", new[]
                          {
                              small.Count > 0 ? $"{small.Count:N0} under 1024x1024 (only {Bytes(small.Sum(t => t.Saving))}; not worth the risk)" : null,
                              idMaps > 0 ? $"{idMaps:N0} dye ID maps (compression breaks dyes)" : null,
                          }.Where(x => x != null)) + ".", Theme.Faint);
        using (W.FoldCard("texlist", "Textures", $"{selected.Count} of {tc.Found.Count}", out texturesListOpen, defaultOpen: false))
        {
            if (texturesListOpen)
            {
                const int shown = 300;
                foreach (var t in tc.Found.Take(shown))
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
                if (tc.Found.Count > shown)
                {
                    W.TextWrapped($"...and {tc.Found.Count - shown:N0} smaller ones (same rules: under 1024x1024 and ID maps unticked).", Theme.Faint);
                    if (W.SecondaryButton("Untick all##texnone"))
                        foreach (var t in tc.Found)
                            tc.Skipped.Add(t.Path);
                    ImGui.SameLine();
                    if (W.SecondaryButton("Recommended only##texrec"))
                    {
                        tc.Skipped.Clear();
                        foreach (var t in tc.Found.Where(t => t.Risky))
                            tc.Skipped.Add(t.Path);
                    }
                }
            }
        }
        W.Spacer();
        var saving = selected.Sum(t => t.Saving);
        if (W.PrimaryButton($"Compress {selected.Count:N0} (saves {Bytes(saving)})##texgo", enabled: selected.Count > 0))
        {
            if (tc.ScannedEverything)
            {
                compressAllStep = 1;
                compressAllOpen = true;
            }
            else
            {
                tc.Convert();
            }
        }
        ImGui.SameLine();
        if (W.SecondaryButton("Check again##texscan3"))
            tc.Scan(tc.ScannedEverything);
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

    /// <summary>Three separate confirmations before converting textures across every installed mod.</summary>
    private void DrawCompressAllModal()
    {
        if (compressAllStep == 0)
            return;
        var tc = hub.Textures;
        if (!compressAllOpen || tc.State != CompressState.Scanned)
        {
            compressAllStep = 0;
            compressAllOpen = false;
            return;
        }
        var selected = tc.Selected.ToList();
        var mods = selected.Select(t => t.Mod).Distinct().Count();
        var (needed, free) = tc.BackupSpace();
        var (title, message, detail, confirm) = compressAllStep switch
        {
            1 => ("Compress all mods (1 of 3)",
                  $"This changes {selected.Count:N0} texture files in {mods:N0} of your installed mods, not just the outfit you're wearing.",
                  "It applies everywhere those mods are used: every character, every outfit, every collection.",
                  "I understand, continue"),
            2 => ("Compress all mods (2 of 3)",
                  $"Every original is backed up first: {Bytes(needed)} in UnitySync's config folder" +
                  (free >= 0 ? $" ({Bytes(free)} free on that drive)." : "."),
                  "If you reinstall or update a mod, it comes back uncompressed, and restoring a backup afterwards would put the OLD files over the new version.",
                  "Continue"),
            _ => ("Compress all mods (3 of 3)",
                  $"Last chance. Convert {selected.Count:N0} textures now, saving about {Bytes(selected.Sum(t => t.Saving))}?",
                  "This can take a while; you can stop it part way. Some textures may look slightly different; restore the backup if they do.",
                  "Compress them"),
        };
        if (compressAllStep == 2 && free >= 0 && free < needed + (512L << 20))
        {
            message = $"Not enough free space for the backup: it needs {Bytes(needed)} and the drive has {Bytes(free)}. Untick some textures or free up space first.";
            detail = null;
            confirm = "OK";
            if (Modal.Confirm(title, ref compressAllOpen, message, confirm))
                compressAllOpen = false;
            if (!compressAllOpen)
                compressAllStep = 0;
            return;
        }
        if (Modal.Confirm(title, ref compressAllOpen, message, confirm, danger: true, detail: detail))
        {
            if (compressAllStep < 3)
            {
                compressAllStep++;
                compressAllOpen = true; // the next warning opens on the next frame
            }
            else
            {
                compressAllStep = 0;
                compressAllOpen = false;
                tc.Convert();
            }
        }
        else if (!compressAllOpen)
        {
            compressAllStep = 0;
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
