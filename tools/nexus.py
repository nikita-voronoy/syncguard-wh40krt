"""Package the UMM plugin for Vortex. Only the protected Nexus action can upload it."""
from __future__ import annotations

from datetime import datetime, timezone
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import promote_release as release
import release_api as remote
import release_candidate as rc
from release_candidate import require, sha256


def archive(folder, version, timestamp=None):
    """The Rogue Trader extension deploys the first DLL's directory under its assembly name."""
    rc.number(version)
    mod = folder / rc.NEXUS_DIST
    require({p.name for p in mod.iterdir()} == set(rc.FILES), "Unexpected Nexus payload")
    info = json.loads((mod / "Info.json").read_bytes())
    require(info["Id"] == "SyncGuard" and info["DisplayName"] == "SyncGuard (Nexus)"
            and info["AssemblyName"] == "SyncGuard.dll" and info["EntryMethod"] == "SyncGuard.Main.Load"
            and info["Version"] == version, "Wrong edition or version for Vortex")
    data = io.BytesIO()
    # HotReload compares DLL size and mtime. A constant ZIP epoch would hide
    # same-size upgrades when a manager preserves the extracted timestamp.
    if timestamp is None:
        timestamp = int(os.environ.get("SOURCE_DATE_EPOCH", (mod / "SyncGuard.dll").stat().st_mtime))
    stamp = datetime.fromtimestamp(timestamp, timezone.utc).timetuple()[:6]
    # The reservation timestamp, file order and stored entries are identical on both runners.
    with zipfile.ZipFile(data, "w") as out:
        for name in rc.FILES:
            entry = zipfile.ZipInfo("SyncGuard/" + name, stamp)
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            out.writestr(entry, (mod / name).read_bytes())
    return data.getvalue()  # The DLL embeds the MIT license.


def verify(folder, version, source):
    release.run(rc.ROOT, "dotnet", "run", "--project", "tools/SyncGuard.Pack", "-c", "Release", "--",
                "verify", str(folder), version, source, "nexus")


def save(version, data):
    path = rc.ROOT / "dist" / f"SyncGuard-{version}-Vortex.zip"
    path.parent.mkdir(exist_ok=True)
    path.write_bytes(data)
    print(sha256(data), path.name)


def target(api, env, event, head):
    """Bind a successful Release run (or explicit recovery) to the current public release."""
    release.require_owner(env, head)
    version = api.latest()
    rc.number(version)
    candidate = api.candidate(version)
    require(candidate and rc.SHA.fullmatch(candidate) and api.tag(version) == candidate,
            "Latest release must point to the active reservation")
    owner = rc.REPO.split("/")[0]
    if env["GITHUB_EVENT_NAME"] == "workflow_run":
        run = event["workflow_run"]
        require(run["path"] == ".github/workflows/release.yml" and run["head_branch"] == "main"
                and run["head_repository"]["full_name"] == rc.REPO and run["actor"]["login"] == owner
                and run["conclusion"] == "success" and (run["event"], run["display_title"]) in (
                    ("workflow_run", "Release rc/" + version), ("workflow_dispatch", "Release " + candidate)),
                "Expected the successful Release run for this version")
        jobs = api.request(f"actions/runs/{int(run['id'])}/attempts/{int(run['run_attempt'])}/jobs")["jobs"]
        # A retry against an already published tag succeeds with the publish job skipped.
        upload = any(job["name"] == "Publish release" and job["conclusion"] == "success" for job in jobs)
    else:
        require(env["GITHUB_EVENT_NAME"] == "workflow_dispatch" and event["inputs"]["version"] == version,
                "Manual recovery requires the latest public version")
        upload = event["inputs"].get("upload") == "true"
    file_id = env.get("NEXUSMODS_FILE_ID", "") if upload else ""
    if file_id:
        require(env["GITHUB_RUN_ATTEMPT"] == "1", "Check Nexus before starting a new manual upload")
        require(re.fullmatch(r"[a-zA-Z0-9_-]{1,128}", file_id), "Invalid Nexus file ID")
        api.check_reservation_rules(version)
        api.check_environment("nexus")
    elif upload and env["GITHUB_EVENT_NAME"] == "workflow_dispatch":
        raise ValueError("Set NEXUSMODS_FILE_ID before requesting an upload")
    return version, candidate, file_id


def published_zip(folder, head, version, candidate, *, inspect):
    # Extract only data from the reservation. All executable tools come from trusted main.
    source = rc.git("show", "-s", "--format=%P", candidate)
    require(rc.SHA.fullmatch(source) and source in rc.git("rev-list", "--first-parent", head).splitlines(),
            "Unreviewed release parent")
    manifest = json.loads(rc.git("show", f"{candidate}:docs/releases/{version}.json"))
    require(manifest["version"] == version and manifest["source"] == source
            and set(manifest.get("nexus_sha256", {})) == set(rc.FILES),
            "Release has no matching Nexus build")
    entries = rc.git("ls-tree", "-r", candidate, "--", "dist/Nexus/").splitlines()
    require(len(entries) == len(rc.FILES)
            and {e.split("\t", 1)[1] for e in entries if e.startswith("100644 blob ")}
            == {rc.NEXUS_DIST + "/" + name for name in rc.FILES}, "Unexpected Nexus release files")
    if inspect:
        rc.export(source, folder)
    mod = folder / rc.NEXUS_DIST
    mod.mkdir(parents=True, exist_ok=True)
    for name in rc.FILES:
        data = rc.git("show", f"{candidate}:{rc.NEXUS_DIST}/{name}", raw=True)
        require(sha256(data) == manifest["nexus_sha256"][name], "Changed Nexus file: " + name)
        (mod / name).write_bytes(data)
    if inspect:
        verify(folder, version, source)
    return archive(folder, version, int(rc.git("show", "-s", "--format=%ct", candidate)))


def review(env, values):
    if env.get("APPROVED_FILE_ID"):
        require(values["file_id"] and all(env["APPROVED_" + key.upper()] == value for key, value in values.items()),
                "Nexus upload differs from the reviewed file, release or destination")
        return
    with open(env["GITHUB_OUTPUT"], "a", encoding="utf-8") as out:
        for key, value in values.items():
            print(f"{key}={value}", file=out)
    with open(env["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
        print(f"## SyncGuard {values['version']} for Vortex\n", file=summary)
        print(f"- Released commit `{values['candidate']}`\n- ZIP SHA-256 `{values['digest']}`", file=summary)
        if values["file_id"]:
            print(f"- Approve **nexus** to update main file `{values['file_id']}` and the mod version.", file=summary)
        else:
            print("- Package only. No upload was requested or configured.", file=summary)


def main():
    if sys.argv[1:] == ["pack"]:
        version = rc.versions.read_source_version()
        # A local build can use a developer's offline SDK and framework settings.
        subprocess.run(["dotnet", "run", "--project", "tools/SyncGuard.Pack", "-c", "Release", "--",
                        "verify", str(rc.ROOT), version, "-", "nexus"], cwd=rc.ROOT, check=True)
        save(version, archive(rc.ROOT, version))
        return
    require(sys.argv[1:] in (["prepare"], ["approved"]), "Usage: nexus.py pack | prepare | approved")
    env = os.environ
    approved = sys.argv[1] == "approved"
    require(approved == bool(env.get("APPROVED_FILE_ID")), "Missing or unexpected Nexus approval inputs")
    api = remote.GitHub(env.pop("GH_TOKEN"))
    head = rc.git("rev-parse", "HEAD")
    event = json.loads(Path(env["GITHUB_EVENT_PATH"]).read_bytes())
    version, candidate, file_id = target(api, env, event, head)
    with tempfile.TemporaryDirectory() as tmp:
        data = published_zip(Path(tmp) / "source", head, version, candidate, inspect=not approved)
    review(env, dict(version=version, candidate=candidate, file_id=file_id, digest=sha256(data)))
    save(version, data)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.SubprocessError) as exc:
        sys.exit(f"Cannot prepare Nexus package: {exc}")
