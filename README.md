# TbmDefense

A BepInEx 5 plugin for Nuclear Option 0.35.4 that makes airbases survive tactical
ballistic missile (TBM) strikes by letting several long-range SAM sites engage the
same incoming TBM.

The game deliberately fires one interceptor per threat: after the first launch every
other site scores the TBM `float.MinValue`. That is right for aircraft and wrong for a
Mach 4 Piledriver, where a single leak destroys the asset. The full diagnosis and the
phased plan are in [docs/implementation-plan.md](docs/implementation-plan.md).

## Current state

Phases 0–3 are implemented. With the default `DryRun = true` the plugin changes no
gameplay and only reports what the game contains, why vanilla target scoring refuses an
incoming TBM, and the launch-time expected loss; set `DryRun = false` to enable
redundancy, expected-loss policy and ordered assignments.

- the defensive weapon catalogue (interceptors, ranges, `pK`, cost, warhead type) and
  the units whose prefabs carry each weapon, logged at `Info` when the encyclopedia
  finishes loading;
- every ballistic missile's warhead yield with the lethal and fragment radii it
  implies, so the threat-valuation thresholds are set from measured values;
- the list of game members the later phases patch, logged at `Debug`, with a warning
  listing any that a game update moved;
- on the server, once per second, the first gate that stopped the engagement for each
  incoming TBM and launcher site in range: missing or stale track, `CalcAttacksNeeded`
  versus `missileAttacks`/`attackers`, the `AnalyzeTarget` score class and the reason
  it zeroed (`why=`), the turret acquisition `mode=`, or the 2 s `potentialTargets`
  clear. Output is change-driven: a line is written only when the gate state changes,
  capped per tick, so a steady battlefield logs nothing and the game is not stalled by
  log writes;
- with `DryRun = false` on the server, Phase 2 raises `WeaponInfo.CalcAttacksNeeded`
  for a qualifying interceptor against a TBM to `InterceptorsPerThreat` (never below vanilla) and keeps a battery on
  that TBM while it still has redundancy budget. That lifts the single-shot veto in
  `CombatAI.AnalyzeTarget`, `FireControl.HQTargetAssessment` and the salvo planner,
  so air defences double-tap instead of counting the first interceptor as enough;
- with `DryRun = false` on the server, the Phase 3 coordinator prices each TBM once at
  launch from its warhead yield (`loss=`, `nuclear=`), defends the highest expected loss
  first, and gives each TBM to the launcher with the deepest range envelope (most time
  to intercept, so a long-range R9 is preferred over a short-range RAM-45 sitting on the
  asset) among those that can fire and aim at it right now (in range of the impact
  point, ammo above the reserve, not reloading, turret not stowed or disabled, firing
  cones admitting the TBM, positive vanilla score) as its preferred launcher. Each
  launcher holds at most `MaxAssignmentsPerSite` preferred threats at once. Every launcher is its own candidate, so trailers sharing one fire
  control rank individually. The preferred launcher's opportunity is given a dominant
  score so the game's own turret scoring picks the designated TBM over nearer cheaper
  ones, and its `ChooseTarget` is re-run immediately on assignment. Preferred assignment
  widens rather than reserving the shot: the preferred launcher alone may engage for
  two seconds (one assessment interval), a second launcher may join after that, and
  every eligible launcher after four seconds. Any launch restarts the window, so the
  budget still holds. A launcher that fails to launch for six simulation seconds sits
  out at least six more. Untried launchers get priority over retries, then the oldest
  timeout goes first. A wave as large as the ready launchers gets one interceptor per
  threat, an unreliable price gets one, otherwise the per-threat budget applies.
  Without a candidate the coordinator leaves scoring alone, and a spent budget holds
  all qualifying launchers. Look for `price tbm`, `assign tbm`, `widen tbm`,
  `rank=<n>*` and `why=coordinator`. Dry runs use the game's unmodified scores, so
  predictions can differ from live play.
- expected-loss policy: a threat at or above `HighValueLoss` gets one more interceptor
  up to the cap; a nuclear warhead always gets the extra interceptor and is never
  suppressed; a reliable, non-nuclear threat below `MinExpectedLoss` (empty ground)
  keeps vanilla single-shot behaviour and logs `suppress tbm` (and `defend tbm` when it
  recovers). When the blast valuation fails it falls back to the aimed-at asset's own
  value, and that unreliable price keeps the baseline redundancy budget instead of
  escalating. A station never fires below `ReserveAmmoFraction` of `FullAmmo`; a site
  holds at most `MaxAssignmentsPerSite` assignments and must be within `0.7 * maxRange`
  of the impact point. `Missile.InterceptPriority`'s value veto weighs `max(expected
  loss, aimed-at value)`, so the expected loss can only make the veto more permissive
  than vanilla: a zero price never stops every launcher. The launch aim point is led to
  the predicted intercept point, the impact point is converted into the floating-origin
  scene frame before distances and linecasts, and a fallback price is kept until the
  target changes. `IncludeShips` gates whether ships count as launcher sites. The
  ammunition reserve is also enforced in the injection path, so a turret never fires
  below it.
- outcome measurement: `launch tbm …` when a TBM is first priced, `fire tbm …` for each
  interceptor fired at one (with the site and committed count), and `impact tbm …` /
  `kill tbm …` when it leaves the battle, so interceptions can be counted against
  impacts.

The coordinator scans units every 0.25 simulation seconds. Diagnostics reuse that
scan once per simulation second. Changing a defence setting clears old assignments.

`BlastModel` prices the expected loss at the impact point from the warhead yield
(one `BattlefieldGrid` query, one linecast per critical part, priced once per launch
and re-priced only when the impact moves more than 200 m). That expected loss drives
the per-threat budget, the value floor and the order threats are defended in. See
*Threat valuation* in the implementation plan.

## Build and install

Install the .NET 10 SDK and [BepInEx 5](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.6)
for Unity 6. The build uses the game's Unity and Mirage assemblies and the Harmony
bundled with BepInEx, and restores offline without NuGet packages.

Set `NUCLEAR_OPTION_GAME` to override the detected game directory.

- `just build` compiles `bin/TbmDefense.dll` with C# 14 targeting .NET Standard 2.1.
- `just test` checks that every planned hook target still exists in the installed game
  and verifies patch bindings, weapon rules, stall recovery, diagnostics and blast estimates.
- `just install` copies the DLL to `BepInEx/plugins/`. Install on the server as well as
  clients: targeting is server-authoritative, so a client-only install changes nothing.
- `just inspect WeaponInfo CalcAttacksNeeded` reads types, fields and IL from the game
  assembly. See the [inspector guide](tools/AssemblyInspector/README.md).

## Configuration

`BepInEx/config/ki.tbmdefense.cfg`:

- Under `[Logging]`, `Verbosity` selects `Errors`, `Warnings`, `Info` (default,
  startup catalogue and diagnosis), `Debug` (hook targets) or `Trace`. Detailed levels
  use the plugin's Info channel so `LogOutput.log` captures them without global debug
  logging.
- Under `[Defense]`, `Enabled` (default `true`) runs the mod on the server and
  `DryRun` (default `true`) leaves all targeting vanilla. `InterceptorsPerThreat`
  (default `2`) and `MaxInterceptorsPerThreat` (default `3`) set the redundancy budget
  applied when `DryRun = false`; `HighValueLoss` (default `500`) is the expected loss
  at or above which a threat gets one more interceptor, and `MinExpectedLoss`
  (default `20`) leaves cheaper threats to vanilla. `ValuationSource` selects
  `LaunchValue` (default) or `DefendersPicture` (use in PvP). `MaxAssignmentsPerSite`
  (default `2`) and `ReserveAmmoFraction` (default `0.25`) bound how a site is used,
  and `IncludeShips` (default `true`) lets ship launchers such as the NL-98 take part.
  `LauncherMinRange` (default `15000` m) drops stations shorter-ranged than a
  re-entering TBM needs: measured, it keeps the R9 and NL-98 (50 km) and the RAM-45
  carried by the Boltstrike (15 km), and excludes IR and other short-range SAMs.
