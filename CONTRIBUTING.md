# Contributing to SyncGuard

## Reporting problems

[Choose an issue form](https://github.com/nikita-voronoy/syncguard-wh40krt/issues/new/choose) for a co-op incident, a general bug or a feature request. Include the steps, affected versions and platform. Remove personal data before sharing log excerpts. Use [private reporting](SECURITY.md) for vulnerabilities.

## Pull requests

Branch from the current `main` in this repository or your fork. Use a short descriptive name such as `fix/save-preview`. Open a PR against `main` with a Conventional Commit title, describe the change and list the checks you ran. Link an issue when one exists. For co-op changes, distinguish tests with two players from offline checks.

Keep the branch up to date, resolve review threads and wait for **Logic tests** and **Release packages**. The maintainer can merge without a second approver. For a squash merge, use the PR title as the commit subject. A regular merge preserves each commit for version calculation. GitHub removes merged source branches in this repository automatically.

Keep saves, full logs, signing keys and game assemblies out of Git. For source changes, test locally with the installed game. Leave the tracked development binaries and existing signatures untouched. CI tests game-independent code and checks the development packages. The maintainer builds fresh release binaries from reviewed source.

## C# style

Use the [runtime conventions](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md)
with the project's [EditorConfig](.editorconfig). Put braces on their own lines. Use
`_camelCase` for private fields, including mutable static fields, and `PascalCase` for
constants and static readonly fields. Keep the names that Harmony, UMM and save data bind to.

Keep simulation decisions in `SyncGuard.Logic` when they can be tested without the game.
Pass in the time or tick. Keep game access, network sends and UI changes in the caller.
Explain which thread or tick owns a change when the order matters. Include a regression
test for boundary cases before simplifying a state transition.

Run these checks from the repository root. The trailing slashes select directories.
The test run builds the source generator in Debug, the configuration used by the style
check. Without the generator, the formatter can mark imports for generated types as unused.
Keep `--verify-no-changes` while reviewing the proposed changes.

```bash
dotnet format whitespace . --folder --verify-no-changes --include src/ tests/ installer/ tools/
dotnet run --project tests/SyncGuard.Logic.Tests
dotnet format style tests/SyncGuard.Logic.Tests --no-restore --verify-no-changes --severity info \
  --diagnostics IDE0005 IDE0011 IDE0036 IDE0044 IDE0065 IDE1006
```

## Adding a fix

Give the fix a unique, revisioned `Id`, an `Install()` method and a `SetActive(bool)`
method. Add its switch to `Settings` and the settings menu. Register it once in
[FixCatalog.xml](src/SyncGuard/Fixes/FixCatalog.xml) in patch installation order.
Use `shared` for changes to simulation or hashing. Use `local` only for repairs
that can run on one machine without requiring agreement from the other players.

The SDK runs [a source generator](tools/SyncGuard.Generator) at compile time.
It binds the methods and reads the switch through a delegate so changing settings
still works. The offline package check regenerates the source and compares its
checksum to the portable PDB. No generator assembly is installed with the mod.

## Commit messages

This repository uses **Conventional Commits** to calculate stable release versions.
Every commit message must match:

```text
<type>(<optional scope>): <description>
```

The local publisher and GitHub Actions use commits since the previous published release.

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

## Publishing a stable update

After review and merge, the maintainer runs `./release publish` from a clean Linux checkout of `main`. The command reserves an unsigned candidate. Successful CI starts the release workflow on main. Only the owner's approval of the protected `release` deployment permits signing. Use `./release check` for an offline build and tests.

See [Publishing and recovery](docs/publishing.md) for the one-time setup, approval, protected reservations, retry and retirement. The version tag identifies the exact release commit. The tracked files in `main` are a development baseline.

## Translations

The mod reads the current game locale when it displays text. To add a language, copy
[`enGB.xml`](src/SyncGuard/Localization/enGB.xml) in the same folder and name the copy
after the game's locale, for example `deDE.xml`. Keep the keys and numbered placeholders.
You can reorder placeholders to match the grammar of the translation. Use `&#10;` for line breaks.

The compiler generates the mod's C# constants from the English catalog. For example,
`strings.Get(MenuText.TabPlay)` looks up `Menu.Tab.Play`. Use a capital letter at the
start of each key segment. The generator rejects names that would collide in C#.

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
