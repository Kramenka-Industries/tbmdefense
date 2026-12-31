using System;
using System.Collections.Generic;
using System.Linq;

namespace TbmDefense;

/// <summary>Reports every defensive weapon and the units that carry it, so launcher filters start from measured values.</summary>
internal static class DefenseCatalogue
{
    /// <summary>Returns whether a weapon belongs in the dump: anything the game will point at an aircraft or missile.</summary>
    internal static bool IsDefensive(in RoleIdentity effectiveness) =>
        effectiveness.antiMissile > 0f || effectiveness.antiAir > 0f;

    /// <summary>Returns whether a weapon asset is defensive. Kept apart from the value check for offline tests.</summary>
    internal static bool IsDefensive(WeaponInfo info) => info != null && IsDefensive(info.effectiveness);

    /// <summary>Returns whether these values describe a TBM interceptor: anti-missile work done by a guided launcher.</summary>
    internal static bool LooksLikeTbmInterceptor(in RoleIdentity effectiveness, bool gun, bool missile) =>
        IsDefensive(effectiveness) && effectiveness.antiMissile > 0f && !gun && missile;

    /// <summary>Returns whether a weapon asset is a plausible TBM interceptor.</summary>
    internal static bool LooksLikeTbmInterceptor(WeaponInfo info) =>
        info != null && LooksLikeTbmInterceptor(info.effectiveness, info.gun, info.missile);

    /// <summary>Returns whether these values describe a launcher site that can reach a re-entering TBM.</summary>
    internal static bool IsTbmLauncher(in RoleIdentity effectiveness, bool gun, bool missile, float maxRange, float minRange) =>
        LooksLikeTbmInterceptor(effectiveness, gun, missile) && maxRange >= minRange;

    /// <summary>Returns whether a weapon asset qualifies as a TBM launcher site, not merely a short-range SAM.</summary>
    internal static bool IsTbmLauncher(WeaponInfo info, float minRange) =>
        info != null && IsTbmLauncher(info.effectiveness, info.gun, info.missile, info.targetRequirements.maxRange, minRange);

    /// <summary>Maps each defensive weapon to the units whose prefab mounts it, sorted by unit key.</summary>
    internal static Dictionary<WeaponInfo, SortedSet<string>> Carriers(Encyclopedia encyclopedia)
    {
        var carriers = new Dictionary<WeaponInfo, SortedSet<string>>();
        foreach (var definition in Definitions(encyclopedia))
        {
            if (definition?.unitPrefab == null) continue;
            var label = $"{definition.jsonKey}({definition.code})";
            foreach (var info in MountedInfos(definition))
            {
                if (!IsDefensive(info)) continue;
                if (!carriers.TryGetValue(info, out var units)) carriers[info] = units = new SortedSet<string>(StringComparer.Ordinal);
                units.Add(label);
            }
        }
        return carriers;
    }

    /// <summary>Formats one log line per defensive weapon, followed by weapons no unit prefab references.</summary>
    internal static IEnumerable<string> Describe(Encyclopedia encyclopedia)
    {
        var carriers = Carriers(encyclopedia);
        foreach (var pair in carriers.OrderBy(pair => pair.Key.weaponName, StringComparer.Ordinal))
        {
            yield return Line(pair.Key, string.Join(", ", pair.Value));
        }
        foreach (var mount in encyclopedia.weaponMounts ?? new List<WeaponMount>())
        {
            if (mount?.info == null || !IsDefensive(mount.info) || carriers.ContainsKey(mount.info)) continue;
            yield return Line(mount.info, $"unreferenced mount {mount.jsonKey}({mount.mountName}), ammo={mount.ammo}");
        }
        foreach (var line in DescribeWarheads(encyclopedia)) yield return line;
    }

    /// <summary>Returns whether a missile definition flies a ballistic profile, ignoring its warhead.</summary>
    internal static bool IsBallisticMissile(MissileDefinition definition) =>
        definition?.unitPrefab != null && definition.unitPrefab.GetComponent<BallisticMissileGuidance>() != null;

    /// <summary>Formats one line per ballistic missile, giving the yields and radii the valuation uses.</summary>
    internal static IEnumerable<string> DescribeWarheads(Encyclopedia encyclopedia)
    {
        foreach (var definition in encyclopedia.missiles ?? new List<MissileDefinition>())
        {
            if (!IsBallisticMissile(definition)) continue;
            var missile = definition.unitPrefab.GetComponent<Missile>();
            var yield = missile.GetYield();
            yield return $"tbm {definition.unitName}({definition.jsonKey}): yield={yield:F0} " +
                $"payloadValue={definition.value:F2} tolerance={definition.damageTolerance:F1} tier={definition.armorTier:F1} " +
                $"lethalRadius={BlastModel.LethalRadius(yield):F0}m fragmentRange={BlastModel.FragmentRange(yield):F0}m " +
                $"nuclear={yield >= BlastModel.NuclearYield}";
        }
    }

    /// <summary>Formats the numbers the coordination policy depends on, so tuning needs no source reading.</summary>
    private static string Line(WeaponInfo info, string carriers)
    {
        var requirements = info.targetRequirements;
        var kind = LooksLikeTbmInterceptor(info) ? "interceptor" : "defensive";
        return $"{kind} {info.weaponName}: pK={info.pK:F2} cost={info.costPerRound:F2} " +
            $"antiAir={info.effectiveness.antiAir:F2} antiMissile={info.effectiveness.antiMissile:F2} " +
            $"range={requirements.minRange:F0}-{requirements.maxRange:F0}m alt<{requirements.maxAltitude:F0}m " +
            $"speed<{requirements.maxSpeed:F0} pK-tier={info.armorTierEffectiveness:F1} " +
            $"missile={info.missile} gun={info.gun} energy={info.energy} nuclear={info.nuclear} " +
            $"carried by: {carriers}";
    }

    private static IEnumerable<UnitDefinition> Definitions(Encyclopedia encyclopedia)
    {
        foreach (var definition in encyclopedia.aircraft ?? new List<AircraftDefinition>()) yield return definition;
        foreach (var definition in encyclopedia.vehicles ?? new List<VehicleDefinition>()) yield return definition;
        foreach (var definition in encyclopedia.buildings ?? new List<BuildingDefinition>()) yield return definition;
        foreach (var definition in encyclopedia.ships ?? new List<ShipDefinition>()) yield return definition;
        foreach (var definition in encyclopedia.otherUnits ?? new List<UnitDefinition>()) yield return definition;
    }

    /// <summary>Collects prefab weapon infos, adding aircraft mounts that only exist as hardpoint options.</summary>
    private static IEnumerable<WeaponInfo> MountedInfos(UnitDefinition definition)
    {
        var seen = new HashSet<WeaponInfo>();
        foreach (var weapon in definition.unitPrefab.GetComponentsInChildren<Weapon>(true))
        {
            if (weapon?.info != null && seen.Add(weapon.info)) yield return weapon.info;
        }
        if (definition.unitPrefab.GetComponent<Aircraft>() is not { weaponManager: not null } aircraft) yield break;
        foreach (var set in aircraft.weaponManager.hardpointSets ?? Array.Empty<HardpointSet>())
        {
            if (set?.weaponOptions == null) continue;
            foreach (var option in set.weaponOptions)
            {
                if (option?.info != null && seen.Add(option.info)) yield return option.info;
            }
        }
    }
}
