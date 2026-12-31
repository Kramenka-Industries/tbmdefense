using System;
using System.Collections.Generic;
using UnityEngine;

namespace TbmDefense;

/// <summary>
/// Server-side ordered response: for each incoming TBM gives the launcher site nearest the
/// impact point first priority, then widens the engagement window if it has not launched.
/// </summary>
/// <remarks>
/// The coordinator only decides eligibility; the game still fires through its own turret and
/// fire-control paths. <see cref="DefenseInjection"/> holds the sites outside the current window
/// and keeps the allowed ones on the TBM. The window is the preferred battery alone at first, the
/// preferred plus the next ranked battery after one second without a launch, and every eligible
/// battery after two; any launch restarts it and a spent budget holds everyone. The decision is
/// also computed while DryRun is set so the diagnosis can log what would happen.
/// </remarks>
internal static class DefenseCoordinator
{
    internal const float IntervalSeconds = 0.25f;
    internal static readonly List<Missile> Threats = new();
    internal static readonly List<Unit> Sites = new();
    private static readonly List<Missile> interceptors = new();
    private static readonly HashSet<uint> active = new();
    private static readonly HashSet<uint> suppressed = new();
    private static readonly List<SiteCandidate> candidates = new();
    private static readonly List<ThreatCandidate> order = new();
    private static readonly Dictionary<uint, Missile> threatsById = new();
    private static readonly Dictionary<uint, EngagementPlan> plans = new();
    private static readonly Dictionary<uint, int> assignments = new();
    private static readonly Dictionary<uint, List<uint>> eligibleBySite = new();
    private static readonly Dictionary<uint, uint> preferredBySite = new();
    private static readonly List<uint> stale = new();
    private static float launcherMinRange;

    /// <summary>Clears every decision when the plugin unloads or a level changes.</summary>
    internal static void Reset()
    {
        Threats.Clear();
        Sites.Clear();
        interceptors.Clear();
        candidates.Clear();
        order.Clear();
        threatsById.Clear();
        assignments.Clear();
        preferredBySite.Clear();
        active.Clear();
        suppressed.Clear();
        plans.Clear();
        eligibleBySite.Clear();
        stale.Clear();
    }

    internal static void Tick(float now, float minimumRange)
    {
        launcherMinRange = minimumRange;
        Collect();
        stale.Clear();
        foreach (uint id in plans.Keys)
            if (!active.Contains(id)) stale.Add(id);
        foreach (uint id in stale) plans.Remove(id);
        DefenseValuation.Prune(active);
        DefenseOutcomes.Prune(active, now);
        suppressed.RemoveWhere(id => !active.Contains(id));
        if (Threats.Count == 0)
        {
            eligibleBySite.Clear();
            return;
        }

        foreach (var list in eligibleBySite.Values) list.Clear();
        foreach (var plan in plans.Values) plan.BeginPass();
        foreach (var missile in interceptors)
        {
            if (plans.TryGetValue(missile.targetID.Id, out var plan))
                plan.CountShot(missile.ownerID.IsValid ? missile.ownerID.Id : null);
            DefenseOutcomes.OnInterceptor(missile, missile.targetID.Id, now);
        }
        // Limited ammunition goes at the warhead that costs most: price each threat at its impact
        // point, leave the ones below the floor to vanilla, then decide in descending expected loss.
        order.Clear();
        threatsById.Clear();
        foreach (var threat in Threats)
        {
            uint id = threat.persistentID.Id;
            threatsById[id] = threat;
            threat.targetID.TryGetUnit(out var victim);
            DefenseValuation.Refresh(threat, ImpactPoint(threat, victim), now);
            DefenseValuation.TryGetPrice(threat, out var price);
            DefenseOutcomes.Observe(threat, null, now);
            bool reliable = DefenseValuation.IsReliable(price);
            // A nuclear warhead or an unreliable price is never suppressed: only a reliable,
            // non-nuclear threat below the floor keeps vanilla single-shot behaviour.
            if (!DefensePolicy.IsDefendable(price.Loss, price.Nuclear, reliable, TbmDefensePlugin.MinExpectedLoss))
            {
                if (plans.TryGetValue(id, out var released)) released.Release();
                if (suppressed.Add(id))
                    DefenseLog.Info?.Invoke($"suppress tbm {Label(threat)}: reliable loss={price.Loss:F0} < " +
                        $"MinExpectedLoss={TbmDefensePlugin.MinExpectedLoss:F0}, left to vanilla");
                continue;
            }
            if (suppressed.Remove(id))
                DefenseLog.Info?.Invoke($"defend tbm {Label(threat)}: loss={price.Loss:F0} reliable={reliable} " +
                    $"nuclear={price.Nuclear}, no longer suppressed");
            order.Add(new ThreatCandidate(id, reliable ? price.Loss : 0f));
        }
        DefensePolicy.RankThreats(order);
        // Capacity is counted across ticks: each launcher holds at most MaxAssignmentsPerSite
        // preferred threats at once, so one launcher is never designated for the whole wave.
        assignments.Clear();
        preferredBySite.Clear();
        foreach (var plan in plans.Values)
        {
            if (plan.Assigned is not uint held) continue;
            assignments.TryGetValue(held, out int heldCount);
            assignments[held] = heldCount + 1;
        }
        int readyLaunchers = CountReadyLaunchers();
        foreach (var candidate in order)
        {
            if (!threatsById.TryGetValue(candidate.Id, out var threat) || threat == null) continue;
            try { Decide(threat, now, candidate.Loss, order.Count, readyLaunchers); }
            catch (System.Exception error)
            {
                plans.Remove(candidate.Id);
                DefenseLog.WarnOnce(error, nameof(Decide));
            }
        }
        stale.Clear();
        foreach (var pair in eligibleBySite)
            if (pair.Value.Count == 0) stale.Add(pair.Key);
        foreach (uint id in stale) eligibleBySite.Remove(id);
    }

    /// <summary>Returns whether this launcher must hold off: another launcher has priority right now.</summary>
    internal static bool Blocks(uint threat, uint site) =>
        plans.TryGetValue(threat, out var plan) && plan.Holds(site);

    /// <summary>Returns whether this launcher is the preferred one for the threat.</summary>
    internal static bool Preferred(uint threat, uint site) =>
        plans.TryGetValue(threat, out var plan) && plan.IsPreferred(site);

    internal static bool AssignedTo(uint threat, uint site) =>
        plans.TryGetValue(threat, out var plan) && plan.Assigned == site;

    /// <summary>Returns the threat ids this launcher is preferred for, empty when none.</summary>
    internal static List<uint> EligibleThreatsFor(uint siteId) =>
        eligibleBySite.TryGetValue(siteId, out var list) ? list : EmptyThreats;

    private static readonly List<uint> EmptyThreats = new();

    /// <summary>Returns the preferred threat for this launcher, or 0 when it holds no preference.</summary>
    internal static uint PreferredThreatFor(uint siteId) =>
        preferredBySite.TryGetValue(siteId, out var threat) ? threat : 0u;

    /// <summary>Returns this site's rank in the TBM's impact-distance order, or -1 when not a candidate.</summary>
    internal static int RankOf(uint threatId, uint siteId)
    {
        if (!plans.TryGetValue(threatId, out var plan)) return -1;
        return plan.Ranked.IndexOf(siteId);
    }

    private static void Collect()
    {
        Threats.Clear();
        Sites.Clear();
        active.Clear();
        interceptors.Clear();
        foreach (var unit in UnitRegistry.allUnits)
        {
            if (unit == null || unit.disabled || !unit.IsServer) continue;
            if (unit is Missile missile)
            {
                if (DefenseRedundancy.IsIncomingTbm(missile))
                {
                    Threats.Add(missile);
                    uint id = missile.persistentID.Id;
                    active.Add(id);
                    if (!plans.ContainsKey(id)) plans.Add(id, new EngagementPlan());
                }
                else if (missile.targetID.IsValid) interceptors.Add(missile);
            }
            else if (unit is not Aircraft && (unit is not Ship || TbmDefensePlugin.IncludeShips)) Sites.Add(unit);
        }
        if (Threats.Count == 0)
        {
            Sites.Clear();
            return;
        }
        Sites.RemoveAll(site => site.NetworkHQ == null || !HasLauncher(site));
        Sites.Sort((a, b) => a.persistentID.Id.CompareTo(b.persistentID.Id));
        Threats.Sort((a, b) => a.persistentID.Id.CompareTo(b.persistentID.Id));
    }

    // A launcher is its own engagement identity: two trailers sharing a fire control are separate
    // launchers, so a wave can be covered by more than one of them.
    private static bool HasLauncher(Unit unit)
    {
        if (unit.weaponStations == null) return false;
        foreach (var station in unit.weaponStations)
        {
            if (DefenseCatalogue.IsTbmLauncher(station?.WeaponInfo, launcherMinRange)) return true;
        }
        return false;
    }

    /// <summary>Counts the launchers that currently have a ready, in-reserve, aimable TBM station.</summary>
    private static int CountReadyLaunchers()
    {
        int ready = 0;
        foreach (var site in Sites)
        {
            if (HasReadyStation(site)) ready++;
        }
        return ready;
    }

    private static bool HasReadyStation(Unit site)
    {
        if (site.weaponStations == null) return false;
        foreach (var station in site.weaponStations)
        {
            if (DefenseInjection.CanFire(station, launcherMinRange)) return true;
        }
        return false;
    }

    private static void Decide(Missile threat, float now, float loss, int waveSize, int readyLaunchers)
    {
        uint id = threat.persistentID.Id;
        threat.targetID.TryGetUnit(out var victim);
        GlobalPosition impact = ImpactPoint(threat, victim);
        var position = threat.GlobalPosition();
        DefenseValuation.TryGetPrice(threat, out var price);
        bool reliable = DefenseValuation.IsReliable(price);
        // A wave as large as the launchers gets one shot per threat instead of doubling up.
        int budget = DefensePolicy.WaveBudget(waveSize, readyLaunchers,
            TbmDefensePlugin.InterceptorsPerThreat, TbmDefensePlugin.MaxInterceptorsPerThreat,
            loss, price.Nuclear, reliable, TbmDefensePlugin.HighValueLoss);

        plans.TryGetValue(id, out var plan);
        uint keep = plan?.Assigned ?? 0u;
        candidates.Clear();
        foreach (var site in Sites)
        {
            if (site.NetworkHQ == null || threat.NetworkHQ == null || site.NetworkHQ.faction == threat.NetworkHQ.faction) continue;
            float threatDistance = FastMath.Distance(site.GlobalPosition(), position);
            float impactDistance = FastMath.Distance(site.GlobalPosition(), impact);
            // Capacity is per launcher; the current preferred launcher keeps its slot while valid.
            assignments.TryGetValue(site.persistentID.Id, out int assigned);
            if (assigned >= Math.Max(TbmDefensePlugin.MaxAssignmentsPerSite, 1) && site.persistentID.Id != keep) continue;
            float margin = CanEngage(site, threat, threatDistance, impactDistance);
            if (margin < 0f) continue;
            candidates.Add(new SiteCandidate(site.persistentID.Id, impactDistance, threatDistance, margin));
        }
        DefenseAssignment.Rank(candidates);

        if (plan == null)
        {
            plan = new EngagementPlan();
            plans[id] = plan;
        }
        var previous = plan.Assigned;
        bool spent = plan.Spent;
        int stageBefore = plan.Stage;
        var stalled = plan.Decide(candidates, now, budget);
        if (stalled.HasValue)
            DefenseLog.Info?.Invoke($"stall tbm {Label(threat)}: {SiteLabel(stalled.Value)} no launch after {EngagementPlan.StallSeconds:F0}s");
        if (previous != plan.Assigned || spent != plan.Spent)
            LogAssignment(threat, plan, budget, victim, reliable ? loss : price.Loss, price.Nuclear, reliable);
        if (plan.Stage > stageBefore && plan.Stage > 0)
            LogWidening(threat, plan, candidates);

        // Every allowed launcher gets the threat re-added to its candidate list; only the preferred
        // launcher consumes one of its assignment slots and gets an immediate re-assessment.
        foreach (var candidate in candidates)
        {
            if (!plan.Allows(candidate.SiteId)) continue;
            if (!eligibleBySite.TryGetValue(candidate.SiteId, out var list)) eligibleBySite[candidate.SiteId] = list = new List<uint>();
            list.Add(id);
        }
        if (previous != plan.Assigned)
        {
            if (previous is uint released)
            {
                assignments.TryGetValue(released, out int left);
                assignments[released] = Math.Max(left - 1, 0);
            }
            if (plan.Assigned is uint gained)
            {
                assignments.TryGetValue(gained, out int taken);
                assignments[gained] = taken + 1;
            }
        }
        if (plan.Assigned is uint chosen)
        {
            preferredBySite[chosen] = id;
            if (previous != chosen) DefenseInjection.Nudge(chosen, id);
        }
    }

    private static void LogWidening(Missile threat, EngagementPlan plan, List<SiteCandidate> ranked)
    {
        if (DefenseLog.Info == null) return;
        int allowed = 0;
        string names = null;
        foreach (var candidate in ranked)
        {
            if (!plan.Allows(candidate.SiteId)) continue;
            allowed++;
            names = names == null ? SiteLabel(candidate.SiteId) : names + "+" + SiteLabel(candidate.SiteId);
        }
        DefenseLog.Info?.Invoke($"widen tbm {Label(threat)}: allowed={allowed} ({names}) " +
            $"after {plan.Elapsed:F1}s, preferred={SiteLabel(plan.Assigned ?? 0)}");
    }

    /// <summary>
    /// Returns the best range-envelope margin of a station able to engage this TBM, or -1 when none
    /// can: in range, inside the impact margin, a live turret that can aim, and a positive vanilla
    /// score.
    /// </summary>
    private static float CanEngage(Unit site, Missile threat, float distance, float impactDistance)
    {
        var tracks = site.NetworkHQ.trackingDatabase;
        if (tracks == null || !tracks.TryGetValue(threat.persistentID, out var track) || track == null ||
            !track.Observed() || !track.TryGetUnit(out var target) || target != threat) return -1f;
        float best = -1f;
        foreach (var station in site.weaponStations)
        {
            var info = station?.WeaponInfo;
            if (!DefenseCatalogue.IsTbmLauncher(info, launcherMinRange)) continue;
            if (!DefenseInjection.CanFire(station, launcherMinRange)) continue;
            float range = info.targetRequirements.maxRange;
            if (distance >= range) continue;
            // Must still have margin while the TBM is above the defended asset.
            if (!DefensePolicy.WithinImpactRange(impactDistance, range)) continue;
            // A launcher whose turrets cannot aim at the TBM right now is not a candidate: reserving
            // the shot there only stalls the defence.
            if (!CanAim(station, threat)) continue;
            if (DefenseInjection.ScoreWithoutHold(station, site, track, out _) <= 0f) continue;
            best = Math.Max(best, range - distance);
        }
        return best;
    }

    /// <summary>Returns whether any live turret of this station may bear on the TBM right now.</summary>
    private static bool CanAim(WeaponStation station, Missile threat)
    {
        var turrets = station.Turrets;
        if (turrets == null || turrets.Count == 0) return false;
        foreach (var turret in turrets)
        {
            if (DefenseInjection.TurretCanAim(turret, threat)) return true;
        }
        return false;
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

    private static void LogAssignment(Missile threat, EngagementPlan plan, int budget, Unit victim,
        float loss, bool nuclear, bool reliable)
    {
        if (DefenseLog.Info == null) return;
        var prefix = TbmDefensePlugin.DefenseActive ? "" : "(dry-run) ";
        int committed = plan.Committed;
        if (plan.Assigned is not uint chosen)
        {
            DefenseLog.Info?.Invoke($"{prefix}assign tbm {Label(threat)}: {(plan.Spent ? "budget spent" : "no assignment")} " +
                $"(committed={committed}/{budget}, loss={loss:F0}, reliable={reliable}, nuclear={nuclear})");
            return;
        }
        int rank = plan.Ranked.IndexOf(chosen);
        float impactDistance = rank >= 0 && rank < candidates.Count ? candidates[rank].ImpactDistance : 0f;
        DefenseLog.Info?.Invoke($"{prefix}assign tbm {Label(threat)}: {SiteLabel(chosen)} " +
            $"rank={rank} impactDist={impactDistance:F0} target={(victim == null ? "none" : Label(victim))} " +
            $"committed={committed}/{budget} loss={loss:F0} reliable={reliable} nuclear={nuclear}");
    }

    internal static string Label(Unit unit) =>
        unit == null ? "unknown" : $"{unit.definition?.jsonKey ?? unit.unitName}#{unit.persistentID}";

    private static string SiteLabel(uint siteId)
    {
        if (UnitRegistry.TryGetUnit(new PersistentID { Id = siteId }, out var site) && site != null) return Label(site);
        return "#" + siteId;
    }
}
