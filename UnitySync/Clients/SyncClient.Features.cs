using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnitySync.Interop;

namespace UnitySync.Clients;

/// <summary>Feature checks, and the actions beyond pausing: reload, notes, always-allow.</summary>
internal abstract partial class SyncClient
{
    private Dictionary<ClientFeature, string> missing = [];
    private bool probed;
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
        probed = false;
    }

    /// <summary>
    /// Checks every member each feature needs (<see cref="ClientRequirements"/>, the same list the nightly client watcher
    /// checks new releases against), once per attach. Framework thread.
    /// </summary>
    private void Probe()
    {
        if (probed)
            return;
        probed = true;

        var found = new Dictionary<ClientFeature, string>();
        var basics = new List<string>();
        var settingsFound = false;
        var settingsMissing = new List<string>();
        foreach (var req in ClientRequirements.For(Kind, FindType))
        {
            var problem = ClientRequirements.Check(req, FindType);
            if (req.Optional)
            {
                if (problem == null)
                    settingsFound = true;
                else
                    settingsMissing.Add(req.ToString());
            }
            else if (problem != null && req.Feature is { } feature)
                found.TryAdd(feature, req.ToString());
            else if (problem != null)
                basics.Add(req.ToString());
        }
        if (!settingsFound)
            found.TryAdd(ClientFeature.Performance, "PlayerPerformanceConfigService");

        missing = found;
        var summary = string.Join("; ", found.Select(f => $"{f.Key.Label()} ({f.Value})")
                                             .Concat(basics.Select(b => $"basics ({b})"))
                                             .Concat(settingsMissing.Select(m => $"shared setting skipped ({m})")));
        if (summary.Length > 0 && summary != lastLoggedMissing)
            Plugin.Log.Warning($"[UnitySync] {Kind.DisplayName()} {Snapshot.Version}: not available: {summary}");
        lastLoggedMissing = summary;
    }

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
}
