using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using UnitySync.Sync;

namespace UnitySync.Audio;

/// <summary>One long custom sound someone near you played: who, which file, how long it is, when and how often.</summary>
internal sealed class HeardSound(string who, string? personKey, bool self, string gamePath, string file, SoundInfo info, DateTime at)
{
    public string Who { get; set; } = who;

    /// <summary>The person (character key) when it's someone you're paired with; null otherwise.</summary>
    public string? PersonKey { get; } = personKey;

    public bool Self { get; } = self;

    /// <summary>The sound the game asked for (what it replaces), and the file on disk it got instead.</summary>
    public string GamePath { get; } = gamePath;

    public string File { get; } = file;

    public SoundInfo Info { get; } = info;

    public DateTime Last { get; set; } = at;
    public int Count { get; set; } = 1;

    public string Name => Path.GetFileNameWithoutExtension(GamePath);

    /// <summary>Probably still playing: a looping sound, or a sound started less than its length ago.</summary>
    public bool MaybePlaying => Info.Loops || DateTime.Now < Last + Info.Length;
}

/// <summary>
/// Who is playing long custom sounds (music) near you. Penumbra reports every file it swaps in for a specific character
/// (<c>Penumbra.GameObjectResourcePathResolved</c>, which the sync clients already listen to); sounds are .scd files, and
/// a custom sound on someone is their mod's file in place of the game's. Each sound file's length is read once from its
/// headers; anything shorter than <see cref="Configuration.SoundMinSeconds"/> (footsteps, spell effects) is dropped
/// right there and never kept. The game's own sounds aren't swapped, so they never show up. Heard when the sound is
/// loaded: a sound replayed while still loaded may not be reported again.
/// </summary>
internal sealed class SoundWatch : IDisposable
{
    private const int MaxKept = 100;
    private static readonly TimeSpan SameStart = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan NoticeAgain = TimeSpan.FromMinutes(10);

    /// <summary>A sound heard, waiting for its file's length to decide whether it's kept.</summary>
    private sealed record Heard(string Who, Person? Person, bool Self, string GamePath, string File, DateTime At);

    private readonly Configuration config;
    private readonly SyncHub hub;
    private readonly ICallGateSubscriber<nint, string, string, object> resolved;
    private readonly ConcurrentQueue<(nint Address, string GamePath, string File)> incoming = new();

    /// <summary>Each sound file's length, read once (null: not a readable sound). Shared by everyone using that file.</summary>
    private readonly ConcurrentDictionary<string, SoundInfo?> lengths = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, byte> reading = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Heard> waiting = [];
    private readonly List<HeardSound> sounds = [];
    private readonly Dictionary<(string Who, string GamePath), DateTime> noticed = [];

    public SoundWatch(Configuration config, SyncHub hub)
    {
        this.config = config;
        this.hub = hub;
        resolved = Plugin.PluginInterface.GetIpcSubscriber<nint, string, string, object>("Penumbra.GameObjectResourcePathResolved");
        resolved.Subscribe(OnResolved);
        Plugin.Framework.Update += OnUpdate;
    }

    /// <summary>Long sounds heard, newest first.</summary>
    public IReadOnlyList<HeardSound> Sounds => sounds;

    public void Clear()
    {
        sounds.Clear();
        noticed.Clear();
    }

    public void Dispose()
    {
        resolved.Unsubscribe(OnResolved);
        Plugin.Framework.Update -= OnUpdate;
    }

    /// <summary>From Penumbra, for every file it swaps, on whatever thread loaded it: a suffix check, and sounds are queued.</summary>
    private void OnResolved(nint address, string gamePath, string file)
    {
        if (config.SoundWatch && address != 0 && gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
            incoming.Enqueue((address, gamePath, file));
    }

    private void OnUpdate(IFramework framework)
    {
        if (incoming.IsEmpty && waiting.Count == 0)
            return;

        Dictionary<nint, Person>? byAddress = null;
        while (incoming.TryDequeue(out var e))
        {
            var file = CleanPath(e.File);
            // A file already known to be short (or not a sound) costs nothing more.
            if (lengths.TryGetValue(file, out var known) && !reading.ContainsKey(file) && !IsLong(known))
                continue;
            byAddress ??= PeopleByAddress();
            var (who, person, self) = Identify(e.Address, byAddress);
            waiting.Add(new Heard(who, person, self, e.GamePath, file, DateTime.Now));
            if (lengths.TryAdd(file, null))
            {
                reading[file] = 0;
                Task.Run(() =>
                {
                    lengths[file] = SoundFile.Read(file);
                    reading.TryRemove(file, out _);
                });
            }
        }

        // Keep what turned out long; drop the rest.
        for (var i = waiting.Count - 1; i >= 0; i--)
        {
            var heard = waiting[i];
            if (reading.ContainsKey(heard.File))
                continue;
            waiting.RemoveAt(i);
            if (lengths.TryGetValue(heard.File, out var info) && IsLong(info))
                Remember(heard, info!.Value);
        }
    }

    private bool IsLong(SoundInfo? info) => info is { } i && i.Length.TotalSeconds >= config.SoundMinSeconds;

    private void Remember(Heard heard, SoundInfo info)
    {
        var key = heard.Person?.Key ?? heard.Who;
        var sound = sounds.FirstOrDefault(s => (s.PersonKey ?? s.Who) == key &&
                                               s.GamePath.Equals(heard.GamePath, StringComparison.OrdinalIgnoreCase));
        if (sound != null)
        {
            // One start can be reported more than once (several parts of a character load the same file).
            if (heard.At - sound.Last <= SameStart)
                return;
            sound.Count++;
            sound.Last = heard.At;
            sound.Who = heard.Who;
            sounds.Remove(sound);
        }
        else
            sound = new HeardSound(heard.Who, heard.Person?.Key, heard.Self, heard.GamePath, heard.File, info, heard.At);
        sounds.Insert(0, sound);
        if (sounds.Count > MaxKept)
            sounds.RemoveAt(sounds.Count - 1);
        hub.Mute.Heard(sound);
        Notice(sound);
    }

    /// <summary>Chat line for someone else's long sound, at most once per person and sound every 10 minutes.</summary>
    private void Notice(HeardSound sound)
    {
        if (!config.SoundChat || sound.Self || (sound.PersonKey != null && hub.Mute.IsMuted(sound.PersonKey)))
            return;
        var key = (sound.PersonKey ?? sound.Who, sound.GamePath);
        var now = DateTime.Now;
        if (noticed.TryGetValue(key, out var last) && now - last < NoticeAgain)
            return;
        noticed[key] = now;
        Plugin.Chat.Print($"[UnitySync] {sound.Who} is playing a sound: {sound.Name} ({Length(sound.Info)}" +
                          $"{(sound.Info.Loops ? ", loops" : string.Empty)}). /usync sounds to see who.");
    }

    public static string Length(SoundInfo info) =>
        info.Length.TotalHours >= 1 ? info.Length.ToString(@"h\:mm\:ss") : info.Length.ToString(@"m\:ss");

    /// <summary>
    /// Who the sound came from: you, someone you're paired with (by their character), or whoever owns the object (a
    /// minion or mount plays its owner's sounds).
    /// </summary>
    private static (string Who, Person? Person, bool Self) Identify(nint address, Dictionary<nint, Person> byAddress)
    {
        var obj = Plugin.Objects.CreateObjectReference(address);
        if (obj != null && obj.ObjectKind != ObjectKind.Pc && obj.OwnerId is not (0 or 0xE0000000) &&
            Plugin.Objects.SearchByEntityId(obj.OwnerId) is { } owner)
            obj = owner;
        var at = obj?.Address ?? address;
        if (at == (Plugin.Objects.LocalPlayer?.Address ?? 0))
            return ("You", null, true);
        if (byAddress.TryGetValue(at, out var person))
            return (person.DisplayName, person, false);
        return (obj?.Name.TextValue is { Length: > 0 } name ? name : "Someone nearby", null, false);
    }

    private Dictionary<nint, Person> PeopleByAddress()
    {
        var map = new Dictionary<nint, Person>();
        foreach (var person in hub.People)
        {
            foreach (var entry in person.Entries.Values)
            {
                if (entry.Address != 0)
                    map.TryAdd(entry.Address, person);
            }
        }
        return map;
    }

    /// <summary>Penumbra can prefix a path with "|collection|" to keep files apart per collection: the file is after it.</summary>
    private static string CleanPath(string file) =>
        file.StartsWith('|') && file.IndexOf('|', 1) is var end and > 0 ? file[(end + 1)..] : file;
}
