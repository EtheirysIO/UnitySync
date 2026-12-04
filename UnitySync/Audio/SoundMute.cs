using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using UnitySync.Interop;
using UnitySync.Sync;

namespace UnitySync.Audio;

/// <summary>Someone whose long sounds are muted: their name (for the list) and the sounds (game path → their file).</summary>
public sealed class MutedPerson
{
    public string Name { get; set; } = string.Empty;
    public Dictionary<string, string> Sounds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Mutes someone's long sounds without pausing them. A Penumbra temporary mod on their collection (the sync client's
/// temporary collection for them) swaps each of their long sounds for a silent copy (<see cref="SilentSound"/>), at a
/// priority above the sync client's own files. Nothing else of theirs changes, and the sync client isn't touched.
/// <para>
/// Kept up on its own: when the sync client gives them a new collection (it does when their data changes or they come
/// back in range) the mod is put on the new one; a new long sound heard from a muted person is muted too. Their
/// character is redrawn when a sound gets muted, which stops it if it's playing. Removed again when unmuted, and
/// from every collection when UnitySync unloads.
/// </para>
/// </summary>
internal sealed class SoundMute : IDisposable
{
    private const string Tag = "UnitySync: muted sounds";
    private const int Priority = 100;
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(1);

    private readonly Configuration config;
    private readonly SyncHub hub;
    private readonly string folder;

    /// <summary>Silent copies being written, and ones that couldn't be (by source file); ready ones are on disk.</summary>
    private readonly ConcurrentDictionary<string, byte> writing = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> failed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Silent copies known to be on disk (source file → copy), so the once-a-second check never touches the disk.</summary>
    private readonly ConcurrentDictionary<string, string> ready = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Collections already checked (installed or temporary): asked of Penumbra once per collection.</summary>
    private readonly Dictionary<Guid, bool> installed = [];

    /// <summary>Per person: the collection the mod is on and what it holds, so it's only set again when either changes.</summary>
    private readonly Dictionary<string, (Guid Collection, string Paths)> applied = [];

    private DateTime nextCheck;

    /// <summary>Per person: what the last check found ("Muted", or why not yet). For the Muted card.</summary>
    private readonly Dictionary<string, string> status = [];

    public string StatusOf(string personKey) => status.GetValueOrDefault(personKey, "Waiting for the first check.");

    public SoundMute(Configuration config, SyncHub hub)
    {
        this.config = config;
        this.hub = hub;
        folder = Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "silent-sounds");
        Plugin.Framework.Update += OnUpdate;
    }

    public bool IsMuted(string personKey) => config.MutedSounds.ContainsKey(personKey);

    /// <summary>Mutes these sounds of this person (and every long sound of theirs heard from now on).</summary>
    public void Mute(Person person, IEnumerable<HeardSound> sounds)
    {
        if (!config.MutedSounds.TryGetValue(person.Key, out var muted))
            config.MutedSounds[person.Key] = muted = new MutedPerson();
        muted.Name = person.DisplayName;
        foreach (var sound in sounds)
            muted.Sounds[sound.GamePath] = sound.File;
        hub.MarkDirty();
        hub.Activity.Add(ActivityKind.Manual, person.DisplayName, "Muted their long sounds (they stay loaded).");
        // Right away: applied and redrawn now if the silent copies exist, else as soon as they're written.
        applied.Remove(person.Key);
        status[person.Key] = Apply(person.Key, muted);
    }

    public void Unmute(string personKey)
    {
        if (!config.MutedSounds.Remove(personKey, out var muted))
            return;
        status.Remove(personKey);
        if (applied.Remove(personKey, out var on))
            PenumbraIpc.RemoveTemporaryMod(Tag, on.Collection, Priority);
        // Always redrawn, so their own sounds are back right away.
        if (FindIndex(personKey) is { } index)
            PenumbraIpc.Redraw(index);
        hub.MarkDirty();
        hub.Activity.Add(ActivityKind.Manual, muted.Name, "Unmuted their sounds.");
    }

    /// <summary>A long sound heard: muted too if it's from someone muted.</summary>
    public void Heard(HeardSound sound)
    {
        if (sound.PersonKey == null || !config.MutedSounds.TryGetValue(sound.PersonKey, out var muted) ||
            sound.File.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            return;
        if (muted.Sounds.TryGetValue(sound.GamePath, out var file) && file == sound.File)
            return;
        muted.Sounds[sound.GamePath] = sound.File;
        hub.MarkDirty();
        nextCheck = DateTime.MinValue;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        foreach (var (_, on) in applied)
            PenumbraIpc.RemoveTemporaryMod(Tag, on.Collection, Priority);
        applied.Clear();
    }

    private void OnUpdate(IFramework framework)
    {
        var now = DateTime.UtcNow;
        if (now < nextCheck || config.MutedSounds.Count == 0)
            return;
        nextCheck = now + CheckEvery;

        foreach (var (key, muted) in config.MutedSounds)
            status[key] = Apply(key, muted);
    }

    /// <summary>Puts (or keeps) the mute on this person's collection. Returns what happened, for the Muted card.</summary>
    private string Apply(string key, MutedPerson muted)
    {
        // Their character has to be here and loaded by a sync client: then their collection is the client's temporary
        // one for them. Never an installed collection (yours, the default everyone else uses): muting a sound there
        // would mute it for everybody.
        if (FindIndex(key) is not { } index)
            return "Not here right now: muted again when they are.";
        if (hub.Find(key) is not { LoadedBy.Count: > 0 })
            return "Not loaded by any sync client right now (their sounds aren't playing).";
        if (PenumbraIpc.CollectionFor(index) is not { } collection)
            return "Penumbra didn't say which collection they use.";
        if (!installed.TryGetValue(collection, out var isInstalled))
        {
            if (PenumbraIpc.IsInstalledCollection(collection) is not { } known)
                return "Penumbra didn't say which collections are shared.";
            installed[collection] = isInstalled = known;
        }
        if (isInstalled)
            return "They're on a shared collection, not the sync client's own for them: not muted (it would mute everyone).";

        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = 0;
        foreach (var (gamePath, file) in muted.Sounds)
        {
            if (SilentCopy(gamePath, file) is { } silent)
                paths[gamePath] = silent;
            else if (!failed.ContainsKey(file))
                pending++;
        }
        if (paths.Count == 0)
            return pending > 0 ? "Making the silent copies..." : "Couldn't make silent copies of their sounds (see /xllog).";

        var signature = string.Join('|', paths.Keys.Order(StringComparer.OrdinalIgnoreCase));
        var done = $"Muted: {paths.Count} {(paths.Count == 1 ? "sound" : "sounds")}.";
        if (applied.TryGetValue(key, out var on) && on.Collection == collection && on.Paths == signature)
            return done;
        if (!PenumbraIpc.SetTemporaryMod(Tag, collection, paths, Priority))
            return "Penumbra didn't take the mute (see /xllog).";
        // Something new is muted (or it's a new collection): reload them so a sound playing right now stops.
        var grew = !applied.ContainsKey(key) || on.Paths != signature;
        applied[key] = (collection, signature);
        Plugin.Log.Information($"[UnitySync] Muted {paths.Count} sound(s) of {muted.Name} on collection {collection}.");
        if (grew)
            PenumbraIpc.Redraw(index);
        return done;
    }

    /// <summary>
    /// The silent copy of their sound file, or null while it's being written (or when it can't be). One per source
    /// file: the copy mirrors that file's layout exactly, and two mods for the same game sound can differ inside.
    /// </summary>
    private string? SilentCopy(string gamePath, string source)
    {
        if (ready.TryGetValue(source, out var copy))
            return copy;
        if (failed.ContainsKey(source) || !writing.TryAdd(source, 0))
            return null;
        // Off the game thread: the disk check, and the copy if it isn't there yet (from an earlier session).
        var target = Path.Combine(folder, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(source.ToLowerInvariant()))) + ".scd");
        Task.Run(() =>
        {
            if (File.Exists(target) || SilentSound.Write(source, target))
                ready[source] = target;
            else
            {
                failed[source] = 0;
                Plugin.Log.Warning($"[UnitySync] Couldn't make a silent copy of {gamePath} ({source}).");
            }
            writing.TryRemove(source, out _);
        });
        return null;
    }

    /// <summary>The object index of this person's character, if it's here.</summary>
    private int? FindIndex(string personKey)
    {
        if (hub.Find(personKey) is not { } person)
            return null;
        foreach (var entry in person.Entries.Values)
        {
            if (entry.Address != 0 && Plugin.Objects.CreateObjectReference(entry.Address) is { } obj)
                return obj.ObjectIndex;
        }
        return null;
    }
}
