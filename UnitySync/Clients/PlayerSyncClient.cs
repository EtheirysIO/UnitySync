using UnitySync.Interop;

namespace UnitySync.Clients;

/// <summary>
/// PlayerSync (InternalName MareSempiterne, namespace MareSynchronos). Host: <c>Plugin._host</c>.
/// Pausing through <c>UserSetPairPermissions</c> skips its "why are you pausing" popup (that only opens for
/// PauseMessage from its own UI).
/// </summary>
internal sealed class PlayerSyncClient() : SyncClient(SyncClientKind.PlayerSync)
{
    protected override object? GetHost(object pluginInstance) => Reflect.Get(pluginInstance, "_host");

    protected override string? GetCharacterKey(object pair)
    {
        if (Reflect.GetString(pair, "HashedCID") is { Length: > 0 } hashed)
            return hashed;
        // Spelled ContendId in PlayerSync.
        return Reflect.Get(pair, "ContendId") is ulong cid and not 0 ? CharacterKeyFromContentId(cid) : null;
    }

    protected override nint GetAddress(object pair) => Reflect.Get(pair, "Address") is nint a ? a : 0;

    /// <summary>PlayerSync keeps why it paused someone; its performance reasons read "Exceeded ... threshold".</summary>
    protected override bool IsPerformancePaused(object pair, string uid, bool wePaused) =>
        wePaused && Reflect.TryCall(pair, "GetPauseReason", out var reason) &&
        reason is string text && text.Contains("threshold", System.StringComparison.OrdinalIgnoreCase);

    protected override string[] AllowLists => ["UIDsToIgnore", "UIDsToIgnoreForHeightPausing"];

    protected override void ProbeClient(System.Type? pairType, object? perfConfig, System.Action<ClientFeature, bool, string> need)
    {
        ProbeAllowLists(perfConfig, need);
        if (pairType == null)
            return;
        need(ClientFeature.PerfDetection, HasMember(pairType, "GetPauseReason"), "Pair.GetPauseReason");
        need(ClientFeature.Reload, HasMember(pairType, "ReapplyCachedData"), "Pair.ReapplyCachedData");
        need(ClientFeature.Notes, HasMember(pairType, "SetNote"), "Pair.SetNote");
    }

    protected override void ReloadCore(object pair) => Reflect.Call(pair, "ReapplyCachedData", true);

    protected override object? FindPair(string uid) =>
        Reflect.TryCall(PairManagerOrNull, "GetPairByUID", out var pair, uid) ? pair : base.FindPair(uid);
}
