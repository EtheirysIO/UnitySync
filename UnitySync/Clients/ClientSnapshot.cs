using System;
using System.Collections.Generic;

namespace UnitySync.Clients;

/// <summary>How far UnitySync got in reaching a client.</summary>
internal enum ClientLink
{
    // Dalamud doesn't list the plugin.
    NotInstalled,

    // Installed but disabled or not loaded.
    NotLoaded,

    // Loaded, but its services aren't up yet (still starting, or reloading).
    Starting,

    // Reading its pairs and syncshells.
    Attached,

    // Loaded, but something about it didn't match what UnitySync expects (usually a client update).
    Error,
}

/// <summary>One pair as one client sees it.</summary>
internal sealed record PairView(
    SyncClientKind Client,
    string Uid,
    string? Alias,
    string? Note,
    string? PlayerName,
    // The SHA256 of the character's content id (PlayerSync/Lightless scheme); null when unknown.
    string? CharacterKey,
    nint Address,
    bool Online,
    bool Visible,
    // We paused them on this client.
    bool WePaused,
    // They paused us on this client: nothing syncs here, whatever we do.
    bool TheyPaused,
    bool Sticky,
    // The client paused or blocked them itself for exceeding its performance limits (VRAM, triangles, height).
    bool PerfPaused,
    // A direct pair (not only through syncshells).
    bool Direct,
    IReadOnlyList<string> Gids)
{
    public string AliasOrUid => string.IsNullOrEmpty(Alias) ? Uid : Alias;
}

/// <summary>One syncshell as one client sees it.</summary>
internal sealed record GroupView(
    SyncClientKind Client,
    string Gid,
    string? Alias,
    string? Owner,
    // We paused the whole syncshell.
    bool WePaused,
    IReadOnlyList<string> MemberUids)
{
    public string AliasOrGid => string.IsNullOrEmpty(Alias) ? Gid : Alias;
}

/// <summary>Everything read from one client in one refresh. Immutable: the UI reads it while the next one is built.</summary>
internal sealed record ClientSnapshot(
    SyncClientKind Kind,
    ClientLink Link,
    Version? Version,
    string? Error,
    string ServerState,
    bool Connected,
    string? Uid,
    string? DisplayName,
    IReadOnlyList<PairView> Pairs,
    IReadOnlyList<GroupView> Groups,
    IReadOnlySet<nint> Handled,
    // Users online on the client's server (0 when unknown).
    int OnlineUsers = 0)
{
    public static ClientSnapshot Empty(SyncClientKind kind, ClientLink link, Version? version = null, string? error = null) =>
        new(kind, link, version, error, link switch
        {
            ClientLink.NotInstalled => "Not installed",
            ClientLink.NotLoaded => "Not loaded",
            ClientLink.Starting => "Starting",
            ClientLink.Error => "Error",
            _ => "Unknown",
        }, false, null, null, [], [], new HashSet<nint>());
}
