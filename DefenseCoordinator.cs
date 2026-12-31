using System.Collections.Generic;
using UnityEngine;

namespace TbmDefense;

/// <summary>
/// Server-side ordered response: for each incoming TBM names the one launcher site that should
/// engage it, nearest the impact point first, so the closest defence answers first.
/// </summary>
/// <remarks>
/// The coordinator only decides eligibility; the game still fires through its own turret and
/// fire-control paths. <see cref="DefenseInjection"/> holds the sites that were not chosen and
/// keeps the chosen one on the TBM. The decision is also computed while DryRun is set so the
/// diagnosis can log which site would have been assigned.
/// </remarks>
internal static class DefenseCoordinator
{
    internal const float IntervalSeconds = 0.25f;
    // A chosen site that has not launched after this long is skipped so it cannot hold the TBM.
    internal const float StallSeconds = 5f;

    private sealed class Plan
    {
        internal uint EligibleSite;
        internal uint[] Ranked = System.Array.Empty<uint>();
        internal int CommittedAtEligible;
        internal float EligibleSince;
    }

    private static readonly List<Missile> threats = new();
    private static readonly List<Unit> sites = new();
    private static readonly List<Missile> interceptors = new();
    private static readonly List<SiteCandidate> candidates = new();
    private static readonly Dictionary<uint, Plan> plans = new();
    private static readonly Dictionary<uint, HashSet<uint>> usedSites = new();
    private static readonly Dictionary<uint, HashSet<uint>> stalledSites = new();
    private static readonly Dictionary<uint, List<uint>> eligibleBySite = new();
    private static readonly Dictionary<uint, int> inboundCount = new();
    private static readonly List<uint> staleThreats = new();
    private static readonly List<uint> staleSites = new();
    private static readonly List<uint> staleCounts = new();
    private static float nextPass;
    private static float launcherMinRange;

    /// <summary>Clears every decision when the plugin unloads or a level changes.</summary>
    internal static void Reset()
    {
        threats.Clear();
        sites.Clear();
        interceptors.Clear();
        candidates.Clear();
        plans.Clear();
        usedSites.Clear();
        stalledSites.Clear();
        eligibleBySite.Clear();
        inboundCount.Clear();
        nextPass = 0f;
        launcherMinRange = 0f;
    }

    /// <summary>Rebuilds the ordered response decisions on the server at most four times a second.</summary>
    internal static void Tick(float now, float minimumRange)
    {
        if (Time.timeScale <= 0f) return;
        if (now < nextPass) return;
        nextPass = now + IntervalSeconds;
        if (!TbmDefensePlugin.ServerActive()) return;
        launcherMinRange = minimumRange;

        Collect();
        usedSites.Clear();
        inboundCount.Clear();
        foreach (var missile in interceptors)
        {
            uint target = missile.targetID.Id;
            if (target == 0) continue;
            if (!usedSites.TryGetValue(target, out var used)) usedSites[target] = used = new HashSet<uint>();
            if (missile.ownerID.IsValid) used.Add(missile.ownerID.Id);
            inboundCount.TryGetValue(target, out int count);
            inboundCount[target] = count + 1;
        }

        eligibleBySite.Clear();
        int budget = DefensePolicy.TbmBudget(TbmDefensePlugin.InterceptorsPerThreat, TbmDefensePlugin.MaxInterceptorsPerThreat);
        foreach (var threat in threats) Decide(threat, now, budget);
        PruneStates();
    }

    /// <summary>Returns whether the coordinator has a decision for this TBM and which site it named.</summary>
    internal static bool TryGetEligible(uint threatId, out uint siteId)
    {
        if (plans.TryGetValue(threatId, out var plan))
        {
            siteId = plan.EligibleSite;
            return true;
        }
        siteId = 0;
        return false;
    }

    /// <summary>Returns the threat ids currently assigned to this site, empty when none.</summary>
    internal static List<uint> EligibleThreatsFor(uint siteId) =>
        eligibleBySite.TryGetValue(siteId, out var list) ? list : EmptyThreats;

    private static readonly List<uint> EmptyThreats = new();

    /// <summary>Returns this site's rank in the TBM's impact-distance order, or -1 when not a candidate.</summary>
    internal static int RankOf(uint threatId, uint siteId)
    {
        if (!plans.TryGetValue(threatId, out var plan)) return -1;
        var ranked = plan.Ranked;
        for (int i = 0; i < ranked.Length; i++)
        {
            if (ranked[i] == siteId) return i;
        }
        return -1;
    }

    private static void Collect()
    {
        threats.Clear();
        sites.Clear();
        interceptors.Clear();
        foreach (var unit in UnitRegistry.allUnits)
        {
            if (unit == null || unit.disabled) continue;
            if (unit is Missile missile)
            {
                if (!missile.IsServer) continue;
                if (missile.GetComponent<BallisticMissileGuidance>() != null)
                {
                    if (!missile.disabled) threats.Add(missile);
                }
                else if (missile.targetID.IsValid)
                {
                    interceptors.Add(missile);
                }
                continue;
            }
            // Aircraft hardpoints are not defence sites.
            if (unit is Aircraft || !unit.IsServer || unit.NetworkHQ == null) continue;
            if (HasLauncher(unit)) sites.Add(unit);
        }
        sites.Sort((left, right) => left.persistentID.Id.CompareTo(right.persistentID.Id));
        threats.Sort((left, right) => left.persistentID.Id.CompareTo(right.persistentID.Id));
    }

    private static bool HasLauncher(Unit unit)
    {
        if (unit.weaponStations == null) return false;
        foreach (var station in unit.weaponStations)
        {
            if (DefenseCatalogue.IsTbmLauncher(station?.WeaponInfo, launcherMinRange)) return true;
        }
        return false;
    }

    private static void Decide(Missile threat, float now, int budget)
    {
        uint id = threat.persistentID.Id;
        threat.targetID.TryGetUnit(out var victim);
        GlobalPosition impact = ImpactPoint(threat, victim);
        float threatMaxSpeed = ThreatTopSpeed(threat);

        candidates.Clear();
        foreach (var site in sites)
        {
            if (site.NetworkHQ == null || threat.NetworkHQ == null || site.NetworkHQ == threat.NetworkHQ) continue;
            float threatDistance = FastMath.Distance(site.GlobalPosition(), threat.GlobalPosition());
            if (!CanEngage(site, threat, threatDistance, threatMaxSpeed)) continue;
            float impactDistance = FastMath.Distance(site.GlobalPosition(), impact);
            candidates.Add(new SiteCandidate(site.persistentID.Id, impactDistance, threatDistance));
        }
        DefenseAssignment.Rank(candidates);

        usedSites.TryGetValue(id, out var used);
        stalledSites.TryGetValue(id, out var stalled);
        inboundCount.TryGetValue(id, out int committed);
        uint chosen = DefenseAssignment.Choose(candidates, used, stalled, committed, budget) ?? 0;

        bool planned = plans.TryGetValue(id, out var plan);
        // A chosen site that never fires must not hold the TBM: after StallSeconds try the next one.
        if (planned && chosen != 0 && chosen == plan.EligibleSite && committed == plan.CommittedAtEligible &&
            now - plan.EligibleSince > StallSeconds)
        {
            if (stalled == null)
            {
                stalled = new HashSet<uint>();
                stalledSites[id] = stalled;
            }
            if (stalled.Add(chosen))
            {
                DefenseLog.Info?.Invoke($"stall tbm {Label(threat)}: {SiteLabel(chosen)} no launch after " +
                    $"{StallSeconds:F0}s, trying the next site");
                chosen = DefenseAssignment.Choose(candidates, used, stalled, committed, budget) ?? 0;
                planned = false;
                plan = null;
            }
        }

        if (!planned || plan.EligibleSite != chosen)
        {
            LogAssignment(threat, chosen, committed, budget, impact, victim);
            plan = new Plan { EligibleSite = chosen, EligibleSince = now, CommittedAtEligible = committed };
        }
        plan.Ranked = RankedSites();
        plans[id] = plan;
        if (chosen != 0)
        {
            if (!eligibleBySite.TryGetValue(chosen, out var list)) eligibleBySite[chosen] = list = new List<uint>();
            list.Add(id);
        }
    }

    private static uint[] RankedSites()
    {
        var ranked = new uint[candidates.Count];
        for (int i = 0; i < ranked.Length; i++) ranked[i] = candidates[i].SiteId;
        return ranked;
    }

    private static bool CanEngage(Unit site, Missile threat, float threatDistance, float threatMaxSpeed)
    {
        foreach (var station in site.weaponStations)
        {
            var info = station?.WeaponInfo;
            if (!DefenseCatalogue.IsTbmLauncher(info, launcherMinRange)) continue;
            if (station.Ammo <= 0 || station.Reloading) continue;
            if (station.Turrets == null || station.Turrets.Count == 0) continue;
            float range = info.targetRequirements.maxRange;
            if (threatDistance > range) continue;
            // Same geometry gate AnalyzeTarget applies: a launcher that cannot catch the TBM is out.
            if (CombatAI.InterceptViability(threat, site, station, range, threatDistance, threatMaxSpeed) <= 0f) continue;
            return true;
        }
        return false;
    }

    private static float ThreatTopSpeed(Missile threat)
    {
        var info = threat.GetWeaponInfo();
        return info != null ? info.GetMaxSpeed() * 0.67f : 0f;
    }

    /// <summary>Returns the defended asset's position, or the TBM's predicted impact when it is unknown.</summary>
    private static GlobalPosition ImpactPoint(Missile threat, Unit victim)
    {
        if (victim != null && !victim.disabled) return victim.GlobalPosition();
        var position = threat.GlobalPosition();
        var body = threat.rb;
        if (body == null) return position;
        var velocity = body.linearVelocity;
        float fall = Kinematics.FallTime(position.y, velocity.y);
        if (fall <= 0f || float.IsNaN(fall) || float.IsInfinity(fall)) return position;
        return new GlobalPosition(position.x + velocity.x * fall, 0f, position.z + velocity.z * fall);
    }

    private static void LogAssignment(Missile threat, uint chosen, int committed, int budget, GlobalPosition impact, Unit victim)
    {
        if (DefenseLog.Info == null) return;
        var prefix = TbmDefensePlugin.Phase2Active ? "" : "(dry-run) ";
        if (chosen == 0)
        {
            DefenseLog.Info?.Invoke($"{prefix}assign tbm {Label(threat)}: no site ({committed}/{budget} interceptors committed)");
            return;
        }
        float impactDistance = 0f;
        if (UnitRegistry.TryGetUnit(new PersistentID { Id = chosen }, out var site) && site != null)
            impactDistance = FastMath.Distance(site.GlobalPosition(), impact);
        int rank = RankOfCandidate(chosen);
        DefenseLog.Info?.Invoke($"{prefix}assign tbm {Label(threat)}: {SiteLabel(chosen)} " +
            $"rank={rank} impactDist={impactDistance:F0} target={(victim == null ? "none" : Label(victim))} " +
            $"committed={committed}/{budget}");
    }

    private static int RankOfCandidate(uint siteId)
    {
        for (int i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].SiteId == siteId) return i;
        }
        return -1;
    }

    private static void PruneStates()
    {
        staleThreats.Clear();
        foreach (var id in plans.Keys)
        {
            bool alive = false;
            foreach (var threat in threats)
            {
                if (threat.persistentID.Id == id) { alive = true; break; }
            }
            if (!alive) staleThreats.Add(id);
        }
        foreach (var id in staleThreats)
        {
            plans.Remove(id);
            stalledSites.Remove(id);
        }
        staleSites.Clear();
        foreach (var id in usedSites.Keys)
        {
            if (!inboundCount.ContainsKey(id)) staleSites.Add(id);
        }
        foreach (var id in staleSites) usedSites.Remove(id);
        staleCounts.Clear();
        foreach (var id in stalledSites.Keys)
        {
            if (!plans.ContainsKey(id)) staleCounts.Add(id);
        }
        foreach (var id in staleCounts) stalledSites.Remove(id);
    }

    private static string Label(Unit unit) =>
        unit == null ? "unknown" : $"{unit.definition?.jsonKey ?? unit.unitName}#{unit.persistentID}";

    private static string SiteLabel(uint siteId)
    {
        if (UnitRegistry.TryGetUnit(new PersistentID { Id = siteId }, out var site) && site != null) return Label(site);
        return "#" + siteId;
    }
}
