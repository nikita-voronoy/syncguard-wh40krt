# SyncGuard changelog

## 0.8.2 - 2026-12-27

### Fixes

- **updates:** hot reload signed GitHub upgrades without restarting the game

## 0.8.1 - 2026-12-27

### Fixes

- **sync:** preserve cabin navigation and synchronize host area loads

### CI

- **release:** verify signing and temporary draft uploads without publishing
- **release:** sign verified builds after GitHub environment approval
- **release:** verify all reservation rules and recover cleanly after interrupted uploads
- **release:** reserve reviewed builds and publish verified signed drafts

### Chores

- sync release workflow with the merged 0.8.0 updater

## 0.8.0 - 2026-12-24

### Features

- **updates:** install signed GitHub releases on exit and support pinned rollback

### Documentation

- document protected branches, licenses and issue reporting

### CI

- publish tagged release snapshots without pushing to main

### Chores

- **issues:** link downloads and use GitHub's built-in private reporting entry
- **github:** add co-op issue forms, private reporting and review guidance

## 0.7.0 - 2026-12-24

### Features

- **i18n:** load mod text from XML and follow the active game locale
- **umm:** add settings and make space battle auto-victory opt-in

### Fixes

- **saves:** preserve co-op save previews and replace shared slots safely
- **net:** bind shared fixes and save recipients to each LoadSave
- **rng:** preserve native unit shots and isolate starship hull draws

### Refactoring

- **setup:** embed installer translations and validate both sets of catalogs

### Documentation

- explain shared save previews and transfer limits in the mod and installer
- explain language selection and how to add a translation
- explain space battle rewards, opt-in and co-op setup

### Tests

- **saves:** exercise both game packers and restore the offline transfer check
## 0.6.28 - 2026-12-24

### Fixes

- **ci:** validate tag version before resolving release metadata

### Refactoring

- **net:** split Rejoin into host, client and peer partials
- **logic:** split save delta and report classes into cohesive files
- **gamecheck:** split checks into partial program files

### Documentation

- document conventional commits and automated releases

### CI

- **release:** add conventional-commit auto-versioning and release publishing

### Chores

- **build:** refresh packaged mod payload after refactoring
## 0.6.27

### Fixes

- Added `sim.entity-reveal/1`: `EntityVisibilityForPlayerController` now decides visibility from
  deterministic synchronized data (camera frustum from all players' synchronized cameras and the
  party/ship sight range) instead of each machine's local GPU fog of war. This prevents local
  `m_IsRevealed` changes from diverging the shared state hash, including the `TrashLoot14`
  container incident in `ReavingTempestSpire_Part02`.
- Extended `sim.area-effect-pattern/2`:
  - `ScanNavMesh` pins the active static scenes of the current area part before scanning, so the
    concurrent light/audio scene coroutine cannot change the collider set mid-scan and produce
    different navmesh graphs and party positions after lift transitions;
  - graph updates are flushed deterministically and pattern invalidation is tracked per graph epoch;
  - `ScriptZoneAllArea` views are ignored by the pattern prefix instead of retried every call;
  - failed pattern builds are not retried every tick within the same epoch;
  - collider bounds refresh mirrors the game's `ForceUpdateColliderBounds` for every collider;
  - pending navmesh stage application is guarded and logged instead of propagating reflection errors.
- `sync.area-transition/1` now shares the deterministic fog helper with `sim.entity-reveal/1`.

### Reliability

- `SafePatcher` now rolls back every patch applied for a feature when a later target of the same
  feature cannot be patched, instead of leaving inactive partial patches installed.
- The `Deploy` MSBuild target refuses to overwrite the installed mod while `WH40KRT.exe` is running
  on Linux unless `-p:DeployForce=true` is passed.

### Verification

- `dotnet build src/SyncGuard -c Release` — clean build, zero warnings/errors.
- `dotnet build installer/SyncGuard.Setup -c Release` — release installer and zip packaged.
- `dotnet run --project tests/SyncGuard.Logic.Tests` — 166 passed.
- `GameCheck` against game assemblies — all checks pass, including new `sim.entity-reveal`,
  `sim.area-effect-pattern/2` and `SafePatcher` rollback checks.
