using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using UnitySync.Clients;

namespace UnitySync.Sync;

/// <summary>
/// Owns the clients, refreshes them on the framework thread, merges their pairs into people, runs the
/// <see cref="Autopilot"/>, and carries out the actions the UI asks for.
/// </summary>
internal sealed partial class SyncHub : IDisposable
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PendingTimeout = TimeSpan.FromSeconds(25);

    private readonly Configuration config;

    /// <summary>Actions sent but not yet visible in the client: (client, uid or "group:gid") → (expiry, wanted paused state).</summary>
    private readonly Dictionary<(SyncClientKind Kind, string Id), (DateTime Expires, bool Paused)> pending = new();

    /// <summary>Content id → character key, for everyone the object table has shown us (SHA256 isn't free every second).</summary>

    private DateTime nextRefresh = DateTime.MinValue;
    private DateTime nextSave = DateTime.MinValue;
    private bool configDirty;

    public SyncHub(Configuration config)
    {
        this.config = config;
        Clients = [new PlayerSyncClient(), new LightlessClient(), new SnowcloakClient(), new SpheneClient()];
        Autopilot = new Autopilot(this, config, Activity);
        Performance = new PerformanceSync(this, config, Activity);
        Mute = new Audio.SoundMute(config, this);
        Sounds = new Audio.SoundWatch(config, this);
        Plugin.Framework.Update += OnUpdate;
    }

    /// <summary>Indexed by <see cref="SyncClientKind"/>.</summary>
    public IReadOnlyList<SyncClient> Clients { get; }

    public ActivityLog Activity { get; } = new();

    public Autopilot Autopilot { get; }

    /// <summary>The shared performance limits.</summary>
    public PerformanceSync Performance { get; }

    /// <summary>The clients' cache folder checks.</summary>
    public Health.CacheHealth Cache { get; } = new();

    /// <summary>Finding and linking files stored by more than one client.</summary>
    public Health.CacheDedupe Dedupe { get; } = new();

    /// <summary>Compressing your own character's uncompressed textures (with backups).</summary>
    public Textures.TextureCompressor Textures { get; } = new();

    /// <summary>Who plays custom sounds near you.</summary>
    public Audio.SoundWatch Sounds { get; }

    /// <summary>Whose long sounds are muted.</summary>
    public Audio.SoundMute Mute { get; }

    /// <summary>Everyone, merged across clients. Replaced as a whole on each refresh.</summary>
    public IReadOnlyList<Person> People { get; private set; } = [];

    /// <summary>Totals over <see cref="People"/>, counted once per refresh.</summary>
    public PeopleCounts Counts { get; private set; } = new(0, 0, 0);

    /// <summary>The person with this key, if they're in the list.</summary>
    public Person? Find(string? key) => key == null ? null : People.FirstOrDefault(p => p.Key == key);

    /// <summary>Bumped on every refresh, so the UI can rebuild filtered lists only when something may have changed.</summary>
    public int Version { get; private set; }

    /// <summary>The last action that failed, for a banner (cleared by the UI).</summary>
    public string? LastError { get; set; }

    public SyncClient Get(SyncClientKind kind) => Clients[(int)kind];

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        Dedupe.Dispose();
        Sounds.Dispose();
        Mute.Dispose();
        Textures.Dispose();
        if (configDirty)
            Plugin.SaveConfig();
    }

    /// <summary>Refresh on the next frame instead of waiting (after an action).</summary>
    public void RefreshSoon() => nextRefresh = DateTime.MinValue;

    /// <summary>Save soon (batched).</summary>
    public void MarkDirty() => configDirty = true;

    /// <summary>The longest a refresh may take in one frame (it goes on next frame), well under one frame's time.</summary>
    private const double FrameBudgetMs = 1.5;

    /// <summary>Which part of the refresh is next: a client's index, then <see cref="FinishStep"/>; -1 when idle.</summary>
    private int step = -1;
    private int FinishStep => Clients.Count;
    private RefreshTiming? timing;

    /// <summary>
    /// Once a second: read the clients, merge them, act. Spread over as many frames as it needs (each client reads a
    /// part per frame, the merge and the rest get a frame of their own), so no frame spends more than about
    /// <see cref="FrameBudgetMs"/> here.
    /// </summary>
    private void OnUpdate(IFramework framework)
    {
        var now = DateTime.UtcNow;
        if (step < 0)
        {
            if (now < nextRefresh)
                return;
            nextRefresh = now + RefreshEvery;
            step = 0;
            timing = new RefreshTiming();
        }

        var frame = System.Diagnostics.Stopwatch.StartNew();
        timing!.NewFrame();
        while (step < FinishStep)
        {
            var client = Clients[step];
            var done = client.Refresh(frame, FrameBudgetMs);
            timing.Mark(client.Kind.DisplayName(), frame);
            if (!done)
                return;
            step++;
            if (frame.Elapsed.TotalMilliseconds >= FrameBudgetMs)
                return;
        }

        step = -1;
        ExpirePending(now);
        People = Merge(Interop.CharacterKeys.Nearby());
        Counts = PeopleCounts.Of(People);
        timing.Mark("merge", frame);
        NoticePerformancePauses();
        Autopilot.Tick(People, now);
        timing.Mark("autopilot", frame);
        Cache.Tick(now);
        timing.Mark("cache", frame);
        Performance.Tick(now);
        timing.Mark("performance", frame);
        Maintain(now);
        timing.Mark("maintain", frame);
        Version++;

        if (configDirty && now >= nextSave && !saving)
        {
            configDirty = false;
            nextSave = now + SaveEvery;
            SaveInBackground();
            timing.Mark("save config", frame);
        }
        timing.Report();
        timing = null;
    }

    private volatile bool saving;

    /// <summary>
    /// Saves the config off the game thread: writing it (and flushing it to disk) can take tens of milliseconds, a
    /// visible hitch. If the config changes while it's being written (the list being saved changes under it), it's
    /// simply saved again on the next tick.
    /// </summary>
    private void SaveInBackground()
    {
        saving = true;
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                Plugin.SaveConfig();
            }
            catch (Exception ex)
            {
                Plugin.Log.Debug(ex, "[UnitySync] Config save retried next time");
                configDirty = true;
            }
            finally
            {
                saving = false;
            }
        });
    }

    /// <summary>
    /// How long a refresh took: the longest single frame (what stutters) and the steps in it. A refresh with a frame
    /// over <see cref="SlowMs"/> is logged, at most every 30 seconds.
    /// </summary>
    private sealed class RefreshTiming
    {
        private const double SlowMs = 16; // a frame at 60 fps: longer and the game visibly stutters
        private static DateTime nextLog;
        private readonly List<string> steps = [];
        private List<string> current = [];
        private double last, worst;
        private int frames;

        public void NewFrame()
        {
            frames++;
            current = [];
            last = 0;
        }

        public void Mark(string step, System.Diagnostics.Stopwatch frame)
        {
            var at = frame.Elapsed.TotalMilliseconds;
            current.Add($"{step} {at - last:0.0}");
            last = at;
            if (at > worst)
            {
                worst = at;
                steps.Clear();
                steps.AddRange(current);
            }
        }

        public void Report()
        {
            if (worst < SlowMs || DateTime.UtcNow < nextLog)
                return;
            nextLog = DateTime.UtcNow.AddSeconds(30);
            Plugin.Log.Warning($"[UnitySync] Slow refresh: {worst:0.0} ms in one frame, over {frames} frames ({string.Join(", ", steps)} ms).");
        }
    }

    // ---------------------------------------------------------------- merging

    private List<Person> Merge(HashSet<string> nearby)
    {
        var people = new Dictionary<string, Person>(StringComparer.Ordinal);
        foreach (var kind in config.Priority)
        {
            var snapshot = Get(kind).Snapshot;
            foreach (var pair in snapshot.Pairs)
            {
                var key = KeyFor(pair);
                if (!people.TryGetValue(key, out var person))
                    people[key] = person = new Person(key);
                if (!person.Entries.TryAdd(kind, pair))
                {
                    // Two UIDs on one client for the same character (an alt account): keep both, unmerged.
                    var own = Configuration.PairKey(kind, pair.Uid);
                    if (!people.TryGetValue(own, out var alt))
                        people[own] = alt = new Person(own);
                    alt.Entries[kind] = pair;
                }
            }
        }

        foreach (var person in people.Values)
        {
            person.InRange = person.KeyKnown && nearby.Contains(person.Key);
            person.Manual = config.Unmanaged.Contains(person.Key);
            Describe(person);
        }
        return people.Values.OrderByDescending(p => p.Visible || p.InRange)
                     .ThenByDescending(p => p.Online)
                     .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                     .ToList();
    }

    /// <summary>
    /// The person key for a pair: the character key if the client knows it (and remembered for next time, since
    /// clients forget it when the pair goes offline), else a remembered one, else the client's own UID.
    /// </summary>
    private string KeyFor(PairView pair)
    {
        var link = Configuration.PairKey(pair.Client, pair.Uid);
        if (pair.CharacterKey != null)
        {
            if (!config.CharacterLinks.TryGetValue(link, out var known) || known != pair.CharacterKey)
            {
                config.CharacterLinks[link] = pair.CharacterKey;
                configDirty = true;
            }
            return pair.CharacterKey;
        }
        return config.CharacterLinks.TryGetValue(link, out var remembered) ? remembered : link;
    }

    private void Describe(Person person)
    {
        PairView? first = null;
        string? name = null, note = null;
        var addresses = new HashSet<nint>();
        foreach (var kind in config.Priority)
        {
            if (!person.Entries.TryGetValue(kind, out var e))
                continue;
            first ??= e;
            name ??= e.PlayerName;
            note ??= string.IsNullOrWhiteSpace(e.Note) ? null : e.Note;
            RememberName(kind, e);
            person.Online |= e.Online;
            person.Visible |= e.Visible;
            if (e.Address != 0)
                addresses.Add(e.Address);
        }
        // Offline, the clients forget the character's name: use the one UnitySync saw last.
        name ??= RememberedName(person);
        // Your nickname (a note) first, then their character name, then their alias or UID.
        person.DisplayName = note ?? name ?? first!.AliasOrUid;
        person.Subtitle = string.Join("  ·  ", config.Priority.Where(person.Entries.ContainsKey)
                                                     .Select(k => $"{k.Letter()} {person.Entries[k].AliasOrUid}"));
        if (name != null && note != null && note != name)
            person.Subtitle = $"{name}  ·  {person.Subtitle}";
        person.CharacterName = name;

        foreach (var kind in config.Priority)
        {
            if (Get(kind).Snapshot.Handled.Overlaps(addresses))
                person.LoadedBy.Add(kind);
        }
        person.SearchText = $"{person.DisplayName} {name} {person.Subtitle}".ToLowerInvariant();
    }

    /// <summary>Saves the character name a client shows for a pair, so it's still known once they go offline.</summary>
    private void RememberName(SyncClientKind kind, PairView e)
    {
        if (string.IsNullOrWhiteSpace(e.PlayerName))
            return;
        var key = Configuration.PairKey(kind, e.Uid);
        if (config.KnownNames.TryGetValue(key, out var known) && known == e.PlayerName)
            return;
        config.KnownNames[key] = e.PlayerName;
        configDirty = true;
    }

    private string? RememberedName(Person person)
    {
        foreach (var kind in config.Priority)
        {
            if (person.Entries.TryGetValue(kind, out var e) &&
                config.KnownNames.TryGetValue(Configuration.PairKey(kind, e.Uid), out var known))
                return known;
        }
        return null;
    }

    // ---------------------------------------------------------------- pausing

    /// <summary>True while a pause/unpause we sent for this pair hasn't shown up in the client yet.</summary>
    public bool IsPending(SyncClientKind kind, string uid) => pending.ContainsKey((kind, uid));

    public bool IsGroupPending(SyncClientKind kind, string gid) => pending.ContainsKey((kind, "group:" + gid));

    /// <summary>
    /// A pause or unpause you asked for. For someone on several clients this takes them over by hand: UnitySync won't
    /// undo it (until you hand them back with <see cref="SetManaged"/>).
    /// </summary>
    public void SetPausedByHand(Person person, SyncClientKind kind, bool paused)
    {
        if (!person.Entries.TryGetValue(kind, out var entry))
            return;
        if (person.Entries.Count > 1 && person.KeyKnown && config.Unmanaged.Add(person.Key))
            Activity.Add(ActivityKind.Manual, person.DisplayName,
                         "You changed their pauses by hand, so UnitySync will leave them as you set them.");
        config.ManagedPauses.Remove(Configuration.PairKey(kind, entry.Uid));
        configDirty = true;
        SendPause(kind, entry, paused, ActivityKind.Manual, person.DisplayName);
    }

    /// <summary>A pause or unpause the <see cref="Autopilot"/> decided on. Remembered, so only these get undone automatically.</summary>
    public void SetPausedAuto(SyncClientKind kind, PairView entry, bool paused)
    {
        var key = Configuration.PairKey(kind, entry.Uid);
        if (paused)
            config.ManagedPauses.Add(key);
        else
            config.ManagedPauses.Remove(key);
        configDirty = true;
        SendPause(kind, entry, paused, null, null);
    }

    /// <summary>Hands someone back to UnitySync (true) or takes them over by hand (false).</summary>
    public void SetManaged(Person person, bool managed)
    {
        if (!person.KeyKnown)
            return;
        var changed = managed ? config.Unmanaged.Remove(person.Key) : config.Unmanaged.Add(person.Key);
        if (!changed)
            return;
        if (managed)
            Autopilot.Unfreeze(person.Key);
        configDirty = true;
        Activity.Add(ActivityKind.Manual, person.DisplayName,
                     managed ? "Handed back to UnitySync." : "Taken over by hand: UnitySync will leave their pauses alone.");
        RefreshSoon();
    }

    /// <summary>
    /// Pauses someone on every client that's loading them or could (by hand: UnitySync won't undo it). For the Sounds page:
    /// stops whatever they're playing. Returns the clients paused on.
    /// </summary>
    public List<SyncClientKind> PauseEverywhere(Person person)
    {
        var paused = new List<SyncClientKind>();
        foreach (var (kind, e) in person.Entries)
        {
            if (e.WePaused || IsPending(kind, e.Uid) || !Get(kind).CanDo(ClientFeature.Pause))
                continue;
            SetPausedByHand(person, kind, true);
            paused.Add(kind);
        }
        return paused;
    }

    /// <summary>
    /// The client <see cref="Unpause"/> would use for someone paused everywhere: the first in order that's connected,
    /// where they haven't paused us and there's a pause on our side to lift. Null when there's none.
    /// </summary>
    public SyncClientKind? UnpauseTarget(Person person)
    {
        foreach (var kind in OrderFor(person))
        {
            if (person.Entries.TryGetValue(kind, out var e) && Get(kind).CanDo(ClientFeature.Pause) &&
                !e.TheyPaused && e.WePaused && !IsPending(kind, e.Uid))
                return kind;
        }
        return null;
    }

    /// <summary>
    /// Gets a stuck person syncing again on the best client they can be. Unlike a badge click this keeps UnitySync
    /// managing them: it's a fix, not a choice of client.
    /// </summary>
    public void Unpause(Person person)
    {
        if (UnpauseTarget(person) is not { } kind)
            return;
        var entry = person.Entries[kind];
        config.ManagedPauses.Remove(Configuration.PairKey(kind, entry.Uid));
        configDirty = true;
        SendPause(kind, entry, false, ActivityKind.Manual, person.DisplayName);
    }

    // Who each client had auto-paused for performance at the last refresh (null entry = not read yet).
    private readonly Dictionary<SyncClientKind, HashSet<string>> perfPausedSeen = new();

    /// <summary>Notes in Activity when a client auto-pauses someone, which is easy to miss in the client's own toast.</summary>
    private void NoticePerformancePauses()
    {
        foreach (var client in Clients)
        {
            if (client.Snapshot.Link != ClientLink.Attached)
            {
                perfPausedSeen.Remove(client.Kind);
                continue;
            }
            var now = client.Snapshot.Pairs.Where(p => p.PerfPaused).Select(p => p.Uid).ToHashSet(StringComparer.Ordinal);
            if (perfPausedSeen.TryGetValue(client.Kind, out var before))
            {
                foreach (var uid in now)
                {
                    if (before.Contains(uid))
                        continue;
                    var person = People.FirstOrDefault(p => p.Entries.TryGetValue(client.Kind, out var e) && e.Uid == uid);
                    var stuck = person?.Stuck == true ? " They're now paused on every client: see the Paused filter." : string.Empty;
                    Activity.Add(ActivityKind.Problem, person?.DisplayName ?? uid,
                                 $"{client.Kind.DisplayName()} auto-paused them for going over its performance limits.{stuck}", client.Kind);
                }
            }
            perfPausedSeen[client.Kind] = now;
        }
    }

    private void SendPause(SyncClientKind kind, PairView entry, bool paused, ActivityKind? logKind, string? person)
    {
        var key = (kind, entry.Uid);
        if (pending.ContainsKey(key))
            return;
        pending[key] = (DateTime.UtcNow + PendingTimeout, paused);
        var what = $"{(paused ? "Pausing" : "Unpausing")} {person ?? entry.AliasOrUid} on {kind.DisplayName()}";
        if (logKind is { } k)
            Activity.Add(k, person ?? entry.AliasOrUid, $"{(paused ? "Paused" : "Unpaused")} on {kind.DisplayName()}.", kind);
        Run(what, () => Get(kind).SetPairPaused(entry.Uid, paused), () => pending.Remove(key));
    }

    /// <summary>Pauses or unpauses a whole syncshell on one client.</summary>
    public void SetGroupPaused(SyncClientKind kind, GroupView group, bool paused)
    {
        var key = (kind, "group:" + group.Gid);
        if (pending.ContainsKey(key))
            return;
        pending[key] = (DateTime.UtcNow + PendingTimeout, paused);
        Activity.Add(ActivityKind.Manual, group.AliasOrGid, $"Syncshell {(paused ? "paused" : "unpaused")} on {kind.DisplayName()}.", kind);
        Run($"{(paused ? "Pausing" : "Unpausing")} syncshell {group.AliasOrGid} on {kind.DisplayName()}",
            () => Get(kind).SetGroupPaused(group.Gid, paused), () => pending.Remove(key));
    }

    // ---------------------------------------------------------------- adding and removing

    /// <summary>Adds a pair by UID or vanity alias on each of these clients (a UID only exists on its own service).</summary>
    public void AddPair(string uidOrAlias, IEnumerable<SyncClientKind> kinds)
    {
        uidOrAlias = uidOrAlias.Trim();
        foreach (var kind in kinds)
        {
            Activity.Add(ActivityKind.Manual, uidOrAlias, $"Pair request sent on {kind.DisplayName()}.", kind);
            Run($"Adding {uidOrAlias} on {kind.DisplayName()}", () => Get(kind).AddPair(uidOrAlias), () => { });
        }
    }

    /// <summary>The clients where this person is only in a syncshell with you, so a direct pair can be added by their UID.</summary>
    public List<SyncClientKind> CanPairDirectly(Person person) =>
        config.Priority.Where(k => person.Entries.TryGetValue(k, out var e) && !e.Direct && Get(k).CanDo(ClientFeature.AddRemove)).ToList();

    /// <summary>Adds the direct pair on every client where they're only in a syncshell with you.</summary>
    public void PairEverywhere(Person person)
    {
        foreach (var kind in CanPairDirectly(person))
        {
            var uid = person.Entries[kind].Uid;
            Activity.Add(ActivityKind.Manual, person.DisplayName, $"Pair request sent on {kind.DisplayName()}.", kind);
            Run($"Adding {person.DisplayName} on {kind.DisplayName()}", () => Get(kind).AddPair(uid), () => { });
        }
    }

    /// <summary>The clients with a direct pair to remove.</summary>
    public List<SyncClientKind> DirectOn(Person person) =>
        config.Priority.Where(k => person.Entries.TryGetValue(k, out var e) && e.Direct && Get(k).CanDo(ClientFeature.AddRemove)).ToList();

    /// <summary>Removes the direct pair on every client that has one (syncshell memberships stay).</summary>
    public void RemoveEverywhere(Person person)
    {
        foreach (var kind in DirectOn(person))
        {
            var uid = person.Entries[kind].Uid;
            config.ManagedPauses.Remove(Configuration.PairKey(kind, uid));
            configDirty = true;
            Activity.Add(ActivityKind.Manual, person.DisplayName, $"Removed on {kind.DisplayName()}.", kind);
            Run($"Removing {person.DisplayName} on {kind.DisplayName()}", () => Get(kind).RemovePair(uid), () => { });
        }
    }

    // ---------------------------------------------------------------- running

    /// <summary><see cref="Run"/> for a synchronous client call (notes, reload, allow lists): logged if it throws.</summary>
    private void RunAction(string what, Action action) => Run(what, () =>
    {
        action();
        return Task.CompletedTask;
    }, () => { });

    private void Run(string what, Func<Task> action, Action onFailure)
    {
        Task task;
        try
        {
            task = action();
        }
        catch (Exception ex)
        {
            Fail(what, ex);
            onFailure();
            return;
        }
        task.ContinueWith(t =>
        {
            if (t.IsFaulted)
                Plugin.Framework.RunOnFrameworkThread(() =>
                {
                    Fail(what, t.Exception!);
                    onFailure();
                });
            else
                Plugin.Framework.RunOnFrameworkThread(RefreshSoon);
        }, TaskScheduler.Default);
    }

    private void Fail(string what, Exception ex)
    {
        var inner = Interop.Errors.Unwrap(ex);
        Plugin.Log.Error(inner, $"[UnitySync] {what} failed");
        LastError = $"{what} failed: {inner.Message}";
        Activity.Add(ActivityKind.Problem, what, inner.Message);
    }

    /// <summary>
    /// A pending action is done once the client shows the new state; it also expires (Lightless reverts a pause its
    /// server never confirmed after about 20 seconds).
    /// </summary>
    private void ExpirePending(DateTime now)
    {
        if (pending.Count == 0)
            return;
        foreach (var (key, (expires, paused)) in pending.ToList())
        {
            var snapshot = Get(key.Kind).Snapshot;
            bool? state = key.Id.StartsWith("group:", StringComparison.Ordinal)
                ? snapshot.Groups.FirstOrDefault(g => g.Gid == key.Id[6..])?.WePaused
                : snapshot.Pairs.FirstOrDefault(p => p.Uid == key.Id)?.WePaused;
            // Done when it reached the wanted state, the pair/syncshell is gone, or we gave up waiting.
            if (state == paused || state == null || now >= expires)
                pending.Remove(key);
        }
    }
}
