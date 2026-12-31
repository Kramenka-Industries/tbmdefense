using System;
using UnityEngine;

namespace TbmDefense;

/// <summary>Wires the launch-time valuation and its value-veto override into the game.</summary>
internal static class DefenseValuationHook
{
    // The diagnostics probe the vanilla veto without letting the override hide it.
    [ThreadStatic] private static bool probing;

    /// <summary>Returns Missile.InterceptPriority as vanilla would compute it, ignoring the override.</summary>
    internal static float ProbeInterceptPriority(Missile missile, Unit toUnit, float minRange, float interceptorValue)
    {
        bool previous = probing;
        probing = true;
        try { return missile.InterceptPriority(toUnit, minRange, interceptorValue); }
        finally { probing = previous; }
    }

    /// <summary>
    /// Postfix on BallisticMissileGuidance.Initialize: prices the warhead at the aim point the
    /// game fixes there, led to the target's predicted intercept point. SetAimpoint runs every
    /// 0.5 s in flight and must not re-price; the coordinator re-prices a zero or moved impact.
    /// </summary>
    internal static void AfterInitialize(BallisticMissileGuidance __instance)
    {
        if (!TbmDefensePlugin.ServerActive()) return;
        try
        {
            var missile = HookTargets.SeekerMissile?.GetValue(__instance) as Missile;
            if (missile == null || HookTargets.KnownPos?.GetValue(__instance) is not GlobalPosition knownPos) return;
            DefenseValuation.PriceAtLaunch(missile, LeadPoint(__instance, missile, knownPos), Time.timeSinceLevelLoad);
        }
        catch (Exception error)
        {
            DefenseLog.WarnOnce(error);
        }
    }

    /// <summary>
    /// Returns the launch aim point moved forward to where the target will be when the warhead
    /// lands, using the same Velocity clamp and FallTime the guidance uses. An unresolved target
    /// keeps the aim point unchanged.
    /// </summary>
    internal static GlobalPosition LeadPoint(BallisticMissileGuidance guidance, Missile missile, GlobalPosition knownPos)
    {
        if (missile == null || !missile.targetID.TryGetUnit(out var target) || target == null) return knownPos;
        var body = target.rb;
        if (body == null) return knownPos;
        float maxSpeed = HookTargets.GuidanceMaxTargetSpeed?.GetValue(guidance) is float limit && limit > 0f ? limit : 20f;
        var missileBody = missile.rb;
        float verticalVelocity = missileBody != null ? missileBody.linearVelocity.y : 0f;
        float fall = Kinematics.FallTime(missile.GlobalPosition().y - knownPos.y, verticalVelocity);
        return DefensePolicy.LeadAimPoint(knownPos, body.linearVelocity, maxSpeed, fall);
    }

    /// <summary>Postfix on Missile.Detonate: records an impact so the outcome is not counted as a kill.</summary>
    internal static void AfterDetonate(Missile __instance)
    {
        if (!TbmDefensePlugin.ServerActive() || __instance == null) return;
        try
        {
            if (!DefenseRedundancy.IsIncomingTbm(__instance)) return;
            DefenseOutcomes.OnDetonate(__instance, __instance.IsArmed());
        }
        catch (Exception error)
        {
            DefenseLog.WarnOnce(error);
        }
    }

    /// <summary>
    /// Prefix on Missile.InterceptPriority: feed the expected loss at the impact point into the
    /// value veto instead of the target's own value, so intercepting a cheap TBM bound for an
    /// expensive asset is no longer scored as cost-ineffective. The expected loss is weighed as
    /// max(expected loss, aimed-at value), so the override can only make the veto more permissive
    /// than vanilla: a zero price on empty ground must never stop every launcher from engaging.
    /// </summary>
    internal static bool BeforeInterceptPriority(Missile __instance, Unit toUnit, float minRange, float interceptorValue, ref float __result)
    {
        if (probing || __instance == null || toUnit == null || !TbmDefensePlugin.DefenseActive) return true;
        try
        {
            Missile missile = __instance;
            if (!DefenseRedundancy.IsIncomingTbm(missile)) return true;
            if (!DefenseValuation.TryGetPrice(missile, out var price)) return true;
            if (price.Loss <= 0f) return true;
            if (!missile.targetID.TryGetUnit(out var asset) || asset == null || asset.disabled) return true;
            var info = missile.GetWeaponInfo();
            if (info == null) return true;
            var definition = missile.definition;
            if (definition == null) return true;

            // Mirrors Missile.InterceptPriority with the expected loss replacing the asset's value.
            float saved = DefensePolicy.EffectiveVetoValue(price.Loss, asset.definition != null ? asset.definition.value : 0f);
            float tbmValue = definition.value;
            float interceptorCost = tbmValue - interceptorValue;
            float savedValue = tbmValue - saved * info.pK;
            if (savedValue > interceptorCost)
            {
                __result = 0f;
                return false;
            }
            float margin = (interceptorCost - savedValue) / (interceptorValue * 10f);
            float squareDistance = FastMath.SquareDistance(asset.GlobalPosition(), toUnit.GlobalPosition());
            if (squareDistance <= 0f)
            {
                __result = 0f;
                return false;
            }
            __result = Mathf.Clamp01(margin * minRange * minRange / squareDistance);
            return false;
        }
        catch (Exception error)
        {
            DefenseLog.WarnOnce(error);
            return true;
        }
    }
}
