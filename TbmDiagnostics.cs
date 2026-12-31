using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace TbmDefense;

/// <summary>Runs the server-only Phase 1 diagnosis; it never changes targeting.</summary>
/// <remarks>
/// BepInEx writes each log line synchronously on the main thread, so the pass is change-driven:
/// a TBM or site line is emitted only when its discrete gate state changes, and a per-tick line
/// budget bounds even a large salvo. A steady battlefield logs nothing.
/// </remarks>
internal static class TbmDiagnostics
{
    private const float IntervalSeconds = 1f;
    // Keep "last seen in potentialTargets" long enough to explain a clear across several assessments.
    private const float PotentialTargetsWindow = 60f;
    // Maximum lines per tick; a suppressed transition is retried on the next tick.
    private const int LinesPerTick = 80;

    private static List<Unit> Sites => DefenseCoordinator.Sites;
    private static List<Missile> Threats => DefenseCoordinator.Threats;
    // Last emitted state per (threat, site, station) and per threat, so steady state logs nothing.
    private static readonly Dictionary<(uint Threat, uint Site, byte Station), GateSignature> siteStates = new();
    private static readonly Dictionary<uint, (uint Target, double Yield, double Loss)> threatStates = new();
    private static readonly HashSet<uint> activeThreats = new();
    private static readonly HashSet<uint> activeSites = new();
    private static readonly List<uint> staleThreats = new();
    private static readonly List<(uint Threat, uint Site, byte Station)> staleStations = new();
    private static readonly Dictionary<(int Turret, uint Threat), float> potentialSeen = new();
    private static readonly List<(int Turret, uint Threat)> stalePotential = new();
    private static float nextPass;
    private static float launcherMinRange;
    private static int lineBudget;
    private static bool announced;
    private static bool reflectionChecked;
    private static bool reflectionWarned;
    private static FieldInfo potentialTargetsField;
    private static FieldInfo acquisitionModeField;

    /// <summary>Clears cached observations when the plugin unloads or a new level starts.</summary>
    internal static void Reset()
    {
        siteStates.Clear();
        threatStates.Clear();
        activeThreats.Clear();
        activeSites.Clear();
        staleThreats.Clear();
        staleStations.Clear();
        potentialSeen.Clear();
        stalePotential.Clear();
        nextPass = 0f;
        launcherMinRange = 0f;
        lineBudget = 0;
        announced = false;
        reflectionChecked = false;
        reflectionWarned = false;
        potentialTargetsField = null;
        acquisitionModeField = null;
    }

    /// <summary>Collects and logs the Phase 1 gate diagnosis on the server at most once per second.</summary>
    internal static void Tick(float now, bool dryRun, float minimumRange)
    {
        if (now < nextPass || DefenseLog.Info == null) return;
        nextPass = now + IntervalSeconds;
        EnsureReflection();
        launcherMinRange = minimumRange;
        PrunePotentialSeen(now);
        activeThreats.Clear();
        activeSites.Clear();
        foreach (var threat in Threats) activeThreats.Add(threat.persistentID.Id);
        foreach (var site in Sites) activeSites.Add(site.persistentID.Id);
        if (Threats.Count == 0)
        {
            PruneStates();
            return;
        }
        if (!announced)
        {
            announced = true;
            DefenseLog.Info?.Invoke($"Phase 1 diagnosis active (dryRun={dryRun})");
        }
        lineBudget = LinesPerTick;
        foreach (var threat in Threats) Report(threat, now);
        PruneStates();
    }

    /// <summary>Resolves the private turret members once and degrades to partial output if they moved.</summary>
    private static void EnsureReflection()
    {
        if (reflectionChecked) return;
        reflectionChecked = true;
        potentialTargetsField = HookTargets.PotentialTargets;
        acquisitionModeField = HookTargets.TargetAcquisitionMode;
        if (potentialTargetsField != null && acquisitionModeField != null) return;
        if (reflectionWarned) return;
        reflectionWarned = true;
        var missing = new List<string>();
        if (potentialTargetsField == null) missing.Add("Turret.potentialTargets");
        if (acquisitionModeField == null) missing.Add("Turret.targetAcquisitionMode");
        DefenseLog.Warning?.Invoke("Diagnosis fields missing, potentialTargets gate unavailable: " + string.Join(", ", missing));
    }

    private static void PrunePotentialSeen(float levelNow)
    {
        if (potentialSeen.Count == 0) return;
        stalePotential.Clear();
        foreach (var pair in potentialSeen)
        {
            if (levelNow - pair.Value > PotentialTargetsWindow) stalePotential.Add(pair.Key);
        }
        foreach (var key in stalePotential) potentialSeen.Remove(key);
    }

    /// <summary>Drops state for threats and stations that have left the battlefield so dictionaries stay small.</summary>
    private static void PruneStates()
    {
        staleThreats.Clear();
        foreach (var id in threatStates.Keys)
        {
            if (!activeThreats.Contains(id)) staleThreats.Add(id);
        }
        foreach (var id in staleThreats) threatStates.Remove(id);

        staleStations.Clear();
        foreach (var key in siteStates.Keys)
        {
            if (!activeThreats.Contains(key.Threat) || !activeSites.Contains(key.Site)) staleStations.Add(key);
        }
        foreach (var key in staleStations) siteStates.Remove(key);
    }

    private static void Report(Missile threat, float levelNow)
    {
        uint threatId = threat.persistentID.Id;
        threat.targetID.TryGetUnit(out var victim);
        float yield = threat.GetYield();
        DefenseValuation.TryGetPrice(threat, out var price);
        // The header state ignores position and speed, which change every tick.
        var header = (victim == null ? 0u : victim.persistentID.Id, Math.Round(yield), Math.Round((double)price.Loss));
        if (!threatStates.TryGetValue(threatId, out var previous) || previous != header)
        {
            if (!TryClaimLine()) return;
            threatStates[threatId] = header;
            var lossTarget = victim == null ? "none" : DefenseCoordinator.Label(victim);
            var distance = victim == null ? -1f : FastMath.Distance(threat.GlobalPosition(), victim.GlobalPosition());
            DefenseLog.Info?.Invoke($"tbm {DefenseCoordinator.Label(threat)} target={lossTarget} yield={yield:F0} loss={price.Loss:F0} " +
                $"nuclear={price.Nuclear} alt={threat.radarAlt:F0} speed={threat.speed:F0} distance={distance:F0}");
        }
        if (threat.NetworkHQ == null) return;
        foreach (var site in Sites) ReportSite(site, threat, levelNow);
    }

    private static void ReportSite(Unit site, Missile threat, float levelNow)
    {
        var hq = site.NetworkHQ;
        if (hq == null || hq.faction == threat.NetworkHQ.faction) return;
        float threatDistance = FastMath.Distance(site.GlobalPosition(), threat.GlobalPosition());
        foreach (var station in site.weaponStations)
        {
            var info = station?.WeaponInfo;
            if (info == null) continue;
            float range = info.targetRequirements.maxRange;
            if (!DefenseCatalogue.IsTbmLauncher(info, launcherMinRange)) continue;
            // A launcher that cannot reach the missile itself cannot take part; AnalyzeTarget's
            // distance Lerp also zeroes anything at or beyond maxRange.
            if (threatDistance > range) continue;

            var key = (threat.persistentID.Id, site.persistentID.Id, station.Number);
            var gate = MeasureSite(hq, station, info, site, threat, levelNow);
            var signature = DefenseDiagnosis.Signature(in gate);
            if (siteStates.TryGetValue(key, out var previous) && previous == signature) continue;
            if (!TryClaimLine()) continue;
            siteStates[key] = signature;

            var label = $"{DefenseCoordinator.Label(site)} station={station.Number}({info.weaponName}) ammo={station.Ammo}/{station.FullAmmo} " +
                $"reload={station.Reloading} range={range:F0} dist={threatDistance:F0} tbm={DefenseCoordinator.Label(threat)}";
            DefenseLog.Info?.Invoke("  " + DefenseDiagnosis.Describe(label, in gate));
        }
    }

    /// <summary>Measures the game's own gate values for one launcher station against one TBM.</summary>
    private static SiteGate MeasureSite(FactionHQ hq, WeaponStation station, WeaponInfo info, Unit site, Missile threat, float levelNow)
    {
        TrackingInfo track = null;
        bool hasTrack = hq.trackingDatabase != null && hq.trackingDatabase.TryGetValue(threat.persistentID, out track) && track != null;
        Unit trackedUnit = null;
        bool hasUnit = hasTrack && track.TryGetUnit(out trackedUnit) && trackedUnit != null;
        float need = 0f;
        float opportunity = 0f;
        bool waiting = false;
        OpportunityBlock block = OpportunityBlock.None;
        if (hasUnit)
        {
            need = info.CalcAttacksNeeded(trackedUnit);
            opportunity = DefenseInjection.ScoreWithoutHold(station, site, track, out waiting);
            if (opportunity > 0f && TbmDefensePlugin.DefenseActive && DefenseCoordinator.Blocks(threat.persistentID.Id, site.persistentID.Id))
            {
                opportunity = 0f;
                block = OpportunityBlock.Coordinator;
            }
            else if (opportunity <= 0f) block = ClassifyBlock(station, info, site, trackedUnit, track);
        }
        var gate = new SiteGate
        {
            HasTrack = hasTrack,
            HasUnit = hasUnit,
            TrackAge = hasTrack ? levelNow - track.lastSpottedTime : -1f,
            AttacksNeeded = need,
            MissileAttacks = hasTrack ? track.missileAttacks : 0,
            Attackers = hasTrack ? track.attackers : 0,
            Opportunity = opportunity,
            WaitingForAlliedAttacks = waiting,
            Block = block,
            PotentialTargetsAge = -1f,
            Rank = DefenseCoordinator.RankOf(threat.persistentID.Id, site.persistentID.Id),
            Assigned = DefenseCoordinator.AssignedTo(threat.persistentID.Id, site.persistentID.Id)
        };
        ReadTurrets(station, threat, levelNow, ref gate);
        return gate;
    }

    /// <summary>Measures the inputs of the AnalyzeTarget checks so a zero score can name its reason.</summary>
    private static OpportunityBlock ClassifyBlock(WeaponStation station, WeaponInfo info, Unit site, Unit trackedUnit, TrackingInfo track)
    {
        var requirements = info.targetRequirements;
        float distance = FastMath.Distance(site.GlobalPosition(), track.GetPosition());
        bool missileTarget = trackedUnit is Missile;
        bool selfAimed = false;
        bool interceptEvaluated = false;
        float veto = 1f;
        float viability = 1f;
        if (missileTarget && trackedUnit.radarAlt > 1f)
        {
            interceptEvaluated = true;
            var missile = (Missile)trackedUnit;
            selfAimed = missile.targetID == site.persistentID;
            if (!selfAimed)
            {
                veto = DefenseValuationHook.ProbeInterceptPriority(missile, site, 5000f, info.costPerRound);
                float threatSpeed = (missile.GetWeaponInfo()?.GetMaxSpeed() ?? 0f) * 0.67f;
                if (threatSpeed > 0f)
                    viability = CombatAI.InterceptViability(trackedUnit, site, station, requirements.maxRange, distance, threatSpeed);
            }
        }
        var inputs = new OpportunityInputs
        {
            BaseOpportunity = station.CalcOpportunityThreat(trackedUnit.definition, site).opportunity,
            Distance = distance,
            MaxRange = requirements.maxRange,
            MaxRangeMultiplier = 1f,
            RadarAlt = trackedUnit.radarAlt,
            MinAltitude = requirements.minAltitude,
            MaxAltitude = requirements.maxAltitude,
            Speed = trackedUnit.speed,
            MaxSpeed = requirements.maxSpeed,
            MinIR = requirements.minIR,
            HasIR = requirements.minIR > 0f && trackedUnit.HasIRSignature(),
            MinRadar = requirements.minRadar,
            HasRadar = requirements.minRadar > 0f && trackedUnit.HasRadarEmission(),
            ArmorTierEffectiveness = info.armorTierEffectiveness,
            ArmorTierOptimism = 0f,
            TargetArmorTier = trackedUnit.definition.armorTier,
            InterceptEvaluated = interceptEvaluated,
            SelfAimed = selfAimed,
            InterceptPriority = veto,
            Viability = viability
        };
        return DefenseDiagnosis.ClassifyBlock(in inputs);
    }

    private static bool TryClaimLine()
    {
        if (lineBudget <= 0) return false;
        lineBudget--;
        return true;
    }

    /// <summary>Reads the turret target and potentialTargets state that the 2 s clear affects.</summary>
    private static void ReadTurrets(WeaponStation station, Missile threat, float levelNow, ref SiteGate gate)
    {
        var turrets = station.Turrets;
        if (turrets == null || turrets.Count == 0) return;
        foreach (var turret in turrets)
        {
            if (turret == null) continue;
            gate.HasTurret = true;
            if (acquisitionModeField == null) continue;
            string mode;
            try
            {
                mode = acquisitionModeField.GetValue(turret)?.ToString();
            }
            catch (Exception error)
            {
                ReportReflectionError("Turret.targetAcquisitionMode", error);
                continue;
            }
            gate.ModeKnown = true;
            if (gate.AcquisitionMode == null) gate.AcquisitionMode = mode;
            else if (!string.Equals(gate.AcquisitionMode, mode, StringComparison.Ordinal)) gate.AcquisitionMode = "mixed";
            // A fireControl turret hands the station to FireControl and never uses potentialTargets.
            if (string.Equals(mode, "fireControl", StringComparison.Ordinal)) continue;
            gate.UsesPotentialTargets = true;
            if (potentialTargetsField == null) continue;
            gate.PotentialKnown = true;
            List<Unit> potential;
            try
            {
                potential = potentialTargetsField.GetValue(turret) as List<Unit>;
            }
            catch (Exception error)
            {
                ReportReflectionError("Turret.potentialTargets", error);
                gate.PotentialKnown = false;
                continue;
            }
            bool listed = Contains(potential, threat);
            bool targeted = turret.GetTarget() == threat;
            if (listed) gate.InPotentialTargets = true;
            if (targeted) gate.IsTarget = true;
            var key = (turret.GetInstanceID(), threat.persistentID.Id);
            if (listed || targeted)
            {
                potentialSeen[key] = levelNow;
                continue;
            }
            if (potentialSeen.TryGetValue(key, out var lastSeen))
            {
                gate.PotentialTargetsAge = Mathf.Max(gate.PotentialTargetsAge, levelNow - lastSeen);
            }
        }
    }

    private static void ReportReflectionError(string member, Exception error)
    {
        if (reflectionWarned) return;
        reflectionWarned = true;
        DefenseLog.Warning?.Invoke($"Cannot read {member}: {error.Message}");
    }

    private static bool Contains(List<Unit> units, Unit candidate)
    {
        if (units == null) return false;
        foreach (var unit in units)
        {
            if (unit == candidate) return true;
        }
        return false;
    }
}
