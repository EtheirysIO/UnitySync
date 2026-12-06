using System;
using System.Collections.Generic;
using System.Linq;

namespace UnitySync.Clients;

/// <summary>The sync clients UnitySync coordinates. The enum order is not the priority order (see Configuration).</summary>
public enum SyncClientKind
{
    PlayerSync,
    Lightless,
    Snowcloak,
    Sphene,
}

internal static class SyncClients
{
    public static readonly SyncClientKind[] All =
        [SyncClientKind.PlayerSync, SyncClientKind.Lightless, SyncClientKind.Snowcloak, SyncClientKind.Sphene];

    /// <summary>
    /// The recommended order: Sphene first (it does the most on its own: it redraws people it thinks are wrong, so it
    /// shouldn't be the one paused), then Lightless (biggest population, best compression), PlayerSync, Snowcloak.
    /// Every UnitySync user on the same order never fights over a person.
    /// </summary>
    public static readonly IReadOnlyList<SyncClientKind> DefaultPriority =
        [SyncClientKind.Sphene, SyncClientKind.Lightless, SyncClientKind.PlayerSync, SyncClientKind.Snowcloak];

    /// <summary>"Lightless, PlayerSync": the clients' names, joined.</summary>
    public static string Names(IEnumerable<SyncClientKind> kinds, string separator = ", ") =>
        string.Join(separator, kinds.Select(k => k.DisplayName()));

    /// <summary>The badge letter shown in front of names.</summary>
    public static string Letter(this SyncClientKind kind) => kind switch
    {
        SyncClientKind.PlayerSync => "P",
        SyncClientKind.Lightless => "L",
        SyncClientKind.Snowcloak => "S",
        SyncClientKind.Sphene => "Sp",
        _ => "?",
    };

    public static string DisplayName(this SyncClientKind kind) => kind switch
    {
        SyncClientKind.PlayerSync => "PlayerSync",
        SyncClientKind.Lightless => "Lightless",
        SyncClientKind.Snowcloak => "Snowcloak",
        SyncClientKind.Sphene => "Sphene",
        _ => kind.ToString(),
    };

    /// <summary>The InternalName Dalamud knows the client by (PlayerSync still ships as MareSempiterne).</summary>
    public static string InternalName(this SyncClientKind kind) => kind switch
    {
        SyncClientKind.PlayerSync => "MareSempiterne",
        SyncClientKind.Lightless => "LightlessSync",
        SyncClientKind.Snowcloak => "Snowcloak",
        SyncClientKind.Sphene => "Sphene",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The IPC label prefix for the client's public IPC (GetHandledAddresses).</summary>
    public static string IpcPrefix(this SyncClientKind kind) => kind switch
    {
        SyncClientKind.PlayerSync => "PlayerSync",
        SyncClientKind.Lightless => "LightlessSync",
        SyncClientKind.Snowcloak => "Snowcloak",
        SyncClientKind.Sphene => "Sphene",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
