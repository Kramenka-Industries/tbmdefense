global using GateSignature = (TbmDefense.DefenseGate Gate, string Track, float Need, int Inbound, int Attackers,
    TbmDefense.OpportunityClass? Score, bool Waiting, TbmDefense.OpportunityBlock Block, string Mode,
    string Potential, int Rank, bool Assigned);

namespace TbmDefense;

/// <summary>Names the first game gate that stops a launcher site from engaging an incoming TBM.</summary>
internal enum DefenseGate
{
    Engaged,
    MissingTrack,
    StaleTrack,
    AttacksExceeded,
    SalvoSatisfied,
    NoOpportunity,
    DroppedFromPotentialTargets
}

/// <summary>Groups AnalyzeTarget's opportunity score by how the game treats it.</summary>
internal enum OpportunityClass { MinValue, Zero, Positive }

/// <summary>Names the first check inside AnalyzeTarget that zeroes the opportunity for a TBM.</summary>
internal enum OpportunityBlock { None, TypeLookup, Altitude, Speed, Signature, ArmorTier, ValueVeto, Viability, Range, Coordinator }

/// <summary>The AnalyzeTarget inputs that can zero an opportunity, measured at the call site.</summary>
internal struct OpportunityInputs
{
    internal float BaseOpportunity;
    internal float Distance;
    internal float MaxRange;
    internal float MaxRangeMultiplier;
    internal float RadarAlt;
    internal float MinAltitude;
    internal float MaxAltitude;
    internal float Speed;
    internal float MaxSpeed;
    internal float MinIR;
    internal bool HasIR;
    internal float MinRadar;
    internal bool HasRadar;
    internal float ArmorTierEffectiveness;
    internal float ArmorTierOptimism;
    internal float TargetArmorTier;
    internal bool InterceptEvaluated;
    internal bool SelfAimed;
    internal float InterceptPriority;
    internal float Viability;
}

/// <summary>One site-versus-threat measurement collected by the Phase 1 diagnostic pass.</summary>
internal struct SiteGate
{
    internal bool HasTrack;
    internal bool HasUnit;
    internal float TrackAge;
    internal float AttacksNeeded;
    internal int MissileAttacks;
    internal int Attackers;
    internal float Opportunity;
    internal bool WaitingForAlliedAttacks;
    internal OpportunityBlock Block;
    internal bool HasTurret;
    internal bool ModeKnown;
    internal string AcquisitionMode;
    internal bool UsesPotentialTargets;
    internal bool PotentialKnown;
    internal bool InPotentialTargets;
    internal bool IsTarget;
    internal float PotentialTargetsAge;
    internal int Rank;
    internal bool Assigned;
}

/// <summary>Classifies why vanilla target scoring refuses a TBM and formats the measurements.</summary>
internal static class DefenseDiagnosis
{
    // TrackingInfo.Observed and GetPosition freeze the position after this age.
    internal const float StaleTrackSeconds = 4f;

    /// <summary>Classifies an AnalyzeTarget opportunity using the comparisons the game itself makes.</summary>
    internal static OpportunityClass ClassifyOpportunity(float opportunity)
    {
        if (opportunity <= float.MinValue * 0.5f) return OpportunityClass.MinValue;
        if (opportunity <= 0f) return OpportunityClass.Zero;
        return OpportunityClass.Positive;
    }

    /// <summary>
    /// Returns the first AnalyzeTarget check that zeroes the score, in the game's evaluation order:
    /// type lookup, altitude, speed, signature, armour tier, missile value veto, intercept viability,
    /// then the distance Lerp. Mirrors CombatAI.AnalyzeTarget against the measured inputs.
    /// </summary>
    internal static OpportunityBlock ClassifyBlock(in OpportunityInputs inputs)
    {
        if (inputs.BaseOpportunity <= 0f) return OpportunityBlock.TypeLookup;
        if (inputs.MaxRange <= 0f) return OpportunityBlock.Range;
        if (inputs.RadarAlt < inputs.MinAltitude * inputs.Distance / inputs.MaxRange ||
            inputs.RadarAlt > inputs.MaxAltitude) return OpportunityBlock.Altitude;
        if (inputs.Speed > inputs.MaxSpeed) return OpportunityBlock.Speed;
        if (inputs.MinIR > 0f && !inputs.HasIR) return OpportunityBlock.Signature;
        if (inputs.MinRadar > 0f && !inputs.HasRadar) return OpportunityBlock.Signature;
        if (inputs.ArmorTierEffectiveness + inputs.ArmorTierOptimism < inputs.TargetArmorTier) return OpportunityBlock.ArmorTier;
        if (inputs.InterceptEvaluated && !inputs.SelfAimed)
        {
            if (inputs.InterceptPriority <= 0f) return OpportunityBlock.ValueVeto;
            if (inputs.Viability <= 0f) return OpportunityBlock.Viability;
        }
        if (inputs.Distance >= inputs.MaxRange * inputs.MaxRangeMultiplier) return OpportunityBlock.Range;
        return OpportunityBlock.None;
    }

    /// <summary>Returns the short token for the reason AnalyzeTarget zeroed the opportunity.</summary>
    internal static string BlockLabel(OpportunityBlock block) => block switch
    {
        OpportunityBlock.TypeLookup => "typelookup",
        OpportunityBlock.Altitude => "altitude",
        OpportunityBlock.Speed => "speed",
        OpportunityBlock.Signature => "signature",
        OpportunityBlock.ArmorTier => "armor-tier",
        OpportunityBlock.ValueVeto => "value-veto",
        OpportunityBlock.Viability => "viability",
        OpportunityBlock.Coordinator => "coordinator",
        OpportunityBlock.Range => "range",
        _ => "none"
    };

    /// <summary>Returns the first gate in the vanilla engagement chain that rejects this site.</summary>
    internal static DefenseGate Classify(in SiteGate gate)
    {
        if (!gate.HasTrack || !gate.HasUnit) return DefenseGate.MissingTrack;
        if (gate.TrackAge > StaleTrackSeconds) return DefenseGate.StaleTrack;
        // CombatAI.AnalyzeTarget returns MinValue when missileAttacks > CalcAttacksNeeded.
        if (gate.MissileAttacks > gate.AttacksNeeded) return DefenseGate.AttacksExceeded;
        // FireControl.HQTargetAssessment requires CalcAttacksNeeded - missileAttacks > 0 and
        // FireControlTarget.shotsRequired subtracts both missileAttacks and attackers.
        if (gate.AttacksNeeded - (gate.MissileAttacks + gate.Attackers) <= 0f) return DefenseGate.SalvoSatisfied;
        if (ClassifyOpportunity(gate.Opportunity) != OpportunityClass.Positive) return DefenseGate.NoOpportunity;
        // Turret.ChooseTarget clears potentialTargets every assessment interval; a TBM absent
        // from both the list and the current target was dropped by that clear.
        if (gate.HasTurret && gate.UsesPotentialTargets && !gate.IsTarget && !gate.InPotentialTargets)
            return DefenseGate.DroppedFromPotentialTargets;
        return DefenseGate.Engaged;
    }

    /// <summary>Returns the turret's target acquisition mode token, or unknown when not read.</summary>
    internal static string ModeToken(in SiteGate gate) => !gate.ModeKnown ? null : gate.AcquisitionMode ?? "unknown";

    /// <summary>Returns the short potentialTargets state token, without the age that changes every tick.</summary>
    internal static string PotentialLabel(in SiteGate gate) =>
        !gate.HasTurret ? "no-turret"
        : !gate.ModeKnown ? "unknown"
        : !gate.UsesPotentialTargets ? "fire-control"
        : !gate.PotentialKnown ? "unknown"
        : gate.IsTarget ? "targeted"
        : gate.InPotentialTargets ? "listed"
        : gate.PotentialTargetsAge >= 0f ? "cleared"
        : "never-detected";

    /// <summary>
    /// Returns the discrete state the log deduplicates on. Continuous values (track age, distance)
    /// are excluded so a steady site produces no repeated lines and no main-thread log stalls.
    /// </summary>
    internal static GateSignature Signature(in SiteGate gate)
    {
        var track = !gate.HasTrack ? "missing"
            : !gate.HasUnit ? "unresolved"
            : gate.TrackAge > StaleTrackSeconds ? "stale"
            : "fresh";
        var kind = Classify(gate);
        bool scored = gate.HasTrack && gate.HasUnit;
        return (kind, track, (float)System.Math.Round(gate.AttacksNeeded, 2), gate.MissileAttacks, gate.Attackers,
            scored ? ClassifyOpportunity(gate.Opportunity) : null, scored && gate.WaitingForAlliedAttacks,
            kind == DefenseGate.NoOpportunity ? gate.Block : OpportunityBlock.None,
            ModeToken(in gate), PotentialLabel(in gate), gate.Rank, gate.Assigned);
    }

    /// <summary>Formats one site line: the blocking gate first, then the numbers behind it.</summary>
    internal static string Describe(string site, in SiteGate gate)
    {
        var kind = Classify(gate);
        var gateLabel = kind switch
        {
            DefenseGate.MissingTrack => "missing-track",
            DefenseGate.StaleTrack => "stale-track",
            DefenseGate.AttacksExceeded => "attacks-exceeded",
            DefenseGate.SalvoSatisfied => "salvo-satisfied",
            DefenseGate.NoOpportunity => "no-opportunity",
            DefenseGate.DroppedFromPotentialTargets => "potential-targets-cleared",
            _ => "none"
        };
        var track = !gate.HasTrack ? "missing" : !gate.HasUnit ? "unresolved" : $"{gate.TrackAge:F1}s";
        var analyze = !gate.HasTrack || !gate.HasUnit
            ? "skipped"
            : $"{ClassifyOpportunity(gate.Opportunity)}({gate.Opportunity:F3}, wait={gate.WaitingForAlliedAttacks})";
        var potential = PotentialLabel(in gate);
        if (potential == "cleared" && gate.PotentialTargetsAge >= 0f) potential = $"cleared({gate.PotentialTargetsAge:F1}s ago)";
        var why = kind == DefenseGate.NoOpportunity ? $" why={BlockLabel(gate.Block)}" : string.Empty;
        var mode = ModeToken(in gate) is { } token ? $" mode={token}" : string.Empty;
        var order = gate.Rank >= 0 ? $" rank={gate.Rank}{(gate.Assigned ? "*" : string.Empty)}" : string.Empty;
        return $"{site}: gate={gateLabel} track={track} need={gate.AttacksNeeded:F2} " +
            $"attacks={gate.MissileAttacks}/{gate.Attackers} " +
            $"salvo={gate.AttacksNeeded - gate.MissileAttacks - gate.Attackers:F2} " +
            $"analyze={analyze}{why}{mode} potential={potential}{order}";
    }
}
