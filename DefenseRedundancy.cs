using System;
using System.Collections.Generic;

namespace TbmDefense;

/// <summary>Phase 2: raises the attacks needed against a TBM and keeps a battery on target while under budget.</summary>
/// <remarks>
/// CalcAttacksNeeded feeds CombatAI.AnalyzeTarget, FireControl.HQTargetAssessment,
/// FireControlTarget.shotsRequired and the salvo planner, so one raised value lifts the
/// "already handled" veto everywhere. TargetHasInboundMissiles then compares the total
/// committed shots at the TBM (launched plus assigned) with that budget, so a battery
/// does not drop a TBM it just launched at and cannot overshoot the budget between salvos.
/// Both patches are inert while DryRun is set, so vanilla can be compared in the same session.
/// </remarks>
internal static class DefenseRedundancy
{
    // A missile's guidance component is fixed for its lifetime. Weak keys allow destroyed units to leave the cache.
    // Last traced attacks-needed value per threat, so Trace only logs an actual change.
    private static readonly Dictionary<uint, float> traced = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Missile, object> guidance = new();
    private static readonly object ballistic = new();
    private static readonly object other = new();

    /// <summary>Returns whether a unit is an incoming ballistic missile.</summary>
    internal static bool IsIncomingTbm(Unit unit) =>
        unit is Missile missile && guidance.GetValue(missile, static m =>
            m.GetComponent<BallisticMissileGuidance>() != null ? ballistic : other) == ballistic;

    /// <summary>Postfix: raise the attacks needed for a TBM to the redundancy budget, never below vanilla.</summary>
    internal static void CalcAttacksNeeded(WeaponInfo __instance, Unit target, ref float __result)
    {
        if (target is not Missile || !TbmDefensePlugin.DefenseActive) return;
        try
        {
            if (!DefenseCatalogue.IsTbmLauncher(__instance, TbmDefensePlugin.LauncherMinRange) || !IsIncomingTbm(target)) return;
            // Below the expected-loss floor the TBM keeps vanilla single-shot behaviour.
            if (!DefenseValuation.IsWorthDefending(target)) return;
            float vanilla = __result;
            if (DefenseValuation.TryGetPrice(target, out var price))
            {
                // An unreliable price keeps the baseline budget instead of escalating.
                int budget = DefensePolicy.BudgetFor(
                    TbmDefensePlugin.InterceptorsPerThreat, TbmDefensePlugin.MaxInterceptorsPerThreat,
                    price.Loss, price.Nuclear, DefenseValuation.IsReliable(price), TbmDefensePlugin.HighValueLoss);
                __result = Math.Max(vanilla, budget);
            }
            else
            {
                __result = DefensePolicy.AttacksNeededForTbm(vanilla,
                    TbmDefensePlugin.InterceptorsPerThreat, TbmDefensePlugin.MaxInterceptorsPerThreat);
            }
            if (DefenseLog.Trace != null && __result != vanilla && Changed(target.persistentID.Id, __result))
                DefenseLog.Trace?.Invoke($"attacks needed for {target.persistentID}: {vanilla:F2} -> {__result:F2}");
        }
        catch (Exception error)
        {
            DefenseLog.WarnOnce(error);
        }
    }

    /// <summary>Returns whether the traced value for this threat changed, recording the new one.</summary>
    private static bool Changed(uint threatId, float value)
    {
        if (traced.TryGetValue(threatId, out float previous) && previous == value) return false;
        traced[threatId] = value;
        return true;
    }

    /// <summary>Clears the trace cache when the plugin unloads or a level changes.</summary>
    internal static void Reset()
    {
        traced.Clear();
    }

    /// <summary>
    /// Prefix: answer whether the battery must treat this TBM as already handled. With budget
    /// left it answers no so the battery keeps engaging; with the budget spent it answers yes.
    /// An unreadable FireControl or an error falls back to the vanilla method.
    /// </summary>
    internal static bool TargetHasInboundMissiles(FireControl __instance, Unit target, ref bool __result)
    {
        if (target is not Missile || !TbmDefensePlugin.DefenseActive || __instance == null) return true;
        try
        {
            if (!IsIncomingTbm(target)) return true;
            // Below the expected-loss floor the TBM keeps vanilla single-shot behaviour.
            if (!DefenseValuation.IsWorthDefending(target)) return true;
            var stations = HookTargets.SubscribedWeaponStations?.GetValue(__instance) as List<WeaponStation>;
            // HQTargetAssessment scores the whole salvo with its first station.
            if (stations == null || stations.Count == 0 || !DefenseInjection.IsLauncherStation(stations[0])) return true;
            if (HookTargets.CurrentMissiles?.GetValue(__instance) is not List<Missile> missiles ||
                HookTargets.AttachedUnit?.GetValue(__instance) is not Unit attached || attached == null) return true;

            float needed = stations[0].WeaponInfo.CalcAttacksNeeded(target);
            int own = 0;
            foreach (var missile in missiles)
            {
                if (missile != null && missile.targetID == target.persistentID) own++;
            }
            TrackingInfo track = null;
            var hq = attached.NetworkHQ;
            if (hq != null && hq.trackingDatabase != null) hq.trackingDatabase.TryGetValue(target.persistentID, out track);
            int committed = track == null
                ? DefensePolicy.Committed(0, 0, own)
                : DefensePolicy.Committed(track.missileAttacks, track.attackers, own);

            bool allow = DefensePolicy.HasRedundancy(committed, needed);
            DefenseLog.Trace?.Invoke($"site battery {(allow ? "may engage" : "holds")} {target.persistentID}: " +
                $"committed={committed} budget={needed:F2}");
            __result = !allow;
            return false;
        }
        catch (Exception error)
        {
            DefenseLog.WarnOnce(error);
            return true;
        }
    }
}
