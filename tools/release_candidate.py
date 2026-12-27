"""Reserve one immutable candidate per version, without touching main or the user's index."""
from __future__ import annotations

import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

import release_version as versions

REPO = "nikita-voronoy/syncguard-wh40krt"
ROOT = versions.ROOT
FILES = ("SyncGuard.dll", "SyncGuard.pdb", "Info.json")
DIST = "dist/SyncGuard"
NEXUS_DIST = "dist/Nexus/SyncGuard"
NEXUS_TEMPLATE = "src/SyncGuard/Info.nexus.json"
UPDATE = "SyncGuard.update"
SHA = re.compile(r"[0-9a-f]{40}")
NUMBER = re.compile(r"(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}")
RC = "refs/remotes/origin/rc/"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def number(version):
    require(NUMBER.fullmatch(version), f"Invalid release number: {version!r}")
    result = tuple(map(int, version.split(".")))
    require(max(result) < 65535, "Version exceeds .NET assembly limits")
    return result


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def git(*args, index=None, data=None, raw=False):
    env = dict(os.environ)
    for key in ("GH_TOKEN", "GITHUB_TOKEN", "GIT_INDEX_FILE", "GIT_DIR", "GIT_WORK_TREE"):
        env.pop(key, None)
    if index:
        env["GIT_INDEX_FILE"] = str(index)
    out = subprocess.check_output(["git", "-c", "core.hooksPath=/dev/null", "-c", "core.autocrlf=false", *args],
                                  cwd=ROOT, env=env, input=data)
    return out if raw else out.decode().strip()


def export(source, folder):
    """Write only tracked files. Neither .git nor ignored local files enter the build."""
    require(SHA.fullmatch(source), "Bad source SHA")
    require(all(entry.startswith((b"100644 ", b"100755 ")) for entry in
                git("ls-tree", "-r", "-z", source, raw=True).split(b"\0") if entry),
            "Links and submodules are not supported for release inputs")
    folder.mkdir()
    with tempfile.TemporaryDirectory() as tmp:
        index = Path(tmp) / "index"
        git("read-tree", source, index=index)
        git("checkout-index", "-a", "--prefix", str(folder) + "/", index=index)


def reservations():
    refs = git("for-each-ref", "--format=%(refname) %(objectname)", RC)
    active, abandoned = {}, {}
    for line in refs.splitlines():
        name, commit = line.split()
        name = name.removeprefix(RC)
        target = abandoned if name.startswith("abandoned-") else active
        version = name.removeprefix("abandoned-")
        number(version)
        target[version] = commit
    for version, commit in abandoned.items():
        require(active.get(version) == commit, "Unmatched abandonment record")
    return active, abandoned


def pending(previous):
    active, abandoned = reservations()
    return {v: sha for v, sha in active.items() if number(v) > number(previous) and v not in abandoned}


class NoChanges(ValueError):
    """The selected history needs no new release."""


def plan(source, previous):
    number(previous)
    require(SHA.fullmatch(source), "Bad source SHA")
    tag = "v" + previous
    commit = git("rev-parse", f"refs/tags/{tag}^{{commit}}")
    lineage = set(git("rev-list", "--first-parent", source).splitlines())
    require(commit in lineage or (git("show", "-s", "--format=%P", commit) in lineage
                                 and git("show", "-s", "--format=%s", commit) == "chore(release): " + tag),
            "Previous release does not belong to this source history")
    _, commits = versions.commits_since(tag, source)
    bump = versions.decide(commits)
    if bump == "none":
        raise NoChanges(f"No changes requiring a release since {tag}.")
    version = versions.next_version(previous, bump)
    _, abandoned = reservations()
    # An abandoned signed version is spent forever, even if the abandoned change was a feature.
    for retired in sorted(abandoned, key=number):
        if number(retired) >= number(version):
            version = versions.next_version(retired, "patch")
    number(version)
    return version, commits


def has_nexus(folder):
    return (folder / NEXUS_TEMPLATE).is_file()


def distributions(folder):
    return (DIST, NEXUS_DIST) if has_nexus(folder) else (DIST,)


def render_nexus(folder, version):
    if has_nexus(folder):
        template = (folder / NEXUS_TEMPLATE).read_text(encoding="utf-8")
        target = folder / NEXUS_DIST
        target.mkdir(parents=True, exist_ok=True)
        (target / "Info.json").write_text(template.replace("@VERSION@", version), encoding="utf-8")


def render(folder, previous, version, commits, date):
    props = (folder / "Directory.Build.props").read_text(encoding="utf-8")
    current = re.search(r"<ModVersion>([^<]+)</ModVersion>", props).group(1)
    old = versions.snapshot_file("refs/tags/v" + previous, "CHANGELOG.md")
    versions.apply_version(current, version, commits, date, old, root=folder)
    template = (folder / "src/SyncGuard/Info.template.json").read_text(encoding="utf-8")
    (folder / DIST / "Info.json").write_text(template.replace("@VERSION@", version), encoding="utf-8")
    render_nexus(folder, version)
    require(not (folder / f"signatures/{version}.sig").exists(),
            "This version already has a signature. Finish its original release first.")


def metadata(folder, source, previous, version, date):
    info = {"source": source, "previous": previous, "version": version, "date": date,
            "sha256": {f: sha256((folder / DIST / f).read_bytes()) for f in FILES}}
    if has_nexus(folder):
        info["nexus_sha256"] = {f: sha256((folder / NEXUS_DIST / f).read_bytes()) for f in FILES}
    return (json.dumps(info, indent=2, sort_keys=True) + "\n").encode()


def release_paths(folder, version):
    return ("Directory.Build.props", "CHANGELOG.md", f"docs/releases/{version}.md",
            f"docs/releases/{version}.json", *(f"{dist}/{name}" for dist in distributions(folder) for name in FILES))


def commit_candidate(folder, source, previous, version, date):
    """Create a single child commit from a fixed list of regular files. No staging of user files."""
    path = folder / f"docs/releases/{version}.json"
    path.write_bytes(metadata(folder, source, previous, version, date))
    with tempfile.TemporaryDirectory() as tmp:
        index = Path(tmp) / "index"
        git("read-tree", source, index=index)
        for name in release_paths(folder, version):
            blob = git("hash-object", "-w", "--stdin", data=(folder / name).read_bytes())
            git("update-index", "--add", "--cacheinfo", f"100644,{blob},{name}", index=index)
        tree = git("write-tree", index=index)
    return git("commit-tree", tree, "-p", source, "-m", f"chore(release): v{version}")


def push_once(version, commit, *, abandon=False):
    number(version)
    require(SHA.fullmatch(commit), "Bad candidate SHA")
    branch = "rc/" + ("abandoned-" if abandon else "") + version
    ref = "refs/heads/" + branch
    # Empty expected value means create only. Never overwrite a previous reservation.
    git("push", "--quiet", "--force-with-lease=" + ref + ":", "origin", commit + ":" + ref)


def restore(folder, version, candidate, previous, main, *, unpublished=False):
    """Recreate metadata from main. Treat the candidate as data, never as a source of tools."""
    number(version)
    number(previous)
    require(SHA.fullmatch(candidate) and SHA.fullmatch(main), "Bad commit SHA")
    expected_refs = {} if unpublished else {version: candidate}
    require(pending(previous) == expected_refs, "Candidate was retired, superseded or conflicts")
    source = git("show", "-s", "--format=%P", candidate)
    require(SHA.fullmatch(source) and source in git("rev-list", "--first-parent", main).splitlines(),
            "Candidate must be a single child of a reviewed main commit")
    require(git("show", "-s", "--format=%s", candidate) == "chore(release): v" + version,
            "Unexpected release subject")
    expected, commits = plan(source, previous)
    require(expected == version, "Release number does not match the approved changes")
    # The reviewed parent decides which editions are mandatory, even when main
    # has since changed. Neither the candidate's paths nor its metadata can opt in or out.
    export(source, folder)
    paths = release_paths(folder, version)
    changed = git("diff", "--no-renames", "--name-only", "-z", source, candidate, raw=True)
    require(set(changed.decode().split("\0")) - {""} <= set(paths), "Unexpected candidate changes")
    for path in paths:
        require(git("ls-tree", candidate, "--", path).startswith("100644 blob "),
                f"Missing or non-regular candidate file: {path}")
    manifest = git("show", f"{candidate}:docs/releases/{version}.json", raw=True)
    date = datetime.date.fromisoformat(json.loads(manifest)["date"]).isoformat()
    render(folder, previous, version, commits, date)
    for dist in distributions(folder):
        for name in FILES[:2]:
            data = git("show", f"{candidate}:{dist}/{name}", raw=True)
            require(0 < len(data) < 4 * 1024 * 1024, "Invalid binary size")
            (folder / dist / name).write_bytes(data)
    (folder / f"docs/releases/{version}.json").write_bytes(metadata(folder, source, previous, version, date))
    for path in paths:
        require((folder / path).read_bytes() == git("show", f"{candidate}:{path}", raw=True),
                f"Candidate differs from regenerated file: {path}")
    return source
