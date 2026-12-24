#!/usr/bin/env python3
"""Derive the next semantic version from Conventional Commits and apply it to release files.

The script is intentionally dependency-free. It is used by the release workflow on pushes to
main and can be run locally with --dry-run to see what the next release would be.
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


def commits_since_last_tag() -> tuple[str | None, list[dict]]:
    try:
        tag = git("describe", "--tags", "--abbrev=0", "--match", "v[0-9]*").strip()
    except RuntimeError:
        tag = ""
    revision = f"{tag}..HEAD" if tag else "HEAD"
    raw = git("log", "--format=%s%x1f%b%x1e", revision)
    commits: list[dict] = []
    for record in raw.split("\x1e"):
        record = record.strip("\n")
        if not record:
            continue
        subject, _, body = record.partition("\x1f")
        parsed = parse_conventional(subject, body)
        if parsed is not None:
            commits.append(parsed)
    return tag or None, commits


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
            f"1. Download `SyncGuard-{version}-Setup.exe` (Windows) or `SyncGuard-{version}.zip`.",
            "2. Close the game and install the mod.",
            "3. Install it for **every player** in the co-op session.",
            "",
            "Linux / Steam Deck: unpack the zip and run `sh install.sh`.",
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


def apply_version(current: str, version: str, commits: list[dict], today: str) -> list[str]:
    changed: list[str] = []

    def replace_file(path: pathlib.Path, text: str) -> None:
        path.write_text(text, encoding="utf-8")
        changed.append(str(path.relative_to(ROOT)))

    props = ROOT / "Directory.Build.props"
    replace_file(props, props.read_text(encoding="utf-8").replace(f"<ModVersion>{current}</ModVersion>", f"<ModVersion>{version}</ModVersion>", 1))

    info_path = ROOT / "dist" / "SyncGuard" / "Info.json"
    info = json.loads(info_path.read_text(encoding="utf-8"))
    info["Version"] = version
    replace_file(info_path, json.dumps(info, ensure_ascii=False, indent=2) + "\n")

    for name, prefix in (
        ("README.md", "**Current version:**"),
        ("README.uk.md", "**Поточна версія:**"),
        ("README.ru.md", "**Текущая версия:**"),
    ):
        path = ROOT / name
        text = path.read_text(encoding="utf-8")
        new_text = text.replace(f"{prefix} `{current}`", f"{prefix} `{version}`", 1)
        if new_text != text:
            replace_file(path, new_text)

    changelog = ROOT / "CHANGELOG.md"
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
    replace_file(changelog, header + "\n".join(section_lines) + remainder)

    notes = ROOT / "docs" / "releases" / f"{version}.md"
    notes.parent.mkdir(parents=True, exist_ok=True)
    notes.write_text(release_notes(version, commits), encoding="utf-8")
    changed.append(str(notes.relative_to(ROOT)))

    # The signed update package is version-specific; CI has no signing key to rebuild it.
    # Removing the stale package prevents a previous release from being embedded into the new installer.
    stale_update = ROOT / "dist" / "SyncGuard" / "SyncGuard.update"
    if stale_update.exists():
        stale_update.unlink()
        changed.append(str(stale_update.relative_to(ROOT)))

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

    current = read_source_version()
    tag, commits = commits_since_last_tag()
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
    changed = apply_version(current, version, commits, today)
    for path in changed:
        print(f"updated {path}")
    print(f"next version: {version} ({bump})")
    write_github_outputs({"changed": "true", "version": version, "tag": f"v{version}", "bump": bump})
    return 0


if __name__ == "__main__":
    sys.exit(main())
