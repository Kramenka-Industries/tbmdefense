# TbmDefense implementation plan

Mod for Nuclear Option 0.35.4 that makes airbases survive tactical ballistic missile
(TBM) strikes by letting several long-range SAM sites engage the same incoming TBM.

## Problem

A TBM is engaged by exactly one launcher. Every other air-defence site scores the
TBM as unengageable once the first interceptor is in flight, so a single leak (or a
single destroyed launcher) lets a Mach 4 Piledriver through. The behaviour is
deliberate in the game's target scoring, not a bug:

| Gate | Location | Effect on a TBM |
| --- | --- | --- |
| `CalcAttacksNeeded` = `max(damageTolerance, 0.1) / max(pK, 0.01)` | `WeaponInfo.cs:117` | Piledriver has `damageTolerance = 0`, so one shot is "enough" |
| `if (missileAttacks > CalcAttacksNeeded) { waitingForAlliedAttacks = true; return MinValue; }` | `CombatAI.cs:123` | After the first interceptor launches, every other site scores the TBM `float.MinValue` |
| `threat /= 1 + 2 * max(missileAttacks + attackers, 0)` | `CombatAI.cs:128` | Score collapses per additional shooter |
| `CalcAttacksNeeded - missileAttacks > 0` and `!TargetHasInboundMissiles(unit)` | `FireControl.cs:426`, `FireControl.cs:454` | A battery's salvo planner refuses a target that already has an inbound interceptor |
| `Missile.InterceptPriority`: `value - targetValue * pK` vs `value - interceptorValue` | `Missile.cs:1335` | Intercepting a cheap TBM to save a `value = 60` control tower scores as cost-ineffective |
| `Turret.ChooseTarget` clears `potentialTargets` every assessment interval (2 s) | `Turret.cs:406`, `Turret.cs:467` | A TBM not chosen this cycle is forgotten until re-detected |
| `ShipAI.AssessHQTargets` skips `radarAlt > 10f \|\| speed > 100f` | `ShipAI.cs:478` | Incoming TBMs are invisible to a ship's own target assessment |

Targeting is fully server-authoritative (`attachedUnit.IsServer` in `Turret.cs:218`
and `FireControl.cs:203`), so all decisions must be made on the server and published
through the existing `Unit.RpcSetStationTargets` path.

## Scope

Only interceptors that can physically reach a re-entering Piledriver take part:

- **R9 Stratolance launcher** (`VehicleDefinition;StratoLance R9 Launcher;SAM R`,
  15 km, `Turret` + `FireControl` datalink)
- **T9K41 Boltstrike** (`SAM R`, own 17 km radar, 16 VLS, `Turret` + `FireControl`)
- **NL-98 on the Argus-class frigate** (ship weapon station, same `Turret` path)

Short-range IR/AAA (AFV8, Linebreaker SAM, CIWS, laser, 30 mm SPAAG) stay vanilla:
they cannot reach a TBM, so doubling them only drains ammunition.

A launcher qualifies when its `WeaponInfo` reports `effectiveness.antiMissile > 0`,
is not a gun and satisfies the configured minimum range. That filter is measured at
startup, not hard-coded to names, so weapon mods are handled the same way.

## Phases

### Phase 0 — Scaffold and measure (no behaviour change)

- Plugin project with the same build layout as `simcity`: `Directory.Build.props`,
  `global.json`, `NuGet.Config`, `TbmDefense.csproj`, `justfile`
  (`build`, `test`, `install`, `inspect`), `tools/AssemblyInspector`.
- `DefenseLog` with `Errors/Warnings/Info/Debug/Trace`, all detailed output on the
  BepInEx Info channel so `LogOutput.log` captures it without global debug logging.
- Startup catalogue dump: every defensive weapon mounted on any unit definition with
  `antiMissile`/`antiAir`, `minRange`/`maxRange`, `pK`, `costPerRound`, `nuclear`,
  `gun`, `energy`, plus the units and prefab parts that carry it. This resolves the one
  unknown the decompiled text cannot answer: the `WeaponInfo` asset values for the R9,
  the Boltstrike and the NL-98.
- Hook probe: the planned patch targets are resolved by reflection and reported as
  found/missing, so a game update that renames a private method degrades to vanilla
  with a log line instead of throwing.

No Harmony patches are applied in this phase.

Delivered as `DefenseCatalogue` (catalogue dump, hung off `Encyclopedia.AfterLoad`) and
`HookTargets` (probe, also asserted by `just test`). Weapon classification is split into
value checks that take a `RoleIdentity` and asset checks that take a `WeaponInfo`,
because a `UnityEngine.Object` constructed without a native instance compares equal to
`null`. The measured values are the first thing to read back in `LogOutput.log`
(grep `interceptor` / `defensive`) before starting Phase 1.

### Phase 1 — Read-only diagnosis

Server-only diagnostic pass (once per second) that walks incoming TBM `Missile`s
(`GetComponent<BallisticMissileGuidance>() != null`) and logs, per launcher site,
which gate stopped the engagement: missing track, stale track
(`lastSpottedTime > 4 s`), `CalcAttacksNeeded` vs `missileAttacks`/`attackers`,
`AnalyzeTarget` result class (`MinValue`, `~0`, positive), or whether the TBM
survived the 2 s `potentialTargets` clear. `DryRun = true` ships first.

The pass treats an aircraft hardpoint or a station below `LauncherMinRange`
(default 15 km, so the RAM-45 on the Boltstrike qualifies and IRM-S2 does not) as
not a launcher site, and only reports sites whose `maxRange` covers the missile.
Each site line carries the threat id, the turret acquisition `mode=`, and for a
zero opportunity a `why=` reason (`range`, `altitude`, `speed`, `signature`,
`armor-tier`, `value-veto`, `viability`, `typelookup`) classified in the game's
own evaluation order. Output is change-driven (one line per gate-state change) with
a per-tick line budget, because BepInEx writes each line synchronously on the main
thread.

### Phase 2 — Per-weapon redundancy

- Postfix `WeaponInfo.CalcAttacksNeeded(Unit)`: for a qualifying launcher against a TBM return
  `max(vanilla, InterceptorsPerThreat)` (default 2, cap 3). This one value feeds
  `CombatAI.AnalyzeTarget`, `FireControl.HQTargetAssessment`,
  `FireControlTarget.shotsRequired` and the salvo planner, so it lifts the
  "already handled" block everywhere at once.
- Prefix `FireControl.TargetHasInboundMissiles(Unit)`: report `false` for a TBM that
  still has redundancy budget, so a battery does not drop a TBM it just launched at.

This gives double-tapping by the *same* battery, not by different sites.

Both patches are gated on the server simulation and are inert while `DryRun` is
set, so the same session can compare vanilla against the budget. `DefensePolicy`
holds the pure budget rule (`TbmBudget`, `AttacksNeededForTbm`, `HasRedundancy`) and
is covered by `tools/DefenseTests`. Measured on 0.35.4: vanilla needs are 0.03 (R9),
0.07 (NL-98, RAM-45) and 0.10 (MMR-S3), so any inbound interceptor collapses
`AnalyzeTarget` to `MinValue`; the budget lifts that to two (or three).

### Phase 3 — Cross-site defence coordinator (the feature)

**Ordered response (implemented first, main run 3).** `DefenseCoordinator` ticks at
0.25 s on the server and, for every incoming TBM, names the one launcher site that
should engage it. Candidates are the sites whose TBM launcher station is in range, has
ammo, is not reloading, has a fresh track and scores positively in `CombatAI.AnalyzeTarget`
without the previous assignment hold. Sites rank by distance
from the site to the impact point (`DefenseAssignment`). The impact point is the
defended asset's position, or the TBM's predicted impact from its velocity and
`Kinematics.FallTime` when the target is unresolved.

- Preferred assignment instead of an exclusive reservation, per launcher (two trailers
  sharing a fire control are separate candidates): candidates rank by the launcher's
  remaining range envelope (`maxRange - threatDistance`, most time to intercept), then
  by distance to the impact point. Measured on 0.35.4, the 15 km RAM-45 preferred by
  proximity fired a median 6.8 s before impact and leaked 15 of 17 shots, while the
  50 km R9 fired 20 s before impact and stopped 15 of 25. Capacity is counted across
  ticks, at most `MaxAssignmentsPerSite` preferred threats per launcher. The preferred
  launcher has priority first, the window widens to a second launcher after 2 s and to
  every eligible launcher after 4 s (`EngagementPlan.SecondSiteSeconds` /
  `AllSitesSeconds`, matched to the game's 2 s `targetAssessmentInterval`). Any launch
  restarts the window, which keeps the interceptor budget. Once every candidate has
  fired, the closest may fire again up to the budget, keeping a single-site scenario
  double-tapping.
- The preferred launcher's opportunity is replaced with a dominant score
  (`DefenseInjection.PreferredScore`), so the game's own `Turret.ChooseTarget` and
  fire-control scoring choose the designated TBM over nearer cheaper ones, and its
  `ChooseTarget` is re-invoked immediately on assignment (`DefenseInjection.Nudge`).
- Candidates must be able to fire and aim right now: station ammo above the reserve,
  not reloading, a live non-stowed turret whose firing cones admit the TBM, plus the
  existing range, impact-margin and vanilla-score checks. The reserve is also enforced
  in `AnalyzeTarget`, so a turret never fires below it.
- A launcher gets six simulation seconds to launch. Changing the assignment or the
  number of in-flight interceptors restarts the timer. A timeout takes that launcher
  out of consideration for at least six simulation seconds. Try all other launchers
  before retrying the oldest timeout. With no candidates, scoring continues without a
  hold. Once the budget is spent, all qualifying launchers hold. Widening is logged as
  `widen tbm ...: allowed=<n> (<sites>) after <s>s`.
- Launchers registered to one radar controller or subscribed to one salvo
  planner share an assignment and
  shot history. Their nearest ready launcher determines the rank. The game
  distributes the target among registered turrets. Other holds follow the
  station owner, falling back to the analyzer when the owner is unavailable.
- Injection is three optional patches: `CombatAI.AnalyzeTarget` postfix zeroes the
  opportunity for a launcher outside the current window and dominates the preferred
  one, `Turret.ChooseTarget` prefix re-adds the eligible TBM to `potentialTargets`
  when the faction track is fresh and the station can fire, and `FireControlTarget`'s
  constructor postfix caps `shotsRequired` to one round per site per salvo. No patch
  fires anything; the game still shoots. Only the preferred launcher consumes one of
  its `MaxAssignmentsPerSite` slots (per launcher, sticky while valid); every allowed
  launcher has the threat re-added to its candidate list.
- A wave as large as the ready launchers gets one interceptor per threat
  (`DefensePolicy.WaveBudget`), and an unreliable price gets one, so ammunition is
  spread over the wave instead of doubling up on one TBM.
- The coordinator runs while `DryRun` is set too, so the diagnosis can log the
  assignment it would make without changing gameplay. Site lines carry
  `rank=<n>` (0 = closest to the impact) and `rank=<n>*` for the assigned site.

Measured on 0.35.4 (run 2, `DryRun = false`): Phase 2 raised the requirement to 2 and
produced three interceptors at a TBM in 101 samples (near-simultaneous turret
assessments before `missileAttacks` counts the launch). The ordered response removes
that race by holding every site but one, and the `shotsRequired` cap stops a single
battery's salvo from spending both slots.

**Threat valuation and policy (implemented).** `DefenseValuation` prices each TBM at
launch from `BallisticMissileGuidance.Initialize`'s fixed aim point (`knownPos`),
using the game's own blast model (`BlastModel`), one `BattlefieldGrid` area query and
one `Physics.Linecast` per critical part on `PhysicsLayers.StaticsMask`. Each unit
counts once at the lethality of its most exposed critical part, weighted by its value
(`definition.value` or `typeIdentity.strategic`, doubled for a building attached to an
airbase). Prices live in a server-side dictionary keyed by persistent id; a threat is
re-priced only when its impact point moves more than 200 m, and at most 512 units are
examined per launch (logged when the cap bites). A threat that launched without a price
is priced by the coordinator on its next pass, so a missed hook degrades to a late
price rather than no valuation.

- `DefensePolicy` (pure, tested): `DesiredInterceptors` (2, or 3 at or above
  `HighValueLoss` or for a nuclear warhead, never above the cap), `ShouldDefend`
  (`MinExpectedLoss` floor), `HasAmmoReserve` (`ReserveAmmoFraction` of `FullAmmo`),
  `WithinSiteCapacity` (`MaxAssignmentsPerSite`), `WithinImpactRange`
  (`0.7 * maxRange`) and `RankThreats` (descending expected loss, ties by id).
- The coordinator defends threats in descending expected-loss order, so limited
  ammunition and per-site capacity go at the warhead that costs most. A threat below
  the floor releases its plan, so vanilla single shot applies again; the same gate
  disables `CalcAttacksNeeded` and `TargetHasInboundMissiles` for it.
- A station below its ammunition reserve or outside `0.7 * maxRange` of the impact
  point is not a candidate. A shared battery at `MaxAssignmentsPerSite` outstanding
  assignments is skipped for lower-priority threats.
- `Missile.InterceptPriority` prefix feeds the expected loss into the value veto
  instead of the aimed-at unit's own value, so intercepting a cheap TBM bound for an
  expensive asset is no longer scored as cost-ineffective. It weighs
  `max(expected loss, aimed-at value)` (`DefensePolicy.EffectiveVetoValue`), so the
  override is never stricter than vanilla: a zero price on empty ground or an off-target
  aim point cannot zero every launcher. The diagnosis probes the vanilla veto so
  `why=value-veto` still means the game refused it.
- The launch aim point is led to the predicted intercept point
  (`DefensePolicy.LeadAimPoint`, the guidance's own velocity clamp and `FallTime`), a
  zero price is re-tried at most once a second as the target moves, and critical parts
  fall back to `Ship.criticalParts` for a ship and to all parts when no part is flagged,
  so a moving or un-flagged asset is priced instead of reading zero.
- `MinExpectedLoss` suppression is logged once per threat as `suppress tbm ...: loss=...
  < MinExpectedLoss=...`, and `defend tbm ...` when it recovers. A nuclear warhead is
  never suppressed and an unreliable price never suppresses; an unreliable price keeps
  the baseline budget (`DefensePolicy.BudgetFor`). When the blast valuation produces
  nothing, the aimed-at asset's own value is used as the fallback price
  (`ThreatPrice.Fallback`).
- The impact point is a `GlobalPosition` while transforms and `Physics.Linecast` live in
  the floating-origin scene frame, so it is converted once with
  `DefensePolicy.ToLocal(impact, Datum.originPosition)` before distances are measured.
  A wrong frame made every part read out of range and every price zero.
- `DefenseOutcomes` measures what happened: `launch tbm` on the first price, `fire tbm`
  for each new interceptor whose target is a TBM (with site and committed count),
  `impact tbm` when `Missile.Detonate` ran, and `kill tbm` when the TBM left the battle
  without detonating. A failed or zero price is retried at most every 5 s and only when
  the target or impact changed, and material price changes log at Info while re-prices
  log at Debug.
- BepInEx hides `Info` when its own config sets `Logging.Disk.LogLevels` without
  `Info`; keep `Message, Info` there to see the catalogue, diagnosis, prices and
  assignments.
- `ValuationSource` selects `LaunchValue` (default, deterministic and cheap) or
  `DefendersPicture` (projects the impact point from the defender's own track of the
  missile). Use `DefendersPicture` in PvP; co-op and single-player are indifferent.

**Launcher catalogue.** Sites = units (R9 trailers, Boltstrikes, optionally ships)
owning a TBM-capable `WeaponStation`. Per site: `PersistentID`, position, station
index, `Ammo`/`FullAmmo`, reload state, turret alive/stowed/disabled.

**Threat catalogue.** Incoming `Missile`s with a `BallisticMissileGuidance` seeker,
resolved to the defended asset through `targetID`. Asset value is
`definition.value`, or `typeIdentity.strategic` for strategic assets, plus a bonus
when the asset is a building attached to a friendly `Airbase`
(`Unit.GetAirbase()` / `Building.Networkairbase`).

**Threat valuation.** The target's own value understates what a Piledriver costs: one
warhead flattens an apron. So the threat level is the *expected loss at the impact
point*, not the price of the aimed-at unit.

Priced once, at launch, on the server, from the warhead's own yield using the game's
blast model (`BlastModel`, reproducing `DamageEffects.FragTrace`):

- fragment range `yield^(1/3) * 20 m`, lethal radius `yield^(1/3) * 13 m` (the same
  radius `CombatAI.GetExclusionRadius` and `Missile.CheckExclusionZone` use);
- overpressure `25000 / max(d / yield^(1/3), 1)^3`, attenuated by
  `clamp01((yield^(1/3) * 500 - blastArmor) / (blastArmor * 2))`, then reduced by
  `blastArmor` and `blastTolerance`, then compared with the part's `hitPoints`
  (mechanics identical to `UnitPart.TakeDamage`, where one destroyed `criticalPart`
  disables the whole unit);
- each unit counts once, at the lethality of its most exposed critical part, weighted
  by `definition.value`; parts behind terrain are dropped by a `Physics.Linecast` on
  `PhysicsLayers.StaticsMask`.

Measured against the shipped prefabs, this grades as expected: a 500 kg HE Piledriver
destroys a 100 hp structure inside ~70 m and damages one out to ~140 m; a 20 kt
warhead destroys everything inside 3.5 km, which is the game's own exclusion radius.

Where the number lives: a server-side dictionary keyed by the missile's `PersistentID`.
No new sync var is added — every targeting decision is server-authoritative anyway, and
a client that disagreed about the number could not act on it. Re-priced if the impact
point moves more than 200 m (retarget in flight), otherwise cached from launch and
carried across `TargetIDChanged`.

Computing it at launch requires the aim point fixed there, which is
`BallisticMissileGuidance.Initialize` (`knownPos`); `SetAimpoint` runs every 0.5 s in
flight and must not re-price. One `BattlefieldGrid` query plus a linecast per critical
part, once per launch.

Fairness: the launch-time figure is derived from the *firing* HQ's tracking, which a
defender may not have. `ValuationSource` selects `LaunchValue` (default: deterministic
and cheap) or `DefendersPicture`, which projects the impact point from the defender's
own track of the missile (position plus velocity, using `Kinematics.FallTime`) and
prices that instead. PvP should use `DefendersPicture`; co-op and single-player are
indifferent.

**Policy (`DefensePolicy`, pure C#, unit-tested).**

- `DesiredInterceptors` = 2, or 3 when the expected loss is at or above
  `HighValueLoss`. A nuclear warhead can be given the 3 as well, on the grounds that
  its lethal radius is measured in kilometres.
- TBMs are defended in descending expected-loss order, so the limited ammunition goes
  at the warhead that costs most.
- Below `MinExpectedLoss` the TBM is left to vanilla single-shot behaviour: empty
  ground is not worth a missile.
- `Missile.InterceptPriority`'s value veto is fed the expected loss instead of the
  target's own value, so intercepting a cheap TBM bound for a 2500-value refinery is no
  longer scored as cost-ineffective.
- Assignment is site-disjoint: never two stations of one site on one TBM, and at most
  `MaxAssignmentsPerSite` outstanding assignments per site.
- Assignments are sticky until the threat is destroyed, impacts, or the interceptor is
  consumed, so the 2 s re-assessment cannot drop them.
- Geometry: only sites with positive `CombatAI.InterceptViability` that will still be
  inside `0.7 * maxRange` while the TBM is above the defended asset; prefer the site
  nearest that asset.
- Ammunition reserve: never fire below `ReserveAmmoFraction` of `FullAmmo`, one round
  per (site, threat) per salvo.

**Injection** through the game's own firing path, never by calling `Fire` directly:

- `Turret.ChooseTarget` prefix re-adds the designated TBM to the private
  `potentialTargets` before the clear; postfix forces the designation when vanilla
  chose nothing better, keeping the `attackers++` / `onDisableUnit` /
  `RpcSetStationTargets` bookkeeping intact (`Turret.cs:415-465`).
- `CombatAI.AnalyzeTarget` postfix replaces `MinValue`/damped scores for a designated
  (station, threat) pair with an opportunity that ignores `missileAttacks + attackers`
  up to the redundancy budget and skips `Missile.InterceptPriority`'s value veto while
  keeping the range, altitude, speed and viability checks.
- `FireControl.HQTargetAssessment` prefix lets one extra salvo entry through for a
  designated TBM, only for the site the coordinator picked, and never while
  `planningSalvo` is set (its lists are shared with the `PlanSalvo`/`LaunchSalvo`
  coroutines).

All decisions require `attachedUnit.IsServer` and publish through
`Unit.RpcSetStationTargets` / `WeaponStation.SetStationTargets`, so clients see the
same turret targets and no new RPCs are added.

### Phase 4 — Ships

If Phase 0/1 shows the Argus NL-98 is driven by `ShipAI.AssessHQTargets` rather than
`FireControl`, patch that filter to include incoming TBMs bound for the ship or a
nearby friendly asset. Otherwise no ship patch is added.

### Phase 5 — Configuration, tests, documentation, install

`[Defense]` keys: `Enabled`, `InterceptorsPerThreat`, `MaxInterceptorsPerThreat`,
`HighValueLoss`, `MinExpectedLoss`, `ValuationSource`, `MaxAssignmentsPerSite`,
`ReserveAmmoFraction`, `LauncherMinRange`, `IncludeShips`, `DryRun`.
`[Logging] Verbosity`. All of these keys exist; `HighValueLoss` and `MinExpectedLoss`
defaults are tuned from the `loss=` values logged at launch.

`tools/DefenseTests` covers `DefensePolicy` on plain structs: budget selection,
site-disjointness, stickiness, reserve, escalation to 3 above `HighValueLoss`,
ordering by expected loss, and that low-value and short-range threats are left to
vanilla. `BlastModel` is already covered there.

## Risks

- **Ammunition drain.** This deliberately overrides a cost model. Reserve fraction,
  per-site cap and `MinExpectedLoss` bound the cost; every extra shot is logged.
- **Valuation spam.** Pricing runs one `BattlefieldGrid` query and one linecast per
  critical part of every unit in the fragment range. It is paid once per launch, so a
  large salvo of nuclear TBMs is the worst case; cap the units examined per launch and
  log when the cap bites.
- **Valuation as a targeting oracle.** A launch-time figure derived from the
  attacker's aim point tells the defender exactly what was aimed at. `ValuationSource`
  keeps that honest in PvP; the default is only appropriate where the factions share
  information, and this is documented in the configuration.
- **Salvo planner re-entrancy.** `FireControl.PlanSalvo`/`LaunchSalvo` are
  `UniTask` coroutines over shared lists (`FireControl.cs:468-645`). No patch may add
  or remove entries mid-salvo.
- **Version drift.** Private members (`Turret.potentialTargets`,
  `FireControl.HQTargetAssessment`, `ShipAI.AssessHQTargets`) can move between game
  versions. Every hook is optional and announces its absence; the mod must degrade to
  vanilla rather than throw.
- **Multiplayer.** Decisions are server-only. A client with a different config is
  harmless; log the mismatch once.
- **Track staleness.** A fast descending TBM ages out of `trackingDatabase`
  (`lastSpottedTime > 4 s` freezes `TrackingInfo.GetPosition()`), so designations must
  hold on last known position and velocity and re-acquire on refresh instead of
  being dropped.

## Status

| Phase | State |
| --- | --- |
| 0 — Scaffold and measure | implemented, including `BlastModel` and the warhead dump |
| 1 — Diagnosis | implemented, read-only once-per-second server pass |
| 2 — Per-weapon redundancy | implemented, gated on `DryRun = false` |
| 3 — Cross-site coordinator | implemented: ordered response, launch-time valuation, expected-loss policy |
| 4 — Ships | pending |
| 5 — Config, tests, docs | pending |

`BlastModel` was written first because the Phase 0 catalogue needs it to print the
lethal and fragment radii; Phase 3 now uses it for the launch-time price, and the
coordinator and `DefensePolicy` consume that expected loss. Phase 4 (ships) and
Phase 5 (config, tests, docs audit) remain.
