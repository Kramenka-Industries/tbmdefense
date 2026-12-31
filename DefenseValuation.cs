using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace TbmDefense;

/// <summary>What a warhead is expected to destroy at an impact point, priced once at launch.</summary>
internal struct ThreatPrice
{
    internal float Loss;
    internal GlobalPosition Impact;
    internal float Yield;
    internal bool Nuclear;
    internal bool Capped;
    internal float PricedAt;
}

/// <summary>
/// Launch-time threat valuation: expected loss at the impact point from the warhead's own yield,
/// using the game's blast model. Priced once per launch and cached per missile.
/// </summary>
/// <remarks>
/// The price is derived from the warhead payload (BlastModel), an area query (BattlefieldGrid) and one
/// linecast per critical part inside the fragment range. The dictionary is server-side only: every
/// targeting decision is server-authoritative, so no sync var is added. Re-priced only when the
/// impact point moves more than <see cref="RepriceDistance"/> metres.
/// </remarks>
internal static class DefenseValuation
{
    internal const float RepriceDistance = 200f;
    // Worst case is a large salvo of nuclear TBMs; cap the units priced per launch.
    internal const int MaxUnitsExamined = 512;
    // A building attached to an airbase is worth more than its own price: one warhead flattens an apron.
    internal const float AirbaseBonus = 2f;

    private static readonly Dictionary<uint, ThreatPrice> prices = new();
    private static readonly List<Unit> inRange = new();
    private static readonly List<(float Value, BlastPart[] Parts)> priced = new();
    private static readonly List<uint> stale = new();
    private static int cappedWarned;

    /// <summary>Clears cached prices when the plugin unloads or a level changes.</summary>
    internal static void Reset()
    {
        prices.Clear();
        inRange.Clear();
        priced.Clear();
        stale.Clear();
        cappedWarned = 0;
    }

    /// <summary>Returns whether this threat has a launch-time price.</summary>
    internal static bool TryGetPrice(Unit threat, out ThreatPrice price)
    {
        if (threat != null && prices.TryGetValue(threat.persistentID.Id, out price)) return true;
        price = default;
        return false;
    }

    /// <summary>Returns whether the mod should treat this threat as defendable, so vanilla applies below the floor.</summary>
    internal static bool IsWorthDefending(Unit threat)
    {
        if (!TryGetPrice(threat, out var price)) return true;
        return DefensePolicy.ShouldDefend(price.Loss, TbmDefensePlugin.MinExpectedLoss);
    }

    /// <summary>Prices a TBM at launch and caches the expected loss by its persistent id.</summary>
    internal static void PriceAtLaunch(Missile missile, GlobalPosition aimPoint)
    {
        if (missile == null) return;
        var impact = TbmDefensePlugin.ValuationSource == DefenseValuationSource.DefendersPicture
            ? DefendersImpact(missile, aimPoint)
            : aimPoint;
        Price(missile, impact);
    }

    /// <summary>
    /// Re-prices a threat when its impact point has moved far enough to change what is at risk, or
    /// when the stored price is still zero (the launch aim point can be un-leaded or off-target).
    /// Also prices one that launched without a price, for example after a missed hook.
    /// </summary>
    internal static void Refresh(Missile missile, GlobalPosition impact, float now)
    {
        if (missile == null) return;
        uint id = missile.persistentID.Id;
        if (!prices.TryGetValue(id, out var price))
        {
            Price(missile, impact, now);
            return;
        }
        if (price.Loss <= 0f)
        {
            // A zero price may mean the aim point is off the asset; retry at most once a second.
            if (now - price.PricedAt < 1f) return;
            Price(missile, impact, now);
            return;
        }
        float threshold = Mathf.Max(RepriceDistance, BlastModel.FragmentRange(price.Yield));
        if (FastMath.Distance(price.Impact, impact) <= threshold) return;
        Price(missile, impact, now);
        DefenseLog.Debug?.Invoke($"re-priced {Label(missile)}: impact moved, loss={prices[id].Loss:F0}");
    }

    /// <summary>Returns the predicted impact point from the defender's track of the missile.</summary>
    private static GlobalPosition DefendersImpact(Missile missile, GlobalPosition fallback)
    {
        var asset = ResolveAsset(missile);
        var hq = asset != null ? asset.NetworkHQ : null;
        if (hq?.trackingDatabase != null &&
            hq.trackingDatabase.TryGetValue(missile.persistentID, out var track) && track != null)
        {
            var position = track.GetPosition();
            var velocity = missile.rb != null ? missile.rb.linearVelocity : Vector3.zero;
            float targetY = asset != null ? asset.GlobalPosition().y : 0f;
            float fall = Kinematics.FallTime(position.y - targetY, velocity.y);
            if (fall > 0f && !float.IsNaN(fall) && !float.IsInfinity(fall))
                return new GlobalPosition(position.x + velocity.x * fall, targetY, position.z + velocity.z * fall);
        }
        return fallback;
    }

    private static Unit ResolveAsset(Missile missile)
    {
        if (missile == null) return null;
        return missile.targetID.TryGetUnit(out var asset) ? asset : null;
    }

    /// <summary>Computes and stores the expected loss of this warhead at an impact point.</summary>
    internal static void Price(Missile missile, GlobalPosition impact, float now = 0f)
    {
        if (missile == null) return;
        float yield = missile.GetYield();
        ThreatPrice price;
        var asset = ResolveAsset(missile);
        try
        {
            price = Evaluate(missile, impact, yield, now);
        }
        catch (Exception error)
        {
            // Pricing is best-effort: an unpriced threat is defended with the plain budget.
            DefenseLog.WarnOnce(error, nameof(Price));
            return;
        }
        prices[missile.persistentID.Id] = price;
        DefenseLog.Info?.Invoke($"price tbm {Label(missile)}: loss={price.Loss:F0} yield={yield:F0} " +
            $"nuclear={price.Nuclear} target={(asset == null ? "none" : Label(asset))} " +
            $"lethal={BlastModel.LethalRadius(yield):F0}m fragment={BlastModel.FragmentRange(yield):F0}m" +
            (price.Capped ? " units-capped" : string.Empty));
    }

    /// <summary>Prices every unit inside the fragment range of the impact point.</summary>
    private static ThreatPrice Evaluate(Missile missile, GlobalPosition impact, float yield, float now)
    {
        float range = BlastModel.FragmentRange(yield);
        float lethal = BlastModel.LethalRadius(yield);
        var price = new ThreatPrice
        {
            Impact = impact,
            Yield = yield,
            Nuclear = yield >= BlastModel.NuclearYield,
            PricedAt = now
        };
        BattlefieldGrid.GetUnitsInRangeNonAlloc(impact, range, inRange);
        priced.Clear();
        Vector3 origin = impact.AsVector3();
        int examined = 0;
        int attackerHq = missile.NetworkHQ != null ? missile.NetworkHQ.GetInstanceID() : 0;
        foreach (var unit in inRange)
        {
            if (unit == null || unit.disabled || unit is Missile) continue;
            // Do not count the attacker's own units as loss.
            if (attackerHq != 0 && unit.NetworkHQ != null && unit.NetworkHQ.GetInstanceID() == attackerHq) continue;
            if (examined >= MaxUnitsExamined)
            {
                price.Capped = true;
                break;
            }
            examined++;
            float value = AssetValue(unit);
            if (value <= 0f) continue;
            var parts = CriticalParts(unit, origin, range);
            if (parts.Length == 0) continue;
            priced.Add((value, parts));
        }
        price.Loss = BlastModel.ExpectedLoss(yield, priced);
        if (price.Capped)
        {
            if (cappedWarned < 3)
            {
                cappedWarned++;
                DefenseLog.Warning?.Invoke($"Valuation capped at {MaxUnitsExamined} units for {Label(missile)}");
            }
            DefenseLog.Debug?.Invoke($"valuation capped for {Label(missile)} at {MaxUnitsExamined} units, lethal={lethal:F0}m");
        }
        if (price.Loss <= 0f)
            DefenseLog.Debug?.Invoke($"zero price for {Label(missile)} at {impact}: units={priced.Count} searched={inRange.Count}");
        return price;
    }

    /// <summary>Returns what the loss of this unit costs its owner: its price, doubled on an airbase.</summary>
    internal static float AssetValue(Unit unit)
    {
        if (unit?.definition == null) return 0f;
        float value = unit.definition.typeIdentity.strategic > unit.definition.value
            ? unit.definition.typeIdentity.strategic
            : unit.definition.value;
        if (unit is Building building && building.Networkairbase != null)
            value += Mathf.Max(value, 0f) * (AirbaseBonus - 1f);
        return value;
    }

    /// <summary>Builds the blast parts of a unit's critical parts that terrain does not shield.</summary>
    private static BlastPart[] CriticalParts(Unit unit, Vector3 origin, float range)
    {
        var selected = SelectCriticalParts(unit);
        if (selected.Count == 0) return Array.Empty<BlastPart>();
        var parts = new List<BlastPart>(selected.Count);
        foreach (var part in selected)
        {
            if (part == null) continue;
            Vector3 position = part.transform.position;
            float distance = Vector3.Distance(origin, position);
            if (distance > range) continue;
            // Parts behind terrain or map statics are shielded from the fragment trace.
            if (distance > 1f && Physics.Linecast(origin, position, PhysicsLayers.StaticsMask)) continue;
            var armor = part.GetArmorProperties();
            float footprint = Footprint(part);
            parts.Add(new BlastPart(distance,
                armor != null ? armor.blastArmor : 0f,
                armor != null ? armor.blastTolerance : 1f,
                part.hitPoints,
                footprint));
        }
        return parts.Count == 0 ? Array.Empty<BlastPart>() : parts.ToArray();
    }

    /// <summary>
    /// Returns the parts whose destruction disables a unit: a ship uses its own critical list
    /// (Ship.criticalParts, disabled at a ratio of them), other units the flagged criticalPart.
    /// When no part is flagged, every part is used so a prefab or mod without the flag still prices.
    /// </summary>
    internal static List<UnitPart> SelectCriticalParts(Unit unit)
    {
        var selected = new List<UnitPart>();
        if (unit == null) return selected;
        if (unit is Ship ship && ship.criticalParts != null && ship.criticalParts.Count > 0)
        {
            foreach (var part in ship.criticalParts)
            {
                if (part != null) selected.Add(part);
            }
            if (selected.Count > 0) return selected;
        }
        var all = unit.GetAllParts();
        if (all == null) return selected;
        var criticalField = HookTargets.PartCritical;
        if (criticalField != null)
        {
            foreach (var part in all)
            {
                if (part != null && criticalField.GetValue(part) is bool critical && critical) selected.Add(part);
            }
            if (selected.Count > 0) return selected;
        }
        foreach (var part in all)
        {
            if (part != null) selected.Add(part);
        }
        return selected;
    }

    /// <summary>Returns the squared average extent FragTrace uses as the exposed footprint.</summary>
    private static float Footprint(UnitPart part)
    {
        var collider = part.GetComponentInChildren<Collider>();
        if (collider == null) return 0.01f;
        Vector3 extents = collider.bounds.extents;
        float average = (extents.x + extents.y + extents.z) * 0.3333f;
        return Mathf.Max(average * average, 0.01f);
    }

    private static string Label(Unit unit) =>
        unit == null ? "unknown" : $"{unit.definition?.jsonKey ?? unit.unitName}#{unit.persistentID}";

    /// <summary>Drops prices for missiles that have left the battlefield.</summary>
    internal static void Prune(HashSet<uint> live)
    {
        if (prices.Count == 0) return;
        stale.Clear();
        foreach (var id in prices.Keys)
        {
            if (!live.Contains(id)) stale.Add(id);
        }
        foreach (var id in stale) prices.Remove(id);
    }
}
