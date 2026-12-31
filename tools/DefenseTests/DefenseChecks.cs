using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TbmDefense;
using UnityEngine;

internal static class DefenseChecks
{
    internal static void CheckEngagements(Action<bool, string> check)
    {
        var one = new List<SiteCandidate> { new(10, 1, 1) };
        var two = new List<SiteCandidate> { new(10, 1, 1), new(20, 2, 2) };
        check(DefenseAssignment.Choose(one, null, null, 0, 2) == 10, "no previous shot or stall");
        check(DefenseAssignment.Choose(two, new HashSet<uint> { 10 }, null, 1, 2) == 20, "no previous stall");

        // Every launcher is its own candidate: two trailers sharing a fire control rank separately.
        var shared = new List<SiteCandidate> { new(91, 8, 2), new(20, 5, 3), new(90, 3, 6) };
        DefenseAssignment.Rank(shared);
        check(shared[0].SiteId == 90 && shared[1].SiteId == 20 && shared[2].SiteId == 91,
            "launchers rank individually by distance to the impact");

        // A launcher with a deeper range envelope ranks ahead of a short-range one sitting on the
        // asset: measured, RAM-45 shots fire a median 6.8 s before impact and mostly leak.
        var envelope = new List<SiteCandidate>
        {
            new(1, impactDistance: 3000f, threatDistance: 5000f, envelopeMargin: 10000f),   // short-range RAM on the asset
            new(2, impactDistance: 12000f, threatDistance: 30000f, envelopeMargin: 20000f)  // R9 further out
        };
        DefenseAssignment.Rank(envelope);
        check(envelope[0].SiteId == 2, "the deeper range envelope is preferred over proximity");
        check(DefenseAssignment.Compare(new SiteCandidate(1, 1f, 1f, 5000f), new SiteCandidate(2, 9f, 9f, 5000f)) < 0,
            "equal envelope falls back to the nearest impact");

        var pair = new EngagementPlan();
        pair.Decide(two, 0, 2);
        check(pair.Decide(two, 6, 2) == 10 && pair.Assigned == 20, "second site takes over");
        check(pair.Decide(two, 12, 2) == 20 && pair.Assigned == 10, "record second timeout before first retry");
        check(pair.Decide(two, 18, 2) == 10 && pair.Assigned == 20, "both sites remain retryable");

        var three = new List<SiteCandidate>(two) { new(30, 3, 3) };
        var rotation = new EngagementPlan();
        rotation.Decide(three, 0, 2);
        check(rotation.Decide(three, 6, 2) == 10 && rotation.Assigned == 20, "first timeout advances");
        check(rotation.Decide(three, 12, 2) == 20 && rotation.Assigned == 30, "try third site before retrying first");
        check(rotation.Decide(three, 18, 2) == 30 && rotation.Assigned == 10, "oldest timeout retries first");
        check(rotation.Decide(three, 24, 2) == 10 && rotation.Assigned == 20, "retry rotation remains fair");

        var plan = new EngagementPlan();
        plan.Decide(new(), 0, 2);
        check(!plan.Holds(10), "no track leaves scoring alone");
        plan.Decide(one, 20, 2);
        check(plan.Assigned == 10 && !plan.Holds(10) && plan.Holds(20), "late track starts the timer");
        check(plan.Decide(one, 20, 2) == null, "paused simulation does not advance the timer");
        plan.BeginPass();
        plan.CountShot(10);
        plan.Decide(one, 24, 2);
        plan.BeginPass();
        check(plan.Decide(one, 26, 2) == null && plan.Assigned == 10, "loss restarts the same site's timer");
        check(plan.Decide(one, 32, 2) == 10 && !plan.Holds(10) && !plan.Holds(20), "all stalled releases holds");
        plan.Decide(one, 38, 2);
        check(plan.Assigned == 10, "site can retry after cooldown");
        check(plan.Decide(two, 44, 2) == 10 && plan.Assigned == 20, "stall hands off immediately");
        plan.BeginPass();
        plan.CountShot(20);
        plan.CountShot(null);
        plan.Decide(new(), 45, 2);
        check(plan.Spent && plan.Holds(10) && plan.Holds(20), "spent budget holds even without candidates");
        plan.BeginPass();
        plan.CountShot(10);
        plan.Decide(two, 48, 2);
        check(plan.Assigned == 20 && !plan.Spent, "remaining shot favors a fresh site");
    }

    internal static void CheckPreferredAssignment(Action<bool, string> check)
    {
        // Preferred assignment: the nearest launcher has priority, and the window widens while it
        // has not launched (steps match the game's 2 s assessment interval). The budget still holds.
        var trio = new List<SiteCandidate> { new(10, 1, 1), new(20, 2, 2), new(30, 3, 3) };
        var plan = new EngagementPlan();
        plan.Decide(trio, 0f, 2);
        check(plan.Assigned == 10 && plan.Allows(10) && !plan.Allows(20) && !plan.Allows(30),
            "only the nearest launcher has priority at first");
        check(plan.IsPreferred(10) && !plan.IsPreferred(20), "only the nearest launcher is preferred");

        plan.Decide(trio, 1.9f, 2);
        check(plan.Stage == 0 && plan.Allows(10) && !plan.Allows(20),
            "still exclusive inside the assessment interval");
        plan.Decide(trio, 2f, 2);
        check(plan.Stage == 1 && plan.Allows(10) && plan.Allows(20) && !plan.Allows(30),
            "a second launcher may join after one assessment interval without a launch");
        plan.Decide(trio, 4f, 2);
        check(plan.Stage == 2 && plan.Allows(10) && plan.Allows(20) && plan.Allows(30),
            "every eligible launcher may join after two assessment intervals");

        // A launch restarts the priority window and moves the preference to the next untried launcher.
        plan.BeginPass();
        plan.CountShot(10);
        plan.Decide(trio, 4.1f, 2);
        check(plan.Assigned == 20 && plan.Allows(20) && !plan.Allows(10) && !plan.Allows(30),
            "a launch restarts the window and prefers the next launcher");

        // The spent budget still holds every launcher.
        plan.BeginPass();
        plan.CountShot(10);
        plan.CountShot(20);
        plan.Decide(trio, 9f, 2);
        check(plan.Spent && !plan.Allows(10) && !plan.Allows(20) && !plan.Allows(30),
            "the spent budget holds every launcher");

        // A stalled launcher is never allowed even when the window is fully open.
        var stalled = new EngagementPlan();
        stalled.Decide(trio, 0f, 3);
        stalled.Decide(trio, 6f, 3);
        check(stalled.Assigned == 20 && !stalled.Allows(10),
            "a stalled launcher leaves the rotation");

        // A lone launcher still engages immediately and its escalation stage stays at zero.
        var lone = new EngagementPlan();
        lone.Decide(new List<SiteCandidate> { new(10, 1, 1) }, 0f, 2);
        check(lone.Allows(10), "a lone launcher engages at once");
        lone.Decide(new List<SiteCandidate> { new(10, 1, 1) }, 4f, 2);
        check(lone.Allows(10) && lone.Stage == 2, "a lone launcher is never blocked by the window");

        // Wave-aware budget: a wave as large as the launchers gets one shot per threat.
        check(DefensePolicy.WaveBudget(10, 10, 2, 3, 900f, true, true, 500f) == 1,
            "a wave as large as the launchers spreads one interceptor per threat");
        check(DefensePolicy.WaveBudget(3, 10, 2, 3, 900f, true, true, 500f) == 3,
            "a small wave keeps the high-value escalation");
        check(DefensePolicy.WaveBudget(3, 10, 2, 3, 30f, false, true, 500f) == 2,
            "a small wave keeps the base budget");
        check(DefensePolicy.WaveBudget(2, 10, 2, 3, 900f, true, false, 500f) == 1,
            "an unreliable price gets one interceptor even in a small wave");
    }

    internal static void CheckHooks(Action<bool, string> check)
    {
        void Binding(MethodBase original, Type hooks, string name)
        {
            var patch = hooks.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
            foreach (var parameter in patch.GetParameters())
            {
                var expected = parameter.Name switch
                {
                    "__instance" => original.DeclaringType,
                    "__result" => ((MethodInfo)original).ReturnType.MakeByRefType(),
                    _ => original.GetParameters().SingleOrDefault(p => p.Name == parameter.Name)?.ParameterType
                };
                check(expected != null && parameter.ParameterType.IsAssignableFrom(expected), $"{name} binds {parameter.Name}");
            }
        }
        Binding(HookTargets.CalcAttacksNeeded(), typeof(DefenseRedundancy), nameof(DefenseRedundancy.CalcAttacksNeeded));
        Binding(HookTargets.TargetHasInboundMissiles(), typeof(DefenseRedundancy), nameof(DefenseRedundancy.TargetHasInboundMissiles));
        Binding(HookTargets.AnalyzeTarget(), typeof(DefenseInjection), nameof(DefenseInjection.AfterAnalyzeTarget));
        Binding(HookTargets.ChooseTarget(), typeof(DefenseInjection), nameof(DefenseInjection.BeforeChooseTarget));
        Binding(HookTargets.FireControlTargetCtor(), typeof(DefenseInjection), nameof(DefenseInjection.AfterFireControlTarget));
        Binding(HookTargets.BallisticMissileInitialize(), typeof(DefenseValuationHook), nameof(DefenseValuationHook.AfterInitialize));
        Binding(HookTargets.InterceptPriority(), typeof(DefenseValuationHook), nameof(DefenseValuationHook.BeforeInterceptPriority));
        check(HookTargets.TurretController.FieldType == typeof(FireControl), "turret controller type");
        check(HookTargets.KnownPos.FieldType == typeof(GlobalPosition), "launch aim point type");
        check(HookTargets.SeekerMissile.FieldType == typeof(Missile), "seeker missile type");
        check(HookTargets.PartCritical.FieldType == typeof(bool), "critical part flag type");
        check(HookTargets.GuidanceMaxTargetSpeed.FieldType == typeof(float), "guidance lead clamp type");
        Binding(HookTargets.Detonate(), typeof(DefenseValuationHook), nameof(DefenseValuationHook.AfterDetonate));
        check(HookTargets.RegisteredTurrets.FieldType == typeof(List<Turret>), "registered turret list type");
        check(HookTargets.ShotsRequired.FieldType == typeof(float), "salvo count is a float");
        check(HookTargets.SubscribedWeaponStations.FieldType == typeof(List<WeaponStation>), "station list type");
        check(HookTargets.CurrentMissiles.FieldType == typeof(List<Missile>), "missile list type");
        check(HookTargets.PotentialTargets.FieldType == typeof(List<Unit>), "potential target type");
        check(HookTargets.AttachedUnit.FieldType == typeof(Unit), "controller owner type");
    }

    internal static void CheckValuationPolicy(Action<bool, string> check)
    {
        // Budget escalates for high-value and nuclear threats and never drops below the base.
        check(DefensePolicy.DesiredInterceptors(2, 3, 50f, false, 500f) == 2, "an ordinary threat gets the base budget");
        check(DefensePolicy.DesiredInterceptors(2, 3, 500f, false, 500f) == 3, "a high-value loss escalates to three");
        check(DefensePolicy.DesiredInterceptors(2, 3, 0f, true, 500f) == 3, "a nuclear warhead gets three even on a cheap target");
        check(DefensePolicy.DesiredInterceptors(2, 2, 900f, true, 500f) == 2, "escalation never exceeds the cap");
        check(DefensePolicy.DesiredInterceptors(1, 3, 900f, false, 500f) == 2, "escalation adds one to the configured base");

        // Empty ground is left to vanilla; losses at the floor are defended.
        check(DefensePolicy.ShouldDefend(25f, 20f), "loss above the floor is defended");
        check(!DefensePolicy.ShouldDefend(19f, 20f), "loss below the floor is left to vanilla");
        check(!DefensePolicy.ShouldDefend(0f, 20f), "empty ground is worth nothing");

        // A station never fires below its reserve of full ammunition.
        check(DefensePolicy.HasAmmoReserve(100, 160, 0.25f), "60 rounds above a 40 reserve may fire");
        check(!DefensePolicy.HasAmmoReserve(40, 160, 0.25f), "a full reserve is not fired");
        check(!DefensePolicy.HasAmmoReserve(10, 160, 0.25f), "below the reserve is not fired");
        check(!DefensePolicy.HasAmmoReserve(0, 0, 0f), "an empty station is not fired");
        check(DefensePolicy.HasAmmoReserve(1, 1, 0f), "a zero reserve allows the last round");

        // A site takes a limited number of outstanding assignments and must have range margin.
        check(DefensePolicy.WithinSiteCapacity(1, 2), "one assignment is under the cap");
        check(!DefensePolicy.WithinSiteCapacity(2, 2), "two assignments fill the cap");
        check(DefensePolicy.WithinSiteCapacity(0, 0), "a zero cap still allows one");
        check(DefensePolicy.WithinImpactRange(30000f, 50000f), "a site 30 km from the asset covers a 50 km launcher");
        check(!DefensePolicy.WithinImpactRange(36000f, 50000f), "a site beyond 0.7 maxRange has no margin");
        check(DefensePolicy.WithinImpactRange(10500f, 15000f), "a RAM-45 at 10.5 km has margin");

        // Threats are defended in descending expected loss, ties broken by id for a stable order.
        var ordered = new List<ThreatCandidate>
        {
            new(1, 40f), new(2, 900f), new(3, 200f), new(4, 900f)
        };
        DefensePolicy.RankThreats(ordered);
        check(ordered[0].Id == 2 && ordered[1].Id == 4, "highest expected loss is defended first, ties by id");
        check(ordered[2].Loss == 200f && ordered[3].Loss == 40f, "lower losses follow");

        // The per-threat budget feeds CalcAttacksNeeded and never lowers a vanilla requirement.
        check(DefensePolicy.AttacksNeededForThreat(0.03f, 2, 3, 900f, false, 500f) == 3f, "a high-value threat raises the requirement to three");
        check(DefensePolicy.AttacksNeededForThreat(0.03f, 2, 3, 10f, false, 500f) == 2f, "an ordinary threat raises the requirement to two");
        check(DefensePolicy.AttacksNeededForThreat(5f, 2, 3, 10f, false, 500f) == 5f, "a higher vanilla requirement is never lowered");

        // The veto never gets stricter than vanilla: a zero expected loss falls back to the
        // aimed-at unit's own value, so a launcher is never blocked by an empty-ground price.
        check(DefensePolicy.EffectiveVetoValue(0f, 2500f) == 2500f, "a zero loss keeps the aimed-at value");
        check(DefensePolicy.EffectiveVetoValue(900f, 8.35f) == 900f, "a priced loss above the asset value wins");
        check(DefensePolicy.EffectiveVetoValue(10f, 2500f) == 2500f, "a cheap loss never undercuts the asset value");
        check(DefensePolicy.EffectiveVetoValue(0f, 0f) == 0f, "unpriced empty ground stays zero");
        check(DefensePolicy.EffectiveVetoValue(-5f, 60f) == 60f, "negative loss falls back to the asset value");

        // Global impact points are converted into the scene frame before measuring against transforms
        // and Physics.Linecast, because the floating origin shifts the scene away from global zero.
        var shifted = DefensePolicy.ToLocal(new GlobalPosition(1000f, 200f, -3000f), new Vector3(20000f, 50f, -15000f));
        check(Math.Abs(shifted.x - 21000f) < 0.01f && Math.Abs(shifted.y - 250f) < 0.01f &&
            Math.Abs(shifted.z + 18000f) < 0.01f, "global impact converts into the floating-origin scene frame");

        // The launch aim point is led to the target's predicted intercept point, clamped like the game.
        var aim = new GlobalPosition(0f, 1000f, 0f);
        var led = DefensePolicy.LeadAimPoint(aim, new Vector3(10f, 0f, 0f), 20f, 20f);
        check(Math.Abs(led.x - 200f) < 0.01f && Math.Abs(led.z) < 0.01f && Math.Abs(led.y - 1000f) < 0.01f,
            "a moving target leads the aim point by velocity times fall time");
        var clamped = DefensePolicy.LeadAimPoint(aim, new Vector3(100f, 0f, 0f), 20f, 20f);
        check(Math.Abs(clamped.x - 400f) < 0.01f, "the target velocity is clamped like the guidance does");
        var noFall = DefensePolicy.LeadAimPoint(aim, new Vector3(10f, 0f, 0f), 20f, -1f);
        check(noFall.Equals(aim), "an invalid fall time leaves the aim point unchanged");
        var zeroFall = DefensePolicy.LeadAimPoint(aim, new Vector3(10f, 0f, 0f), 20f, 0f);
        check(zeroFall.Equals(aim), "a zero fall time leaves the aim point unchanged");

        // A nuclear warhead or an unreliable price is never suppressed; vanilla applies only to a
        // reliable, non-nuclear threat below the floor.
        check(DefensePolicy.IsDefendable(0f, nuclear: true, reliable: true, minExpectedLoss: 20f),
            "a nuclear warhead is defended even at zero loss");
        check(DefensePolicy.IsDefendable(0f, nuclear: false, reliable: false, minExpectedLoss: 20f),
            "an unreliable price never suppresses");
        check(DefensePolicy.IsDefendable(25f, nuclear: false, reliable: true, minExpectedLoss: 20f),
            "a reliable loss above the floor is defended");
        check(!DefensePolicy.IsDefendable(5f, nuclear: false, reliable: true, minExpectedLoss: 20f),
            "a reliable non-nuclear loss below the floor is left to vanilla");

        // An unreliable price keeps the baseline redundancy budget available.
        check(DefensePolicy.BudgetFor(2, 3, 900f, nuclear: false, reliable: false, highValueLoss: 500f) == 2,
            "an unreliable price keeps the base budget instead of escalating");
        check(DefensePolicy.BudgetFor(2, 3, 0f, nuclear: true, reliable: false, highValueLoss: 500f) == 3,
            "a nuclear warhead still gets its extra interceptor without a reliable price");
        check(DefensePolicy.BudgetFor(2, 2, 0f, nuclear: true, reliable: false, highValueLoss: 500f) == 2,
            "the cap still applies when unreliable");
        check(DefensePolicy.BudgetFor(2, 3, 900f, nuclear: false, reliable: true, highValueLoss: 500f) == 3,
            "a reliable high-value loss escalates");
        check(DefensePolicy.BudgetFor(2, 3, 30f, nuclear: false, reliable: true, highValueLoss: 500f) == 2,
            "a reliable ordinary loss keeps the base budget");

        // A released plan no longer holds any site, so vanilla targeting applies again.
        var plan = new EngagementPlan();
        var pair = new List<SiteCandidate> { new(10, 1, 1), new(20, 2, 2) };
        plan.Decide(pair, 0, 2);
        check(plan.Holds(20), "the plan holds the sites it did not pick");
        plan.Release();
        check(!plan.Holds(10) && !plan.Holds(20) && !plan.Spent, "release drops every hold");
        check(plan.Decide(pair, 1, 3) == null && plan.Assigned == 10, "a released plan decides fresh");
    }

    internal static void CheckLogging(Action<bool, string> check)
    {
        var lines = new List<string>();
        DefenseLog.Configure(DefenseVerbosity.Warnings, lines.Add, lines.Add, lines.Add);
        check(DefenseLog.Info == null && DefenseLog.Trace == null, "disabled sinks skip formatting");
        var error = new Exception("probe");
        DefenseLog.WarnOnce(error, "one");
        DefenseLog.WarnOnce(error, "one");
        DefenseLog.WarnOnce(error, "two");
        check(lines.Count == 2, "warn once per operation");
        DefenseLog.Reset();
        DefenseLog.Configure(DefenseVerbosity.Trace, lines.Add, lines.Add, lines.Add);
        DefenseLog.WarnOnce(error, "one");
        DefenseLog.Trace("probe");
        check(lines.Count == 4 && lines[3].Contains("Z] [Trace] probe"), "reload resets warnings and routes trace");
        DefenseLog.Reset();
    }
}
