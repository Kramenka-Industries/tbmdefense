using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TbmDefense;

internal static class DefenseChecks
{
    internal static void CheckEngagements(Action<bool, string> check)
    {
        var one = new List<SiteCandidate> { new(10, 1, 1) };
        var two = new List<SiteCandidate> { new(10, 1, 1), new(20, 2, 2) };
        check(DefenseAssignment.Choose(one, null, null, 0, 2) == 10, "no previous shot or stall");
        check(DefenseAssignment.Choose(two, new HashSet<uint> { 10 }, null, 1, 2) == 20, "no previous stall");

        var shared = new List<SiteCandidate> { new(90, 8, 2), new(20, 5, 3), new(90, 3, 6) };
        DefenseAssignment.RankBatteries(shared, new());
        check(shared.Count == 2 && shared[0].SiteId == 90 && shared[0].ImpactDistance == 3,
            "a shared controller ranks once at its nearest ready launcher");
        var battery = new EngagementPlan();
        battery.Decide(shared, 0, 2);
        check(!battery.Holds(90) && battery.Holds(20), "shared battery receives one turn");
        battery.BeginPass();
        battery.CountShot(90);
        battery.Decide(shared, 1, 2);
        check(battery.Assigned == 20, "shot from a shared battery advances to another controller");

        var pair = new EngagementPlan();
        pair.Decide(two, 0, 2);
        check(pair.Decide(two, 5, 2) == 10 && pair.Assigned == 20, "second site takes over");
        check(pair.Decide(two, 10, 2) == 20 && pair.Assigned == 10, "record second timeout before first retry");
        check(pair.Decide(two, 15, 2) == 10 && pair.Assigned == 20, "both sites remain retryable");

        var three = new List<SiteCandidate>(two) { new(30, 3, 3) };
        var rotation = new EngagementPlan();
        rotation.Decide(three, 0, 2);
        check(rotation.Decide(three, 5, 2) == 10 && rotation.Assigned == 20, "first timeout advances");
        check(rotation.Decide(three, 10, 2) == 20 && rotation.Assigned == 30, "try third site before retrying first");
        check(rotation.Decide(three, 15, 2) == 30 && rotation.Assigned == 10, "oldest timeout retries first");
        check(rotation.Decide(three, 20, 2) == 10 && rotation.Assigned == 20, "retry rotation remains fair");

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
        check(plan.Decide(one, 31, 2) == 10 && !plan.Holds(10) && !plan.Holds(20), "all stalled releases holds");
        plan.Decide(one, 36, 2);
        check(plan.Assigned == 10, "site can retry after cooldown");
        check(plan.Decide(two, 41, 2) == 10 && plan.Assigned == 20, "stall hands off immediately");
        plan.BeginPass();
        plan.CountShot(20);
        plan.CountShot(null);
        plan.Decide(new(), 42, 2);
        check(plan.Spent && plan.Holds(10) && plan.Holds(20), "spent budget holds even without candidates");
        plan.BeginPass();
        plan.CountShot(10);
        plan.Decide(two, 47, 2);
        check(plan.Assigned == 20 && !plan.Spent, "remaining shot favors a fresh site");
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
        check(HookTargets.TurretController.FieldType == typeof(FireControl), "turret controller type");
        check(HookTargets.RegisteredTurrets.FieldType == typeof(List<Turret>), "registered turret list type");
        check(HookTargets.ShotsRequired.FieldType == typeof(float), "salvo count is a float");
        check(HookTargets.SubscribedWeaponStations.FieldType == typeof(List<WeaponStation>), "station list type");
        check(HookTargets.CurrentMissiles.FieldType == typeof(List<Missile>), "missile list type");
        check(HookTargets.PotentialTargets.FieldType == typeof(List<Unit>), "potential target type");
        check(HookTargets.AttachedUnit.FieldType == typeof(Unit), "controller owner type");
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
