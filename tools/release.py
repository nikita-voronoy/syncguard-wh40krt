"""Prepare a release on the maintainer's Linux machine. See docs/publishing.md."""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import release_api as remote
import release_build as builder
import release_candidate as rc
from release_candidate import REPO, git, require


def refresh():
    """Fetch remote branch tips; never alter the working tree or overwrite tags."""
    args = ["fetch", "--no-tags"]
    if git("rev-parse", "--is-shallow-repository") == "true":
        args.append("--unshallow")
    git(*args, "origin", "+refs/heads/main:refs/remotes/origin/main",
        "+refs/heads/rc/*:refs/remotes/origin/rc/*", "refs/tags/v*:refs/tags/v*")


def local_main():
    allowed = {f"git@github.com:{REPO}", f"https://github.com/{REPO}", f"ssh://git@github.com/{REPO}"}
    for flags in ([], ["--push"]):
        require(git("remote", "get-url", "--all", *flags, "origin").removesuffix(".git") in allowed,
                f"Use the original repository {REPO} as origin")
    require(git("branch", "--show-current") == "main" and not git("status", "--porcelain"),
            "Run from a clean, reviewed main checkout")
    refresh()
    source = git("rev-parse", "HEAD")
    require(source == git("rev-parse", "origin/main"), "Refresh your main checkout before publishing")
    return source


def confirm(prompt):
    require(sys.stdin.isatty(), "A release needs interactive approval")
    require(input(f"Type '{prompt}' to proceed, or press Enter to cancel: ").strip() == prompt, "Cancelled")


def check(folder):
    """Local preflight only. No API credentials, writes to Git refs, or signing key."""
    source = git("rev-parse", "HEAD")
    require(not git("status", "--porcelain"), "Check a clean commit so the result identifies its source")
    rc.export(source, folder)
    version = rc.versions.read_source_version()
    rc.render_nexus(folder, version)
    builder.build(folder, source)
    builder.verify(folder, version, source)
    editions = "SyncGuard and SyncGuard Nexus" if rc.has_nexus(folder) else "SyncGuard"
    print(f"Offline checks passed for {editions} at {source} (no signing or publishing).")


def ensure_previous(api, previous):
    require(api.latest() == previous and api.tag(previous) == git("rev-parse", f"v{previous}^{{commit}}"),
            "Previous release changed or is missing")


def prepare(api, folder, source, previous):
    active = rc.pending(previous)
    if active:
        require(len(active) == 1, "Multiple pending candidates. Inspect and retire the unwanted version first")
        version, candidate = next(iter(active.items()))
        base = rc.restore(folder, version, candidate, previous, source)
        print(f"Reusing reserved version {version} from {base}")
    else:
        version, commits = rc.plan(source, previous)
        date = datetime.now(timezone.utc).date().isoformat()
        base, candidate = source, None
        rc.export(source, folder)
        rc.render(folder, previous, version, commits, date)
        builder.build(folder, source)

    builder.verify(folder, version, base)
    api.check_reservation_rules(version)
    api.check_environment()
    require(api.tag(version) is None, "Conflicting release tag")
    require(git("show", f"v{previous}:src/SyncGuard/Core/UpdateKey.cs", raw=True)
            == (folder / "src/SyncGuard/Core/UpdateKey.cs").read_bytes(), "Public update key changed")
    approved = builder.candidate_fingerprints(folder)
    print(f"Unsigned SyncGuard {version} from {base}")
    for dist, digests in approved.items():
        for name, digest in digests.items():
            print(digest, f"{dist}/{name}")
    print((folder / f"docs/releases/{version}.md").read_text(encoding="utf-8"))
    ensure_previous(api, previous)

    if not candidate:
        candidate = rc.commit_candidate(folder, base, previous, version, date)
        restored = folder.parent / "reserved"
        # Check the exact ref locally before its first and only push.
        rc.restore(restored, version, candidate, previous, source, unpublished=True)
        require(builder.candidate_fingerprints(restored) == approved, "Reservation differs from checked files")
        rc.push_once(version, candidate)
    return version, candidate


def publish(api, folder, source, previous):
    try:
        version, candidate = prepare(api, folder, source, previous)
    except rc.NoChanges as idle:
        if rc.pending(previous):
            raise
        print(idle)
        return
    print("Reserved", version, candidate)
    print(f"Review the Release job and approve in GitHub after CI: https://github.com/{REPO}/actions")
    print("If CI was interrupted, rerun it for rc/" + version + " or use the Release workflow with the SHA above.")


def abandon(api, version, previous):
    pending = rc.pending(previous)
    require(version in pending, "No such pending release")
    require(api.tag(version) is None, "A tagged candidate cannot be retired")
    print("Cancel any running publication first. This permanently retires the version and keeps any draft.")
    confirm("abandon " + version)
    rc.push_once(version, pending[version], abandon=True)
    print("Retired", version, "without reusing its number.")


def main():
    parser = argparse.ArgumentParser(prog="./release", description=__doc__)
    cmds = parser.add_subparsers(dest="action", required=True)
    cmds.add_parser("check", help="build this clean commit offline without credentials")
    cmds.add_parser("publish", help="build and reserve an unsigned update for approval on GitHub")
    cmds.add_parser("abandon", help="retire a pending version permanently").add_argument("version")
    args = parser.parse_args()
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="syncguard-") as tmp:
        folder = Path(tmp) / "source"
        if args.action == "check":
            return check(folder)
        import fcntl  # The isolated maintainer command runs on Linux.
        cache = Path(git("rev-parse", "--absolute-git-dir")) / "syncguard-release"
        cache.mkdir(mode=0o700, exist_ok=True)
        with (cache / "lock").open("w") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            source = local_main()
            api = remote.GitHub()
            for workflow in ("ci", "release"):
                require(api.request(f"actions/workflows/{workflow}.yml")["state"] == "active",
                        f"{workflow} workflow is disabled")
            previous = api.latest()
            ensure_previous(api, previous)
            if args.action == "abandon":
                return abandon(api, args.version, previous)
            publish(api, folder, source, previous)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, subprocess.SubprocessError, KeyError, EOFError, KeyboardInterrupt) as exc:
        sys.exit(f"Release stopped: {exc}")
