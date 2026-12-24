# Contributing to SyncGuard

## Reporting problems

[Choose an issue form](https://github.com/nikita-voronoy/syncguard-wh40krt/issues/new/choose) for a co-op incident, a general bug or a feature request. Include the steps, affected versions and platform. Remove personal data before sharing log excerpts. Use [private reporting](SECURITY.md) for vulnerabilities.

## Pull requests

Branch from the current `main` in this repository or your fork. Use a short descriptive name such as `fix/save-preview`. Open a PR against `main` with a Conventional Commit title, describe the change and list the checks you ran. Link an issue when one exists. For co-op changes, distinguish tests with two players from offline checks.

Keep the branch up to date, resolve review threads and wait for **Logic tests** and **Release packages**. The maintainer can merge without a second approver. For a squash merge, use the PR title as the commit subject. A regular merge preserves each commit for version calculation. GitHub removes merged source branches in this repository automatically.

Never commit saves, full logs, signing keys or game assemblies. If the mod changes, rebuild the tracked DLL and PDB locally with the installed game and put the generated files in a separate build commit for review. CI builds the installer and ZIP from this tracked payload. It cannot compile the game-dependent DLL.

## Commit messages

This repository uses **Conventional Commits** and derives release versions automatically in CI.
Every commit message must match:

```text
<type>(<optional scope>): <description>
```

The release workflow parses commits since the previous `v*` tag on every push to `main`:

| Commit type | Version bump |
|---|---|
| `fix:`, `perf:` | patch (`0.6.27` → `0.6.28`) |
| `feat:` | minor (`0.6.27` → `0.7.0`) |
| `feat!:` or `BREAKING CHANGE:` in the body | major (`0.6.27` → `1.0.0`) |
| `docs:`, `refactor:`, `test:`, `ci:`, `build:`, `chore:`, `style:` | no release |

Examples:

```text
feat(sync): add deterministic reveal handling
fix(core): roll back partially applied patches
docs: update Ukrainian README
ci(release): publish packages from conventional commits
```

When a bump is needed, the release workflow writes the version, mod manifest, changelog and release notes into a release commit based on the merged revision. It pushes only its `vX.Y.Z` tag. The protected `main` branch receives changes through PRs. The tag points to the exact sources and manifest used for packaging.

Use the [latest release](https://github.com/nikita-voronoy/syncguard-wh40krt/releases/latest) for the current version. The version in `main` is a development baseline. To reproduce a published package or sign its matching `SyncGuard.update`, check out the release tag. Never move an existing release tag. To retry a failed publication, rerun the failed job against the same tag.

Fetch the history and tags before running `python3 tools/release_version.py --dry-run` to preview the next release. Unsigned releases remain available for manual installation.

### Signing a stable update

Only the maintainer signs an exact, tested build. Keep the private key on the signing machine. For a signed release, match `ModVersion` in `Directory.Build.props` to the predicted release number before building. Confirm that the manifest, DLL and PDB in `dist/SyncGuard` are the tested files. For 0.8.0 the commands are

```sh
dotnet run --project tools/SyncGuard.Pack -- sign dist/SyncGuard signatures/0.8.0.sig keys/update-signing.pem
dotnet run --project tools/SyncGuard.Pack -- assemble dist/SyncGuard signatures/0.8.0.sig
```

Commit the detached signature with the tracked payload. The assembly command uses only public information. It checks the signature over the version and all three files before creating `SyncGuard.update`. CI uses this command before packaging. A change to any signed byte requires a new signature. Keep historical signatures unchanged. Never sign a different build with a released version number. To contribute without the key, submit source changes for the maintainer to build before release.

## Translations

The mod reads the current game locale when it displays text. To add a language, copy
[`enGB.xml`](src/SyncGuard/Localization/enGB.xml) in the same folder and name the copy
after the game's locale, for example `deDE.xml`. Keep the keys and numbered placeholders.
You can reorder placeholders to match the grammar of the translation. Use `&#10;` for line breaks.

Rebuild the mod to embed the XML in `SyncGuard.dll`. This keeps a hot reload or peer update
self-contained. Missing strings fall back to English. Capture `L10n.Current` on the game
thread before passing a report to a worker.

The standalone [installer](installer/SyncGuard.Setup/Localization) has its own catalogs
and selects the language from the Windows UI culture.

## Local checks

```bash
dotnet run --project tests/SyncGuard.Logic.Tests
python3 -m unittest discover -s tests -p 'test_*.py'
python3 tools/check-version.py
dotnet build src/SyncGuard -c Release
```

`tools/SyncGuard.GameCheck` additionally validates game patch installation against the installed
game assemblies.

For an offline shared-save check, run `GameCheck.exe SyncGuard.dll sharedsave` in a separate
process with the game assemblies and Harmony available. With the game's Mono, put
`MonoPosixHelper.dll` from `MonoBleedingEdge/EmbedRuntime` beside the test executable.
This check creates a temporary save, compares the normal session payload with a shared copy,
then reads back both PNGs after the game's receive step and a slot replacement. A live co-op
test still needs to verify both previews in the load menu on the receiving machine.
