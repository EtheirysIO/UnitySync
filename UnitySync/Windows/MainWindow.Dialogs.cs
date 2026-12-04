using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using phys1ksUI;
using UnitySync.Clients;
using UnitySync.Sync;

namespace UnitySync.Windows;

/// <summary>The add-pair and remove-pair dialogs.</summary>
internal sealed partial class MainWindow
{
    private bool addOpen;
    private string addUid = string.Empty;
    private readonly HashSet<SyncClientKind> addOn = [];

    private bool removeOpen;
    private string? removeKey;

    private void OpenAddPair()
    {
        addUid = string.Empty;
        addOn.Clear();
        foreach (var kind in config.Priority)
        {
            if (hub.Get(kind).CanAct)
                addOn.Add(kind);
        }
        addOpen = true;
    }

    private void DrawAddPairModal() => Modal.Draw("Add a pair", ref addOpen, () =>
    {
        var width = Theme.S(300f);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
        ImGui.TextColored(Theme.Dim, "Their UID or vanity name. A UID only exists on the service that made it, so tick the client " +
                                     "it's from; a vanity name may exist on several.");
        ImGui.PopTextWrapPos();
        W.Spacer();
        W.TextInput("##adduid", ref addUid, "UID or vanity name", width, 64);
        W.Spacer();

        foreach (var kind in config.Priority)
        {
            var connected = hub.Get(kind).CanAct;
            var on = addOn.Contains(kind) && connected;
            if (W.Checkbox("##addon" + kind.Letter(), ref on, enabled: connected,
                           tooltip: connected ? null : $"{kind.DisplayName()} isn't connected."))
            {
                if (on)
                    addOn.Add(kind);
                else
                    addOn.Remove(kind);
            }
            ImGui.SameLine();
            ImGui.TextColored(connected ? Theme.Ink : Theme.Faint, kind.DisplayName());
        }
        W.Spacer();

        var targets = config.Priority.Where(k => addOn.Contains(k) && hub.Get(k).CanAct).ToList();
        var ready = addUid.Trim().Length > 0 && targets.Count > 0;
        if (W.PrimaryButton("Add##addgo", enabled: ready))
        {
            hub.AddPair(addUid, targets);
            Modal.Close(ref addOpen);
        }
        ImGui.SameLine();
        if (W.SecondaryButton("Cancel##addcancel"))
            Modal.Close(ref addOpen);
    });

    private bool noteOpen;
    private string? noteKey;
    private string noteText = string.Empty;

    private void OpenNote(Person person)
    {
        noteKey = person.Key;
        noteText = hub.NoteOf(person) ?? string.Empty;
        noteOpen = true;
    }

    private void DrawNoteModal() => Modal.Draw("Note", ref noteOpen, () =>
    {
        var person = hub.People.FirstOrDefault(p => p.Key == noteKey);
        if (person == null)
        {
            Modal.Close(ref noteOpen);
            return;
        }
        var width = Theme.S(300f);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
        ImGui.TextColored(Theme.Dim, $"For {person.DisplayName}, saved on every client they're on. Leave it empty to clear it.");
        ImGui.PopTextWrapPos();
        W.Spacer();
        W.TextInput("##notetext", ref noteText, "Note", width, 200);
        W.Spacer();
        if (W.PrimaryButton("Save##notesave"))
        {
            hub.SetNote(person, noteText);
            Modal.Close(ref noteOpen);
        }
        ImGui.SameLine();
        if (W.SecondaryButton("Cancel##notecancel"))
            Modal.Close(ref noteOpen);
    });

    private void OpenRemove(Person person)
    {
        removeKey = person.Key;
        removeOpen = true;
    }

    private void DrawRemoveModal()
    {
        if (!removeOpen)
            return;
        var person = hub.People.FirstOrDefault(p => p.Key == removeKey);
        if (person == null)
        {
            removeOpen = false;
            return;
        }
        var on = hub.DirectOn(person);
        var where = string.Join(", ", on.Select(k => k.DisplayName()));
        if (Modal.Confirm("Remove pair", ref removeOpen, $"Remove {person.DisplayName} on {where}?", "Remove", danger: true,
                          detail: "Only the direct pairs are removed. Syncshells you share stay, and so does syncing through them."))
            hub.RemoveEverywhere(person);
    }
}
