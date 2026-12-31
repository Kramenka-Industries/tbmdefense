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
            if (!usedSites.Contains(site) && !stalledSites.Contains(site)) return site;
        }
        for (int i = 0; i < ranked.Count; i++)
        {
            uint site = ranked[i].SiteId;
            if (!stalledSites.Contains(site)) return site;
        }
        return null;
    }
}
