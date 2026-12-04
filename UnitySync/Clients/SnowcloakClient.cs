using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnitySync.Interop;

namespace UnitySync.Clients;

/// <summary>
/// Snowcloak (InternalName Snowcloak). Host: <c>Plugin._host</c>. Its pair idents use its own scheme, so the
/// character key comes from the visible character's content id instead. Syncshell-only pairs have no
/// <c>UserPair</c>: they're paused per syncshell membership (<c>OwnGroupUserPermissions</c>), like its own UI does.
/// </summary>
internal sealed class SnowcloakClient() : SyncClient(SyncClientKind.Snowcloak)
{
    protected override object? GetHost(object pluginInstance) => Reflect.Get(pluginInstance, "_host");

    protected override string? GetCharacterKey(object pair)
    {
        var cid = ContentIdAt(GetAddress(pair));
        return cid != 0 ? CharacterKeyFromContentId(cid) : null;
    }

    protected override nint GetAddress(object pair)
    {
        if (!Reflect.GetBool(pair, "IsVisible") || Reflect.Get(pair, "ObjectIndex") is not { } boxed)
            return 0;
        var index = Convert.ToInt32(boxed);
        return index >= 0 && index < Plugin.Objects.Length ? Plugin.Objects[index]?.Address ?? 0 : 0;
    }

    protected override bool IsDirect(object pair) => Reflect.Get(pair, "UserPair") != null;

    protected override (bool We, bool They, bool Sticky) GetPauseState(object pair)
    {
        if (Reflect.Get(pair, "UserPair") != null)
            return base.GetPauseState(pair);
        // Syncshell-only: paused when every membership is paused (Snowcloak's EffectivePermissionsResolver).
        var memberships = Memberships(pair).ToList();
        if (memberships.Count == 0)
            return (false, false, false);
        var we = memberships.All(m => Reflect.HasFlag(Reflect.Get(m, "OwnGroupUserPermissions"), "Paused"));
        var they = memberships.All(m => Reflect.HasFlag(Reflect.Get(m, "OtherGroupUserPermissions"), "Paused"));
        return (we, they, false);
    }

    protected override Task SetPairPausedCore(object api, object pair, bool paused, bool sticky)
    {
        if (Reflect.Get(pair, "UserPair") != null)
            return base.SetPairPausedCore(api, pair, paused, sticky);

        var dtoType = RequireType("GroupPairUserPermissionDto");
        var userData = Reflect.Get(pair, "UserData");
        var tasks = new List<Task>();
        foreach (var membership in Memberships(pair))
        {
            var own = Reflect.Get(membership, "OwnGroupUserPermissions");
            if (own == null || Reflect.HasFlag(own, "Paused") == paused)
                continue;
            var dto = Reflect.Create(dtoType, Reflect.Get(membership, "Group"), userData, Reflect.WithFlags(own, paused, "Paused"));
            tasks.Add(Reflect.CallAsync(api, "GroupChangeIndividualPermissionState", dto));
        }
        return tasks.Count == 0 ? Task.CompletedTask : Task.WhenAll(tasks);
    }

    /// <summary>
    /// Snowcloak doesn't pause heavy characters on the server: it holds them locally (<c>Pair.IsAutoPaused</c>), so the
    /// pair still looks online and unpaused.
    /// </summary>
    protected override bool IsPerformancePaused(object pair, string uid, bool wePaused) => Reflect.GetBool(pair, "IsAutoPaused");

    /// <summary>Snowcloak saves through <c>Update(Action&lt;T&gt;)</c>, which marks the document for its save loop.</summary>
    protected override void SavePerformance(object service, Action<object> apply)
    {
        var configType = Reflect.Get(service, "Current")?.GetType() ?? throw new InvalidOperationException("No performance settings.");
        var action = typeof(Action<>).MakeGenericType(configType);
        var bridge = new ActionBridge(apply);
        var method = typeof(ActionBridge).GetMethod(nameof(ActionBridge.Invoke))!.MakeGenericMethod(configType);
        var update = service.GetType().GetMethod("Update", [action]) ?? throw new MissingMethodException("Snowcloak's config has no Update.");
        update.Invoke(service, [Delegate.CreateDelegate(action, bridge, method)]);
    }

    /// <summary>Turns our Action&lt;object&gt; into the client's Action&lt;T&gt; (T lives in its load context).</summary>
    private sealed class ActionBridge(Action<object> apply)
    {
        public void Invoke<T>(T value) => apply(value!);
    }

    protected override void ProbeClient(Type? pairType, object? perfConfig, Action<ClientFeature, bool, string> need)
    {
        need(ClientFeature.AlwaysAllow, HasMember(ResolveService("BlockListStore")?.GetType(), "AddWhitelistUid"),
             "BlockListStore.AddWhitelistUid");
        if (pairType == null)
            return;
        need(ClientFeature.PerfDetection, HasMember(pairType, "IsAutoPaused"), "Pair.IsAutoPaused");
        need(ClientFeature.Reload, HasMember(pairType, "ApplyLastReceivedData"), "Pair.ApplyLastReceivedData");
        need(ClientFeature.Notes, HasMember(pairType, "SetNote"), "Pair.SetNote");
    }

    protected override void ReloadCore(object pair) => Reflect.Call(pair, "ApplyLastReceivedData", true);

    /// <summary>Snowcloak's never-auto-pause list is its whitelist (BlockListStore), which also skips its mod stripping.</summary>
    public override bool? IsAllowed(string uid) =>
        Can(ClientFeature.AlwaysAllow) && Reflect.TryCall(ResolveService("BlockListStore"), "IsUidWhitelisted", out var r, uid) ? r is true : null;

    public override void SetAllowed(string uid, bool allowed)
    {
        var store = ResolveService("BlockListStore") ?? throw new InvalidOperationException("Snowcloak's BlockListStore isn't available.");
        Reflect.Call(store, allowed ? "AddWhitelistUid" : "RemoveWhitelistUid", uid);
    }

    /// <summary>The pair's syncshell memberships (GroupPairFullInfoDto), from <c>Pair.GroupPair</c>.</summary>
    private static IEnumerable<object> Memberships(object pair) => Reflect.Values(Reflect.Get(pair, "GroupPair"));

    protected override object? FindPair(string uid) =>
        Reflect.TryCall(PairManagerOrNull, "GetPairByUID", out var pair, uid) ? pair : base.FindPair(uid);
}
