using System;
using System.Collections.Generic;
using TbmDefense;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void Near(float actual, float expected, string message, float tolerance = 0.01f)
{
    if (Math.Abs(actual - expected) > tolerance) throw new Exception($"{message}: {actual} != {expected}");
}

// The probe guards against a game update moving the members later phases patch.
foreach (var line in HookTargets.Describe()) Console.WriteLine(line);
var missing = HookTargets.Missing();
Check(missing.Count == 0, "Hook targets missing: " + string.Join(", ", missing));

// Weapon classification drives which launchers the coordinator may use. The value checks take a
// RoleIdentity because a UnityEngine.Object built without a native instance compares equal to null.
var interceptor = new RoleIdentity { antiMissile = 1f };
Check(DefenseCatalogue.LooksLikeTbmInterceptor(interceptor, gun: false, missile: true), "radar SAM is an interceptor");

Check(!DefenseCatalogue.LooksLikeTbmInterceptor(interceptor, gun: true, missile: false), "anti-missile gun is not an interceptor");
Check(DefenseCatalogue.IsDefensive(interceptor), "anti-missile gun still appears in the catalogue");

var airToAir = new RoleIdentity { antiAir = 1f };
Check(!DefenseCatalogue.LooksLikeTbmInterceptor(airToAir, gun: false, missile: true), "air-to-air missile is not an interceptor");
Check(DefenseCatalogue.IsDefensive(airToAir), "air-to-air missile appears in the catalogue");

Check(!DefenseCatalogue.IsDefensive(default(RoleIdentity)), "an unarmed mount is not a defensive weapon");

// Blast pricing models DamageEffects.FragTrace so a launch-time valuation matches the warhead.
// A 20 kt payload is 2e7 yield units; a 500 kg HE payload is 500.
const float nuclear = 2e7f;
const float heavy = 500f;

// The game calls pow(yield, 0.3333), so the cube root of 8000 is 20 to four figures.
Near(BlastModel.Power(8000f), 20f, "power is the cube root");
Near(BlastModel.LethalRadius(8000f), 260f, "lethal radius is power * 13", 0.5f);
Near(BlastModel.FragmentRange(8000f), 400f, "fragment range is power * 20", 0.5f);
Check(BlastModel.LethalRadius(nuclear) > BlastModel.LethalRadius(heavy), "a nuke reaches further");

// FragTrace clamps the distance ratio at 1, so anything inside the blast power takes full pressure.
Near(BlastModel.Overpressure(nuclear, 1f), 25000f, "overpressure is capped inside the blast power");
Check(BlastModel.Overpressure(nuclear, 1000f) < BlastModel.Overpressure(nuclear, 500f), "overpressure falls with distance");

// Unarmoured parts would divide by zero in FragTrace; they take the full pressure instead.
Check(BlastModel.ArmorFactor(heavy, 0f) == 1f, "unarmoured parts take full overpressure");
Check(BlastModel.ArmorFactor(heavy, 2000f) < 1f, "armour attenuates the blast");
Check(BlastModel.ArmorFactor(heavy, 1e6f) == 0f, "armour above the blast power stops it entirely");

// A control tower 60 m from a 500 kg Piledriver: 100 hit points, blastArmor 5.
var near = new BlastPart(distance: 10f, blastArmor: 5f, blastTolerance: 1f, hitPoints: 100f, footprint: 100f);
var mid = new BlastPart(distance: 100f, blastArmor: 5f, blastTolerance: 1f, hitPoints: 100f, footprint: 100f);
var edge = new BlastPart(distance: BlastModel.FragmentRange(heavy) + 1f, blastArmor: 0f, blastTolerance: 1f, hitPoints: 100f, footprint: 100f);
Check(BlastModel.Lethality(heavy, near) == 1f, "a direct hit destroys the tower");
Check(BlastModel.Lethality(heavy, mid) > 0f && BlastModel.Lethality(heavy, mid) < 1f, "100 m damages but does not destroy");
Check(BlastModel.Lethality(heavy, near) > BlastModel.Lethality(heavy, mid), "lethality falls with distance");
Check(BlastModel.Lethality(heavy, edge) == 0f, "nothing dies outside the fragment range");
Check(BlastModel.Overpressure(0f, 0f) == 0f && BlastModel.Lethality(0f, near) == 0f, "zero yield has no effect");

// Expected loss counts a unit once, at its most exposed critical part, and skips partless units.
var units = new[]
{
    (Value: 60f, CriticalParts: new[] { mid }),
    (Value: 60f, CriticalParts: new[] { edge, near }),
    (Value: 2500f, CriticalParts: Array.Empty<BlastPart>())
};
var loss = BlastModel.ExpectedLoss(heavy, units);
Check(Math.Abs(loss - (60f * BlastModel.Lethality(heavy, mid) + 60f)) < 0.01f, "loss is value times lethality");
Check(loss > 60f && loss < 120f, $"one tower damaged, one destroyed: {loss}");
Check(BlastModel.ExpectedLoss(heavy, Array.Empty<(float, BlastPart[])>()) == 0f, "empty impact is worth nothing");
Check(BlastModel.ExpectedLoss(nuclear, units) > loss, "a bigger warhead puts more at risk");

// Phase 1 diagnosis names the first gate in the vanilla engagement chain that refuses a site.
SiteGate Passing() => new SiteGate
{
    HasTrack = true,
    HasUnit = true,
    TrackAge = 1f,
    AttacksNeeded = 1f,
    Opportunity = 0.5f,
    HasTurret = true,
    ModeKnown = true,
    AcquisitionMode = "datalink",
    UsesPotentialTargets = true,
    PotentialKnown = true,
    InPotentialTargets = true
};

Check(DefenseDiagnosis.Classify(Passing()) == DefenseGate.Engaged, "a fresh, affordable, listed TBM has no blocker");

var missingTrack = Passing();
missingTrack.HasTrack = false;
Check(DefenseDiagnosis.Classify(missingTrack) == DefenseGate.MissingTrack, "no tracking entry is a missing track");

var unresolved = Passing();
unresolved.HasUnit = false;
Check(DefenseDiagnosis.Classify(unresolved) == DefenseGate.MissingTrack, "an unresolvable track cannot be engaged");

var stale = Passing();
stale.TrackAge = DefenseDiagnosis.StaleTrackSeconds + 0.1f;
Check(DefenseDiagnosis.Classify(stale) == DefenseGate.StaleTrack, "a track older than 4 s is stale");

var attacked = Passing();
attacked.MissileAttacks = 2;
Check(DefenseDiagnosis.Classify(attacked) == DefenseGate.AttacksExceeded, "missileAttacks above CalcAttacksNeeded returns MinValue");

var equal = Passing();
equal.MissileAttacks = 1;
Check(DefenseDiagnosis.Classify(equal) == DefenseGate.SalvoSatisfied, "equality leaves no salvo shot required");

var assigned = Passing();
assigned.Attackers = 1;
Check(DefenseDiagnosis.Classify(assigned) == DefenseGate.SalvoSatisfied, "an existing turret attacker satisfies the salvo");

var rejected = Passing();
rejected.Opportunity = 0f;
Check(DefenseDiagnosis.Classify(rejected) == DefenseGate.NoOpportunity, "a zero opportunity is no opportunity");
rejected.Opportunity = float.MinValue;
Check(DefenseDiagnosis.Classify(rejected) == DefenseGate.NoOpportunity, "MinValue is no opportunity");

var dropped = Passing();
dropped.InPotentialTargets = false;
Check(DefenseDiagnosis.Classify(dropped) == DefenseGate.DroppedFromPotentialTargets, "an absent TBM was cleared from potentialTargets");
dropped.IsTarget = true;
Check(DefenseDiagnosis.Classify(dropped) == DefenseGate.Engaged, "a current turret target survived the clear");
dropped.IsTarget = false;
dropped.UsesPotentialTargets = false;
Check(DefenseDiagnosis.Classify(dropped) == DefenseGate.Engaged, "fire-control turrets do not use potentialTargets");
dropped.UsesPotentialTargets = true;
dropped.HasTurret = false;
Check(DefenseDiagnosis.Classify(dropped) == DefenseGate.Engaged, "stations without a turret skip the potentialTargets gate");

Check(DefenseDiagnosis.ClassifyOpportunity(float.MinValue) == OpportunityClass.MinValue, "MinValue is its own class");
Check(DefenseDiagnosis.ClassifyOpportunity(0f) == OpportunityClass.Zero, "zero is the near-zero class");
Check(DefenseDiagnosis.ClassifyOpportunity(-1f) == OpportunityClass.Zero, "negative opportunity is not positive");
Check(DefenseDiagnosis.ClassifyOpportunity(0.01f) == OpportunityClass.Positive, "a positive score is an opportunity");

var described = DefenseDiagnosis.Describe("site", in stale);
Check(described.Contains("gate=stale-track"), "the description leads with the blocking gate: " + described);
Check(described.Contains("track=4"), "the description reports track age: " + described);
dropped.HasTurret = true;
dropped.ModeKnown = true;
dropped.UsesPotentialTargets = true;
dropped.PotentialKnown = true;
dropped.InPotentialTargets = false;
dropped.IsTarget = false;
dropped.PotentialTargetsAge = 2.5f;
Check(DefenseDiagnosis.Describe("site", in dropped).Contains("cleared(2"), "the description reports when potentialTargets dropped the TBM");

// The launcher filter keeps only stations that can reach a re-entering TBM, dropping IR and
// short-range SAMs. Measured maxRange: RAM-45 15000 m, IRM-S2 10000 m, NL-98/R9 50000 m.
Check(DefenseCatalogue.IsTbmLauncher(interceptor, gun: false, missile: true, maxRange: 15000f, minRange: 15000f),
    "RAM-45 (Boltstrike) at 15 km qualifies at the 15 km minimum");
Check(DefenseCatalogue.IsTbmLauncher(interceptor, gun: false, missile: true, maxRange: 50000f, minRange: 15000f),
    "R9 and NL-98 at 50 km qualify");
Check(!DefenseCatalogue.IsTbmLauncher(interceptor, gun: false, missile: true, maxRange: 10000f, minRange: 15000f),
    "IRM-S2 at 10 km is not a TBM launcher site");
Check(!DefenseCatalogue.IsTbmLauncher(interceptor, gun: true, missile: false, maxRange: 50000f, minRange: 15000f),
    "an anti-missile gun is not a launcher site");
Check(!DefenseCatalogue.IsTbmLauncher(airToAir, gun: false, missile: true, maxRange: 50000f, minRange: 15000f),
    "an air-to-air missile is not a launcher site");
Check(!DefenseCatalogue.IsTbmLauncher(default(RoleIdentity), gun: false, missile: true, maxRange: 50000f, minRange: 15000f),
    "an unarmed station is not a launcher site");

// The diagnostic logs on state transitions only, so the signature must ignore values that change
// every tick (track age, potentialTargets age, distance) and react to real gate changes.
var fresh = Passing();
fresh.TrackAge = 0.2f;
fresh.PotentialTargetsAge = 3f;
var later = Passing();
later.TrackAge = 3.8f;
later.PotentialTargetsAge = 31f;
Check(DefenseDiagnosis.Signature(fresh) == DefenseDiagnosis.Signature(later),
    "a steady site has the same signature across ticks");

var staleSig = Passing();
staleSig.TrackAge = DefenseDiagnosis.StaleTrackSeconds + 1f;
Check(DefenseDiagnosis.Signature(fresh) != DefenseDiagnosis.Signature(staleSig),
    "a stale track changes the signature");

var droppedSig = Passing();
droppedSig.InPotentialTargets = false;
Check(DefenseDiagnosis.Signature(fresh) != DefenseDiagnosis.Signature(droppedSig),
    "losing potentialTargets membership changes the signature");

var attackedSig = Passing();
attackedSig.MissileAttacks = 1;
Check(DefenseDiagnosis.Signature(fresh) != DefenseDiagnosis.Signature(attackedSig),
    "an added inbound interceptor changes the signature");

// AnalyzeTarget's zero-opportunity reason is classified in the game's evaluation order so the
// Phase 1 log can say why a site was refused instead of only printing a zero score.
OpportunityInputs Open() => new OpportunityInputs
{
    BaseOpportunity = 1f,
    Distance = 20000f,
    MaxRange = 50000f,
    MaxRangeMultiplier = 1f,
    RadarAlt = 5000f,
    MinAltitude = 0f,
    MaxAltitude = 100000f,
    Speed = 500f,
    MaxSpeed = 100000f,
    MinIR = 0f,
    HasIR = false,
    MinRadar = 0f,
    HasRadar = false,
    ArmorTierEffectiveness = 4f,
    ArmorTierOptimism = 0f,
    TargetArmorTier = 0.1f,
    InterceptEvaluated = true,
    SelfAimed = false,
    InterceptPriority = 1f,
    Viability = 1f
};

Check(DefenseDiagnosis.ClassifyBlock(Open()) == OpportunityBlock.None, "an in-range TBM has no zeroing check");

var typeLookup = Open();
typeLookup.BaseOpportunity = 0f;
Check(DefenseDiagnosis.ClassifyBlock(typeLookup) == OpportunityBlock.TypeLookup, "no role match zeroes the type lookup");

var high = Open();
high.RadarAlt = high.MaxAltitude + 1f;
Check(DefenseDiagnosis.ClassifyBlock(high) == OpportunityBlock.Altitude, "above max altitude is refused");

var low = Open();
low.MinAltitude = 10f;
low.RadarAlt = 1f;
Check(DefenseDiagnosis.ClassifyBlock(low) == OpportunityBlock.Altitude, "below the scaled minimum altitude is refused");

var fast = Open();
fast.Speed = fast.MaxSpeed + 1f;
Check(DefenseDiagnosis.ClassifyBlock(fast) == OpportunityBlock.Speed, "above max speed is refused");

var dark = Open();
dark.MinIR = 1f;
Check(DefenseDiagnosis.ClassifyBlock(dark) == OpportunityBlock.Signature, "missing a required signature is refused");
dark.HasIR = true;
Check(DefenseDiagnosis.ClassifyBlock(dark) == OpportunityBlock.None, "a present signature passes");

var armoured = Open();
armoured.ArmorTierEffectiveness = 0f;
armoured.TargetArmorTier = 4f;
Check(DefenseDiagnosis.ClassifyBlock(armoured) == OpportunityBlock.ArmorTier, "insufficient armour tier effectiveness is refused");

var vetoed = Open();
vetoed.InterceptPriority = 0f;
Check(DefenseDiagnosis.ClassifyBlock(vetoed) == OpportunityBlock.ValueVeto, "the intercept value veto zeroes the opportunity");

var selfAimed = Open();
selfAimed.SelfAimed = true;
selfAimed.InterceptPriority = 0f;
selfAimed.Viability = -5f;
Check(DefenseDiagnosis.ClassifyBlock(selfAimed) == OpportunityBlock.None, "a missile aimed at the site skips veto and viability");

var notEvaluated = Open();
notEvaluated.InterceptEvaluated = false;
notEvaluated.InterceptPriority = 0f;
Check(DefenseDiagnosis.ClassifyBlock(notEvaluated) == OpportunityBlock.None, "a low-flying target skips the missile checks");

var unviable = Open();
unviable.Viability = -0.2f;
Check(DefenseDiagnosis.ClassifyBlock(unviable) == OpportunityBlock.Viability, "a failing intercept viability is refused");

var outOfRange = Open();
outOfRange.Distance = outOfRange.MaxRange;
Check(DefenseDiagnosis.ClassifyBlock(outOfRange) == OpportunityBlock.Range, "distance at maxRange Lerps the score to zero");
outOfRange.Distance = outOfRange.MaxRange - 1f;
Check(DefenseDiagnosis.ClassifyBlock(outOfRange) == OpportunityBlock.None, "just inside maxRange still scores");

var zeroWhy = Passing();
zeroWhy.Opportunity = 0f;
zeroWhy.Block = OpportunityBlock.ValueVeto;
var whyText = DefenseDiagnosis.Describe("site", in zeroWhy);
Check(whyText.Contains("why=value-veto"), "a no-opportunity line names its reason: " + whyText);
Check(whyText.Contains("mode=datalink"), "the site line reports the turret acquisition mode: " + whyText);
zeroWhy.Block = OpportunityBlock.Coordinator;
Check(DefenseDiagnosis.Describe("site", zeroWhy).Contains("why=coordinator"), "held scores name the coordinator");

var noWhy = Passing();
Check(!DefenseDiagnosis.Describe("site", in noWhy).Contains("why="), "a non-zero gate prints no reason");

var modeSig = Passing();
modeSig.AcquisitionMode = "fireControl";
modeSig.UsesPotentialTargets = false;
Check(DefenseDiagnosis.Signature(Passing()) != DefenseDiagnosis.Signature(modeSig),
    "a change of acquisition mode changes the signature");

var blockSig = Passing();
blockSig.Opportunity = 0f;
blockSig.Block = OpportunityBlock.Range;
var blockSig2 = Passing();
blockSig2.Opportunity = 0f;
blockSig2.Block = OpportunityBlock.ValueVeto;
Check(DefenseDiagnosis.Signature(blockSig) != DefenseDiagnosis.Signature(blockSig2),
    "a change of zeroing reason changes the signature");

// Phase 2 redundancy policy: the budget raises the attacks needed, never lowers vanilla, and a
// battery may keep firing at a TBM only while it has budget left.
Check(DefensePolicy.TbmBudget(2, 3) == 2, "the default budget is two interceptors");
Check(DefensePolicy.TbmBudget(5, 3) == 3, "a budget above the cap is clamped");
Check(DefensePolicy.TbmBudget(0, 3) == 1, "a non-positive budget becomes one");
Check(DefensePolicy.TbmBudget(2, 0) == 1, "a non-positive cap still allows one shot");

Check(DefensePolicy.AttacksNeededForTbm(0.03f, 2, 3) == 2f, "vanilla R9 requirement is raised to the budget");
Check(DefensePolicy.AttacksNeededForTbm(0.07f, 2, 3) == 2f, "vanilla NL-98 requirement is raised to the budget");
Check(DefensePolicy.AttacksNeededForTbm(5f, 2, 3) == 5f, "a higher vanilla requirement is never lowered");
Check(DefensePolicy.AttacksNeededForTbm(0.03f, 5, 3) == 3f, "the raised value honours the cap");

Check(DefensePolicy.Committed(0, 0, 0) == 0, "nothing committed yet");
Check(DefensePolicy.Committed(1, 1, 0) == 2, "launched missiles and assigned attackers both count");
Check(DefensePolicy.Committed(0, 0, 2) == 2, "a battery's own missiles count when tracking is missing");
Check(DefensePolicy.Committed(1, 0, 3) == 3, "the higher of tracking and own count wins");

Check(DefensePolicy.HasRedundancy(0, 2f), "no inbound missile leaves the full budget");
Check(DefensePolicy.HasRedundancy(1, 2f), "one inbound missile leaves one more shot");
Check(!DefensePolicy.HasRedundancy(2, 2f), "the budget is spent at two inbound missiles");

// Ordered response: the launcher nearest the impact point engages first, one site at a time,
// and a second site joins only once the first has launched.
var ranked = new List<SiteCandidate>
{
    new SiteCandidate(siteId: 30, impactDistance: 22000f, threatDistance: 30000f),
    new SiteCandidate(siteId: 10, impactDistance: 4000f, threatDistance: 41000f),
    new SiteCandidate(siteId: 20, impactDistance: 12000f, threatDistance: 26000f)
};
DefenseAssignment.Rank(ranked);
Check(ranked[0].SiteId == 10 && ranked[1].SiteId == 20 && ranked[2].SiteId == 30,
    "candidates rank by distance to the impact point, not to the missile");
Check(DefenseAssignment.Compare(new SiteCandidate(1, 5000f, 9000f), new SiteCandidate(2, 5000f, 4000f)) > 0,
    "equal impact distance breaks the tie on distance to the missile");
Check(DefenseAssignment.Compare(new SiteCandidate(1, 5000f, 4000f), new SiteCandidate(2, 5000f, 4000f)) < 0,
    "a full tie is broken by site id for a stable order");

var none = new HashSet<uint>();
var noStall = new HashSet<uint>();
Check(DefenseAssignment.Choose(ranked, none, noStall, committed: 0, budget: 2) == 10,
    "the closest site answers first");
Check(DefenseAssignment.Choose(ranked, new HashSet<uint> { 10 }, noStall, committed: 1, budget: 2) == 20,
    "the second site joins once the closest has launched");
Check(DefenseAssignment.Choose(ranked, new HashSet<uint> { 10, 20 }, noStall, committed: 2, budget: 2) == null,
    "the budget stops further assignments");
Check(DefenseAssignment.Choose(ranked, new HashSet<uint> { 10, 20, 30 }, noStall, committed: 2, budget: 3) == 10,
    "with every site used the nearest may fire again until the budget is spent");
Check(DefenseAssignment.Choose(ranked, none, new HashSet<uint> { 10 }, committed: 0, budget: 2) == 20,
    "a stalled closest site is skipped so it cannot hold the TBM");
Check(DefenseAssignment.Choose(ranked, none, new HashSet<uint> { 10, 20, 30 }, committed: 0, budget: 2) == null,
    "every site stalled leaves the TBM to vanilla");
Check(DefenseAssignment.Choose(Array.Empty<SiteCandidate>(), none, noStall, committed: 0, budget: 2) == null,
    "no reachable site means no assignment");

DefenseChecks.CheckEngagements(Check);
DefenseChecks.CheckValuationPolicy(Check);
DefenseChecks.CheckPreferredAssignment(Check);
DefenseChecks.CheckHooks(Check);
DefenseChecks.CheckLogging(Check);
Console.WriteLine("DefenseTests passed");
