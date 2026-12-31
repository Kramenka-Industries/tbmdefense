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
    [ThreadStatic] private static bool probing;

    // The previous assignment must not veto other candidates during reassessment.
    internal static float ScoreWithoutHold(WeaponStation station, Unit site, TrackingInfo track, out bool waiting)
    {
        bool previous = probing;
        probing = true;
        try { return CombatAI.AnalyzeTarget(station, site, track, out waiting, 0f, -1f, 1f).opportunity; }
        finally { probing = previous; }
    }

    /// <summary>
    /// Postfix on CombatAI.AnalyzeTarget: zero the opportunity for a TBM launcher outside the
    /// coordinator's current window, so the nearest site engages first and others join only when
    /// the window widens.
    /// </summary>
    internal static void AfterAnalyzeTarget(WeaponStation weaponStation, Unit analyzer, TrackingInfo trackingInfo, ref OpportunityThreat __result)
    {
        if (probing || __result.opportunity <= 0f || !TbmDefensePlugin.DefenseActive) return;
        try
        {
            if (analyzer == null || analyzer is Aircraft) return;
            if (!IsLauncherStation(weaponStation)) return;
            if (trackingInfo == null || !trackingInfo.TryGetUnit(out var target)) return;
            var site = weaponStation.OwnerUnit != null ? weaponStation.OwnerUnit : analyzer;
            if (target is not Missile || !DefenseCoordinator.Blocks(target.persistentID.Id, site.persistentID.Id)) return;
            // Not this site's turn: no opportunity, so turrets and fire control look elsewhere.
            __result = new OpportunityThreat(0f, __result.threat);
            DefenseLog.Trace?.Invoke($"hold {site.persistentID} on {target.persistentID}");
        }
        catch (Exception error)
        {
            DefenseLog.WarnOnce(error);
        }
    }

    /// <summary>
    /// Prefix on Turret.ChooseTarget: re-add the TBM assigned to this site before the game
    /// scores its candidates, so the 2 s potentialTargets clear cannot drop the designation.
    /// </summary>
    internal static void BeforeChooseTarget(Turret __instance)
    {
        if (!TbmDefensePlugin.DefenseActive) return;
        try
        {
            var unit = __instance.GetAttachedUnit();
            if (unit == null || unit is Aircraft) return;
            if (!IsLauncherStation(__instance.GetWeaponStation())) return;
            var hq = unit.NetworkHQ;
            if (hq?.trackingDatabase == null) return;
            var threats = DefenseCoordinator.EligibleThreatsFor(unit.persistentID.Id);
            if (threats.Count == 0) return;
            var potential = HookTargets.PotentialTargets?.GetValue(__instance) as List<Unit>;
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
            DefenseLog.WarnOnce(error);
        }
    }

    /// <summary>
    /// Postfix on FireControlTarget's constructor: one round per site per salvo against a TBM,
    /// so a battery's salvo cannot spend the whole redundancy budget by itself.
    /// </summary>
    internal static void AfterFireControlTarget(object __instance, TrackingInfo trackingInfo, WeaponStation weaponStation)
    {
        if (!TbmDefensePlugin.DefenseActive || __instance == null || trackingInfo == null) return;
        try
        {
            if (!IsLauncherStation(weaponStation) || !trackingInfo.TryGetUnit(out var target) || !DefenseRedundancy.IsIncomingTbm(target)) return;
            var field = HookTargets.ShotsRequired;
            if (field == null) return;
            if (field.GetValue(__instance) is not float required || required <= 1f) return;
            field.SetValue(__instance, 1f);
        }
        catch (Exception error)
        {
            DefenseLog.WarnOnce(error);
        }
    }

    internal static bool IsLauncherStation(WeaponStation station) =>
        station != null && station.OwnerUnit is not Aircraft &&
        DefenseCatalogue.IsTbmLauncher(station.WeaponInfo, TbmDefensePlugin.LauncherMinRange);
}
