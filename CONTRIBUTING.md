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

## Local checks

```bash
dotnet run --project tests/SyncGuard.Logic.Tests
python3 -m unittest discover -s tests -p 'test_*.py'
python3 tools/check-version.py
dotnet build src/SyncGuard -c Release
```

`tools/SyncGuard.GameCheck` additionally validates game patch installation against the installed
game assemblies.
