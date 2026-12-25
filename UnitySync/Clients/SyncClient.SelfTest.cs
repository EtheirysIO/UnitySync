using System;
using System.Collections.Generic;
using System.Linq;
using UnitySync.Interop;

namespace UnitySync.Clients;

/// <summary>One line of a self-test: what was tried, whether it worked, and what was seen.</summary>
internal sealed record SelfTestResult(string Check, bool Ok, string Detail);

/// <summary>The self-test: every read UnitySync does, run live and reported. Changes nothing, pauses nobody.</summary>
internal abstract partial class SyncClient
{
    /// <summary>Runs every read path once and says what worked. Framework thread.</summary>
    public List<SelfTestResult> SelfTest()
    {
        var results = new List<SelfTestResult>();
        void Run(string check, Func<string> test)
        {
            try
            {
                results.Add(new SelfTestResult(check, true, test()));
            }
            catch (Exception ex)
            {
                results.Add(new SelfTestResult(check, false, Errors.Unwrap(ex).Message));
            }
        }

        var s = Snapshot;
        if (s.Link != ClientLink.Attached)
        {
            results.Add(new SelfTestResult("Reach the client", false, s.Error ?? s.Link.ToString()));
            return results;
        }

        Run("Members UnitySync uses", () =>
        {
            var reqs = ClientRequirements.For(Kind, FindType);
            var missing = reqs.Where(r => ClientRequirements.Check(r, FindType) != null).ToList();
            if (missing.Any(r => !r.Optional))
                throw new InvalidOperationException($"{reqs.Count - missing.Count} of {reqs.Count} found; missing {string.Join(", ", missing)}");
            return missing.Count == 0 ? $"all {reqs.Count} found" : $"{reqs.Count - missing.Count} of {reqs.Count} found; skipped settings: {string.Join(", ", missing)}";
        });
        Run("Read pairs and syncshells", () =>
        {
            var fresh = ReadNow(s.Version);
            return $"{fresh.Pairs.Count} pairs, {fresh.Groups.Count} syncshells, connection: {fresh.ServerState}";
        });
        Run("Who it's loading (IPC)", () =>
        {
            var handled = handledIpc.InvokeFunc().Count(a => a != 0);
            return $"{handled} {(handled == 1 ? "character" : "characters")}";
        });
        Run("Recognise people nearby", () =>
        {
            var visible = s.Pairs.Where(p => p.Visible).ToList();
            var known = visible.Count(p => p.CharacterKey != null);
            if (known < visible.Count)
                throw new InvalidOperationException($"{known} of {visible.Count} visible pairs recognised");
            return visible.Count == 0 ? "nobody visible to check" : $"all {visible.Count} visible pairs recognised";
        });
        Run("Read performance settings", () =>
        {
            var values = ReadPerformance() ?? throw new InvalidOperationException("its settings couldn't be read");
            var total = PerformanceFields.For(Kind).Reads.Count;
            if (values.Count == 0)
                throw new InvalidOperationException("none of its settings were found");
            return $"{values.Count} of {total} settings read";
        });
        if (Can(ClientFeature.AlwaysAllow) && s.Uid != null)
        {
            Run("Read the always-allow list", () =>
                IsAllowed(s.Uid) != null ? "readable" : throw new InvalidOperationException("couldn't be read"));
        }
        return results;
    }
}
