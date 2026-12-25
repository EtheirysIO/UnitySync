using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace UnitySync.Clients;

/// <summary>
/// One member UnitySync reaches in a client: <see cref="Member"/> on the type named <see cref="Type"/> (simple name, found
/// in the client's own assemblies), or with <see cref="Via"/> on the type of that type's <c>Via</c> property (the
/// settings object behind a config service's <c>Current</c>).
/// </summary>
/// <param name="Feature">The feature that needs it; null for the basics (connection, pair list) everything needs.</param>
/// <param name="Optional">Used when present, skipped when missing (each shared setting): reported, never switches a feature off.</param>
internal sealed record Requirement(ClientFeature? Feature, string Type, string Member, string? Via = null, bool Optional = false)
{
    public override string ToString() => Via == null ? $"{Type}.{Member}" : $"{Type}.{Via}.{Member}";
}

/// <summary>
/// Everything UnitySync needs from each client, in one place. The plugin checks it when it attaches to a client (a
/// missing member switches off only its feature), and the nightly client watcher checks every new client release
/// against it before anyone installs it (tools/ClientCheck). Both pass <see cref="Check"/> their own way of finding a
/// type: live types in game, metadata-only types in CI.
/// </summary>
internal static class ClientRequirements
{
    /// <summary>PlayerSync 1.15.6.12+: the service keeping its per-server never-auto-pause lists.</summary>
    internal const string PlayerSyncOverrides = "PerformanceConfigurationManager";

    /// <summary>PlayerSync's enum naming each override list (in PlayerSync.Api.dll).</summary>
    internal const string PlayerSyncOverrideList = "PairOverrideList";

    /// <summary>The lists always-allow uses: threshold and height auto-pausing.</summary>
    internal static readonly string[] PlayerSyncOverrideLists = ["AutoThresholdPausing", "AutoHeightPausing"];

    private const BindingFlags AllMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    /// <param name="findType">The same type finder <see cref="Check"/> gets: picks between the members of a client's
    /// older and newer releases where they differ (PlayerSync's always-allow lists).</param>
    public static IReadOnlyList<Requirement> For(SyncClientKind kind, Func<string, Type?> findType)
    {
        var list = new List<Requirement>();
        void Add(ClientFeature? feature, string type, params string[] members) =>
            list.AddRange(members.Select(m => new Requirement(feature, type, m)));

        // Basics: reach the host, connection state, pairs.
        switch (kind)
        {
            case SyncClientKind.Lightless:
                Add(null, "Plugin", "_lifecycle");
                Add(null, "PluginLifecycle", "_host");
                Add(null, "PairManager", "GetCollectionView");
                Add(null, "PairCollectionView", "DirectPairs", "GroupPairs", "Groups");
                Add(null, "Pair", "Ident", "PlayerCharacter");
                break;
            case SyncClientKind.PlayerSync:
                Add(null, "Plugin", "_host");
                Add(null, "PairManager", "DirectPairs", "GroupPairs", "Groups");
                Add(null, "Pair", "HashedCID", "Address");
                break;
            case SyncClientKind.Sphene:
                Add(null, "Plugin", "_host");
                Add(null, "PairManager", "DirectPairs", "GroupPairs", "Groups");
                Add(null, "Pair", "Ident", "GetPlayerCharacterAddress", "IsDirectlyPaired");
                break;
            default:
                Add(null, "Plugin", "_host");
                Add(null, "PairManager", "DirectPairs", "GroupPairs", "Groups");
                Add(null, "Pair", "GroupPair");
                break;
        }
        Add(null, "ApiController", "ServerState", "IsConnected", "UID", "DisplayName", "OnlineUsers");
        Add(null, "Pair", "UserData", "UserPair", "PlayerName", "IsOnline", "IsVisible");
        Add(null, "UserData", "UID");

        // Features every client shares.
        Add(ClientFeature.Pause, "ApiController", "UserSetPairPermissions");
        Add(ClientFeature.Pause, "UserPermissionsDto", ".ctor");
        Add(ClientFeature.SyncshellPause, "ApiController", "GroupChangeIndividualPermissionState");
        Add(ClientFeature.SyncshellPause, "GroupPairUserPermissionDto", ".ctor");
        Add(ClientFeature.AddRemove, "ApiController", "UserAddPair", "UserRemovePair");
        Add(ClientFeature.AddRemove, "UserDto", ".ctor");

        // Per client.
        switch (kind)
        {
            case SyncClientKind.PlayerSync:
                Add(ClientFeature.PerfDetection, "Pair", "GetPauseReason");
                Add(ClientFeature.Reload, "Pair", "ReapplyCachedData");
                Add(ClientFeature.Notes, "Pair", "SetNote");
                // 1.15.6.12 moved its never-auto-pause lists into per-server notes, kept by PerformanceConfigurationManager.
                if (findType(PlayerSyncOverrides) != null)
                {
                    Add(ClientFeature.AlwaysAllow, PlayerSyncOverrides, "HasOverride", "ChangeOverride");
                    Add(ClientFeature.AlwaysAllow, PlayerSyncOverrideList, PlayerSyncOverrideLists);
                }
                else
                {
                    AddVia(list, ClientFeature.AlwaysAllow, "PlayerPerformanceConfigService", "UIDsToIgnore", "UIDsToIgnoreForHeightPausing");
                }
                break;
            case SyncClientKind.Lightless:
                AddVia(list, ClientFeature.PerfDetection, "PlayerPerformanceConfigService", "AutoPausedPlayers");
                Add(ClientFeature.Reload, "Pair", "ApplyLastReceivedData");
                Add(ClientFeature.Notes, "ServerConfigurationManager", "SetNoteForUid");
                AddVia(list, ClientFeature.AlwaysAllow, "PlayerPerformanceConfigService", "UIDsToIgnore", "HeightAutoPauseIgnoredUIDs");
                break;
            case SyncClientKind.Sphene:
                // No PerfDetection: Sphene doesn't record whom it auto-paused.
                Add(ClientFeature.Reload, "Pair", "ApplyLastReceivedData");
                Add(ClientFeature.Notes, "Pair", "SetNote");
                AddVia(list, ClientFeature.AlwaysAllow, "PlayerPerformanceConfigService", "UIDsToIgnore");
                break;
            default:
                Add(ClientFeature.PerfDetection, "Pair", "IsAutoPaused");
                Add(ClientFeature.Reload, "Pair", "ApplyLastReceivedData");
                Add(ClientFeature.Notes, "Pair", "SetNote");
                Add(ClientFeature.AlwaysAllow, "BlockListStore", "AddWhitelistUid", "RemoveWhitelistUid", "IsUidWhitelisted");
                break;
        }

        // Shared settings: each one is optional (a missing one is skipped, the rest still shared).
        foreach (var write in PerformanceFields.For(kind).Writes.DistinctBy(w => w.Member))
        {
            var main = PerformanceFields.IsMain(write.Member, out var member);
            list.Add(new Requirement(ClientFeature.Performance, main ? PerformanceFields.MainService(kind) : "PlayerPerformanceConfigService",
                                     member, "Current", Optional: true));
        }
        return list;
    }

    private static void AddVia(List<Requirement> list, ClientFeature feature, string service, params string[] members) =>
        list.AddRange(members.Select(m => new Requirement(feature, service, m, "Current")));

    /// <summary>
    /// Null when the requirement is met, else what's missing. <paramref name="findType"/> finds a type by simple name in
    /// the client's assemblies. Works on live types and on metadata-only ones.
    /// </summary>
    public static string? Check(Requirement r, Func<string, Type?> findType)
    {
        try
        {
            if (findType(r.Type) is not { } type)
                return $"type {r.Type} not found";
            if (r.Via != null)
            {
                if (FindProperty(type, r.Via) is not { } via)
                    return $"{r.Type}.{r.Via} not found";
                type = via.PropertyType;
            }
            if (r.Member == ".ctor")
                return type.GetConstructors().Length > 0 ? null : $"{type.Name} has no public constructor";
            return HasMember(type, r.Member) ? null : $"{type.Name}.{r.Member} not found";
        }
        catch (Exception ex)
        {
            return $"couldn't inspect {r}: {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static PropertyInfo? FindProperty(Type type, string name)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            var p = t.GetProperty(name, AllMembers | BindingFlags.DeclaredOnly);
            if (p != null)
                return p;
        }
        return null;
    }

    /// <summary>True when the type or a base type declares any member with this name.</summary>
    public static bool HasMember(Type? type, string name)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            if (t.GetMember(name, AllMembers | BindingFlags.DeclaredOnly).Length > 0)
                return true;
        }
        return false;
    }
}
