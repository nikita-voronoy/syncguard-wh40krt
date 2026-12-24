# SyncGuard

**English** | [Українська](README.uk.md) | [Русский](README.ru.md)

[![Release](https://img.shields.io/github/v/release/nikita-voronoy/syncguard-wh40krt?style=flat-square)](https://github.com/nikita-voronoy/syncguard-wh40krt/releases)
[![CI](https://img.shields.io/github/actions/workflow/status/nikita-voronoy/syncguard-wh40krt/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/nikita-voronoy/syncguard-wh40krt/actions/workflows/ci.yml)
[![Buy Me A Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-nick_voronoy-FFDD00?style=flat-square&logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/nick_voronoy)

**SyncGuard** is a co-op **desync guard mod for Warhammer 40,000: Rogue Trader**. It removes the causes of state divergence between players: isolates frame-driven and UI code from synchronized random streams, repairs game bugs in area loading, navigation and transitions, normalizes local-only state leaks, and collects evidence with a cause analysis if a desync still happens.

**Current version:** `0.6.28` · **Game:** Warhammer 40,000: Rogue Trader `1.7.2` · **Platforms:** Windows, Linux / Steam Deck (Proton)

## Download and install

Ready-to-install builds are published on the **[Releases](https://github.com/nikita-voronoy/syncguard-wh40krt/releases)** page:

- `SyncGuard-<version>-Setup.exe` — single-file Windows installer;
- `SyncGuard-<version>.zip` — manual install archive with `install.bat` / `uninstall.bat` for Windows and `install.sh` for Linux / Steam Deck;
- `SyncGuard.update` — signed update package used by the mod's peer-to-peer updater;
- `SHA256SUMS.txt` — release checksums.

Install the mod **for every player in the co-op session**. The mod has no in-game window or buttons: put it in and forget it; settings live in `Settings.xml` next to the mod. Restart the game after installation. A successful load is logged as `[SyncGuard] Active.` in `GameLogFull.txt`.

More: [Build, install, tests](#build-install-tests), [Transfer the mod to another player](#transfer-the-mod-to-another-player).

## Support the project

SyncGuard is a free community mod. If it helps your co-op sessions, you can support the author:

[![Buy Me A Coffee](https://img.shields.io/badge/☕%20Buy%20Me%20a%20Coffee-buymeacoffee.com%2Fnick__voronoy-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/nick_voronoy)

Thank you — your support helps find and fix new causes of desyncs.

## Contents

- [Requirements](#requirements)
- [What gets fixed](#what-gets-fixed)
- [How fixes are enabled](#how-fixes-are-enabled)
- [Compatibility with other mods](#compatibility-with-other-mods)
- [What stays on disk after a desync](#what-stays-on-disk-after-a-desync)
- [Finding the cause of a desync](#finding-the-cause-of-a-desync)
- [If the session breaks](#if-the-session-breaks)
- [Quality-of-life networking features](#quality-of-life-networking-features)
- [Performance](#performance)
- [Build, install, tests](#build-install-tests)
- [Transfer the mod to another player](#transfer-the-mod-to-another-player)
- [Project layout](#project-layout)

## Requirements

1. **Invisible to the player.** No windows, buttons or prompts. The mod is install-and-forget; the only configuration is `Settings.xml` next to the mod.
2. **Prevent desyncs instead of treating them.** SyncGuard removes the causes in the game itself.
3. **Compatible with any other mod** on either side and harmless to players who do not run it.
4. **Evidence is collected on the host.** On a desync, the client's report, event journal and game-log tail are sent automatically to the host and stored next to the host's own files.

## What gets fixed

The game synchronizes not only the world state but also its random number generators: one extra random draw on one machine is already a desync. A large class of causes is code that runs a different number of times on different players and pulls values from synchronized streams.

| Fix | Game-side cause | When it shows up |
|---|---|---|
| `rng.frame-isolation/1` | Frame-driven code outside the simulation tick draws from synchronized streams (e.g. weather lightning/rain controllers every frame) | Weather, any frame-driven effects and UI |
| `rng.loading-screen/1` | The loading screen chooses its picture/tip from a synchronized stream; the draw count depends on DLC, death counter, input device | Level loading |
| `hash.visual-streams/1` | Eight purely visual random streams are hashed into the shared state | Attacks, unit deaths, loading |
| `hash.map-highlight/1` | `WasHighlightedOnReveal` is local UI state but is included in `MapObjectEntity.GetHash128` | Map objects revealed at different times |
| `rng.projectile-launch/1` | Projectile launch consumes a different number of random values depending on loaded effect locators | Attacks |
| `sim.frustum-bounds/1` | "Is the unit on screen" is computed in simulation from visual model bounds that depend on asset loading; affects sleeping units | Loading, screen edges |
| `sim.death-visuals/1` | Death visuals consume the unit's own random stream and `View`, and write dismemberment cancellation into unit state; depends on frame time and personal gore settings | Attacks, unit deaths |
| `rng.animation-start/1` | Random animation phase is assigned from a unit's own stream only when its model is loaded | Loading, mode switches |
| `rng.idle-variants/2` | Idle animation selection inside simulation draws from the hashed `Animation3` stream; allowed animations depend on the local animation state | Exploration, idling, combat |
| `sim.weather-fade/1` | A weather effect waits `local visual weather intensity × fade speed`, while the intensity is chosen locally by Unity's random generator; setting the weather then draws from synchronized `Weather` | Weather-changing effects, warp storms |
| `sim.preview-leak/3` | Hidden UI copies of characters stay subscribed to global game events and rules, trigger buffs on real units and draw synchronized IDs | Combat start, extra turns, buff triggers |
| `sim.hit-policy/1` | ToyBox's first attack policy override changes the first attack/roll after launch even with cheats off | First attack/burst after launch for a ToyBox user |
| `sim.stat-override/2` | Foreign stat multipliers/overrides change `ModifiedValue`, `PermanentValue` or modifier stacking on one machine | Combat rules, first hit |
| `sim.condition-override/1` | Foreign condition hooks crash on unnamed elements or flip condition results on one machine | Dialogues, abilities, etudes |
| `sim.movement-override/1` | Foreign movement-speed patches change `ModifiedSpeedMps` or `OverrideSpeed` on one machine | Movement, space combat |
| `sim.pause-rotate/1` | Rotating a visible unit without grounder IK while paused throws and aborts the tick's unit commands | Paused camera rotation |
| `sim.anim-exit/1` | Ending an interrupted buff-loop/stun animation whose clip never started throws into ability execution | Interrupted abilities |
| `sim.error-path/1` | An unreachable move path throws `NullReferenceException` every tick instead of reporting no path | Movement near blocked paths |
| `sim.virtual-pos/1` | UI hover holograms, cross-target path slices and decorative crowd actors leak into combat rules and grid blockers | Hovering, charge paths, crowd scenes |
| `sync.area-transition/1` | Area transitions/elevators dispatch one synchronized command; cutscene anchors and sleeping units ignore local GPU fog | Area transitions, lifts, cutscenes |
| `sim.entity-reveal/1` | `EntityVisibilityForPlayerController` sets shared `m_IsRevealed` from local GPU fog; now visibility uses synchronized cameras and party/ship range | Area load, containers and objects at visibility edges |
| `sim.area-effect-pattern/2` | Area-effect patterns and navmesh: deterministic graph/collider flush, static scenes pinned before `ScanNavMesh`, pattern rebuild on graph changes | Areas with covers and destructibles |
| `space.skip-combat/1` | Optional host prompt on entering a space battle: fight manually or take a synchronized automatic victory with full rewards | Space battles |
| `sim.pause-screen/1` | Pause is a shared command, but the game refuses to pause while a loading screen (only on the saving machine) is visible and never retries | Saving during cutscene/pause |
| `sync.respec/2` | ToyBox respec runs locally and its "Respec from Level 0/15/35" changes the depth per machine; the mod runs the original game respec and negotiates depth | Talent reset |
| `sync.ship-weapon/1` | The space-combat weapon-slot button switches to weapon 0 locally when the active ability is detached; now sent as a synchronized game command | Space combat ship selection |
| `sync.vendor-start/1` | Faction vendor trade starts locally when `CapitalPartyMode` is false; now sent as a synchronized command to every player | Faction vendor trade |
| `load.bundle-race/1` | A resource bundle requested concurrently by background scene loading and unit spawn fails, so one machine silently lacks a unit until restart | Level loading |

Unit inspection (enemy info window) was checked and needs no fix: the game excludes its data from synchronized state (`[GameStateIgnore]`) and isolates the knowledge roll from synchronized streams.

Full game-code rationale for every fix is in the XML comment of the corresponding class under `src/SyncGuard/Fixes`.

## How fixes are enabled

A fix changes what simulation computes, so enabling it on one machine only would itself cause a desync:

- patches are installed at game start-up but do nothing until the fix is enabled;
- the **host decides** the session set: it intersects fixes offered by every player and sends the list; clients enable exactly that list;
- the set switches only once a machine has entered the loading process and is no longer simulating; announcing a load is not enough, because the machine that started it may still simulate for about a second;
- a client that has no host list when loading starts keeps its current set until the list arrives;
- if any player lacks the mod (or disabled a fix), negotiated fixes stay off and the game behaves as unmodified;
- single-machine repairs (`load.bundle-race/1`, `sync.respec/2`, `sim.preview-leak/3`, `sim.hit-policy/1`, `sync.ship-weapon/1`, `sync.vendor-start/1`, etc.) are active while in a co-op room and need no agreement.

What was enabled is logged in `GameLogFull.txt` as `[Fixes] set for this session`.

## Compatibility with other mods

- Harmony patches are prefixes/postfixes on game methods; no game method is rewritten. The original is skipped only for unmistakably mod-owned input: mod network messages; respec started outside the game update during a session; a second background bundle request while the same bundle is loading; a hidden UI copy acting on a real unit.
- The mod attaches to the game's desync detector through its own handler lists and polls public session state.
- Nothing is sent to players without the mod; the unmodified game ignores the unknown player property with one log line.
- The mod uses its own signed Photon event code `173` (the game uses 1–41, MultiplayerStability uses 100).
- If a game update removes a field or method, only the dependent part stays off.

The mod cannot promise to cancel a divergence if another mod changes game logic on only one machine. It names such mods in the report, including the per-method list `Game logic patched by other mods on this machine`. The one exception where a foreign change is overridden is the attack hit policy (`sim.hit-policy/1`); consequently ToyBox's "all attacks hit" cheat does not work in co-op.

## What stays on disk after a desync

A folder `SyncGuard/Reports/desync_<time>_tick<tick>_<kind>` is created next to the game logs. On the host it contains:

- `report_host.txt` — diverged state pieces, per-object digests, active fixes, mod/DLC comparison;
- `gamelog_host.txt` — host log tail;
- `from_<player>_report.txt` and `from_<player>_gamelog.txt` — the same from the client;
- `trace_host.txt` and `from_<player>_trace.txt` — event journals of both machines;
- `cause.txt` — the first event that differed, with both stacks;
- `state.json` — full state dump (serious desync only).

The report lists concrete diverged objects and random streams, plus unit stats/modifiers/buffs (the game itself does not compare those).

## Finding the cause of a desync

The game detects a desync by the state hash: it shows *what* diverged, not *where it started*. SyncGuard records events that change shared game state on every machine:

| Event | Hook |
|---|---|
| draw from a synchronized random stream | `Rand.Get` |
| new identifier | `Uuid.CreateGuid` |
| fact/buff/talent attached or detached | `EntityFact.Attach`, `Detach` |
| stat modifier added/removed | `ModifiableValue.AddModifier`, `PrepareForRemoval` |
| entity enters/leaves state | `SceneEntitiesState.AddEntityData`, `RemoveEntityData` |
| player command | `GameCommand.Execute` |
| rule roll/action with its numbers | standard rule hooks, without patches |

Each event has a tick, a location (simulation step, loading, frame step, outside update) and, where useful, nearest call stack. The last 60,000 events are kept.

On a desync each machine saves its journal into the incident folder; the client sends its journal to the host and the host compares them:

- simulation-step events must match one-to-one and in order; loading events match as a set. The first mismatch is where the machines diverged, shown from both sides with stacks in `cause.txt`;
- if one step produced different numbers (same roll, different chance), the report names the diverged numbers and the calculations before them;
- changes made outside simulation on one machine only (UI, frame code, foreign mod window) are listed separately; if such a change touched a unit from the first mismatch, it is named as a likely cause.

The one-line verdict is logged as `[Cause]`.

If one machine took more values from the shared identifier stream than the other and no recorded object received them, the report names that first: all new identifiers differ as a consequence.

Limitations: the journal only sees the listed events; a divergence from something else (e.g. unit position) is shown by its first visible consequence. Stacks are sampled under a time budget on Mono (the journal header reports how many events lacked a stack). Compare journals of the same mod version only. Disable with `Trace` (`TraceStacks` separately).

## If the session breaks

A connection break differs from a desync: only the dropped player's machine knows why it dropped, and at that moment it cannot report it. Therefore:

- when a co-op session ends, each machine saves a slice of its log around the break and its event journal into `SyncGuard/Reports/break_<time>_tick<tick>`;
- the client sends this to the same host the next time it joins that host's room;
- the host stores both sides and writes `cause.txt`: who dropped, what their log says (network library reason, game session stop reason, errors in the minute before the break), and whether journals matched to the end.

If the game crashes or is closed mid-session, a marker `SyncGuard/session.marker` remains; on the next launch the mod takes `GameLogFullPrev.txt` and `Player-prev.log` (crash entry) and handles them the same way. During a session, frames longer than two seconds are logged as `[Stall]` because a game pause also pauses network exchange and the server drops a player after about ten seconds of silence. Controlled by `SessionEndReports`.

## Quality-of-life networking features

- **Hot reload / updates:** a new `SyncGuard.dll` is picked up without restarting the game; while in a co-op room it waits until leaving. Since 0.6.4 the mod can receive a newer signed version from another player in the lobby (`AcceptUpdates`, off by default; the installer asks).
- **Automatic resync:** after a serious desync the host saves its current state and sends it to everyone (fast resync path with Brotli, usually 1–2 s); the game's desync dialog is suppressed when the host handles it. Progress is not lost — the host state at the moment of desync is loaded. Resync waits up to 90 s for a safe save moment (not during enemy turn, dialog or cutscene), otherwise shows the usual dialog. It stops automatically until leaving the room if a desync returns within 45 s after resync or after three resyncs in 10 minutes. Controlled by `AutoResync`.
- **Shared saves:** every manual/quick save in co-op can be sent to other modded players in the background (`ShareSaves`).
- **Fast save transfer:** sends only missing/changed save files as a delta, verified by checksums, packed with Brotli when all players support it. Cache lives in `SyncGuard/SaveCache` (up to 5–9 MB files); disable with `FastSaveTransfer`.
- **Reconnect without leaving to the menu:** if a client connection breaks, both machines keep the session and reconnect for up to three minutes (`Rejoin`, `RejoinWaitSeconds`); a player returning later during the relay window gets the host's state.
- **Character roles memory:** the host remembers which player plays which character per campaign and player and restores roles after a reload that lost them (`RememberRoles`).

## Performance

The mod measures its own cost and logs a `[Perf]` line every 10 minutes in a room and at session end. Per-frame own work is measured directly; very hot patched methods are counted and sampled. Recorded stacks are budgeted by `StackBudget` (0.5% for ordinary events, 1% for critical identifier/copy events). The desync report logs how long it held the main thread (`[Desync] writing this report held the game for N ms`).

## Build, install, tests

Requires .NET SDK 10 and an installed copy of the game. The mod compiles against the game's own assemblies; no NuGet packages are needed for the mod itself.

```bash
dotnet build src/SyncGuard -c Release
```

The ready mod is produced in `dist/SyncGuard`. To install, copy that folder into the game's `UnityModManager` folder while the game is closed, or run:

```bash
dotnet build src/SyncGuard -c Release -t:Deploy
```

On Linux `Deploy` refuses to overwrite the installed mod while `WH40KRT.exe` is running unless `-p:DeployForce=true` is passed. The mod must be installed for every player in the session.

```bash
dotnet run --project tests/SyncGuard.Logic.Tests
```

These 166 game-independent tests cover logic and installer file operations. Game-coupled patch installation and critical branches are checked by `tools/SyncGuard.GameCheck` against the game assemblies. See `CHANGELOG.md` for release notes and verification results.

## Transfer the mod to another player

```bash
dotnet build installer/SyncGuard.Setup -c Release
```

This produces in `dist`:

- `SyncGuard-<version>-Setup.exe` — single-file Windows installer (no admin rights; installs/updates/uninstalls; `/uninstall`, `/quiet`, `/dir=<game data dir>`);
- `SyncGuard-<version>.zip` — mod folder, Windows/Linux install scripts and `README.txt`.

The installer works on the .NET Framework built into Windows 10/11 and is unsigned, so SmartScreen warns on first launch ("More info" → "Run anyway"). It was verified under Proton/wine and Linux scripts; real Windows GUI has not been tested.

GitHub Actions build and publish releases from tags `v*`; see `.github/workflows/ci.yml` and `.github/workflows/release.yml`.

## Project layout

- `src/SyncGuard/` — in-game mod (patches, coordinator, networking, recovery, diagnostics);
- `src/SyncGuard.Logic/` — game-independent protocol, save/delta/update/trace logic;
- `tests/SyncGuard.Logic.Tests/` — dependency-free test runner;
- `tools/` — `GameCheck`, `SaveCheck`, `TraceCheck`, `Pack` and `check-version.py`;
- `installer/` — Windows installer and package scripts;
- `dist/SyncGuard/` — packaged mod payload used by CI/release packaging (source build requires the game);
- `docs/releases/` — release notes;
- `keys/` — **never committed**; holds the update signing key if present locally.

Support the project: **[buymeacoffee.com/nick_voronoy](https://buymeacoffee.com/nick_voronoy)**
