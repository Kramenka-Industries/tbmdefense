using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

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

    /// <summary>Returns whether this station has a TBM launcher and may fire without breaking its reserve.</summary>
    internal static bool CanFire(WeaponStation station, float launcherMinRange)
    {
        if (station?.WeaponInfo == null || station.OwnerUnit is Aircraft) return false;
        if (!DefenseCatalogue.IsTbmLauncher(station.WeaponInfo, launcherMinRange)) return false;
        if (station.Reloading) return false;
        if (!DefensePolicy.HasAmmoReserve(station.Ammo, station.FullAmmo, TbmDefensePlugin.ReserveAmmoFraction)) return false;
        return station.Turrets != null && station.Turrets.Count > 0;
    }

    /// <summary>Returns whether this turret is live, not stowed, and its firing cones admit the TBM.</summary>
    internal static bool TurretCanAim(Turret turret, Unit threat)
    {
        if (turret == null || threat == null) return false;
        if (HookTargets.TurretDisabled?.GetValue(turret) is bool disabled && disabled) return false;
        if (HookTargets.TurretStowed?.GetValue(turret) is bool stowed && stowed) return false;
        if (HookTargets.FiringCones?.GetValue(turret) is not FiringCone[] cones || cones.Length == 0) return true;
        Vector3 toTarget = threat.transform.position - turret.transform.position;
        return FiringConeChecker.VectorWithinFiringCones(cones, toTarget, out _);
    }

    /// <summary>
    /// Applies the coordinator's decision to one opportunity: a launcher outside the current window
    /// scores zero, and the preferred launcher gets a dominant score so the game's own turret and
    /// fire-control scoring pick the designated TBM over nearer cheaper ones. Range, altitude,
    /// speed, armour and viability checks already ran inside AnalyzeTarget.
    /// </summary>
    internal static void AfterAnalyzeTarget(WeaponStation weaponStation, Unit analyzer, TrackingInfo trackingInfo, ref OpportunityThreat __result)
    {
        if (probing || __result.opportunity <= 0f || !TbmDefensePlugin.DefenseActive) return;
        try
        {
            if (analyzer == null || analyzer is Aircraft) return;
            if (!IsLauncherStation(weaponStation)) return;
            if (trackingInfo == null || !trackingInfo.TryGetUnit(out var target)) return;
            if (target is not Missile) return;
            uint threat = target.persistentID.Id;
            uint site = SiteId(weaponStation, analyzer);
            if (!CanFire(weaponStation, TbmDefensePlugin.LauncherMinRange))
            {
                // Never fire below the reserve, even when vanilla scoring would.
                __result = new OpportunityThreat(0f, __result.threat);
                return;
            }
            if (DefenseCoordinator.Blocks(threat, site))
            {
                // Not this launcher's turn: no opportunity, so turrets and fire control look elsewhere.
                __result = new OpportunityThreat(0f, __result.threat);
                DefenseLog.Trace?.Invoke($"hold {site} on {threat}");
                return;
            }
            if (DefenseCoordinator.Preferred(threat, site))
            {
                // Dominant score so this TBM wins the game's own candidate ranking; the expected
                // loss breaks ties between several threats preferred to the same launcher.
                float loss = DefenseValuation.TryGetPrice(target, out var price) ? Math.Max(price.Loss, 0f) : 0f;
                __result = new OpportunityThreat(PreferredScore + loss, __result.threat);
                DefenseLog.Trace?.Invoke($"prefer {site} on {threat}");
            }
        }
        catch (Exception error)
        {
            DefenseLog.WarnOnce(error);
        }
    }

    // Large enough to beat any vanilla opportunity (which scales with a distance Lerp of 0..1 and a
    // value factor of 1 + sqrt(value) * 0.01) without overflowing the threat factor.
    private const float PreferredScore = 1e4f;

    private static uint SiteId(WeaponStation station, Unit analyzer) =>
        station.OwnerUnit != null ? station.OwnerUnit.persistentID.Id : analyzer.persistentID.Id;

    /// <summary>
    /// Invokes the game's own ChooseTarget on the launchers of the newly preferred site, so the
    /// designation is acted on at once instead of waiting for the 2 s assessment interval.
    /// Fire-control turrets are skipped: their targeting belongs to FireControl's salvo planner.
    /// </summary>
    internal static void Nudge(uint siteId, uint threatId)
    {
        if (!TbmDefensePlugin.DefenseActive) return;
        try
        {
            if (!UnitRegistry.TryGetUnit(new PersistentID { Id = siteId }, out var site) || site == null) return;
            var choose = HookTargets.ChooseTarget();
            if (choose == null) return;
            if (site.weaponStations == null) return;
            foreach (var station in site.weaponStations)
            {
                if (!CanFire(station, TbmDefensePlugin.LauncherMinRange)) continue;
                foreach (var turret in station.Turrets)
                {
                    if (turret == null) continue;
                    if (HookTargets.TargetAcquisitionMode?.GetValue(turret)?.ToString() == "fireControl") continue;
                    choose.Invoke(turret, new object[] { false });
                }
            }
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
            if (!CanFire(__instance.GetWeaponStation(), TbmDefensePlugin.LauncherMinRange)) return;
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
