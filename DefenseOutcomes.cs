using System.Collections.Generic;
using UnityEngine;

namespace TbmDefense;

/// <summary>
/// Measures what actually happened to each incoming TBM: when it launched, how many interceptors
/// were fired at it and by which site, and whether it was shot down or impacted.
/// </summary>
/// <remarks>
/// Launches are new interceptor missiles whose target is a TBM; interceptions are TBMs that left
/// the battle without detonating; impacts are TBMs whose Detonate ran. The outcome is logged once
/// per TBM at Info and kept in a small tally so a session can be summarised.
/// </remarks>
internal static class DefenseOutcomes
{
    private sealed class Track
    {
        internal uint TargetId;
        internal float LaunchedAt;
        internal float LastSeenAt;
        internal GlobalPosition LastPosition;
        internal float LastAltitude;
        internal float LastSpeed;
        internal int Interceptors;
        internal uint FirstSite;
        internal bool Detonated;
        internal bool Armed;
    }

    private static readonly Dictionary<uint, Track> tracks = new();
    private static readonly HashSet<uint> seenInterceptors = new();
    private static readonly List<uint> stale = new();
    private static int intercepted;
    private static int impacted;
    private static int escaped;

    /// <summary>Clears every track and tally when the plugin unloads or a level changes.</summary>
    internal static void Reset()
    {
        tracks.Clear();
        seenInterceptors.Clear();
        stale.Clear();
        intercepted = 0;
        impacted = 0;
        escaped = 0;
    }

    /// <summary>Records the launch of an incoming TBM so its engagement can be measured.</summary>
    internal static void OnLaunch(Missile threat, GlobalPosition aimPoint, ThreatPrice price, float now)
    {
        if (threat == null) return;
        uint id = threat.persistentID.Id;
        tracks[id] = new Track
        {
            TargetId = threat.targetID.Id,
            LaunchedAt = now,
            LastSeenAt = now,
            LastPosition = threat.GlobalPosition(),
            LastAltitude = threat.radarAlt,
            LastSpeed = threat.speed
        };
        DefenseLog.Info?.Invoke($"launch tbm {DefenseCoordinator.Label(threat)}: target=" +
            $"{TargetLabel(threat)} yield={price.Yield:F0} loss={price.Loss:F0} nuclear={price.Nuclear} " +
            $"reliable={DefenseValuation.IsReliable(price)}");
    }

    /// <summary>Refreshes the last known state of an incoming TBM and detects new interceptors.</summary>
    internal static void Observe(Missile threat, Missile interceptor, float now)
    {
        if (threat == null) return;
        uint id = threat.persistentID.Id;
        if (!tracks.TryGetValue(id, out var track))
        {
            track = new Track { TargetId = threat.targetID.Id, LaunchedAt = now };
            tracks[id] = track;
        }
        track.LastSeenAt = now;
        track.LastPosition = threat.GlobalPosition();
        track.LastAltitude = threat.radarAlt;
        track.LastSpeed = threat.speed;
    }

    /// <summary>Records an interceptor fired at a TBM, once per interceptor missile.</summary>
    internal static void OnInterceptor(Missile interceptor, uint threatId, float now)
    {
        if (interceptor == null) return;
        if (!seenInterceptors.Add(interceptor.persistentID.Id)) return;
        if (!tracks.TryGetValue(threatId, out var track)) return;
        track.Interceptors++;
        uint site = interceptor.ownerID.IsValid ? interceptor.ownerID.Id : 0u;
        if (track.FirstSite == 0u) track.FirstSite = site;
        var weapon = interceptor.definition?.jsonKey ?? interceptor.unitName ?? "unknown";
        DefenseLog.Info?.Invoke($"fire tbm {ThreatLabel(threatId)}: interceptor={weapon} site={SiteLabel(site)} " +
            $"committed={track.Interceptors} elapsed={now - track.LaunchedAt:F1}s");
    }

    /// <summary>Records that a TBM detonated, so its removal is reported as an impact, not a kill.</summary>
    internal static void OnDetonate(Missile threat, bool armed)
    {
        if (threat == null) return;
        uint id = threat.persistentID.Id;
        if (tracks.TryGetValue(id, out var track))
        {
            track.Detonated = true;
            track.Armed = armed;
            return;
        }
        tracks[id] = new Track
        {
            LaunchedAt = Time.timeSinceLevelLoad,
            LastSeenAt = Time.timeSinceLevelLoad,
            LastPosition = threat.GlobalPosition(),
            Detonated = true,
            Armed = armed
        };
    }

    /// <summary>Prunes tracks for TBMs that have left the battle and reports their outcome.</summary>
    internal static void Prune(HashSet<uint> live, float now)
    {
        if (tracks.Count == 0) return;
        stale.Clear();
        foreach (var id in tracks.Keys)
        {
            if (!live.Contains(id)) stale.Add(id);
        }
        foreach (var id in stale)
        {
            var track = tracks[id];
            tracks.Remove(id);
            Report(id, track, now);
        }
    }

    private static void Report(uint id, Track track, float now)
    {
        if (DefenseLog.Info == null) return;
        float flight = track.LastSeenAt > 0f && track.LaunchedAt > 0f ? track.LastSeenAt - track.LaunchedAt : 0f;
        var label = ThreatLabel(id);
        if (track.Detonated)
        {
            impacted++;
            DefenseLog.Info?.Invoke($"impact tbm {label}: armed={track.Armed} pos={track.LastPosition} " +
                $"interceptors={track.Interceptors} flight={flight:F1}s");
            return;
        }
        if (track.Interceptors > 0)
        {
            intercepted++;
            DefenseLog.Info?.Invoke($"kill tbm {label}: interceptors={track.Interceptors} " +
                $"site={SiteLabel(track.FirstSite)} flight={flight:F1}s");
            return;
        }
        escaped++;
        DefenseLog.Debug?.Invoke($"lost tbm {label}: no interceptor, flight={flight:F1}s");
    }

    /// <summary>Returns a one-line engagement summary of the session so far.</summary>
    internal static string Summary() =>
        $"outcomes intercepted={intercepted} impacted={impacted} lost={escaped}";

    private static string TargetLabel(Missile threat)
    {
        if (threat == null || !threat.targetID.TryGetUnit(out var target) || target == null) return "none";
        return DefenseCoordinator.Label(target);
    }

    private static string ThreatLabel(uint id) =>
        UnitRegistry.TryGetUnit(new PersistentID { Id = id }, out var threat) && threat != null
            ? DefenseCoordinator.Label(threat)
            : "tbm#" + id;

    private static string SiteLabel(uint id) =>
        id != 0 && UnitRegistry.TryGetUnit(new PersistentID { Id = id }, out var site) && site != null
            ? DefenseCoordinator.Label(site)
            : "#" + id;
}
