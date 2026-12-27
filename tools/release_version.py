#!/usr/bin/env python3
"""Derive the next semantic version from Conventional Commits and apply it to release files.

The local publisher and CI share these rules. --dry-run previews the next version from tags.
"""
from __future__ import annotations

import argparse
import datetime
import json
import os
import pathlib
import re
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
CONVENTIONAL = re.compile(
    r"^(?P<type>[A-Za-z]+)(?:\((?P<scope>[^)]+)\))?(?P<breaking>!)?: (?P<description>.+)$"
)
VERSION = re.compile(r"^(?P<major>\d+)\.(?P<minor>\d+)\.(?P<patch>\d+)$")
RANK = {"none": 0, "patch": 1, "minor": 2, "major": 3}


def parse_conventional(subject: str, body: str = "") -> dict | None:
    match = CONVENTIONAL.match(subject.strip())
    if not match:
        return None
    breaking = bool(match.group("breaking")) or "BREAKING CHANGE:" in body or "BREAKING-CHANGE:" in body
    kind = match.group("type").lower()
    return {
        "type": kind,
        "scope": match.group("scope") or "",
        "description": match.group("description").strip(),
        "breaking": breaking,
    }


def bump_for(commit: dict) -> str:
    if commit.get("breaking"):
        return "major"
    kind = commit.get("type", "")
    if kind == "feat":
        return "minor"
    if kind in ("fix", "perf"):
        return "patch"
    return "none"


def decide(parsed_commits: list[dict]) -> str:
    bump = "none"
    for commit in parsed_commits:
        candidate = bump_for(commit)
        if RANK[candidate] > RANK[bump]:
            bump = candidate
    return bump


def next_version(current: str, bump: str) -> str:
    match = VERSION.match(current)
    if not match:
        raise ValueError(f"not a semantic version: {current}")
    major, minor, patch = (int(match.group(key)) for key in ("major", "minor", "patch"))
    if bump == "major":
        return f"{major + 1}.0.0"
    if bump == "minor":
        return f"{major}.{minor + 1}.0"
    if bump == "patch":
        return f"{major}.{minor}.{patch + 1}"
    if bump == "none":
        return current
    raise ValueError(f"unknown bump: {bump}")


def read_source_version() -> str:
    props = (ROOT / "Directory.Build.props").read_text(encoding="utf-8")
    match = re.search(r"<ModVersion>([^<]+)</ModVersion>", props)
    if not match:
        raise SystemExit("ModVersion not found in Directory.Build.props")
    return match.group(1).strip()


def git(*args: str) -> str:
    result = subprocess.run(
        ["git", *args], cwd=ROOT, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False
    )
    if result.returncode != 0:
        raise RuntimeError(result.stderr.strip() or f"git {' '.join(args)} failed")
    return result.stdout


def snapshot_file(ref: str, path: str) -> str:
    if not git("ls-tree", "--name-only", ref, "--", path):
        return ""
    return git("show", f"{ref}:{path}")


def latest_release_tag() -> str | None:
    """Old releases are on main. New ones are a single version commit off main."""
    mainline = set(git("rev-list", "--first-parent", "HEAD").splitlines())
    for tag in git("tag", "--list", "v*", "--sort=-version:refname").splitlines():
        if not VERSION.fullmatch(tag[1:]):
            continue
        ref = f"refs/tags/{tag}^{{}}"
        if git("cat-file", "-t", ref).strip() != "commit":
            continue
        commit, parents, subject = git("show", "-s", "--format=%H%n%P%n%s", ref, "--").split("\n", 2)
        # An unrelated branch or a tag on a PR commit must not advance the release line.
        if commit not in mainline and not (parents in mainline and subject.strip() == f"chore(release): {tag}"):
            continue
        if f"<ModVersion>{tag[1:]}</ModVersion>" in snapshot_file(commit, "Directory.Build.props"):
            return tag
    return None


def commits_since_last_tag() -> tuple[str | None, list[dict]]:
    return commits_since(latest_release_tag())


def commits_since(tag: str | None, end: str = "HEAD") -> tuple[str | None, list[dict]]:
    # The two-dot range excludes the release's parent and all its ancestors even
    # when the version commit itself was only ever pushed as a tag.
    revision = f"refs/tags/{tag}..{end}" if tag else end
    raw = git("log", "--format=%s%x1f%b%x1e", revision, "--")
    commits: list[dict] = []
    for record in raw.split("\x1e"):
        record = record.strip("\n")
        if not record:
            continue
        subject, _, body = record.partition("\x1f")
        parsed = parse_conventional(subject, body)
        if parsed is not None:
            commits.append(parsed)
    return tag, commits


def installation_notes(version: str) -> list[str]:
    # CI compares regenerated notes byte for byte with the reserved candidate.
    if tuple(map(int, version.split("."))) < (0, 8, 2):
        return [
            f"1. Download `SyncGuard-{version}-Setup.exe` (Windows) or `SyncGuard-{version}.zip`.",
            "2. Close the game and install the mod.",
            "3. Install it for **every player** in the co-op session.",
            "",
            "Linux / Steam Deck: unpack the zip and run `sh install.sh`.",
        ]

    return [
        "Install SyncGuard for **every player** in the co-op session. Close the game for the first install.",
        "",
        f"- On Windows, run `SyncGuard-{version}-Setup.exe` or unpack `SyncGuard-{version}.zip` and run `install.bat`.",
        "- On Linux or Steam Deck, unpack the ZIP and run `sh install.sh`.",
        "",
        "## Updates",
        "",
        "If SyncGuard **0.6.3 or later** is already running, you can use **Setup or the install script** "
        "while the game is open. With hot reload enabled, the new version loads in the lobby or outside "
        "an active co-op session. If hot reload is off, restart the game.",
        "",
        "For **GitHub updates**, open **Ctrl+F10 → SyncGuard → Updates** outside a co-op room. "
        "Check which version is currently running.",
        "",
        "- With **0.8.0 or 0.8.1**, quit the game normally to install the update, then restart.",
        "- With **0.8.2 or later**, SyncGuard uses hot reload for signed upgrades when safe. "
        "It waits for active co-op sessions and transfers to finish. If hot reload is off or unavailable, "
        "the update installs when you quit normally. Rollbacks and backup restores always wait for exit.",
    ]


def release_notes(version: str, commits: list[dict]) -> str:
    sections = [
        ("feat", "Features"),
        ("fix", "Bug Fixes"),
        ("perf", "Performance"),
        ("refactor", "Refactoring"),
        ("docs", "Documentation"),
        ("test", "Tests"),
        ("ci", "CI"),
        ("build", "Build"),
        ("chore", "Chores"),
    ]
    lines = [
        f"# SyncGuard {version}",
        "",
        "A co-op desync guard mod for **Warhammer 40,000: Rogue Trader**.",
        "",
        "## What's new",
        "",
    ]
    used = set()
    for kind, title in sections:
        entries = [c for c in commits if c["type"] == kind]
        if not entries:
            continue
        used.add(kind)
        lines.append(f"### {title}")
        lines.append("")
        for entry in entries:
            scope = f"**{entry['scope']}:** " if entry["scope"] else ""
            lines.append(f"- {scope}{entry['description']}")
        lines.append("")
    remaining = [c for c in commits if c["type"] not in used]
    if remaining:
        lines.append("### Other Changes")
        lines.append("")
        for entry in remaining:
            scope = f"**{entry['scope']}:** " if entry["scope"] else ""
            lines.append(f"- {scope}{entry['description']}")
        lines.append("")
    lines.extend(
        [
            "## Installation",
            "",
            *installation_notes(version),
            "",
            "## Support",
            "",
            "If SyncGuard helps your co-op sessions, you can support the project:",
            "",
            "**https://buymeacoffee.com/nick_voronoy**",
            "",
        ]
    )
    return "\n".join(lines)


def missing_release_sections(current: str, previous: str) -> list[str]:
    """Carry generated sections forward while keeping main's edits to existing entries."""
    heading = re.compile(r"^## (\d+\.\d+\.\d+)\b", re.MULTILINE)
    known = set(heading.findall(current))
    missing = []
    for section in re.split(r"(?m)(?=^## )", previous):
        match = heading.match(section)
        if match and match[1] not in known:
            missing.append(section.rstrip())
            known.add(match[1])
    return missing


def apply_version(current: str, version: str, commits: list[dict], today: str, previous: str = "",
                  root: pathlib.Path = ROOT) -> list[str]:
    changed: list[str] = []

    def replace_file(path: pathlib.Path, text: str) -> None:
        path.write_text(text, encoding="utf-8")
        changed.append(str(path.relative_to(root)))

    props = root / "Directory.Build.props"
    replace_file(props, props.read_text(encoding="utf-8").replace(f"<ModVersion>{current}</ModVersion>", f"<ModVersion>{version}</ModVersion>", 1))

    info_path = root / "dist" / "SyncGuard" / "Info.json"
    info = json.loads(info_path.read_text(encoding="utf-8"))
    info["Version"] = version
    replace_file(info_path, json.dumps(info, ensure_ascii=False, indent=2) + "\n")

    changelog = root / "CHANGELOG.md"
    old = changelog.read_text(encoding="utf-8")
    header = "# SyncGuard changelog\n\n"
    section_lines = [f"## {version} - {today}", ""]
    for kind, title in (("feat", "Features"), ("fix", "Fixes"), ("perf", "Performance"), ("refactor", "Refactoring"), ("docs", "Documentation"), ("test", "Tests"), ("ci", "CI"), ("chore", "Chores")):
        entries = [c for c in commits if c["type"] == kind]
        if not entries:
            continue
        section_lines.append(f"### {title}")
        section_lines.append("")
        for entry in entries:
            scope = f"**{entry['scope']}:** " if entry["scope"] else ""
            section_lines.append(f"- {scope}{entry['description']}")
        section_lines.append("")
    remainder = old[len(header):] if old.startswith(header) else old
    sections = ["\n".join(section_lines).rstrip(), *missing_release_sections(old, previous), remainder]
    replace_file(changelog, header + "\n\n".join(sections))

    notes = root / "docs" / "releases" / f"{version}.md"
    notes.parent.mkdir(parents=True, exist_ok=True)
    notes.write_text(release_notes(version, commits), encoding="utf-8")
    changed.append(str(notes.relative_to(root)))

    # The signed update package is version-specific; CI has no signing key to rebuild it.
    # Removing the stale package prevents a previous release from being embedded into the new installer.
    stale_update = root / "dist" / "SyncGuard" / "SyncGuard.update"
    if stale_update.exists():
        stale_update.unlink()
        changed.append(str(stale_update.relative_to(root)))

    return changed


def write_github_outputs(values: dict[str, str]) -> None:
    output = os.environ.get("GITHUB_OUTPUT")
    if not output:
        return
    with open(output, "a", encoding="utf-8") as stream:
        for key, value in values.items():
            stream.write(f"{key}={value}\n")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dry-run", action="store_true", help="print the next version without changing files")
    parser.add_argument("--apply", action="store_true", help="write version changes to the working tree")
    args = parser.parse_args()

    source = read_source_version()
    tag, commits = commits_since_last_tag()
    current = tag[1:] if tag else source
    bump = decide(commits)
    if bump == "none":
        print(f"no release: no feat/fix/perf/breaking commit since {tag or 'the beginning'}")
        write_github_outputs({"changed": "false", "version": current, "tag": ""})
        return 0

    version = next_version(current, bump)
    if args.dry_run or not args.apply:
        print(f"next version: {version} ({bump} bump from {current}, commits since {tag or 'beginning'}: {len(commits)})")
        write_github_outputs({"changed": "true", "version": version, "tag": f"v{version}", "bump": bump})
        return 0

    today = datetime.date.today().isoformat()
    previous = snapshot_file(f"refs/tags/{tag}", "CHANGELOG.md") if tag else ""
    changed = apply_version(source, version, commits, today, previous)
    for path in changed:
        print(f"updated {path}")
    print(f"next version: {version} ({bump})")
    write_github_outputs({"changed": "true", "version": version, "tag": f"v{version}", "bump": bump})
    return 0


if __name__ == "__main__":
    sys.exit(main())
