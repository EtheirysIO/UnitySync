using System;
using System.Collections.Generic;
using UnitySync.Clients;

namespace UnitySync.Sync;

internal enum ActivityKind
{
    /// <summary>A duplicate paused: the person was syncing on more than one client.</summary>
    Deduped,

    /// <summary>The active client dropped and another took over (or a higher one came back).</summary>
    FailedOver,

    /// <summary>Something you did by hand (pause, unpause, add, remove).</summary>
    Manual,

    /// <summary>UnitySync gave up on a person or something failed.</summary>
    Problem,

    Info,
}

internal sealed record ActivityEntry(DateTime Time, ActivityKind Kind, string Person, string Text, SyncClientKind? Client = null);

/// <summary>What UnitySync did, newest first, capped. Framework thread only.</summary>
internal sealed class ActivityLog
{
    private const int Cap = 300;
    private readonly List<ActivityEntry> entries = [];

    public IReadOnlyList<ActivityEntry> Entries => entries;

    /// <summary>Bumped on every add, so the UI knows when to look again.</summary>
    public int Version { get; private set; }

    public void Add(ActivityKind kind, string person, string text, SyncClientKind? client = null)
    {
        entries.Insert(0, new ActivityEntry(DateTime.Now, kind, person, text, client));
        if (entries.Count > Cap)
            entries.RemoveRange(Cap, entries.Count - Cap);
        Version++;
        Plugin.Log.Information($"[UnitySync] {kind}: {person}: {text}");
    }
}
