using System;
using System.Collections.Generic;
using System.Linq;
using UnitySync.Clients;

namespace UnitySync.Sync;

/// <summary>Per-person extras: reload, notes, always allow, preferred client. And the slow upkeep behind them.</summary>
internal sealed partial class SyncHub
{
    private static readonly TimeSpan MaintainEvery = TimeSpan.FromSeconds(30);
    private DateTime nextMaintain = DateTime.MinValue;

    // ---------------------------------------------------------------- reload

    /// <summary>The clients a reload goes to: the ones loading them, else the first that's open for them.</summary>
    public List<SyncClientKind> ReloadTargets(Person person)
    {
        var loading = person.LoadedBy.Where(k => Get(k).Can(ClientFeature.Reload)).ToList();
        if (loading.Count > 0)
            return loading;
        foreach (var kind in OrderFor(person))
        {
            if (person.Entries.TryGetValue(kind, out var e) && Person.Open(e) && e.Online && Get(kind).Can(ClientFeature.Reload))
                return [kind];
        }
        return [];
    }

    /// <summary>Has the client(s) loading them apply their appearance again (forced redraw).</summary>
    public void Reload(Person person)
    {
        foreach (var kind in ReloadTargets(person))
        {
            var uid = person.Entries[kind].Uid;
            Activity.Add(ActivityKind.Manual, person.DisplayName, $"Reloaded on {kind.DisplayName()}.", kind);
            Run($"Reloading {person.DisplayName} on {kind.DisplayName()}", () => SyncClient.Attempt(() => Get(kind).Reload(uid)), () => { });
        }
    }

    // ---------------------------------------------------------------- notes

    /// <summary>The person's note: the first client's (in order) that has one.</summary>
    public string? NoteOf(Person person)
    {
        foreach (var kind in config.Priority)
        {
            if (person.Entries.TryGetValue(kind, out var e) && !string.IsNullOrWhiteSpace(e.Note))
                return e.Note;
        }
        return null;
    }

    /// <summary>Sets the same note on every client they're on (empty clears it everywhere).</summary>
    public void SetNote(Person person, string note)
    {
        note = note.Trim();
        foreach (var (kind, e) in person.Entries)
        {
            if (!Get(kind).Can(ClientFeature.Notes) || (e.Note ?? string.Empty) == note)
                continue;
            var uid = e.Uid;
            Run($"Setting the note for {person.DisplayName} on {kind.DisplayName()}",
                () => SyncClient.Attempt(() => Get(kind).SetNote(uid, note)), () => { });
        }
        Activity.Add(ActivityKind.Manual, person.DisplayName, note.Length == 0 ? "Note cleared on every client." : $"Note set to \"{note}\" on every client.");
        RefreshSoon();
    }

    // ---------------------------------------------------------------- always allow

    public bool IsAlwaysAllowed(Person person) => config.AlwaysAllow.Contains(person.Key);

    /// <summary>
    /// Never auto-pause them for performance, on every client (each client's own list: PlayerSync and Lightless "UIDs to
    /// ignore", Snowcloak's whitelist). Kept that way: UnitySync re-adds them if a client drops them.
    /// </summary>
    public void SetAlwaysAllowed(Person person, bool allowed)
    {
        if (allowed ? !config.AlwaysAllow.Add(person.Key) : !config.AlwaysAllow.Remove(person.Key))
            return;
        configDirty = true;
        Activity.Add(ActivityKind.Manual, person.DisplayName, allowed
            ? "Always allowed: no client will auto-pause them for performance."
            : "No longer always allowed: the clients' performance limits apply again.");
        ApplyAllowed(person, allowed);
    }

    private void ApplyAllowed(Person person, bool allowed)
    {
        foreach (var (kind, e) in person.Entries)
        {
            var client = Get(kind);
            if (!client.Can(ClientFeature.AlwaysAllow) || client.IsAllowed(e.Uid) == allowed)
                continue;
            var uid = e.Uid;
            Run($"{(allowed ? "Allowing" : "Un-allowing")} {person.DisplayName} on {kind.DisplayName()}",
                () => SyncClient.Attempt(() => client.SetAllowed(uid, allowed)), () => { });
        }
    }

    // ---------------------------------------------------------------- preferred client

    public SyncClientKind? PinOf(Person person) => config.Pins.TryGetValue(person.Key, out var k) ? k : null;

    /// <summary>Prefers this client for them over the usual order (null: back to the usual order).</summary>
    public void SetPin(Person person, SyncClientKind? kind)
    {
        if (!person.KeyKnown)
            return;
        if (kind is { } k)
            config.Pins[person.Key] = k;
        else if (!config.Pins.Remove(person.Key))
            return;
        // Choosing a client is handing them to UnitySync to keep on it.
        config.Unmanaged.Remove(person.Key);
        Autopilot.Unfreeze(person.Key);
        configDirty = true;
        Activity.Add(ActivityKind.Manual, person.DisplayName,
                     kind is { } pinned ? $"Prefers {pinned.DisplayName()} from now on." : "Back to the usual client order.");
        RefreshSoon();
    }

    /// <summary>The client order for this person: their preferred client first, then the usual order.</summary>
    public IReadOnlyList<SyncClientKind> OrderFor(Person person)
    {
        if (PinOf(person) is not { } pin)
            return config.Priority;
        var order = new List<SyncClientKind>(3) { pin };
        order.AddRange(config.Priority.Where(k => k != pin));
        return order;
    }

    // ---------------------------------------------------------------- upkeep

    /// <summary>Every 30 s: keeps always-allowed people in every client's list, and copies notes across.</summary>
    private void Maintain(DateTime now)
    {
        if (now < nextMaintain)
            return;
        nextMaintain = now + MaintainEvery;

        var copied = 0;
        foreach (var person in People)
        {
            if (config.AlwaysAllow.Contains(person.Key))
                ApplyAllowed(person, true);
            if (config.CopyNotes && person.Entries.Count > 1 && CopyNote(person))
                copied++;
        }
        if (copied > 0)
            Activity.Add(ActivityKind.Info, "Notes", $"Copied notes to the other clients for {copied} {(copied == 1 ? "person" : "people")}.");
    }

    private bool CopyNote(Person person)
    {
        if (NoteOf(person) is not { } note)
            return false;
        var any = false;
        foreach (var (kind, e) in person.Entries)
        {
            if (!string.IsNullOrWhiteSpace(e.Note) || !Get(kind).Can(ClientFeature.Notes))
                continue;
            var uid = e.Uid;
            Run($"Copying the note for {person.DisplayName} to {kind.DisplayName()}",
                () => SyncClient.Attempt(() => Get(kind).SetNote(uid, note)), () => { });
            any = true;
        }
        return any;
    }
}
