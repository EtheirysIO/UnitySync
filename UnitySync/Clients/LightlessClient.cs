using UnitySync.Interop;

namespace UnitySync.Clients;

/// <summary>
/// Lightless (InternalName LightlessSync). Host: <c>Plugin._lifecycle._host</c>, null until its LoadAsync has built
/// it. Its PairManager keeps pairs in an immutable registry exposed through the internal <c>GetCollectionView()</c>.
/// A pause isn't final until its server confirms it; unconfirmed requests revert after about 20 seconds.
/// </summary>
internal sealed class LightlessClient() : SyncClient(SyncClientKind.Lightless)
{
    protected override object? GetHost(object pluginInstance) =>
        Reflect.Get(Reflect.Get(pluginInstance, "_lifecycle"), "_host");

    protected override object? CollectionRoot(object pm) =>
        Reflect.TryCall(pm, "GetCollectionView", out var view) ? view : pm;

    protected override string? GetCharacterKey(object pair)
    {
        if (Reflect.GetString(pair, "Ident") is { Length: > 0 } ident)
            return ident;
        return Reflect.GetString(pair, "LastKnownIdent") is { Length: > 0 } last ? last : null;
    }

    protected override nint GetAddress(object pair) => Reflect.Get(pair, "PlayerCharacter") is nint a ? a : 0;

    private System.Collections.IDictionary? autoPaused;

    /// <summary>Lightless lists whom it auto-paused (UID → when) in its performance settings.</summary>
    protected override void BeginRead() =>
        autoPaused = Reflect.Get(Reflect.Get(PerformanceService, "Current"), "AutoPausedPlayers") as System.Collections.IDictionary;

    protected override bool IsPerformancePaused(object pair, string uid, bool wePaused) =>
        wePaused && autoPaused != null && autoPaused.Contains(uid);

    protected override string[] AllowLists => ["UIDsToIgnore", "HeightAutoPauseIgnoredUIDs"];

    protected override void ProbeClient(System.Type? pairType, object? perfConfig, System.Action<ClientFeature, bool, string> need)
    {
        ProbeAllowLists(perfConfig, need);
        need(ClientFeature.PerfDetection, Reflect.Get(perfConfig, "AutoPausedPlayers") is System.Collections.IDictionary,
             "PlayerPerformanceConfig.AutoPausedPlayers");
        need(ClientFeature.Notes, HasMember(ResolveService("ServerConfigurationManager")?.GetType(), "SetNoteForUid"),
             "ServerConfigurationManager.SetNoteForUid");
        if (pairType == null)
            return;
        need(ClientFeature.Reload, HasMember(pairType, "ApplyLastReceivedData"), "Pair.ApplyLastReceivedData");
    }

    protected override void ReloadCore(object pair) => Reflect.Call(pair, "ApplyLastReceivedData", true);

    /// <summary>Lightless's Pair has no SetNote: its (internal) ServerConfigurationManager.SetNoteForUid saves it.</summary>
    protected override void SetNoteCore(object pair, string uid, string note) =>
        Reflect.Call(ResolveService("ServerConfigurationManager") ?? throw new System.InvalidOperationException("No ServerConfigurationManager."),
                     "SetNoteForUid", uid, note, true);

    protected override object? FindPair(string uid) =>
        Reflect.TryCall(PairManagerOrNull, "GetPairByUID", out var pair, uid) ? pair : base.FindPair(uid);
}
