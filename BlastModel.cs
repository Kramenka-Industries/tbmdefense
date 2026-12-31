using System.Collections.Generic;
using UnityEngine;

namespace TbmDefense;

/// <summary>One damageable part as the blast sees it: where it is, how armoured, how much it can take.</summary>
internal readonly struct BlastPart
{
    internal readonly float Distance;
    internal readonly float BlastArmor;
    internal readonly float BlastTolerance;
    internal readonly float HitPoints;
    internal readonly float Footprint;

    internal BlastPart(float distance, float blastArmor, float blastTolerance, float hitPoints, float footprint = 0f)
    {
        Distance = distance;
        BlastArmor = blastArmor;
        BlastTolerance = blastTolerance;
        HitPoints = hitPoints;
        Footprint = footprint;
    }
}

/// <summary>Reproduces the game's blast model so a warhead's cost can be priced before it lands.</summary>
/// <remarks>
/// Constants and curves mirror DamageEffects.FragTrace and CombatAI.GetExclusionRadius.
/// DamageEffects.FragTrace computes the same falloff for every part it reaches; the trace is
/// skipped here, so interposing structures must be rejected by the caller's line-of-sight check.
/// </remarks>
internal static class BlastModel
{
    // DamageEffects.BlastFrag casts fragment traces out to pow(yield, 1/3) * 20 m.
    internal const float FragmentRangeFactor = 20f;
    // CombatAI.GetExclusionRadius and Missile.CheckExclusionZone treat pow(yield, 1/3) * 13 m as lethal.
    internal const float LethalRadiusFactor = 13f;
    // Missile.CheckExclusionZone treats 100000 and above as nuclear; Gun fragments use 400.
    internal const float NuclearYield = 100000f;

    /// <summary>Returns pow(yield, 1/3): the scale every radius and the overpressure curve use.</summary>
    internal static float Power(float yield) => Mathf.Pow(Mathf.Max(yield, 0f), 0.3333f);

    /// <summary>Returns the distance fragments are traced to.</summary>
    internal static float FragmentRange(float yield) => Power(yield) * FragmentRangeFactor;

    /// <summary>Returns the radius the game itself treats as unsurvivable.</summary>
    internal static float LethalRadius(float yield) => Power(yield) * LethalRadiusFactor;

    /// <summary>Returns overpressure at a distance, before armour, per DamageEffects.FragTrace.</summary>
    internal static float Overpressure(float yield, float distance)
    {
        if (yield <= 0f) return 0f;
        float ratio = distance / Mathf.Max(Power(yield), 0.0001f);
        // FragTrace clamps the ratio at 1, so everything inside the blast power takes full pressure.
        ratio = Mathf.Max(ratio, 1f);
        return 25000f / (ratio * ratio * ratio);
    }

    /// <summary>Returns FragTrace's armour factor: thick armour attenuates overpressure before subtraction.</summary>
    internal static float ArmorFactor(float yield, float blastArmor)
    {
        // FragTrace divides by blastArmor * 2, which yields NaN for unarmoured parts. Those take full pressure.
        if (blastArmor <= 0f) return 1f;
        return Mathf.Clamp01((Power(yield) * 500f - blastArmor) / (blastArmor * 2f));
    }

    /// <summary>Returns the fraction of a part's hit points this blast removes at that distance, clamped to 1.</summary>
    internal static float Lethality(float yield, in BlastPart part)
    {
        float power = Power(yield);
        if (yield <= 0f || part.Distance > power * FragmentRangeFactor) return 0f;
        float armorFactor = ArmorFactor(yield, part.BlastArmor);
        // FragTrace scales damage by how much of the part the blast can see: max(distance^2, power^2) / size^2.
        float footprint = Mathf.Max(part.Footprint, 0.01f);
        float seen = Mathf.Clamp(Mathf.Max(part.Distance * part.Distance, power * power) / footprint, 0f, 10f);
        float amountAffected = seen / (1f + part.BlastArmor * 0.05f);
        float netBlast = (Overpressure(yield, part.Distance) * armorFactor - part.BlastArmor) * amountAffected
            / Mathf.Max(part.BlastTolerance, 0.01f);
        return netBlast <= 0f ? 0f : Mathf.Clamp01(netBlast / Mathf.Max(part.HitPoints, 0.01f));
    }

    /// <summary>
    /// Returns the value a warhead puts at risk at this impact point: each unit counts once, at the
    /// lethality of its most exposed critical part, because one destroyed critical part disables it.
    /// </summary>
    internal static float ExpectedLoss(float yield, IEnumerable<(float Value, BlastPart[] CriticalParts)> units)
    {
        float loss = 0f;
        foreach (var (value, parts) in units)
        {
            if (parts == null || parts.Length == 0) continue;
            float lethality = 0f;
            foreach (var part in parts) lethality = Mathf.Max(lethality, Lethality(yield, part));
            loss += value * lethality;
        }
        return loss;
    }
}
