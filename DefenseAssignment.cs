using System.Collections.Generic;

namespace TbmDefense;

/// <summary>A site that could engage a TBM, with the distances that rank it.</summary>
internal readonly struct SiteCandidate
{
    internal readonly uint SiteId;
    internal readonly float ImpactDistance;
    internal readonly float ThreatDistance;

    internal SiteCandidate(uint siteId, float impactDistance, float threatDistance)
    {
        SiteId = siteId;
        ImpactDistance = impactDistance;
        ThreatDistance = threatDistance;
    }
}

/// <summary>
/// Pure ordered-response policy: the site nearest the impact engages first, one site at a time.
/// </summary>
internal static class DefenseAssignment
{
    /// <summary>Sorts candidates by distance to the impact point, then to the TBM, then by site id.</summary>
    internal static void Rank(List<SiteCandidate> candidates) => candidates.Sort(Compare);

    /// <summary>Keep the closest viable launcher as the distance for each shared battery.</summary>
    internal static void RankBatteries(List<SiteCandidate> candidates, HashSet<uint> seen)
    {
        Rank(candidates);
        seen.Clear();
        int count = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (seen.Add(candidate.SiteId)) candidates[count++] = candidate;
        }
        candidates.RemoveRange(count, candidates.Count - count);
    }

    /// <summary>Orders two candidates: nearest the impact point first, stable on ties.</summary>
    internal static int Compare(SiteCandidate a, SiteCandidate b)
    {
        int byImpact = a.ImpactDistance.CompareTo(b.ImpactDistance);
        if (byImpact != 0) return byImpact;
        int byThreat = a.ThreatDistance.CompareTo(b.ThreatDistance);
        if (byThreat != 0) return byThreat;
        return a.SiteId.CompareTo(b.SiteId);
    }

    /// <summary>Returns the site that should engage next, or null when the budget is spent.</summary>
    /// <remarks>
    /// A fresh site is preferred, nearest the impact point first, so the closest launcher answers
    /// a TBM and a second site joins only after the first has launched. Once every candidate has
    /// fired, the nearest one may fire again until the budget is spent. A stalled site is skipped
    /// so a launcher that cannot get a shot off does not hold the TBM for the whole flight.
    /// </remarks>
    internal static uint? Choose(
        IReadOnlyList<SiteCandidate> ranked,
        ISet<uint> usedSites,
        ISet<uint> stalledSites,
        int committed,
        int budget)
    {
        if (committed >= budget || ranked == null || ranked.Count == 0) return null;
        for (int i = 0; i < ranked.Count; i++)
        {
            uint site = ranked[i].SiteId;
            if (usedSites?.Contains(site) != true && stalledSites?.Contains(site) != true) return site;
        }
        for (int i = 0; i < ranked.Count; i++)
        {
            uint site = ranked[i].SiteId;
            if (stalledSites?.Contains(site) != true) return site;
        }
        return null;
    }
}

/// <summary>Tracks one missile's in-flight shots and the time its current launcher has had to fire.</summary>
internal sealed class EngagementPlan
{
    internal const float StallSeconds = 5f;
    internal readonly List<uint> Ranked = new();
    private readonly HashSet<uint> used = new();
    private readonly HashSet<uint> stalled = new();
    private readonly Dictionary<uint, float> retryAt = new();
    private int previousCount;
    private float since;
    internal int Committed { get; private set; }
    internal uint? Assigned { get; private set; }
    internal bool Spent { get; private set; }

    internal bool Holds(uint site) => Spent || (Assigned.HasValue && Assigned != site);

    /// <summary>Drops every designation so vanilla targeting applies to this threat again.</summary>
    internal void Release()
    {
        Assigned = null;
        Spent = false;
        Committed = 0;
        previousCount = 0;
        used.Clear();
        stalled.Clear();
        retryAt.Clear();
        Ranked.Clear();
    }

    internal void BeginPass()
    {
        used.Clear();
        Committed = 0;
    }

    internal void CountShot(uint? owner)
    {
        Committed++;
        if (owner.HasValue) used.Add(owner.Value);
    }

    /// <summary>Returns the site that timed out on this pass, if any.</summary>
    internal uint? Decide(List<SiteCandidate> candidates, float now, int budget)
    {
        Ranked.Clear();
        foreach (var candidate in candidates) Ranked.Add(candidate.SiteId);

        Spent = Committed >= budget;
        uint? next = DefenseAssignment.Choose(candidates, used, stalled, Committed, budget);
        uint? timeout = null;
        if (next.HasValue && next == Assigned && previousCount == Committed && now - since >= StallSeconds)
        {
            timeout = next;
            stalled.Add(next.Value);
            retryAt[next.Value] = now + StallSeconds;
            next = DefenseAssignment.Choose(candidates, used, stalled, Committed, budget);
        }
        // Releasing every expired cooldown before selection would starve the third site.
        // Exhaust untried candidates first, then admit only the oldest eligible retry.
        if (!Spent && next == null)
        {
            float oldest = float.PositiveInfinity;
            foreach (uint site in Ranked)
            {
                if (!retryAt.TryGetValue(site, out float retry) || retry > now || retry >= oldest) continue;
                next = site;
                oldest = retry;
            }
            if (next.HasValue)
            {
                stalled.Remove(next.Value);
                retryAt.Remove(next.Value);
            }
        }
        if (next != Assigned || previousCount != Committed) since = now;
        Assigned = next;
        previousCount = Committed;
        return timeout;
    }
}
