using System;
using System.Collections.Generic;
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
    // True when the blast valuation produced nothing and the aimed-at asset's own value stood in.
    internal bool Fallback;
    internal uint AssetId;
}

/// <summary>
/// Launch-time threat valuation: expected loss at the impact point from the warhead's own yield,
/// using the game's blast model. Priced once per launch and cached per missile.
/// </summary>
/// <remarks>
/// The price is derived from the warhead payload (BlastModel), an area query (BattlefieldGrid) and one
/// linecast per critical part inside the fragment range. The dictionary is server-side only: every
/// targeting decision is server-authoritative, so no sync var is added. A reliable price is re-priced
/// only when the impact point moves more than <see cref="RepriceDistance"/> metres (or the fragment
/// range for a nuclear warhead). A failed or zero price falls back to the aimed-at asset's value and
/// is retried slowly, only when the target or impact actually changed.
/// </remarks>
internal static class DefenseValuation
{
    internal const float RepriceDistance = 200f;
    // A failed price is retried at most this often, and only if the impact moved past this margin.
    internal const float ZeroRetrySeconds = 5f;
    internal const float ZeroRetryDistance = 50f;
    // Worst case is a large salvo of nuclear TBMs; cap the units priced per launch.
    internal const int MaxUnitsExamined = 512;
    // A building attached to an airbase is worth more than its own price: one warhead flattens an apron.
    internal const float AirbaseBonus = 2f;

    private static readonly Dictionary<uint, ThreatPrice> prices = new();
    private static readonly Dictionary<uint, float> zeroLogged = new();
    private static readonly List<Unit> inRange = new();
    private static readonly List<(float Value, BlastPart[] Parts)> priced = new();
    private static readonly List<uint> stale = new();
    private static int cappedWarned;

    /// <summary>Clears cached prices when the plugin unloads or a level changes.</summary>
    internal static void Reset()
    {
        prices.Clear();
        zeroLogged.Clear();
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

    /// <summary>Returns whether a price came from the blast model rather than the asset-value fallback.</summary>
    internal static bool IsReliable(in ThreatPrice price) => price.Loss > 0f && !price.Fallback;

    /// <summary>
    /// Returns whether the mod should defend this threat. A nuclear warhead is always defended and
    /// an unreliable price never suppresses, so vanilla single shot only applies to a reliable,
    /// non-nuclear threat below the floor.
    /// </summary>
    internal static bool IsWorthDefending(Unit threat)
    {
        if (!TryGetPrice(threat, out var price)) return true;
        return DefensePolicy.IsDefendable(price.Loss, price.Nuclear, IsReliable(price), TbmDefensePlugin.MinExpectedLoss);
    }

    /// <summary>Prices a TBM at launch and caches the expected loss by its persistent id.</summary>
    internal static void PriceAtLaunch(Missile missile, GlobalPosition aimPoint, float now)
    {
        if (missile == null) return;
        var impact = TbmDefensePlugin.ValuationSource == DefenseValuationSource.DefendersPicture
            ? DefendersImpact(missile, aimPoint)
            : aimPoint;
        Price(missile, impact, now, first: true);
        ThreatPrice price;
        TryGetPrice(missile, out price);
        DefenseOutcomes.OnLaunch(missile, impact, price, now);
    }

    /// <summary>
    /// Re-prices a threat when a reliable price has moved far enough to change what is at risk, and
    /// retries a failed or zero price only when the target or impact actually changed. Also prices
    /// one that launched without a price, for example after a missed hook.
    /// </summary>
    internal static void Refresh(Missile missile, GlobalPosition impact, float now)
    {
        if (missile == null) return;
        uint id = missile.persistentID.Id;
        if (!prices.TryGetValue(id, out var price))
        {
            Price(missile, impact, now, first: true);
            return;
        }
        uint assetId = ResolveAsset(missile) is { } asset ? asset.persistentID.Id : 0u;
        if (!IsReliable(price))
        {
            // Retry slowly and only on a real change: a static off-target aim point stays put.
            if (now - price.PricedAt < ZeroRetrySeconds) return;
            if (assetId == price.AssetId && FastMath.Distance(price.Impact, impact) <= ZeroRetryDistance) return;
            Price(missile, impact, now, first: false);
            return;
        }
        float threshold = Mathf.Max(RepriceDistance, BlastModel.FragmentRange(price.Yield));
        if (assetId == price.AssetId && FastMath.Distance(price.Impact, impact) <= threshold) return;
        Price(missile, impact, now, first: false);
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
    internal static void Price(Missile missile, GlobalPosition impact, float now, bool first = true)
    {
        if (missile == null) return;
        float yield = missile.GetYield();
        var asset = ResolveAsset(missile);
        ThreatPrice price;
        try
        {
            price = Evaluate(missile, impact, yield, now, asset);
        }
        catch (Exception error)
        {
            // Pricing is best-effort: fall back to the targeted asset's value rather than dropping it.
            DefenseLog.WarnOnce(error, nameof(Price));
            price = FallbackPrice(impact, yield, now, asset);
        }
        uint id = missile.persistentID.Id;
        bool previousReliable = prices.TryGetValue(id, out var previous) && IsReliable(previous);
        float previousLoss = previous.Loss;
        prices[id] = price;

        // A first price and a material change are worth Info; a re-price is Debug.
        bool material = first || !IsReliable(price) != !previousReliable ||
            Mathf.Abs(price.Loss - previousLoss) >= Mathf.Max(1f, previousLoss * 0.1f);
        var line = $"price tbm {Label(missile)}: loss={price.Loss:F0} yield={yield:F0} nuclear={price.Nuclear} " +
            $"target={(asset == null ? "none" : Label(asset))} targeted={price.Fallback} " +
            $"lethal={BlastModel.LethalRadius(yield):F0}m fragment={BlastModel.FragmentRange(yield):F0}m" +
            (price.Capped ? " units-capped" : string.Empty);
        if (material) DefenseLog.Info?.Invoke(line);
        else DefenseLog.Debug?.Invoke(line);
    }

    /// <summary>Returns the fallback price used when the blast valuation produced nothing.</summary>
    private static ThreatPrice FallbackPrice(GlobalPosition impact, float yield, float now, Unit asset)
    {
        var price = new ThreatPrice
        {
            Impact = impact,
            Yield = yield,
            Nuclear = yield >= BlastModel.NuclearYield,
            PricedAt = now,
            AssetId = asset != null ? asset.persistentID.Id : 0u
        };
        if (asset != null)
        {
            price.Loss = AssetValue(asset);
            price.Fallback = price.Loss > 0f;
        }
        return price;
    }

    /// <summary>Prices every unit inside the fragment range of the impact point.</summary>
    private static ThreatPrice Evaluate(Missile missile, GlobalPosition impact, float yield, float now, Unit asset)
    {
        float range = BlastModel.FragmentRange(yield);
        var price = new ThreatPrice
        {
            Impact = impact,
            Yield = yield,
            Nuclear = yield >= BlastModel.NuclearYield,
            PricedAt = now,
            AssetId = asset != null ? asset.persistentID.Id : 0u
        };
        BattlefieldGrid.GetUnitsInRangeNonAlloc(impact, range, inRange);
        priced.Clear();
        // BattlefieldGrid works in global coordinates while transforms and Physics.Linecast are local
        // to the floating origin, so the impact point is converted once into the scene frame.
        Vector3 originLocal = DefensePolicy.ToLocal(impact, Datum.originPosition);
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
            var parts = CriticalParts(unit, originLocal, range);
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
            DefenseLog.Debug?.Invoke($"valuation capped for {Label(missile)} at {MaxUnitsExamined} units");
        }
        if (price.Loss > 0f) return price;

        // Nothing was priced at the impact point: fall back to what the TBM is aimed at instead of
        // reading zero, so a missed heavy-mortar or an off-target aim point still defends the asset.
        var fallback = FallbackPrice(impact, yield, now, asset);
        price.Loss = fallback.Loss;
        price.Fallback = fallback.Fallback;
        uint id = missile.persistentID.Id;
        if (zeroLogged.TryGetValue(id, out float logged) && now - logged < ZeroRetrySeconds) return price;
        zeroLogged[id] = now;
        DefenseLog.Debug?.Invoke($"zero price for {Label(missile)} at {impact}: units={priced.Count} " +
            $"searched={inRange.Count} fallback={price.Loss:F0}");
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
    private static BlastPart[] CriticalParts(Unit unit, Vector3 originLocal, float range)
    {
        var selected = SelectCriticalParts(unit);
        if (selected.Count == 0) return Array.Empty<BlastPart>();
        var parts = new List<BlastPart>(selected.Count);
        foreach (var part in selected)
        {
            if (part == null) continue;
            Vector3 position = part.transform.position;
            float distance = Vector3.Distance(originLocal, position);
            if (distance > range) continue;
            // Parts behind terrain or map statics are shielded from the fragment trace.
            if (distance > 1f && Physics.Linecast(originLocal, position, PhysicsLayers.StaticsMask)) continue;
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
        if (zeroLogged.Count == 0) return;
        stale.Clear();
        foreach (var id in zeroLogged.Keys)
        {
            if (!live.Contains(id)) stale.Add(id);
        }
        foreach (var id in stale) zeroLogged.Remove(id);
    }
}
