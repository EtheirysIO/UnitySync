using System;
using System.Collections.Generic;
using System.Linq;
using UnitySync.Clients;

namespace UnitySync.Sync;

/// <summary>What the first check after loading found and did.</summary>
internal sealed class StartupReport
{
    public DateTime Time { get; } = DateTime.Now;

    /// <summary>People seen on two or more clients (the ones UnitySync looks after).</summary>
    public int MultiClient { get; set; }

    /// <summary>People that were syncing on more than one client at once, and what was done.</summary>
    public List<(string Person, SyncClientKind Kept, List<SyncClientKind> Paused)> Deduped { get; } = [];

    /// <summary>People nearby with nothing syncing, handed to another client.</summary>
    public List<(string Person, SyncClientKind To)> FailedOver { get; } = [];

    /// <summary>Clients that weren't connected when the check ran.</summary>
    public List<SyncClientKind> Missing { get; } = [];

    public bool AutoManageOff { get; set; }

    public int PausedCount => Deduped.Sum(d => d.Paused.Count);
}

/// <summary>
/// Keeps every person on exactly one client, by priority (their preferred client first, when set), and treats the others as failovers:
/// <list type="number">
/// <item>Syncing on two or more clients (online, not paused by either side): pause all but the first by priority.</item>
/// <item>Nearby, but syncing on none for a little while: unpause the next client UnitySync paused for them (failover).</item>
/// <item>UnitySync-paused on a client above the one in use: unpause it, so the preferred client comes back once it can
/// (then rule 1 pauses the lower one again).</item>
/// <item>Nearby and "syncing" on a client that hasn't loaded them for 90 s: hand them to the next client; the stuck one
/// gets them back after 30 minutes.</item>
/// </list>
/// Only pauses UnitySync made itself are ever undone. A client where they paused us doesn't count for them, which shifts
/// the order per person to wherever they accept us. Each person settles between actions, and someone who keeps flipping
/// (another UnitySync user on a different order, a flaky client) is frozen and flagged.
/// </summary>
internal sealed class Autopilot(SyncHub hub, Configuration config, ActivityLog log)
{
    /// <summary>After acting on a person, wait this long before acting on them again (Lightless confirms pauses slowly).</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(20);

    /// <summary>A nearby person with nothing syncing waits this long (plus jitter) before failing over.</summary>
    private static readonly TimeSpan FailoverGrace = TimeSpan.FromSeconds(12);

    /// <summary>Once every loaded client is connected, give their pair lists this long to fill before the first check.</summary>
    private static readonly TimeSpan StartupQuiet = TimeSpan.FromSeconds(10);

    /// <summary>Run the first check anyway after this long, with whatever is connected.</summary>
    private static readonly TimeSpan StartupMax = TimeSpan.FromSeconds(90);

    /// <summary>A nearby person "syncing" on a client that hasn't loaded them for this long is handed to the next client.</summary>
    private static readonly TimeSpan NotLoadingGrace = TimeSpan.FromSeconds(90);

    /// <summary>After that, the stuck client isn't given them back (rule 3) for this long.</summary>
    private static readonly TimeSpan StuckRetryAfter = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan FlipWindow = TimeSpan.FromHours(1);
    private const int FlipCap = 8;

    private readonly DateTime started = DateTime.UtcNow;
    private readonly Dictionary<string, DateTime> lastAction = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DateTime>> history = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> idleSince = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan> jitter = new(StringComparer.Ordinal);
    private readonly HashSet<string> frozen = new(StringComparer.Ordinal);
    private readonly HashSet<string> heldForPerformance = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> notLoadingSince = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Person, SyncClientKind Client), DateTime> suppressed = new();
    private readonly Random random = new();
    private DateTime? allConnectedAt;

    /// <summary>The first check has run.</summary>
    public bool Ready { get; private set; }

    /// <summary>Set once, by the first check.</summary>
    public StartupReport? Report { get; private set; }

    /// <summary>Raised (framework thread) when <see cref="Report"/> is set.</summary>
    public event Action<StartupReport>? ReportReady;

    /// <summary>People UnitySync stopped looking after this session because they kept switching.</summary>
    public bool IsFrozen(string personKey) => frozen.Contains(personKey);

    public void Unfreeze(string personKey)
    {
        frozen.Remove(personKey);
        history.Remove(personKey);
    }

    /// <summary>Runs after every refresh (framework thread).</summary>
    public void Tick(IReadOnlyList<Person> people, DateTime now)
    {
        StartupReport? report = null;
        if (!Ready)
        {
            if (!StartupDone(now))
                return;
            Ready = true;
            report = new StartupReport();
            foreach (var client in hub.Clients)
            {
                if (client.Snapshot.Link != ClientLink.NotInstalled && !client.CanAct)
                    report.Missing.Add(client.Kind);
            }
        }

        if (!config.AutoManage)
        {
            if (report != null)
                Publish(report, people, autoOff: true);
            return;
        }

        foreach (var person in people)
        {
            if (person.Entries.Count < 2 || !person.KeyKnown || config.Unmanaged.Contains(person.Key) || frozen.Contains(person.Key))
                continue;
            Manage(person, now, report);
        }

        if (report != null)
            Publish(report, people, autoOff: false);
    }

    private void Publish(StartupReport report, IReadOnlyList<Person> people, bool autoOff)
    {
        report.AutoManageOff = autoOff;
        report.MultiClient = people.Count(p => p.Entries.Count > 1 && p.KeyKnown);
        Report = report;
        ReportReady?.Invoke(report);
    }

    /// <summary>Waits for every loaded client to connect (or gives up waiting), then a quiet moment for the pair lists.</summary>
    private bool StartupDone(DateTime now)
    {
        if (now - started >= StartupMax)
            return true;
        var anyLoaded = false;
        foreach (var client in hub.Clients)
        {
            var link = client.Snapshot.Link;
            if (link is ClientLink.NotInstalled or ClientLink.NotLoaded)
                continue;
            anyLoaded = true;
            if (!client.CanAct)
            {
                allConnectedAt = null;
                return false;
            }
        }
        if (!anyLoaded)
            return false;
        allConnectedAt ??= now;
        return now - allConnectedAt >= StartupQuiet;
    }

    private void Manage(Person person, DateTime now, StartupReport? report)
    {
        if (lastAction.TryGetValue(person.Key, out var last) && now - last < Settle)
            return;

        // The clients that can sync this person, best first (their preferred client, then the usual order):
        // connected, and they haven't paused us there.
        var usable = new List<(SyncClientKind Kind, PairView Entry)>(3);
        foreach (var kind in hub.OrderFor(person))
        {
            if (!person.Entries.TryGetValue(kind, out var e))
                continue;
            if (hub.IsPending(kind, e.Uid))
                return; // something we sent hasn't landed yet: look again later
            var client = hub.Get(kind);
            if (!client.CanAct)
                continue;
            if (!client.Can(ClientFeature.Pause))
                return; // a client UnitySync can't steer (an update changed it): leave the person as they are
            if (!e.TheyPaused)
                usable.Add((kind, e));
        }
        if (usable.Count == 0)
            return;

        var syncing = usable.Where(u => u.Entry.Online && !u.Entry.WePaused).ToList();

        // 1. On two or more at once: keep the first, pause the rest.
        if (syncing.Count >= 2)
        {
            idleSince.Remove(person.Key);
            notLoadingSince.Remove(person.Key);
            var keep = syncing[0];
            var paused = new List<SyncClientKind>();
            foreach (var (kind, entry) in syncing.Skip(1))
            {
                hub.SetPausedAuto(kind, entry, true);
                paused.Add(kind);
            }
            log.Add(ActivityKind.Deduped, person.DisplayName,
                    $"Was syncing on {Names(syncing.Select(s => s.Kind))}. Kept {keep.Kind.DisplayName()}, paused {Names(paused)}.",
                    keep.Kind);
            report?.Deduped.Add((person.DisplayName, keep.Kind, paused));
            Acted(person, now);
            return;
        }

        if (syncing.Count == 1)
        {
            idleSince.Remove(person.Key);
            var active = syncing[0];

            // 3. A UnitySync pause above the client in use: give the preferred client its turn back.
            var activeIndex = usable.IndexOf(active);
            for (var i = 0; i < activeIndex; i++)
            {
                var (kind, entry) = usable[i];
                if (!IsManaged(kind, entry) || Suppressed(person, kind, now))
                    continue;
                hub.SetPausedAuto(kind, entry, false);
                notLoadingSince.Remove(person.Key);
                log.Add(ActivityKind.FailedOver, person.DisplayName,
                        $"Trying {kind.DisplayName()} again (preferred over {active.Kind.DisplayName()}).", kind);
                Acted(person, now);
                return;
            }

            // 4. Nearby, "syncing" on a client that still hasn't loaded them: a stuck or failing download. Hand them to the
            // next client, and leave the stuck one alone for a while.
            NotLoading(person, usable, active, now, report);
            return;
        }

        notLoadingSince.Remove(person.Key);

        // 2. Nothing syncing. A client that paused them for being too heavy means "don't load this one": switching to a
        // client with looser limits would undo that, so leave them alone.
        if (usable.FirstOrDefault(u => u.Entry.PerfPaused) is { Entry: not null } heavy)
        {
            idleSince.Remove(person.Key);
            if (heldForPerformance.Add(person.Key))
                log.Add(ActivityKind.Info, person.DisplayName,
                        $"{heavy.Kind.DisplayName()} paused them for going over its performance limits, so UnitySync won't switch them to another client.",
                        heavy.Kind);
            return;
        }
        heldForPerformance.Remove(person.Key);

        // Only matters while they're nearby (no mods to show otherwise), and give a dropped client a moment to come back
        // before switching (a reconnect shouldn't bounce everyone).
        if (!person.InRange)
        {
            idleSince.Remove(person.Key);
            return;
        }
        if (!idleSince.TryGetValue(person.Key, out var since))
        {
            idleSince[person.Key] = now;
            return;
        }
        if (now - since < FailoverGrace + Jitter(person.Key))
            return;

        foreach (var (kind, entry) in usable)
        {
            if (!IsManaged(kind, entry) || Suppressed(person, kind, now))
                continue;
            hub.SetPausedAuto(kind, entry, false);
            log.Add(ActivityKind.FailedOver, person.DisplayName,
                    $"Nothing was syncing them; switched to {kind.DisplayName()}.", kind);
            report?.FailedOver.Add((person.DisplayName, kind));
            idleSince.Remove(person.Key);
            Acted(person, now);
            return;
        }
    }

    private bool IsManaged(SyncClientKind kind, PairView entry) =>
        entry.WePaused && config.ManagedPauses.Contains(Configuration.PairKey(kind, entry.Uid));

    private bool Suppressed(Person person, SyncClientKind kind, DateTime now) =>
        suppressed.TryGetValue((person.Key, kind), out var until) && now < until;

    /// <summary>Rule 4: the active client has had them nearby for a while without loading them.</summary>
    private void NotLoading(Person person, List<(SyncClientKind Kind, PairView Entry)> usable, (SyncClientKind Kind, PairView Entry) active,
                            DateTime now, StartupReport? report)
    {
        if (!person.InRange || person.LoadedBy.Contains(active.Kind) || active.Entry.PerfPaused)
        {
            notLoadingSince.Remove(person.Key);
            return;
        }
        if (!notLoadingSince.TryGetValue(person.Key, out var since))
        {
            notLoadingSince[person.Key] = now;
            return;
        }
        if (now - since < NotLoadingGrace)
            return;

        var next = usable.FirstOrDefault(u => u.Kind != active.Kind && IsManaged(u.Kind, u.Entry) && !u.Entry.PerfPaused &&
                                              !Suppressed(person, u.Kind, now));
        if (next.Entry == null)
            return; // nobody to hand them to: keep waiting on this one

        hub.SetPausedAuto(active.Kind, active.Entry, true);
        hub.SetPausedAuto(next.Kind, next.Entry, false);
        suppressed[(person.Key, active.Kind)] = now + StuckRetryAfter;
        notLoadingSince.Remove(person.Key);
        log.Add(ActivityKind.FailedOver, person.DisplayName,
                $"{active.Kind.DisplayName()} had them nearby for {NotLoadingGrace.TotalSeconds:0} s without loading them; switched to " +
                $"{next.Kind.DisplayName()}. {active.Kind.DisplayName()} gets another try in {StuckRetryAfter.TotalMinutes:0} minutes.",
                next.Kind);
        report?.FailedOver.Add((person.DisplayName, next.Kind));
        Acted(person, now);
    }

    /// <summary>
    /// A per-person random 0-20 s on top of the failover grace. Two UnitySync users on different orders would otherwise
    /// react to each other on the same beat forever; the jitter lets one of them settle first.
    /// </summary>
    private TimeSpan Jitter(string key)
    {
        if (!jitter.TryGetValue(key, out var j))
            jitter[key] = j = TimeSpan.FromSeconds(random.NextDouble() * 20);
        return j;
    }

    private void Acted(Person person, DateTime now)
    {
        lastAction[person.Key] = now;
        if (!history.TryGetValue(person.Key, out var times))
            history[person.Key] = times = [];
        times.Add(now);
        times.RemoveAll(t => now - t > FlipWindow);
        if (times.Count <= FlipCap)
            return;
        frozen.Add(person.Key);
        log.Add(ActivityKind.Problem, person.DisplayName,
                $"Switched clients {times.Count} times in the last hour, so UnitySync stopped managing them for now. " +
                "This usually means they also run UnitySync with a different client order, or one of their clients keeps dropping.");
    }

    private static string Names(IEnumerable<SyncClientKind> kinds) =>
        string.Join(" and ", kinds.Select(k => k.DisplayName()));
}
