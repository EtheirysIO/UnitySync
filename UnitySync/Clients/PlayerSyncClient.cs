using System;
using UnitySync.Interop;

namespace UnitySync.Clients;

/// <summary>
/// PlayerSync (InternalName MareSempiterne, namespace MareSynchronos). Host: <c>Plugin._host</c>.
/// Pausing through <c>UserSetPairPermissions</c> skips its "why are you pausing" popup (that only opens for
/// PauseMessage from its own UI).
/// </summary>
internal sealed class PlayerSyncClient() : SyncClient(SyncClientKind.PlayerSync)
{
    protected override string? GetCharacterKey(object pair)
    {
        if (Reflect.GetString(pair, "HashedCID") is { Length: > 0 } hashed)
            return hashed;
        // Spelled ContendId in PlayerSync.
        return Reflect.Get(pair, "ContendId") is ulong cid and not 0 ? CharacterKeys.Of(cid) : null;
    }

    protected override nint GetAddress(object pair) => Reflect.Get(pair, "Address") is nint a ? a : 0;

    /// <summary>PlayerSync keeps why it paused someone; its performance reasons read "Exceeded ... threshold".</summary>
    protected override bool IsPerformancePaused(object pair, string uid, bool wePaused) =>
        wePaused && Reflect.TryCall(pair, "GetPauseReason", out var reason) &&
        reason is string text && text.Contains("threshold", System.StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- always allow

    // 1.15.6.12 moved the never-auto-pause lists into per-server notes storage, behind PerformanceConfigurationManager:
    // HasOverride(PairOverrideList, UserData) and ChangeOverride(PairOverrideList, UserData, bool add), which saves.
    // Older releases keep them in the performance config (AllowLists).
    private const string OverrideManager = ClientRequirements.PlayerSyncOverrides;
    private static string[] OverrideLists => ClientRequirements.PlayerSyncOverrideLists;

    protected override string[] AllowLists => ["UIDsToIgnore", "UIDsToIgnoreForHeightPausing"];

    public override bool? IsAllowed(string uid)
    {
        if (ResolveService(OverrideManager) is not { } manager)
            return base.IsAllowed(uid);
        if (!Can(ClientFeature.AlwaysAllow))
            return null;
        var user = UserFor(uid);
        foreach (var list in OverrideLists)
        {
            if (Reflect.Call(manager, "HasOverride", ListValue(list), user) is not true)
                return false;
        }
        return true;
    }

    public override void SetAllowed(string uid, bool allowed)
    {
        if (ResolveService(OverrideManager) is not { } manager)
        {
            base.SetAllowed(uid, allowed);
            return;
        }
        if (!Can(ClientFeature.AlwaysAllow))
            throw new InvalidOperationException($"{Kind.DisplayName()} doesn't support {ClientFeature.AlwaysAllow.Label()}.");
        var user = UserFor(uid);
        foreach (var list in OverrideLists)
            Reflect.Call(manager, "ChangeOverride", ListValue(list), user, allowed);
    }

    /// <summary>The pair's own UserData (it carries the alias the lists also match), else one built from the UID.</summary>
    private object UserFor(string uid) =>
        (FindPair(uid) is { } pair ? Reflect.Get(pair, "UserData") : null) ?? Reflect.Create(RequireType("UserData"), uid);

    private object ListValue(string name) => Enum.Parse(RequireType(ClientRequirements.PlayerSyncOverrideList), name);

    protected override void ReloadCore(object pair) => Reflect.Call(pair, "ReapplyCachedData", true);
}
