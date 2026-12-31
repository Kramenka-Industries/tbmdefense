using System;
using System.Collections.Generic;
using UnityEngine;

namespace TbmDefense;

/// <summary>A threat's expected loss, used to order a site's limited ammunition.</summary>
internal struct ThreatCandidate
{
    internal uint Id;
    internal float Loss;

    internal ThreatCandidate(uint id, float loss)
    {
        Id = id;
        Loss = loss;
    }
}

/// <summary>Pure defence policy, kept free of Unity types for offline tests.</summary>
internal static class DefensePolicy
{
    // A site must be this fraction of its maxRange from the impact point to have margin to engage.
    internal const float ImpactRangeFraction = 0.7f;

    /// <summary>Clamps the configured per-threat interceptor count into a usable budget (at least one).</summary>
    internal static int TbmBudget(int perThreat, int maxPerThreat)
    {
        int cap = Math.Max(maxPerThreat, 1);
        return Math.Clamp(perThreat, 1, cap);
    }

    /// <summary>
    /// Returns the interceptors wanted for this threat: the configured budget, raised by one up to the
    /// cap when the expected loss is high or the warhead is nuclear.
    /// </summary>
    internal static int DesiredInterceptors(int perThreat, int maxPerThreat, float expectedLoss, bool nuclear, float highValueLoss)
    {
        int budget = TbmBudget(perThreat, maxPerThreat);
        int cap = Math.Max(maxPerThreat, 1);
        if (budget < cap && (nuclear || expectedLoss >= highValueLoss)) budget++;
        return budget;
    }

    /// <summary>Returns whether this TBM is worth intercepting at all; empty ground is left to vanilla.</summary>
    internal static bool ShouldDefend(float expectedLoss, float minExpectedLoss) => expectedLoss >= minExpectedLoss;

    /// <summary>
    /// Returns whether the mod should defend a threat. A nuclear warhead is always defended, and an
    /// unreliable price (blast valuation fell back to the aimed-at value or priced nothing) never
    /// suppresses; only a reliable, non-nuclear threat below the floor keeps vanilla single shot.
    /// </summary>
    internal static bool IsDefendable(float expectedLoss, bool nuclear, bool reliable, float minExpectedLoss)
    {
        if (nuclear) return true;
        if (!reliable) return true;
        return ShouldDefend(expectedLoss, minExpectedLoss);
    }

    /// <summary>
    /// Returns the interceptors wanted for a threat in the context of a wave: when the wave is as
    /// large as the ready launchers (or the price is unreliable), every threat gets one interceptor
    /// so the limited ammunition is spread over the whole wave instead of doubling up on one TBM.
    /// </summary>
    internal static int WaveBudget(int threats, int readyLaunchers, int perThreat, int maxPerThreat,
        float expectedLoss, bool nuclear, bool reliable, float highValueLoss)
    {
        int budget = BudgetFor(perThreat, maxPerThreat, expectedLoss, nuclear, reliable, highValueLoss);
        if (budget <= 1) return budget;
        if (!reliable) return 1;
        if (threats >= Math.Max(readyLaunchers, 1)) return 1;
        return budget;
    }

    /// <summary>
    /// Returns the interceptors wanted for a threat given the reliability of its price: an
    /// unreliable price keeps the baseline budget, a reliable one escalates on high value or nuclear.
    /// </summary>
    internal static int BudgetFor(int perThreat, int maxPerThreat, float expectedLoss, bool nuclear,
        bool reliable, float highValueLoss)
    {
        if (!reliable)
        {
            int baseBudget = TbmBudget(perThreat, maxPerThreat);
            int baseCap = Math.Max(maxPerThreat, 1);
            // A nuclear warhead still earns its extra interceptor; its yield is known without pricing.
            return nuclear && baseBudget < baseCap ? baseBudget + 1 : baseBudget;
        }
        return DesiredInterceptors(perThreat, maxPerThreat, expectedLoss, nuclear, highValueLoss);
    }

    /// <summary>Returns whether a station may fire without dropping below its ammunition reserve.</summary>
    internal static bool HasAmmoReserve(int ammo, int fullAmmo, float reserveFraction)
    {
        if (ammo <= 0) return false;
        float floor = Math.Max(reserveFraction, 0f) * Math.Max(fullAmmo, 0);
        return ammo > floor;
    }

    /// <summary>Returns whether this site may take on one more outstanding assignment.</summary>
    internal static bool WithinSiteCapacity(int assignedAtSite, int maxAssignmentsPerSite) =>
        assignedAtSite < Math.Max(maxAssignmentsPerSite, 1);

    /// <summary>Returns whether a site is close enough to the impact point to still engage the TBM.</summary>
    internal static bool WithinImpactRange(float impactDistance, float maxRange) =>
        impactDistance <= ImpactRangeFraction * maxRange;

    /// <summary>Orders threats by expected loss, highest first, breaking ties by id for a stable order.</summary>
    internal static void RankThreats(List<ThreatCandidate> threats)
    {
        if (threats == null) return;
        threats.Sort((left, right) =>
        {
            int byLoss = right.Loss.CompareTo(left.Loss);
            return byLoss != 0 ? byLoss : left.Id.CompareTo(right.Id);
        });
    }

    /// <summary>
    /// Returns the attacks needed against a TBM: the configured budget, never lower than the vanilla
    /// value, so a low-pK weapon keeps its higher requirement and a weak one is raised to the budget.
    /// </summary>
    internal static float AttacksNeededForTbm(float vanilla, int perThreat, int maxPerThreat) =>
        Math.Max(vanilla, TbmBudget(perThreat, maxPerThreat));

    /// <summary>Returns the attacks needed against a TBM whose expected loss and warhead are known.</summary>
    internal static float AttacksNeededForThreat(
        float vanilla, int perThreat, int maxPerThreat, float expectedLoss, bool nuclear, float highValueLoss) =>
        Math.Max(vanilla, DesiredInterceptors(perThreat, maxPerThreat, expectedLoss, nuclear, highValueLoss));

    /// <summary>
    /// Returns the shots already committed to a TBM: the faction tracking's launched missiles plus
    /// assigned attackers, or the battery's own inbound count when the tracking entry is missing.
    /// </summary>
    internal static int Committed(int trackingInbound, int trackingAttackers, int batteryInbound)
    {
        int total = trackingInbound + trackingAttackers;
        return Math.Max(total, batteryInbound);
    }

    /// <summary>Returns whether a battery may launch another interceptor at this TBM.</summary>
    internal static bool HasRedundancy(int committed, float attacksNeeded) => committed < attacksNeeded;

    /// <summary>
    /// Returns the value the intercept veto should weigh against the interceptor: the expected loss
    /// at the impact point, but never less than the aimed-at unit's own price, so feeding the
    /// expected loss in can never make the veto stricter than vanilla and stop every launcher.
    /// </summary>
    internal static float EffectiveVetoValue(float expectedLoss, float assetValue) =>
        Math.Max(expectedLoss, Math.Max(assetValue, 0f));

    /// <summary>
    /// Converts a global impact point into the scene frame the floating origin keeps transforms in
    /// (Datum.originPosition), so distances and Physics.Linecast compare like with like.
    /// </summary>
    internal static Vector3 ToLocal(GlobalPosition global, Vector3 originPosition) =>
        new Vector3(global.x + originPosition.x, global.y + originPosition.y, global.z + originPosition.z);

    /// <summary>
    /// Returns the launch aim point led to where the target will be after the warhead's fall time,
    /// clamping the target velocity the same way BallisticMissileGuidance does. An invalid fall
    /// time leaves the aim point unchanged.
    /// </summary>
    internal static GlobalPosition LeadAimPoint(GlobalPosition aim, Vector3 targetVelocity, float maxTargetSpeed, float fall)
    {
        if (fall <= 0f || float.IsNaN(fall) || float.IsInfinity(fall)) return aim;
        Vector3 velocity = Vector3.ClampMagnitude(targetVelocity, Math.Max(maxTargetSpeed, 0f));
        return new GlobalPosition(aim.x + velocity.x * fall, aim.y + velocity.y * fall, aim.z + velocity.z * fall);
    }
}
