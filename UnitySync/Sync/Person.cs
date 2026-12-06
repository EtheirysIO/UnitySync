using System.Collections.Generic;
using UnitySync.Clients;

namespace UnitySync.Sync;

/// <summary>
/// One real person, merged across clients: the same character seen as a pair on PlayerSync, Lightless, Sphene
/// and/or Snowcloak. Merged by character key (SHA256 of the content id), which the clients report directly
/// (PlayerSync, Lightless, Sphene) or which UnitySync learns from the visible character (Snowcloak) and remembers.
/// </summary>
internal sealed class Person(string key)
{
    /// <summary>The character key, or "P:UID"-style when no client has told us who this is yet.</summary>
    public string Key { get; } = key;

    public bool KeyKnown => Key.Length == 64;

    public Dictionary<SyncClientKind, PairView> Entries { get; } = new();

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Their character name: live from a client, or the one UnitySync saw last. Null if never seen.</summary>
    public string? CharacterName { get; set; }

    /// <summary>Aliases / UIDs per client, for the second line.</summary>
    public string Subtitle { get; set; } = string.Empty;

    public bool Online { get; set; }

    public bool Visible { get; set; }

    /// <summary>Their character is in the object table right now (whether or not any client is loading them).</summary>
    public bool InRange { get; set; }

    /// <summary>You took this person over by hand: UnitySync leaves their pauses alone.</summary>
    public bool Manual { get; set; }

    /// <summary>The clients actually applying mods to this person's character right now (their GetHandledAddresses).</summary>
    public List<SyncClientKind> LoadedBy { get; } = [];

    /// <summary>A client could sync them right now: they haven't paused us there, and nobody paused or held them.</summary>
    public static bool Open(PairView e) => !e.WePaused && !e.PerfPaused && !e.TheyPaused;

    /// <summary>
    /// Paused everywhere, and at least one of those pauses is ours to undo (by you, by UnitySync, or a client's
    /// performance auto-pause). People who paused us on every client aren't stuck: nothing on our side can fix that.
    /// </summary>
    public bool Stuck
    {
        get
        {
            if (Entries.Count == 0)
                return false;
            var ours = false;
            foreach (var e in Entries.Values)
            {
                if (Open(e))
                    return false;
                if (!e.TheyPaused)
                    ours = true;
            }
            return ours;
        }
    }

    /// <summary>Lower-case text the search box matches against.</summary>
    public string SearchText { get; set; } = string.Empty;
}
