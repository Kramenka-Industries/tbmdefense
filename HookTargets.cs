using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DefenseTests")]

namespace TbmDefense;

/// <summary>Names the game members later phases patch, so a game update degrades to vanilla instead of throwing.</summary>
internal static class HookTargets
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>Returns the planned patch target and its resolved method, or null when the game moved it.</summary>
    internal static IEnumerable<(string Name, MethodBase Method)> Resolve()
    {
        yield return ("Turret.ChooseTarget", ChooseTarget());
        yield return ("Turret.SetTarget", Find(typeof(Turret), "SetTarget", AnyInstance, typeof(PersistentID), typeof(byte)));
        yield return ("CombatAI.AnalyzeTarget", AnalyzeTarget());
        yield return ("WeaponInfo.CalcAttacksNeeded", CalcAttacksNeeded());
        yield return ("FireControl.HQTargetAssessment", Find(typeof(FireControl), "HQTargetAssessment", AnyInstance));
        yield return ("FireControl.TargetHasInboundMissiles", TargetHasInboundMissiles());
        yield return ("FireControl.DistributeTurretTargets", Find(typeof(FireControl), "DistributeTurretTargets", AnyInstance));
        yield return ("FireControlTarget..ctor", FireControlTargetCtor());
        yield return ("BallisticMissileGuidance.Initialize", BallisticMissileInitialize());
        yield return ("Missile.InterceptPriority", InterceptPriority());
        yield return ("Missile.Detonate", Detonate());
        yield return ("ShipAI.AssessHQTargets", Find(typeof(ShipAI), "AssessHQTargets", AnyInstance));
        yield return ("Encyclopedia.AfterLoad", Find(typeof(Encyclopedia), "AfterLoad", AnyInstance));
    }

    /// <summary>Returns the private fields the mod reads, or null when the game moved them.</summary>
    internal static IEnumerable<(string Name, FieldInfo Field)> ResolveFields()
    {
        yield return ("Turret.fireControl", TurretController);
        yield return ("Turret.firingCones", FiringCones);
        yield return ("Turret.stowed", TurretStowed);
        yield return ("Turret.disabled", TurretDisabled);
        yield return ("FireControl.turrets", RegisteredTurrets);
        yield return ("Turret.potentialTargets", PotentialTargets);
        yield return ("Turret.targetAcquisitionMode", TargetAcquisitionMode);
        yield return ("FireControl.currentMissiles", CurrentMissiles);
        yield return ("FireControl.subscribedWeaponStations", SubscribedWeaponStations);
        yield return ("FireControl.attachedUnit", AttachedUnit);
        yield return ("FireControlTarget.shotsRequired", ShotsRequired);
        yield return ("BallisticMissileGuidance.knownPos", KnownPos);
        yield return ("BallisticMissileGuidance.maxTargetSpeed", GuidanceMaxTargetSpeed);
        yield return ("MissileSeeker.missile", SeekerMissile);
        yield return ("UnitPart.criticalPart", PartCritical);
    }

    /// <summary>Returns Turret.ChooseTarget(bool), the Phase 3 candidate-injection target.</summary>
    internal static MethodInfo ChooseTarget() => Find(typeof(Turret), "ChooseTarget", AnyInstance, typeof(bool));

    /// <summary>Returns CombatAI.AnalyzeTarget(...), the Phase 3 opportunity-gating target.</summary>
    internal static MethodInfo AnalyzeTarget() => Find(typeof(CombatAI), "AnalyzeTarget", AnyStatic,
        typeof(WeaponStation), typeof(Unit), typeof(TrackingInfo), typeof(bool).MakeByRefType(),
        typeof(float), typeof(float), typeof(float));

    /// <summary>Returns WeaponInfo.CalcAttacksNeeded(Unit), the Phase 2 patch target.</summary>
    internal static MethodInfo CalcAttacksNeeded() => Find(typeof(WeaponInfo), "CalcAttacksNeeded", AnyInstance, typeof(Unit));

    /// <summary>Returns FireControl.TargetHasInboundMissiles(Unit), the Phase 2 prefix target.</summary>
    internal static MethodInfo TargetHasInboundMissiles() => Find(typeof(FireControl), "TargetHasInboundMissiles", AnyInstance, typeof(Unit));

    /// <summary>Returns BallisticMissileGuidance.Initialize, where the aim point is fixed at launch.</summary>
    internal static MethodInfo BallisticMissileInitialize() =>
        Find(typeof(BallisticMissileGuidance), "Initialize", AnyInstance, typeof(Unit), typeof(GlobalPosition));

    /// <summary>Returns Missile.InterceptPriority, whose value veto the valuation feeds.</summary>
    internal static MethodInfo InterceptPriority() =>
        Find(typeof(Missile), "InterceptPriority", AnyInstance, typeof(Unit), typeof(float), typeof(float));

    /// <summary>Returns Missile.Detonate, which marks an impact as opposed to an interception.</summary>
    internal static MethodInfo Detonate() =>
        Find(typeof(Missile), "Detonate", AnyInstance, typeof(Vector3), typeof(bool), typeof(bool));

    internal static readonly FieldInfo TurretController = FindField(typeof(Turret), "fireControl");
    internal static readonly FieldInfo FiringCones = FindField(typeof(Turret), "firingCones");
    internal static readonly FieldInfo TurretStowed = FindField(typeof(Turret), "stowed");
    internal static readonly FieldInfo TurretDisabled = FindField(typeof(Turret), "disabled");
    internal static readonly FieldInfo RegisteredTurrets = FindField(typeof(FireControl), "turrets");

    /// <summary>Returns Turret.potentialTargets, the list ChooseTarget clears every assessment interval.</summary>
    internal static readonly FieldInfo PotentialTargets = FindField(typeof(Turret), "potentialTargets");

    /// <summary>Returns Turret.targetAcquisitionMode, which decides whether potentialTargets is used.</summary>
    internal static readonly FieldInfo TargetAcquisitionMode = FindField(typeof(Turret), "targetAcquisitionMode");

    /// <summary>Returns FireControl.currentMissiles, the battery's own launched missiles.</summary>
    internal static readonly FieldInfo CurrentMissiles = FindField(typeof(FireControl), "currentMissiles");

    /// <summary>Returns FireControl.subscribedWeaponStations, the stations the battery plans salvos for.</summary>
    internal static readonly FieldInfo SubscribedWeaponStations = FindField(typeof(FireControl), "subscribedWeaponStations");

    /// <summary>Returns FireControl.attachedUnit, the battery's owning unit and its faction HQ.</summary>
    internal static readonly FieldInfo AttachedUnit = FindField(typeof(FireControl), "attachedUnit");

    /// <summary>Returns the constructor of FireControl's private per-target salvo entry.</summary>
    internal static ConstructorInfo FireControlTargetCtor() =>
        FireControlTargetType()?.GetConstructor(AnyInstance, null,
            new[] { typeof(OpportunityThreat), typeof(TrackingInfo), typeof(WeaponStation) }, null);

    /// <summary>Returns FireControlTarget.shotsRequired, the shots its salvo plans for the target.</summary>
    internal static readonly FieldInfo ShotsRequired = FireControlTargetType()?.GetField("shotsRequired", AnyInstance);

    /// <summary>Returns BallisticMissileGuidance.knownPos, the launch-time aim point.</summary>
    internal static readonly FieldInfo KnownPos = FindField(typeof(BallisticMissileGuidance), "knownPos");

    /// <summary>Returns BallisticMissileGuidance.maxTargetSpeed, the lead velocity clamp the game uses.</summary>
    internal static readonly FieldInfo GuidanceMaxTargetSpeed = FindField(typeof(BallisticMissileGuidance), "maxTargetSpeed");

    /// <summary>Returns MissileSeeker.missile, the seeker's owning missile.</summary>
    internal static readonly FieldInfo SeekerMissile = FindField(typeof(MissileSeeker), "missile");

    /// <summary>Returns UnitPart.criticalPart, which marks the parts whose loss disables the unit.</summary>
    internal static readonly FieldInfo PartCritical = FindField(typeof(UnitPart), "criticalPart");

    private static Type FireControlTargetType() =>
        typeof(FireControl).GetNestedType("FireControlTarget", AnyInstance);

    /// <summary>Returns the names that did not resolve, empty when the game still matches the plan.</summary>
    internal static IReadOnlyList<string> Missing() =>
        Resolve().Where(target => target.Method == null).Select(target => target.Name)
            .Concat(ResolveFields().Where(target => target.Field == null).Select(target => target.Name))
            .ToList();

    /// <summary>Returns one log line per planned target, marking the ones the game no longer provides.</summary>
    internal static IEnumerable<string> Describe() =>
        Resolve().Select(target => $"hook {target.Name}: {(target.Method == null ? "missing" : "found")}")
            .Concat(ResolveFields().Select(target => $"field {target.Name}: {(target.Field == null ? "missing" : "found")}"));

    private static MethodInfo Find(Type type, string name, BindingFlags flags, params Type[] parameters) =>
        type.GetMethod(name, flags, null, parameters, null);

    private static FieldInfo FindField(Type type, string name) => type.GetField(name, AnyInstance);
}
