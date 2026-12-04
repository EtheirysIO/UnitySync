using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using phys1ksUI;
using UnitySync.Common;
using UnitySync.Clients;
using UnitySync.Health;

namespace UnitySync.Windows;

/// <summary>Clients → Duplicate files: find files every client stores separately and share one copy.</summary>
internal sealed partial class MainWindow
{
    private void DrawDedupeCard()
    {
        var dedupe = hub.Dedupe;
        using var card = W.Card("dedupe", "Duplicate files", dedupe.FinishedAt is { } at ? at.ToString("t") : null);

        W.TextWrapped("The same mod file is often downloaded by more than one client. UnitySync can keep one copy, the " +
                      "preferred client's, and point the others at it (a hard link). Every client still finds its file, " +
                      "so nothing downloads again.", Theme.Faint);
        W.Spacer();

        var folders = DedupeFolders();
        string? blocked = hub.Cache.HasErrors ? "Fix the cache folder problems above first."
                        : folders.Count < 2 ? "Needs at least two clients with a cache folder."
                        : null;

        switch (dedupe.State)
        {
            case DedupeState.Scanning or DedupeState.Linking:
            {
                ProgressRow(dedupe.Stage, dedupe.Done, dedupe.Total);
                return;
            }
            case DedupeState.Scanned:
                DrawScanResult(dedupe, blocked);
                return;
            case DedupeState.Linked:
                W.TextWrapped($"Freed {Format.Bytes(dedupe.LinkedBytes)}: {dedupe.LinkedFiles:N0} files now share one copy." +
                              (dedupe.SkippedFiles > 0 ? $" {dedupe.SkippedFiles:N0} were in use or changed and were left as they were; scan again later to get them too." : string.Empty),
                              Theme.Positive);
                W.Spacer();
                break;
            case DedupeState.Failed:
                W.TextWrapped($"It stopped: {dedupe.Error}", Theme.Negative);
                W.Spacer();
                break;
        }

        if (W.SecondaryButton(dedupe.State == DedupeState.Idle ? "Scan for duplicates##dedupescan" : "Scan again##dedupescan", enabled: blocked == null))
            dedupe.Scan(folders, DedupeThreads());
        if (blocked != null)
            W.TextWrapped(blocked, Theme.Faint);
        else if (dedupe.State == DedupeState.Idle)
            W.TextWrapped("The first scan reads the files the clients may have in common (a minute or two); later scans only " +
                          "read new files. Nothing changes until you choose to.", Theme.Faint);
    }

    private void DrawScanResult(CacheDedupe dedupe, string? blocked)
    {
        if (dedupe.DuplicateFiles == 0)
        {
            W.TextWrapped("No duplicates: every client's files are its own or already shared." +
                          (dedupe.AlreadySharedBytes > 0 ? $" ({Format.Bytes(dedupe.AlreadySharedBytes)} already shared.)" : string.Empty), Theme.Dim);
        }
        else
        {
            W.TextWrapped($"{dedupe.DuplicateFiles:N0} files ({Format.Bytes(dedupe.DuplicateBytes)}) are stored twice.", Theme.Ink);
            var byClient = config.Priority.Where(dedupe.BytesByClient.ContainsKey)
                                 .Select(k => $"{Format.Bytes(dedupe.BytesByClient[k])} in {k.DisplayName()}'s cache");
            W.TextWrapped($"Copies: {string.Join(", ", byClient)}. They'd link to the copy of the first client in the order that has the file.",
                          Theme.Faint);
            if (dedupe.AlreadySharedBytes > 0)
                W.TextWrapped($"{Format.Bytes(dedupe.AlreadySharedBytes)} already shared from before.", Theme.Faint);
        }
        var took = dedupe.ScanTime.TotalSeconds < 60 ? $"{dedupe.ScanTime.TotalSeconds:0.#} s" : $"{(int)dedupe.ScanTime.TotalMinutes} min {dedupe.ScanTime.Seconds} s";
        var perClient = string.Join(", ", config.Priority.Where(dedupe.ListedByClient.ContainsKey)
                                                         .Select(k => $"{k.DisplayName()} {dedupe.ListedByClient[k]:N0}"));
        W.TextWrapped($"Checked {dedupe.ListedFiles:N0} files ({perClient}) in {took}: " +
                      (dedupe.NewFiles == 0 && dedupe.ReadBytes == 0
                          ? "nothing new, nothing read."
                          : $"{dedupe.NewFiles:N0} new or changed, {Format.Bytes(dedupe.ReadBytes)} read. The rest was remembered."),
                      Theme.Faint);
        if (dedupe.OtherDriveBytes > 0)
            W.TextWrapped($"{Format.Bytes(dedupe.OtherDriveBytes)} more are duplicates on different drives, which can't share a file. " +
                          "Putting the cache folders on one drive would let them.", Theme.Warning);
        W.Spacer();
        if (dedupe.DuplicateFiles > 0)
        {
            if (W.PrimaryButton($"Free {Format.Bytes(dedupe.DuplicateBytes)}##dedupelink", enabled: blocked == null))
                dedupe.Link();
            ImGui.SameLine();
        }
        if (W.SecondaryButton("Scan again##dedupescan2", enabled: blocked == null))
            dedupe.Scan(DedupeFolders(), DedupeThreads());
        if (dedupe.DuplicateFiles > 0)
            W.TextWrapped("Files open in the game right now are skipped. Each client still counts its own copy in its cache size.", Theme.Faint);
    }

    /// <summary>Files read at once: a few when every cache is on an SSD, one at a time otherwise (hard drives slow down).</summary>
    private int DedupeThreads()
    {
        var caches = hub.Cache.Caches.Where(c => c is { Folder: not null, Exists: true }).ToList();
        return caches.Count > 0 && caches.All(c => c.Drive == DriveKind.Ssd) ? System.Math.Clamp(System.Environment.ProcessorCount / 4, 2, 4) : 1;
    }

    /// <summary>The clients' cache folders that exist, best client first.</summary>
    private List<(SyncClientKind Client, string Folder)> DedupeFolders()
    {
        var folders = new List<(SyncClientKind, string)>();
        foreach (var kind in config.Priority)
        {
            var cache = hub.Cache.Caches.FirstOrDefault(c => c.Client == kind);
            if (cache is { Folder: { } folder, Exists: true })
                folders.Add((kind, folder));
        }
        return folders;
    }

}
