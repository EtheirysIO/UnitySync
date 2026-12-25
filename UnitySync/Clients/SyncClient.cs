using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Dalamud.Plugin.Ipc;
using UnitySync.Interop;

namespace UnitySync.Clients;

/// <summary>
/// One sync client, reached by reflection into its running instance. All of them are Mare descendants with the same
/// shape (an IHost holding ApiController and PairManager singletons, pairs with UserData and permission flags), so
/// this base does the work and the subclasses only say where each one differs.
///
/// Everything here runs on the framework thread: the clients' own UIs read their pair managers there too.
/// </summary>
internal abstract partial class SyncClient
{
    private readonly ICallGateSubscriber<List<nint>> handledIpc;
    private object? instance;
    private IServiceProvider? services;
    private object? api;
    private object? pairManager;
    private object? perfService;
    private readonly Dictionary<string, Type?> types = new(StringComparer.Ordinal);
    private string? lastLoggedError;

    protected SyncClient(SyncClientKind kind)
    {
        Kind = kind;
        Snapshot = ClientSnapshot.Empty(kind, ClientLink.NotInstalled);
        handledIpc = Plugin.PluginInterface.GetIpcSubscriber<List<nint>>($"{kind.IpcPrefix()}.GetHandledAddresses");
    }

    public SyncClientKind Kind { get; }

    /// <summary>The last refresh. Replaced as a whole, so readers on other threads see a consistent picture.</summary>
    public ClientSnapshot Snapshot { get; private set; }

    public bool CanAct => Snapshot is { Link: ClientLink.Attached, Connected: true };

    // ---------------------------------------------------------------- what differs per client

    /// <summary>The client's IHost, from its Dalamud plugin instance (null while it's starting).</summary>
    protected virtual object? GetHost(object pluginInstance) => Reflect.Get(pluginInstance, "_host");

    /// <summary>The object with DirectPairs / GroupPairs / Groups: the pair manager itself, or a view of it.</summary>
    protected virtual object? CollectionRoot(object pm) => pm;

    /// <summary>Every pair the client knows (direct and through syncshells), once each.</summary>
    protected virtual IEnumerable<object> EnumeratePairs(object pm)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var root = CollectionRoot(pm);
        foreach (var pair in Reflect.Values(Reflect.Get(root, "DirectPairs")))
        {
            if (seen.Add(pair))
                yield return pair;
        }
        foreach (var (_, members) in Reflect.Entries(Reflect.Get(root, "GroupPairs")))
        {
            foreach (var pair in Reflect.Values(members))
            {
                if (seen.Add(pair))
                    yield return pair;
            }
        }
    }

    /// <summary>Every syncshell (GroupFullInfoDto) with its member pairs.</summary>
    protected virtual IEnumerable<(object Group, IEnumerable<object> Members)> EnumerateGroups(object pm)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var root = CollectionRoot(pm);
        foreach (var (group, members) in Reflect.Entries(Reflect.Get(root, "GroupPairs")))
        {
            if (Gid(group) is { } gid && seen.Add(gid))
                yield return (group, Reflect.Values(members));
        }
        // Syncshells with nobody else online in them aren't in GroupPairs.
        foreach (var group in Reflect.Values(Reflect.Get(root, "Groups")))
        {
            if (Gid(group) is { } gid && seen.Add(gid))
                yield return (group, []);
        }
    }

    /// <summary>The character key (SHA256 of the content id) when the client knows it, else null.</summary>
    protected abstract string? GetCharacterKey(object pair);

    /// <summary>The game object address of the pair's character, or 0 when not visible.</summary>
    protected abstract nint GetAddress(object pair);

    protected virtual bool IsDirect(object pair) => Reflect.GetBool(pair, "IsDirectlyPaired");

    /// <summary>(we paused them, they paused us, sticky) for this pair.</summary>
    protected virtual (bool We, bool They, bool Sticky) GetPauseState(object pair)
    {
        var userPair = Reflect.Get(pair, "UserPair");
        var own = Reflect.Get(userPair, "OwnPermissions");
        var other = Reflect.Get(userPair, "OtherPermissions");
        return (Reflect.HasFlag(own, "Paused"), Reflect.HasFlag(other, "Paused"), Reflect.HasFlag(own, "Sticky"));
    }

    /// <summary>Pauses or unpauses one pair on the server, the same call the client's own pause button ends in.</summary>
    protected virtual Task SetPairPausedCore(object api, object pair, bool paused, bool sticky)
    {
        var userPair = Reflect.Get(pair, "UserPair") ?? throw new InvalidOperationException("The pair has no permissions to change.");
        var own = Reflect.Get(userPair, "OwnPermissions") ?? throw new InvalidOperationException("The pair's permissions couldn't be read.");
        var perms = Reflect.WithFlags(own, paused, "Paused");
        if (paused && sticky)
            perms = Reflect.WithFlags(perms, true, "Sticky");
        var dto = Reflect.Create(RequireType("UserPermissionsDto"), Reflect.Get(pair, "UserData"), perms);
        return Reflect.CallAsync(api, "UserSetPairPermissions", dto);
    }

    // ---------------------------------------------------------------- refresh

    /// <summary>Reads the client again. Framework thread only.</summary>
    /// <summary>A read in progress (it can take several frames), and what it produces when done.</summary>
    private IEnumerator<bool>? reading;
    private ClientSnapshot? read;

    /// <summary>
    /// Reads the client again, a part per frame: returns false when it stopped because this frame's time is used up
    /// (<paramref name="frame"/> past <paramref name="budgetMs"/>); call again next frame to go on. True when done, and
    /// <see cref="Snapshot"/> is the new picture. Reading every pair in one go took several milliseconds per client with
    /// many pairs: a stutter once a second. Framework thread.
    /// </summary>
    public bool Refresh(System.Diagnostics.Stopwatch frame, double budgetMs)
    {
        if (reading == null)
        {
            var (installed, loaded, version) = LoadedPlugins.Status(Plugin.PluginInterface, Kind.InternalName());
            if (!installed || !loaded)
            {
                Detach();
                Snapshot = ClientSnapshot.Empty(Kind, installed ? ClientLink.NotLoaded : ClientLink.NotInstalled, version);
                return true;
            }
            try
            {
                if (!Attach())
                {
                    Snapshot = ClientSnapshot.Empty(Kind, ClientLink.Starting, version, LoadedPlugins.Error);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Failed(ex, version);
                return true;
            }
            readVersion = version;
            reading = Read(version).GetEnumerator();
        }

        try
        {
            while (reading.MoveNext())
            {
                if (frame.Elapsed.TotalMilliseconds >= budgetMs)
                    return false;
            }
            reading.Dispose();
            reading = null;
            Snapshot = read!;
            read = null;
            lastLoggedError = null;
            return true;
        }
        catch (Exception ex)
        {
            reading = null;
            read = null;
            Failed(ex, readVersion);
            return true;
        }
    }

    private Version? readVersion;

    /// <summary>A whole read in one go (Self-test).</summary>
    private ClientSnapshot ReadNow(Version? version)
    {
        foreach (var _ in Read(version))
        {
        }
        var result = read!;
        read = null;
        return result;
    }

    /// <summary>A read went wrong: keep the last picture, or show the client as reloading or broken.</summary>
    private void Failed(Exception ex, Version? version)
    {
        if (Interop.Errors.Unwrap(ex) is InvalidOperationException ioe &&
            (ioe.TargetSite?.Name.Contains("EnumFailedVersion", StringComparison.Ordinal) ?? false))
        {
            // The client changed a list while we read it (its own background work). Keep the last picture; next tick retries.
            return;
        }
        Detach();
        if (ex is ObjectDisposedException || ex.GetBaseException() is ObjectDisposedException)
        {
            // The client is unloading or reloading: its host is gone. Find the new one next time.
            Snapshot = ClientSnapshot.Empty(Kind, ClientLink.Starting, version);
            return;
        }
        var message = ex.GetBaseException().Message;
        if (message != lastLoggedError)
        {
            lastLoggedError = message;
            Plugin.Log.Error(ex, $"[UnitySync] Reading {Kind.DisplayName()} failed");
        }
        Snapshot = ClientSnapshot.Empty(Kind, ClientLink.Error, version, message);
    }

    /// <summary>Finds the client's instance and services. False while it's still starting.</summary>
    private bool Attach()
    {
        var current = LoadedPlugins.FindInstance(Kind.InternalName());
        if (current == null)
        {
            Detach();
            return false;
        }
        if (!ReferenceEquals(current, instance))
        {
            // New instance (first sight or a reload): nothing cached from the old one may be used.
            Detach();
            instance = current;
        }
        if (services != null && api != null && pairManager != null)
            return true;

        var host = GetHost(current);
        if (host == null || Reflect.Get(host, "Services") is not IServiceProvider provider)
            return false;
        services = provider;
        api = Resolve("ApiController");
        pairManager = Resolve("PairManager");
        if (api == null || pairManager == null)
        {
            services = null;
            return false;
        }
        return true;
    }

    private void Detach()
    {
        if (instance != null)
            Reflect.ForgetMembers(); // a client went away or reloaded: let its old types go
        instance = null;
        reading?.Dispose();
        reading = null;
        read = null;
        services = null;
        api = null;
        pairManager = null;
        perfService = null;
        types.Clear();
        ResetProbe();
    }

    /// <summary>A singleton of the client by type name (null while detached or when it has none).</summary>
    protected object? ResolveService(string typeName) => services != null ? Resolve(typeName) : null;

    private object? Resolve(string typeName) =>
        FindType(typeName) is { } type ? services!.GetService(type) : null;

    // ---------------------------------------------------------------- performance settings

    /// <summary>The client's PlayerPerformanceConfigService (a singleton in all of them) while attached.</summary>
    protected object? PerformanceService => perfService ??= services != null ? Resolve("PlayerPerformanceConfigService") : null;

    /// <summary>
    /// The client's current value for each shared setting it has (bool or int). Null while it can't be read.
    /// Works whenever the client is attached, connected or not: the settings are local.
    /// </summary>
    public Dictionary<PerfSetting, object>? ReadPerformance()
    {
        if (Snapshot.Link != ClientLink.Attached || Reflect.Get(PerformanceService, "Current") is not { } current)
            return null;
        var main = Reflect.Get(MainConfigService, "Current");
        var values = new Dictionary<PerfSetting, object>();
        foreach (var (setting, read) in PerformanceFields.For(Kind).Reads)
        {
            if (read(member => PerformanceFields.IsMain(member, out var name) ? Reflect.Get(main, name) : Reflect.Get(current, member)) is { } v)
                values[setting] = v;
        }
        return values;
    }

    /// <summary>The client's main settings service (MareConfigService / LightlessConfigService / SnowcloakConfigService).</summary>
    protected object? MainConfigService => ResolveService(PerformanceFields.MainService(Kind));

    /// <summary>
    /// Writes the shared values into the client's live settings and has the client save them. Only what differs is
    /// written. Returns the settings changed (empty when it already matched). Framework thread only.
    /// </summary>
    public List<PerfSetting> WritePerformance(SharedPerformance shared)
    {
        var changed = new List<PerfSetting>();
        var perfService = PerformanceService;
        if (Snapshot.Link != ClientLink.Attached || Reflect.Get(perfService, "Current") is not { } perf)
            return changed;
        var mainService = MainConfigService;
        var main = Reflect.Get(mainService, "Current");
        var perfWrites = new List<(string Member, object Value)>();
        var mainWrites = new List<(string Member, object Value)>();
        foreach (var write in PerformanceFields.For(Kind).Writes)
        {
            var isMain = PerformanceFields.IsMain(write.Member, out var member);
            var target = isMain ? main : perf;
            if (Reflect.MemberType(target, member) is not { } type)
                continue; // this version of the client doesn't have it
            if (PerformanceFields.ConvertTo(write.Want(shared), type) is not { } want || Equals(Reflect.Get(target, member), want))
                continue;
            (isMain ? mainWrites : perfWrites).Add((member, want));
            if (!changed.Contains(write.Setting))
                changed.Add(write.Setting);
        }
        Apply(perfService!, perfWrites);
        if (mainService != null)
            Apply(mainService, mainWrites);
        return changed;

        void Apply(object service, List<(string Member, object Value)> writes)
        {
            if (writes.Count == 0)
                return;
            SavePerformance(service, config =>
            {
                foreach (var (m, value) in writes)
                    Reflect.Set(config, m, value);
            });
        }
    }

    /// <summary>Runs <paramref name="apply"/> on the client's performance config and saves it the client's way.</summary>
    protected virtual void SavePerformance(object service, Action<object> apply)
    {
        apply(Reflect.Get(service, "Current")!);
        Reflect.Call(service, "Save");
    }

    /// <summary>
    /// The client itself paused (or blocked) this pair for being too heavy: its VRAM, triangle or height limits.
    /// <paramref name="wePaused"/> is the server pause state already read.
    /// </summary>
    protected virtual bool IsPerformancePaused(object pair, string uid, bool wePaused) => false;

    /// <summary>Called once before each read of the pairs (to fetch anything shared by all of them).</summary>
    protected virtual void BeginRead()
    {
    }

    /// <summary>A type by simple name from any assembly in the client's load context (its own, its API package...).</summary>
    protected Type? FindType(string name)
    {
        if (types.TryGetValue(name, out var cached))
            return cached;
        Type? found = null;
        if (instance != null)
        {
            var context = AssemblyLoadContext.GetLoadContext(instance.GetType().Assembly);
            var assemblies = context?.Assemblies ?? [instance.GetType().Assembly];
            foreach (var asm in assemblies)
            {
                found = SafeTypes(asm).FirstOrDefault(t => t.Name == name && !t.IsNested);
                if (found != null)
                    break;
            }
        }
        types[name] = found;
        return found;
    }

    protected Type RequireType(string name) =>
        FindType(name) ?? throw new TypeLoadException($"{Kind.DisplayName()} has no type named {name}.");

    private static IEnumerable<Type> SafeTypes(Assembly asm)
    {
        try
        {
            return asm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t != null)!;
        }
    }

    /// <summary>
    /// Reads everything, yielding every few pairs so <see cref="Refresh"/> can stop and go on next frame. The pair and
    /// syncshell objects are listed first (cheap) and read afterwards, so the client changing its lists meanwhile
    /// doesn't matter. Sets <see cref="read"/> at the end.
    /// </summary>
    private IEnumerable<bool> Read(Version? version)
    {
        const int PerStep = 16;
        var state = Reflect.Get(api, "ServerState")?.ToString() ?? "Unknown";
        var connected = Reflect.GetBool(api, "IsConnected");
        var uid = Reflect.GetString(api, "UID");
        var displayName = Reflect.GetString(api, "DisplayName");

        var groupObjects = EnumerateGroups(pairManager!).Select(g => (g.Group, Members: g.Members.ToList())).ToList();
        yield return true;
        var pairObjects = EnumeratePairs(pairManager!).ToList();
        yield return true;
        var step = 0;

        // Groups first: pairs list which syncshells they're in.
        var groups = new List<GroupView>();
        var gidsByUid = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (group, members) in groupObjects)
        {
            var gid = Gid(group)!;
            var memberUids = new List<string>();
            foreach (var member in members)
            {
                if (++step % PerStep == 0)
                    yield return true; // a big syncshell: hundreds of members
                if (Uid(member) is not { } muid)
                    continue;
                memberUids.Add(muid);
                if (!gidsByUid.TryGetValue(muid, out var list))
                    gidsByUid[muid] = list = [];
                list.Add(gid);
            }
            var groupData = Reflect.Get(group, "Group");
            groups.Add(new GroupView(
                Kind, gid,
                Reflect.GetString(groupData, "Alias"),
                Reflect.GetString(Reflect.Get(group, "Owner"), "AliasOrUID"),
                Reflect.HasFlag(Reflect.Get(group, "GroupUserPermissions"), "Paused"),
                memberUids));
            yield return true;
        }

        BeginRead();
        var pairs = new List<PairView>();
        foreach (var pair in pairObjects)
        {
            if (++step % PerStep == 0)
                yield return true;
            var userData = Reflect.Get(pair, "UserData");
            var uidValue = Reflect.GetString(userData, "UID");
            if (string.IsNullOrEmpty(uidValue))
                continue;
            var (we, they, sticky) = GetPauseState(pair);
            Reflect.TryCall(pair, "GetNote", out var note);
            pairs.Add(new PairView(
                Kind, uidValue,
                Reflect.GetString(userData, "Alias"),
                note as string is { Length: > 0 } n ? n : null,
                Reflect.GetString(pair, "PlayerName") is { Length: > 0 } name ? name : null,
                GetCharacterKey(pair) is { Length: > 0 } key ? key : null,
                GetAddress(pair),
                Reflect.GetBool(pair, "IsOnline"),
                Reflect.GetBool(pair, "IsVisible"),
                we, they, sticky,
                IsPerformancePaused(pair, uidValue, we),
                IsDirect(pair),
                gidsByUid.TryGetValue(uidValue, out var gids) ? gids : []));
        }

        Probe();
        read = new ClientSnapshot(Kind, ClientLink.Attached, version, null, state, connected, uid, displayName,
                                  pairs, groups, ReadHandled(), Reflect.Get(api, "OnlineUsers") is int online ? online : 0);
    }

    /// <summary>The characters the client is applying mods to right now (its public GetHandledAddresses IPC).</summary>
    private HashSet<nint> ReadHandled()
    {
        try
        {
            return handledIpc.InvokeFunc().Where(a => a != 0).ToHashSet();
        }
        catch
        {
            // Not registered yet (still starting) or the IPC went away: nothing handled.
            return [];
        }
    }

    private static string? Uid(object? pair) => Reflect.GetString(Reflect.Get(pair, "UserData"), "UID");

    private static string? Gid(object? group) =>
        Reflect.GetString(group, "GID") ?? Reflect.GetString(Reflect.Get(group, "Group"), "GID");

    // ---------------------------------------------------------------- actions

    /// <summary>Pauses or unpauses one pair (by UID) on this client's server. Framework thread only.</summary>
    public Task SetPairPaused(string uid, bool paused, bool sticky = false)
    {
        RequireConnected(ClientFeature.Pause);
        return SetPairPausedCore(api!, RequirePair(ClientFeature.Pause, uid), paused, sticky);
    }

    /// <summary>Pauses or unpauses a whole syncshell for us (the syncshell's own pause button). Framework thread only.</summary>
    public Task SetGroupPaused(string gid, bool paused)
    {
        RequireConnected(ClientFeature.SyncshellPause);
        var group = EnumerateGroups(pairManager!).Select(g => g.Group).FirstOrDefault(g => Gid(g) == gid)
                    ?? throw new InvalidOperationException($"{Kind.DisplayName()} has no syncshell {gid}.");
        var perms = Reflect.Get(group, "GroupUserPermissions") ?? throw new InvalidOperationException("The syncshell's permissions couldn't be read.");
        var self = Reflect.Create(RequireType("UserData"), Reflect.GetString(api, "UID"));
        var dto = Reflect.Create(RequireType("GroupPairUserPermissionDto"), Reflect.Get(group, "Group"), self,
                                 Reflect.WithFlags(perms, paused, "Paused"));
        return Reflect.CallAsync(api!, "GroupChangeIndividualPermissionState", dto);
    }

    /// <summary>Sends a pair request / adds a direct pair by UID or vanity alias (the client's own "add pair" box).</summary>
    public Task AddPair(string uidOrAlias)
    {
        RequireConnected(ClientFeature.AddRemove);
        var dto = Reflect.Create(RequireType("UserDto"), Reflect.Create(RequireType("UserData"), uidOrAlias));
        // PlayerSync's takes a second "pairing notice" flag.
        if (Reflect.FindMethod(api!.GetType(), "UserAddPair", dto, false) != null)
            return Reflect.CallAsync(api, "UserAddPair", dto, false);
        return Reflect.CallAsync(api, "UserAddPair", dto);
    }

    /// <summary>Removes the direct pair with this UID (syncshell membership stays).</summary>
    public Task RemovePair(string uid)
    {
        RequireConnected(ClientFeature.AddRemove);
        var pair = RequirePair(ClientFeature.AddRemove, uid);
        var dto = Reflect.Create(RequireType("UserDto"), Reflect.Get(pair, "UserData"));
        return Reflect.CallAsync(api!, "UserRemovePair", dto);
    }

    /// <summary>The pair with this UID: the client's own GetPairByUID where it has one, else a scan.</summary>
    protected object? FindPair(string uid) =>
        Reflect.TryCall(pairManager, "GetPairByUID", out var pair, uid) && pair != null
            ? pair
            : EnumeratePairs(pairManager!).FirstOrDefault(p => Uid(p) == uid);
}
