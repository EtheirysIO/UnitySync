using System.Collections.Generic;
using Dalamud.Configuration;
using phys1ksUI;
using UnitySync.Clients;

namespace UnitySync;

public sealed class Configuration : IPluginConfiguration
{
    /// <summary>2 = the recommended order became Lightless, PlayerSync, Snowcloak.</summary>
    public int Version { get; set; } = 2;

    // ---------------------------------------------------------------- appearance (phys1ksUI)

    public AccentColor Accent { get; set; } = AccentColor.Orange;

    public float TextScale { get; set; } = 1f;

    public bool Colorblind { get; set; }

    // ---------------------------------------------------------------- sync

    /// <summary>
    /// Which client loads a person seen on several (first wins). Fixed, not a setting: every UnitySync user on the same
    /// order means two of them always pick the same client for each other. Internal, so it isn't saved (an older
    /// config's "Priority" is ignored).
    /// </summary>
    internal IReadOnlyList<SyncClientKind> Priority => SyncClients.DefaultPriority;

    /// <summary>Pick one client per person automatically: pause the duplicates, fail over when the active one drops.</summary>
    public bool AutoManage { get; set; } = true;

    /// <summary>Print what the first check after loading did (and show the details).</summary>
    public bool StartupReport { get; set; } = true;

    /// <summary>Keep track of who plays long custom sounds near you (the Sounds page).</summary>
    public bool SoundWatch { get; set; } = true;

    /// <summary>Say in chat when someone starts a long custom sound.</summary>
    public bool SoundChat { get; set; } = true;

    /// <summary>What counts as long: shorter sounds (footsteps, spell effects) are ignored entirely.</summary>
    public int SoundMinSeconds { get; set; } = 20;

    /// <summary>People (character keys) whose long sounds are muted, with the sounds (game path → their file).</summary>
    public Dictionary<string, Audio.MutedPerson> MutedSounds { get; set; } = new();

    /// <summary>The performance limits kept the same on every client (when enabled).</summary>
    public SharedPerformance Performance { get; set; } = new();

    /// <summary>
    /// Pairs UnitySync paused itself ("L:UID"). Only these are ever unpaused automatically: a pause you made by hand,
    /// in UnitySync or in the client, stays.
    /// </summary>
    public HashSet<string> ManagedPauses { get; set; } = [];

    /// <summary>People (character keys) you took over by hand: UnitySync leaves their pauses alone.</summary>
    public HashSet<string> Unmanaged { get; set; } = [];

    /// <summary>
    /// "P:UID" / "L:UID" / "S:UID" → character key (SHA256 of the content id). Clients forget who an offline pair is;
    /// this lets UnitySync keep someone's PlayerSync, Lightless and Snowcloak pairs together while they're offline.
    /// </summary>
    public Dictionary<string, string> CharacterLinks { get; set; } = new();

    /// <summary>Person key → the client to prefer for them over the usual order (still fails over when it can't).</summary>
    public Dictionary<string, SyncClientKind> Pins { get; set; } = new();

    /// <summary>People (person keys) never auto-paused for performance on any client: kept in each client's own list.</summary>
    public HashSet<string> AlwaysAllow { get; set; } = [];

    /// <summary>"L:UID" → the character name last seen for that pair (the clients forget it while they're offline).</summary>
    public Dictionary<string, string> KnownNames { get; set; } = new();

    /// <summary>Copy a note set on one client to the person's other clients where they have none.</summary>
    public bool CopyNotes { get; set; } = true;

    /// <summary>Upgrades an older config. True when something changed.</summary>
    internal bool Normalize()
    {
        if (Version >= 2)
            return false;
        Version = 2; // version 1 saved a client order; the order is fixed now
        return true;
    }

    /// <summary>The "L:UID" key used by <see cref="ManagedPauses"/> and <see cref="CharacterLinks"/>.</summary>
    internal static string PairKey(SyncClientKind kind, string uid) => $"{kind.Letter()}:{uid}";
}
