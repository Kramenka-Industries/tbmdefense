using System;
using System.Collections.Generic;

namespace TbmDefense;

/// <summary>
/// Phase 3 injection: only the site the coordinator named may score a TBM, and that site keeps
/// the TBM in its candidate list through the game's own targeting path.
/// </summary>
/// <remarks>
/// Every hook is optional and falls back to vanilla on error or version drift. Nothing here
/// fires a weapon: the game still decides when and how to shoot.
/// </remarks>
internal static class DefenseInjection
{
    private static bool warned;

    /// <summary>
    /// Postfix on CombatAI.AnalyzeTarget: zero the opportunity for a TBM launcher that the
    /// coordinator did not name, so only the nearest site engages while its turn is open.
    /// </summary>
    internal static void AfterAnalyzeTarget(WeaponStation weaponStation, Unit analyzer, TrackingInfo trackingInfo, ref OpportunityThreat __result)
    {
        if (!TbmDefensePlugin.Phase2Active) return;
        try
        {
            if (analyzer == null || analyzer is Aircraft) return;
            if (!IsLauncherStation(weaponStation)) return;
            if (trackingInfo == null || !trackingInfo.TryGetUnit(out var target)) return;
            if (!DefenseRedundancy.IsIncomingTbm(target)) return;
            if (!DefenseCoordinator.TryGetEligible(target.persistentID.Id, out uint eligible)) return;
            if (eligible == analyzer.persistentID.Id) return;
            // Not this site's turn: no opportunity, so turrets and fire control look elsewhere.
            __result = new OpportunityThreat(0f, __result.threat);
            DefenseLog.Trace?.Invoke($"hold {analyzer.persistentID} on {target.persistentID}, eligible is #{eligible}");
        }
        catch (Exception error)
        {
            Warn(error);
        }
    }

    /// <summary>
    /// Prefix on Turret.ChooseTarget: re-add the TBM assigned to this site before the game
    /// scores its candidates, so the 2 s potentialTargets clear cannot drop the designation.
    /// </summary>
    internal static void BeforeChooseTarget(Turret __instance)
    {
        if (!TbmDefensePlugin.Phase2Active) return;
        try
        {
            var unit = __instance.GetAttachedUnit();
            if (unit == null || unit is Aircraft) return;
            if (!IsLauncherStation(__instance.GetWeaponStation())) return;
            var hq = unit.NetworkHQ;
            if (hq?.trackingDatabase == null) return;
            var threats = DefenseCoordinator.EligibleThreatsFor(unit.persistentID.Id);
            if (threats.Count == 0) return;
            var potential = HookTargets.PotentialTargets()?.GetValue(__instance) as List<Unit>;
            if (potential == null) return;
            foreach (uint threatId in threats)
            {
                if (!hq.trackingDatabase.TryGetValue(new PersistentID { Id = threatId }, out var track) || track == null) continue;
                if (!track.Observed()) continue;
                if (!track.TryGetUnit(out var threat) || threat == null || threat.disabled) continue;
                if (!DefenseRedundancy.IsIncomingTbm(threat)) continue;
                if (!potential.Contains(threat)) potential.Add(threat);
            }
        }
        catch (Exception error)
        {
            Warn(error);
        }
    }

    /// <summary>
    /// Postfix on FireControlTarget's constructor: one round per site per salvo against a TBM,
    /// so a battery's salvo cannot spend the whole redundancy budget by itself.
    /// </summary>
    internal static void AfterFireControlTarget(object __instance, TrackingInfo trackingInfo)
    {
        if (!TbmDefensePlugin.Phase2Active || __instance == null || trackingInfo == null) return;
        try
        {
            if (!trackingInfo.TryGetUnit(out var target) || !DefenseRedundancy.IsIncomingTbm(target)) return;
            var field = HookTargets.ShotsRequired();
            if (field == null) return;
            if (field.GetValue(__instance) is not float required || required <= 1f) return;
            field.SetValue(__instance, 1f);
        }
        catch (Exception error)
        {
            Warn(error);
        }
    }

    private static bool IsLauncherStation(WeaponStation station) =>
        station?.WeaponInfo != null &&
        DefenseCatalogue.IsTbmLauncher(station.WeaponInfo, TbmDefensePlugin.LauncherMinRange);

    private static void Warn(Exception error)
    {
        if (warned) return;
        warned = true;
        DefenseLog.Warning?.Invoke("Injection patch failed, falling back to vanilla: " + error.Message);
    }
}
