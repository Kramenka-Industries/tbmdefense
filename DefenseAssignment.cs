using System.Collections.Generic;

namespace TbmDefense;

/// <summary>A site that could engage a TBM, with the distances that rank it.</summary>
internal readonly struct SiteCandidate
{
    internal readonly uint SiteId;
    internal readonly float ImpactDistance;
    internal readonly float ThreatDistance;
    // Metres of launcher range left beyond the TBM: the launcher with the deepest envelope has the
    // most time to intercept and is preferred first. A short-range launcher sitting on the asset is
    // a worse choice than a long-range one further out.
    internal readonly float EnvelopeMargin;

    internal SiteCandidate(uint siteId, float impactDistance, float threatDistance, float envelopeMargin = 0f)
    {
        SiteId = siteId;
        ImpactDistance = impactDistance;
        ThreatDistance = threatDistance;
        EnvelopeMargin = envelopeMargin;
    }
}

/// <summary>
/// Pure ordered-response policy: the site nearest the impact has first priority, and the
/// engagement window widens while it has not launched.
/// </summary>
internal static class DefenseAssignment
{
    /// <summary>Sorts candidates by distance to the impact point, then to the TBM, then by site id.</summary>
    internal static void Rank(List<SiteCandidate> candidates) => candidates.Sort(Compare);

    /// <summary>
    /// Orders two candidates: the deepest range envelope first (most time to intercept), then the
    /// nearest to the impact point, then the nearest to the TBM, then by site id for a stable order.
    /// </summary>
    internal static int Compare(SiteCandidate a, SiteCandidate b)
    {
        int byMargin = b.EnvelopeMargin.CompareTo(a.EnvelopeMargin);
        if (byMargin != 0) return byMargin;
        int byImpact = a.ImpactDistance.CompareTo(b.ImpactDistance);
        if (byImpact != 0) return byImpact;
        int byThreat = a.ThreatDistance.CompareTo(b.ThreatDistance);
        if (byThreat != 0) return byThreat;
        return a.SiteId.CompareTo(b.SiteId);
    }

    /// <summary>Returns the site that should have priority next, or null when the budget is spent.</summary>
    /// <remarks>
    /// A fresh site is preferred, nearest the impact point first, so the closest launcher answers
    /// a TBM first. Once every candidate has fired, the nearest one may fire again until the budget
    /// is spent. A stalled site is skipped so a launcher that cannot get a shot off does not hold
    /// the TBM for the whole flight.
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

/// <summary>
/// Tracks one missile's in-flight shots and the engagement window: the nearest battery has first
/// priority, a second may join after one second without a launch, and every eligible battery after
/// two. Any launch restarts the window, and a spent budget holds everyone.
/// </summary>
internal sealed class EngagementPlan
{
    internal const float StallSeconds = 6f;
    // The engagement window widens while the preferred site has not launched. The game re-scores
    // its turrets every targetAssessmentInterval (2 s), so the steps match that cadence.
    internal const float SecondSiteSeconds = 2f;
    internal const float AllSitesSeconds = 4f;
    internal readonly List<uint> Ranked = new();
    private readonly HashSet<uint> used = new();
    private readonly HashSet<uint> stalled = new();
    private readonly Dictionary<uint, float> retryAt = new();
    private int previousCount;
    private float since;
    internal int Committed { get; private set; }
    internal uint? Assigned { get; private set; }
    internal bool Spent { get; private set; }
    // Time of the last decision, used to widen the window between ticks.
    internal float Now { get; private set; }
    // 0: preferred only, 1: second site joins, 2: every eligible site.
    internal int Stage { get; private set; }
    internal float Elapsed => Now - since;

    /// <summary>Returns whether this site must hold off: another launcher has priority right now.</summary>
    internal bool Holds(uint site) => !Allows(site);

    /// <summary>Returns whether this site is the preferred launcher for the threat.</summary>
    internal bool IsPreferred(uint site) => Assigned.HasValue && Assigned.Value == site;

    /// <summary>Returns whether this site may engage the TBM on the current pass.</summary>
    /// <remarks>
    /// The preferred site is allowed at once. Once the window widens the next ranked battery, and
    /// then every eligible one, may engage as well, so a busy or stalled battery never blocks the
    /// defence. A launch resets the window through <see cref="Since"/> in <see cref="Decide"/>.
    /// </remarks>
    internal bool Allows(uint site)
    {
        if (Spent) return false;
        // No preferred site (no candidates, or every candidate stalled): leave scoring to vanilla.
        if (Assigned == null) return true;
        if (site == Assigned.Value) return true;
        if (stalled.Contains(site)) return false;
        int limit = Stage >= 2 ? int.MaxValue : Stage == 1 ? 2 : 1;
        int position = 1;
        foreach (uint each in Ranked)
        {
            if (each == Assigned.Value || stalled.Contains(each)) continue;
            if (each == site) return position < limit;
            position++;
        }
        return false;
    }

    /// <summary>Returns the preferred site's elapsed time since the window last restarted.</summary>
    internal float Since => since;

    /// <summary>Drops every designation so vanilla targeting applies to this threat again.</summary>
    internal void Release()
    {
        Assigned = null;
        Spent = false;
        Committed = 0;
        previousCount = 0;
        Stage = 0;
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
        Now = now;
        Stage = Spent || next == null
            ? 0
            : now - since >= AllSitesSeconds ? 2 : now - since >= SecondSiteSeconds ? 1 : 0;
        return timeout;
    }
}
