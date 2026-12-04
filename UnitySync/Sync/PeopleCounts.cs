using System.Collections.Generic;

namespace UnitySync.Sync;

/// <summary>Totals over the merged people list.</summary>
/// <param name="Online">People online on any client.</param>
/// <param name="StuckOnline">Online people paused on every client they're on (and at least one pause is ours to undo).</param>
/// <param name="Doubled">People being loaded by more than one client right now.</param>
internal sealed record PeopleCounts(int Online, int StuckOnline, int Doubled)
{
    public static PeopleCounts Of(IReadOnlyList<Person> people)
    {
        int online = 0, stuck = 0, doubled = 0;
        foreach (var p in people)
        {
            if (p.Online)
                online++;
            if (p.Online && p.Stuck)
                stuck++;
            if (p.LoadedBy.Count > 1)
                doubled++;
        }
        return new PeopleCounts(online, stuck, doubled);
    }
}
