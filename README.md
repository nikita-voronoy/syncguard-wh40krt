# SyncGuard

**English** | [Українська](README.uk.md) | [Русский](README.ru.md)

[![Release](https://img.shields.io/github/v/release/nikita-voronoy/syncguard-wh40krt?style=flat-square)](https://github.com/nikita-voronoy/syncguard-wh40krt/releases)
[![CI](https://img.shields.io/github/actions/workflow/status/nikita-voronoy/syncguard-wh40krt/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/nikita-voronoy/syncguard-wh40krt/actions/workflows/ci.yml)
[![Buy Me A Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-nick_voronoy-FFDD00?style=flat-square&logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/nick_voronoy)

**SyncGuard** helps prevent co-op desyncs in **Warhammer 40,000: Rogue Trader**. It keeps UI and visual effects from consuming shared random numbers, fixes problems during area transitions and collects diagnostic reports when players fall out of sync.

In co-op, SyncGuard can [share manual and quick saves](#shared-saves) in the background, including previews when available.

Space battles play as usual by default. The optional [space battle prompt](#space-battle-settings) lets you choose an automatic victory in single-player or co-op.

**[Latest release](https://github.com/nikita-voronoy/syncguard-wh40krt/releases/latest)** · **Game:** Warhammer 40,000: Rogue Trader `1.7.2.2549` · **Platforms:** Windows, Linux / Steam Deck (Proton)

[Report a problem or request a feature](https://github.com/nikita-voronoy/syncguard-wh40krt/issues/new/choose) · [Contributing](CONTRIBUTING.md) · [Report a security issue privately](SECURITY.md)

SyncGuard is distributed under the [MIT License](LICENSE). The game, its assets and third-party dependencies remain subject to their own terms.

## Download and install

### Nexus Mods with Vortex

1. Manage Rogue Trader in Vortex. Install the [game extension](https://www.nexusmods.com/site/mods/1627) if prompted.
2. Choose **Mod Manager Download** on the SyncGuard Files tab. In Vortex, **Enable** the mod and **Deploy** if prompted.
3. Start the game. **Ctrl+F10** should show **SyncGuard (Nexus)**. The game includes Unity Mod Manager.

Use the same edition and version on every PC. To test a local `SyncGuard-<version>-Vortex.zip`, use **Install From File** in Vortex. If switching from a manual install, move the old `SyncGuard` folder outside `UnityModManager` first.

Update through Vortex. This edition supports hot reload after deployment. GitHub downloads and transfers of the mod itself between players are disabled. Sharing extra saves, reports, state digests and mod lists is opt-in on a fresh install.

### GitHub

Ready-to-install builds are published on the **[Releases](https://github.com/nikita-voronoy/syncguard-wh40krt/releases)** page:

- `SyncGuard-<version>-Setup.exe` — single-file Windows installer;
- `SyncGuard-<version>.zip` — manual install archive with `install.bat` / `uninstall.bat` for Windows and `install.sh` for Linux / Steam Deck;
- `SyncGuard.update` — signed package for automatic GitHub updates and lobby transfers. The installer and ZIP also work without it.
- `SHA256SUMS.txt` — release checksums.

Install SyncGuard **for every player in the co-op session**. For the first install, close the game, install the mod and launch the game normally. In `GameLogFull.txt`, look for `SyncGuard <version> on game <build>` followed by the list of available fixes.

If SyncGuard 0.6.3 or later is already running, you can use the installer or ZIP without closing the game. With `HotReload` enabled, the mod can reload in the lobby. During co-op it waits for the session and any transfers to finish. If hot reload is off, restart the game after updating.

More: [Build, install, tests](#build-install-tests), [Transfer the mod to another player](#transfer-the-mod-to-another-player).

## GitHub updates and rollback

Install updates from **Ctrl+F10 → SyncGuard → Updates** only outside a co-op room. Since 0.8.0, SyncGuard checks GitHub for the latest stable release at startup by default. You can turn this off. No login is needed. The updater sends no reports, saves or account IDs.

- **If you’re running 0.8.0 or 0.8.1**, wait for the 0.8.2 download to finish, quit through the game menu and relaunch.
- **If you’re running 0.8.2 or later**, choose **Install** or enable **Automatically install new signed stable releases**. Both use hot reload for newer signed versions as soon as it’s safe.
- **If hot reload is unavailable or disabled**, quit through the game menu to apply the update. Rollbacks and backup restores also apply on normal exit. Relaunch to use the installed version.
- **Choose version…** opens release history. Review the notes and confirm your choice. A rollback locks the version and turns off accepting updates from players. To resume, clear the lock and re-enable peer updates if wanted. Versions before 0.8.0 need a manual upgrade.
- **Restore local backup** restores the previous files and settings, even offline. If the game cannot start, close it and run the 0.8.0 or newer installer with `/restore` on Windows or run `sh install.sh restore` from the unpacked ZIP on Linux / Steam Deck. This requires a backup in `SyncGuard/PreviousVersion`.

Incomplete downloads, invalid signatures and mismatched versions are rejected. The only ZIP accepted by the picker is the exact 0.7.0 archive for an explicit downgrade. Its SHA-256 is pinned in SyncGuard. Other releases without a signed package require manual installation.

## Space battle settings

In our campaigns, we sometimes wanted to skip a space battle and get back to the story. The game gave us no way to do that, so we added a choice at the start of each battle.

**Offer to skip space battles** is off on a fresh install and when older settings are migrated, even if a previous default set `AskSkipSpaceCombat` to `true`. Leave it off to fight as usual without a prompt.

SyncGuard follows the game's language. Changing it updates the settings panel and new messages without a restart. The mod includes [English](src/SyncGuard/Localization/enGB.xml) and [Russian](src/SyncGuard/Localization/ruRU.xml). Other languages use English. The standalone installer follows Windows.

1. Open **Unity Mod Manager** (default **Ctrl+F10**) and select the gear next to **SyncGuard**. Change settings outside co-op rooms and space battles. Changes are saved immediately to `Settings.xml`.
2. On the **Play** tab, leave **Enable gameplay fixes** on and select **Offer to skip space battles**. In co-op, every player must enable it before hosting or joining the room.
3. At the start of a space battle, choose **Fight** or **Auto-Victory**. In single-player you decide. In co-op only the host sees the prompt, and the choice applies to everyone.

**Auto-Victory changes game balance.** It grants full rewards and repairs damage your ship took during that battle. Enabling the prompt alone never skips a fight.

## Support the project

SyncGuard is a free community mod. If it helps your co-op sessions, you can support the author:

[![Buy Me A Coffee](https://img.shields.io/badge/☕%20Buy%20Me%20a%20Coffee-buymeacoffee.com%2Fnick__voronoy-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/nick_voronoy)

Thank you — your support helps find and fix new causes of desyncs.

## Contents

- [GitHub updates and rollback](#github-updates-and-rollback)
- [Space battle settings](#space-battle-settings)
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

1. **Automatic fixes.** The default settings enable desync fixes without requiring you to open a menu.
2. **Recovery.** If a desync still occurs, SyncGuard can resync players to the host's state.
3. **Shared settings.** Players use the set of simulation fixes that everyone supports and has enabled. Other mods that change game logic can still cause desyncs.
4. **Reports and saves.** By default, clients send desync reports, event journals and recent log entries to the host. Logs can include player names and file paths. Review sharing under **Reports** and manual and quick save sharing under **Co-op**.

## What gets fixed

The game synchronizes not only the world state but also its random number generators: one extra random draw on one machine is already a desync. A large class of causes is code that runs a different number of times on different players and pulls values from synchronized streams.

| Fix | Game-side cause | When it shows up |
|---|---|---|
| `rng.frame-isolation/1` | Frame-driven code outside the simulation tick draws from synchronized streams (e.g. weather lightning/rain controllers every frame) | Weather, any frame-driven effects and UI |
| `rng.loading-screen/1` | The loading screen chooses its picture/tip from a synchronized stream; the draw count depends on DLC, death counter, input device | Level loading |
| `hash.visual-streams/1` | Eight purely visual random streams are hashed into the shared state | Attacks, unit deaths, loading |
| `hash.map-highlight/1` | `WasHighlightedOnReveal` is local UI state but is included in `MapObjectEntity.GetHash128` | Map objects revealed at different times |
| `rng.projectile-launch/2` | The mod keeps the shared random stream in sync when a shot picks a point on a ship’s hull. The game handles infantry targets as usual. | Ship combat |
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
| `sim.area-effect-pattern/3` | The navigation scan covers all parts of the area, including the bridge and cabin. Cover and area effects update at a shared simulation step. | Multi-part areas, cover and area effects |
| `sync.host-area-load/1` | Direct `Game.LoadArea` requests from a host mod window use the game’s synchronized command. Applies outside the game tick to calls without a callback. | Host travel to an area entry point |
| `sim.pause-screen/1` | Pause is a shared command, but the game refuses to pause while a loading screen (only on the saving machine) is visible and never retries | Saving during cutscene/pause |
| `sync.respec/2` | ToyBox respec runs locally and its "Respec from Level 0/15/35" changes the depth per machine; the mod runs the original game respec and negotiates depth | Talent reset |
| `sync.ship-weapon/1` | The space-combat weapon-slot button switches to weapon 0 locally when the active ability is detached; now sent as a synchronized game command | Space combat ship selection |
| `sync.vendor-start/1` | Faction vendor trade starts locally when `CapitalPartyMode` is false; now sent as a synchronized command to every player | Faction vendor trade |
| `load.bundle-race/1` | A resource bundle requested concurrently by background scene loading and unit spawn fails, so one machine silently lacks a unit until restart | Level loading |

Unit inspection (enemy info window) was checked and needs no fix: the game excludes its data from synchronized state (`[GameStateIgnore]`) and isolates the knowledge roll from synchronized streams.

Full game-code rationale for every fix is in the XML comment of the corresponding class under `src/SyncGuard/Fixes`.

## How fixes are enabled

On game build `1.7.2.2549`, the player who starts a load sends the list of shared fixes with the game's `LoadSave` command. The list includes only the fixes that every player supports and has enabled. This lets all players apply the same set when loading a save.

If a player lacks SyncGuard, uses an older version without this protocol, or runs an unrecognized game build, negotiated fixes stay off. This also disables the co-op space battle prompt (`space.skip-combat/1`). Local repairs and diagnostics can still run.

For loads that support negotiation, check `GameLogFull.txt` for `[Fixes] set for this session`. A missing or inconsistent decision in a negotiated transfer can cancel the load.

## Compatibility with other mods

- SyncGuard uses Harmony to run code before and after game methods. Some patches can skip the original call, for example when a UI copy of a character tries to act on a real unit.
- The mod attaches to the game's desync detector through its own handler lists and polls public session state.
- Nothing is sent to players without the mod; the unmodified game ignores the unknown player property with one log line.
- SyncGuard uses Photon event code `173` for its own messages.
- A game update can disable shared fixes or individual repairs that depend on a changed method or field.

The report lists game methods affected by other mods under `Game logic patched by other mods on this machine`. With the corresponding repairs enabled in co-op, SyncGuard restores the game's own calculations for hit rolls, stats, conditions and movement speed. This can override other mods' settings, including ToyBox's “all attacks hit”.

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

- **Hot reload.** With `HotReload` enabled, SyncGuard can load a replacement DLL without restarting the game, including in the lobby before a session starts. During play it waits for the co-op session to end and any transfers to finish.
- **Updates from other players.** On the **Updates** tab, enable `AcceptUpdates` before joining a room to receive newer signed versions in the lobby. This is off by default and requires hot reload. A player can offer their version only if `ShareUpdates` is enabled and they have the matching signed `SyncGuard.update` package.
- **Automatic resync:** after a serious desync the host saves its current state and sends it to everyone (fast resync path with Brotli, usually 1–2 s); the game's desync dialog is suppressed when the host handles it. Everyone loads the host's save. Changes seen only on a client can be lost. Resync waits up to 90 s for a safe save moment (not during enemy turn, dialog or cutscene), otherwise shows the usual dialog. It stops automatically until leaving the room if a desync returns within 45 s after resync or after three resyncs in 10 minutes. Controlled by `AutoResync`.
- **Fast save transfer:** sends only missing/changed save files as a delta, verified by checksums, packed with Brotli when all players support it. Cache lives in `SyncGuard/SaveCache` (up to 5–9 MB files); disable with `FastSaveTransfer`.
- **Reconnection.** The relay can hold a disconnected client's place for up to three minutes. By default the host waits up to 15 seconds if no other client is active. A later return can require loading the host's state (`Rejoin`, `RejoinWaitSeconds`).
- **Character roles memory:** the host remembers which player plays which character per campaign and player and restores roles after a reload that lost them (`RememberRoles`).

### Shared saves

Before creating or joining a room, both the sender and recipient need save sharing (`ShareSaves`) and fast transfer (`FastSaveTransfer`) enabled in **Unity Mod Manager → SyncGuard ⚙ → Co-op**. Both are on by default. Sharing is disabled in Ironman.

Look for a manual save named `Player: save name` in the load menu. A new copy from the same player replaces the previous copy of that slot once the new file is written. Reopen the menu if it was already open during the transfer.

To share a new copy with a preview, **update SyncGuard on the sender’s machine and save again**. SyncGuard copies the thumbnail (`header.png`) and full-size image (`highres.png`) from the root of the original save when available. It cannot repair a black screenshot or add images to copies already received. Session starts, network loads and resyncs still omit these images.

Images add data, so a copy can take longer to arrive. The sender transfers up to 24 KiB every half second across all recipients when the network is free. If the message exceeds 32 MiB, SyncGuard retries without the full-size image, then without either image. Individual images over 8 MiB are skipped. If the save alone still exceeds the limit, the sender logs a warning and the previous copy stays in place. The `save.share/1` format is unchanged.

## Performance

The mod measures its own cost and logs a `[Perf]` line every 10 minutes in a room and at session end. Per-frame own work is measured directly; very hot patched methods are counted and sampled. Recorded stacks are budgeted by `StackBudget` (0.5% for ordinary events, 1% for critical identifier/copy events). The desync report logs how long it held the main thread (`[Desync] writing this report held the game for N ms`).

## Build, install, tests

Requires .NET SDK 10 and an installed copy of the game. The mod compiles against the game's own assemblies; no NuGet packages are needed for the mod itself.

```bash
dotnet build src/SyncGuard -c Release
```

The built mod is in `dist/SyncGuard`. Ordinary builds always omit `SyncGuard.update` and remove any leftover copy from this folder. Copy the folder into the game's `UnityModManager` directory or run the following command.

```bash
dotnet build src/SyncGuard -c Release -t:Deploy
```

On Linux `Deploy` refuses to overwrite the installed mod while `WH40KRT.exe` is running unless `-p:DeployForce=true` is passed. The mod must be installed for every player in the session.

```bash
dotnet run --project tests/SyncGuard.Logic.Tests
```

The game-independent tests cover logic and installer file operations. `tools/SyncGuard.GameCheck` checks patch installation and critical branches against the game assemblies. See `CHANGELOG.md` for release notes and verification results.

## Transfer the mod to another player

```bash
dotnet build installer/SyncGuard.Setup -c Release
```

This produces in `dist`:

- `SyncGuard-<version>-Setup.exe` — single-file Windows installer (no admin rights; installs/updates/uninstalls; `/restore`, `/uninstall`, `/quiet`, `/dir=<game data dir>`);
- `SyncGuard-<version>.zip` — mod folder, Windows/Linux install scripts and `README.txt`.

The installer works on the .NET Framework built into Windows 10/11 and is unsigned, so SmartScreen warns on first launch ("More info" → "Run anyway"). It was verified under Proton/wine and Linux scripts; real Windows GUI has not been tested.

After review the maintainer runs `./release publish` to build against the installed game. GitHub Actions checks the candidate, waits for the owner's approval, signs the update and verifies the ZIP and EXE before publishing. See [Publishing and recovery](docs/publishing.md).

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
