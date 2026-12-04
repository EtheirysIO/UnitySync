using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnitySync.Interop;

namespace UnitySync.Clients;

/// <summary>Something UnitySync does with a client, checked on its own so a client update only switches off what it broke.</summary>
internal enum ClientFeature
{
    Pause,
    SyncshellPause,
    AddRemove,
    Performance,
    PerfDetection,
    AlwaysAllow,
    Reload,
    Notes,
}

internal static class ClientFeatures
{
    public static string Label(this ClientFeature f) => f switch
    {
        ClientFeature.Pause => "pausing people",
        ClientFeature.SyncshellPause => "pausing syncshells",
        ClientFeature.AddRemove => "adding and removing pairs",
        ClientFeature.Performance => "shared performance limits",
        ClientFeature.PerfDetection => "seeing its performance auto-pauses",
        ClientFeature.AlwaysAllow => "always allow",
        ClientFeature.Reload => "reloading a character",
        _ => "notes",
    };
}

/// <summary>Feature checks, and the actions beyond pausing: reload, notes, always-allow.</summary>
internal abstract partial class SyncClient
{
    private Dictionary<ClientFeature, string> missing = [];
    private bool pairProbed;
    private bool apiProbed;
    private string? lastLoggedMissing;

    /// <summary>Features this version of the client doesn't support, with what was missing. Empty while detached.</summary>
    public IReadOnlyDictionary<ClientFeature, string> Missing => missing;

    /// <summary>Attached, and this feature's members were found.</summary>
    public bool Can(ClientFeature feature) => Snapshot.Link == ClientLink.Attached && !missing.ContainsKey(feature);

    /// <summary>Connected to its server and this feature is available: a server action can be sent now.</summary>
    public bool CanDo(ClientFeature feature) => CanAct && Can(feature);

    private void ResetProbe()
    {
        missing = [];
        pairProbed = false;
        apiProbed = false;
    }

    /// <summary>
    /// Checks every member each feature needs, once per attach (and once more when the first pair shows up: some checks
    /// need a pair to look at). Read path only, framework thread.
    /// </summary>
    private void Probe(object? samplePair)
    {
        if (apiProbed && (pairProbed || samplePair == null))
            return;
        apiProbed = true;
        pairProbed = samplePair != null;

        var found = new Dictionary<ClientFeature, string>();
        void Need(ClientFeature feature, bool ok, string what)
        {
            if (!ok && !found.ContainsKey(feature))
                found[feature] = what;
        }

        var apiType = api?.GetType();
        Need(ClientFeature.Pause, HasMember(apiType, "UserSetPairPermissions") && FindType("UserPermissionsDto") != null,
             "ApiController.UserSetPairPermissions");
        Need(ClientFeature.SyncshellPause,
             HasMember(apiType, "GroupChangeIndividualPermissionState") && FindType("GroupPairUserPermissionDto") != null,
             "ApiController.GroupChangeIndividualPermissionState");
        Need(ClientFeature.AddRemove, HasMember(apiType, "UserAddPair") && HasMember(apiType, "UserRemovePair") && FindType("UserDto") != null,
             "ApiController.UserAddPair / UserRemovePair");
        var perfConfig = Reflect.Get(PerformanceService, "Current");
        Need(ClientFeature.Performance,
             perfConfig != null && PerformanceFields.For(Kind).Writes.Any(w => Reflect.Has(perfConfig, w.Member)),
             "PlayerPerformanceConfigService");
        ProbeClient(samplePair?.GetType(), perfConfig, Need);

        missing = found;
        var summary = string.Join("; ", found.Select(f => $"{f.Key.Label()} ({f.Value})"));
        if (found.Count > 0 && summary != lastLoggedMissing)
            Plugin.Log.Warning($"[UnitySync] {Kind.DisplayName()} {Snapshot.Version}: not available: {summary}");
        lastLoggedMissing = summary;
    }

    /// <summary>
    /// The client's own checks. <paramref name="pairType"/> is null until it has a pair: skip pair checks then (they're
    /// run again once one shows up).
    /// </summary>
    protected abstract void ProbeClient(Type? pairType, object? perfConfig, Action<ClientFeature, bool, string> need);

    protected static bool HasMember(Type? type, string name) => Reflect.HasMember(type, name);

    /// <summary>Throws unless this feature is available (attached, members found).</summary>
    private void Require(ClientFeature feature)
    {
        if (!Can(feature))
            throw new InvalidOperationException(missing.TryGetValue(feature, out var what)
                ? $"{Kind.DisplayName()} {Snapshot.Version} doesn't support {feature.Label()} ({what} is missing)."
                : $"{Kind.DisplayName()} isn't attached.");
    }

    /// <summary>Throws unless this feature is available and the client is connected to its server.</summary>
    private void RequireConnected(ClientFeature feature)
    {
        Require(feature);
        if (!CanAct)
            throw new InvalidOperationException($"{Kind.DisplayName()} isn't connected.");
    }

    private object RequirePair(ClientFeature feature, string uid)
    {
        Require(feature);
        return FindPair(uid) ?? throw new InvalidOperationException($"{Kind.DisplayName()} has no pair {uid}.");
    }

    // ---------------------------------------------------------------- reload

    /// <summary>Applies the pair's last received appearance again, forced (their mods redrawn). Framework thread.</summary>
    public void Reload(string uid) => ReloadCore(RequirePair(ClientFeature.Reload, uid));

    /// <summary>Re-applies the pair's last data (Lightless, Snowcloak; PlayerSync overrides).</summary>
    protected virtual void ReloadCore(object pair) => Reflect.Call(pair, "ApplyLastReceivedData", true);

    // ---------------------------------------------------------------- notes

    /// <summary>Sets the client's note for a pair (empty clears it). Framework thread.</summary>
    public void SetNote(string uid, string note) => SetNoteCore(RequirePair(ClientFeature.Notes, uid), uid, note);

    protected virtual void SetNoteCore(object pair, string uid, string note) => Reflect.Call(pair, "SetNote", note);

    // ---------------------------------------------------------------- always allow

    /// <summary>The performance config lists of UIDs never auto-paused (PlayerSync/Lightless; Snowcloak overrides).</summary>
    protected virtual string[] AllowLists => [];

    /// <summary>Whether the client never auto-pauses this UID for performance. Null when it can't tell.</summary>
    public virtual bool? IsAllowed(string uid)
    {
        if (!Can(ClientFeature.AlwaysAllow) || Reflect.Get(PerformanceService, "Current") is not { } config)
            return null;
        foreach (var list in AllowLists)
        {
            if (Reflect.Get(config, list) is ICollection<string> uids && !uids.Contains(uid))
                return false;
        }
        return true;
    }

    /// <summary>Adds the UID to (or removes it from) the client's never-auto-pause lists. Framework thread.</summary>
    public virtual void SetAllowed(string uid, bool allowed)
    {
        if (!Can(ClientFeature.AlwaysAllow))
            throw new InvalidOperationException($"{Kind.DisplayName()} doesn't support {ClientFeature.AlwaysAllow.Label()}.");
        var service = PerformanceService!;
        SavePerformance(service, config =>
        {
            foreach (var list in AllowLists)
            {
                if (Reflect.Get(config, list) is not ICollection<string> uids)
                    continue;
                if (allowed && !uids.Contains(uid))
                    uids.Add(uid);
                else if (!allowed)
                    while (uids.Remove(uid)) { }
            }
        });
    }

    /// <summary>Probe helper for the Mare-style allow lists.</summary>
    protected void ProbeAllowLists(object? perfConfig, Action<ClientFeature, bool, string> need)
    {
        foreach (var list in AllowLists)
            need(ClientFeature.AlwaysAllow, Reflect.Get(perfConfig, list) is ICollection<string>, $"PlayerPerformanceConfig.{list}");
    }

}
