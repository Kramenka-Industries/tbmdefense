# TbmDefense

A BepInEx 5 plugin for Nuclear Option 0.35.4 that makes airbases survive tactical
ballistic missile (TBM) strikes by letting several long-range SAM sites engage the
same incoming TBM.

The game deliberately fires one interceptor per threat: after the first launch every
other site scores the TBM `float.MinValue`. That is right for aircraft and wrong for a
Mach 4 Piledriver, where a single leak destroys the asset. The full diagnosis and the
phased plan are in [docs/implementation-plan.md](docs/implementation-plan.md).

## Current state

Phases 0–2 and the ordered response in Phase 3 are implemented. With the default `DryRun = true` the plugin
changes no gameplay and only reports what the game contains and why vanilla target
scoring refuses an incoming TBM; set `DryRun = false` to enable redundancy and ordered assignments.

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
- with `DryRun = false` on the server, the Phase 3 ordered response assigns each TBM
  to the nearest ready launcher with a fresh track and a positive game score.
  After a launch, another available site gets priority. A lone launcher can fire again.
  Launchers sharing a radar controller or salvo planner count as one site. The nearest
  ready launcher determines its rank and the game selects the firing turret.
  A site that fails to launch for five simulation seconds sits out at least five more.
  Untried sites get priority over retries, then the oldest timeout goes first.
  Without a candidate, the coordinator leaves scoring alone. A spent budget holds
  all qualifying sites. Look for `assign tbm`, `rank=<n>*` and `why=coordinator`.
  Dry runs use the game's unmodified scores, so predictions can differ from live play.

The coordinator scans units every 0.25 simulation seconds. Diagnostics reuse that
scan once per simulation second. Changing a defence setting clears old assignments.

`BlastModel` estimates blast damage for diagnostics and tests. Expected loss does
not yet influence targeting. See *Threat valuation* in the implementation plan.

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
  applied when `DryRun = false`. `LauncherMinRange` (default `15000` m) drops stations
  shorter-ranged than a re-entering TBM needs: measured, it keeps the R9 and NL-98
  (50 km) and the RAM-45 carried by the Boltstrike (15 km), and excludes IR and other
  short-range SAMs.
