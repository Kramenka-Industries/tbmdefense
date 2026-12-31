using System;

namespace TbmDefense;

/// <summary>Pure redundancy policy for a TBM engagement, kept free of Unity types for offline tests.</summary>
internal static class DefensePolicy
{
    /// <summary>Clamps the configured per-threat interceptor count into a usable budget (at least one).</summary>
    internal static int TbmBudget(int perThreat, int maxPerThreat)
    {
        int cap = Math.Max(maxPerThreat, 1);
        return Math.Clamp(perThreat, 1, cap);
    }

    /// <summary>
    /// Returns the attacks needed against a TBM: the configured budget, never lower than the vanilla
    /// value, so a low-pK weapon keeps its higher requirement and a weak one is raised to the budget.
    /// </summary>
    internal static float AttacksNeededForTbm(float vanilla, int perThreat, int maxPerThreat) =>
        Math.Max(vanilla, TbmBudget(perThreat, maxPerThreat));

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
}
