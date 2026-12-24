# Contributing to SyncGuard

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

When a bump is needed, `.github/workflows/release.yml` updates `Directory.Build.props`,
`dist/SyncGuard/Info.json`, the three README headers, `CHANGELOG.md` and
`docs/releases/<version>.md`, commits `chore(release): v<version>`, tags it and publishes a
GitHub release. The signed `SyncGuard.update` package requires the private signing key and is
built by the maintainer locally; release CI omits it when it is not present.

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
