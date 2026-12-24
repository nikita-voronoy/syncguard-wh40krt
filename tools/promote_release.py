"""GitHub-side verification and publication. Receives a draft reference, never a signing key."""
from __future__ import annotations

import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import release_api as remote
import release_candidate as rc
from release_candidate import DIST, ROOT, REPO, UPDATE, git, require, sha256


def run(folder, *args):
    # Keep GitHub credentials and Actions command files out of build and packaging processes.
    env = {k: os.environ[k] for k in ("HOME", "PATH", "DOTNET_ROOT", "NUGET_PACKAGES", "LANG") if k in os.environ}
    env.update(DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1", TZ="UTC")
    subprocess.run(args, cwd=folder, env=env, check=True, timeout=420)


def checksums(files):
    return "".join(f"{sha256(data)}  {name}\n" for name, data in sorted(files.items())).encode()


def package(folder, source, version, update):
    (folder / DIST / UPDATE).write_bytes(update)
    # Verify using the trusted checkout before embedding the package in either installer.
    run(ROOT, "dotnet", "run", "--project", "tools/SyncGuard.Pack", "-c", "Release", "--",
        "verify", str(folder), version, source, "signed")
    run(folder, "dotnet", "build", "installer/SyncGuard.Setup", "-c", "Release",
        "-p:BuildProjectReferences=false", "-p:IncludeSignedUpdate=true",
        "-p:SourceRevisionId=" + source, "-p:PathMap=" + str(folder) + "=/build")
    dist = folder / "dist"
    archive = dist / f"SyncGuard-{version}.zip"
    # ZipDirectory inherits extraction timestamps. Normalize for byte-identical retries.
    with zipfile.ZipFile(archive) as z:
        entries = [(item.filename, z.read(item), item.external_attr) for item in z.infolist()]
    with zipfile.ZipFile(archive, "w") as z:
        for name, data, attrs in sorted(entries):
            info = zipfile.ZipInfo(name)
            info.external_attr = attrs
            z.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED)
    run(folder, sys.executable, "-I", "tools/check-package.py", "--signed", "--revision", source)
    setup = dist / f"SyncGuard-{version}-Setup.exe"
    files = {UPDATE: update, archive.name: archive.read_bytes(), setup.name: setup.read_bytes()}
    files["SHA256SUMS.txt"] = checksums(files)
    return files


def review(api, item, candidate, version, files):
    names = remote.check_target(api, item, candidate, version)
    found = remote.assets(item)
    require(set(found) == set(files) == names, "Release asset set is incomplete")
    for name, data in files.items():
        remote.verify_asset(api, found[name], data)


def promote(api, folder, candidate, release_id, digest, main):
    require(rc.SHA.fullmatch(candidate) and re.fullmatch(r"[0-9a-f]{64}", digest), "Invalid promotion inputs")
    item = api.get(release_id)
    version = item["tag_name"].removeprefix("v")
    rc.number(version)
    names = remote.check_target(api, item, candidate, version)
    update = remote.download_update(api, item, digest)
    if not item["draft"]:
        # A successful PATCH can be followed by a timeout. Reconcile without moving 'latest'.
        found = remote.assets(item)
        require(set(found) == names, "Incomplete published release")
        files = {n: api.read(found[n]) for n in names if n != "SHA256SUMS.txt"}
        require(files[UPDATE] == update and api.read(found["SHA256SUMS.txt"]) == checksums(files),
                "Published files conflict with the checksums")
        print(f"Release {version} is already published.")
        return

    api.check_reservation_rules(version)
    previous = api.latest()
    require(api.tag(previous) == git("rev-parse", f"v{previous}^{{commit}}"), "Previous tag changed")
    source = rc.restore(folder, version, candidate, previous, main)
    key = "src/SyncGuard/Core/UpdateKey.cs"
    require(git("show", f"v{previous}:{key}", raw=True) == (ROOT / key).read_bytes() == (folder / key).read_bytes(),
            "Update trust key changed")
    files = package(folder, source, version, update)
    for name, data in files.items():
        if name != UPDATE:
            api.put(release_id, name, data)
    current = api.get(release_id)
    require(current["draft"], "Draft was published concurrently")
    review(api, current, candidate, version, files)
    require(api.latest() == previous and api.candidate(version) == candidate, "Superseded candidate")
    notes = (folder / f"docs/releases/{version}.md").read_text(encoding="utf-8")
    # GitHub creates a missing tag at the exact target commit when the draft is published.
    api.publish(release_id, candidate, version, notes)
    final = api.get(release_id)
    require(not final["draft"], "Release still in draft")
    review(api, final, candidate, version, files)
    print(f"Published https://github.com/{REPO}/releases/tag/v{version}")


def main():
    env = os.environ
    require(env["GITHUB_REPOSITORY"] == REPO and env["GITHUB_EVENT_NAME"] == "workflow_dispatch"
            and env["GITHUB_REF"] == "refs/heads/main" and env["GITHUB_SHA"] == git("rev-parse", "HEAD")
            and env["GITHUB_ACTOR"] == REPO.split("/")[0], "Expected the owner's dispatch on main")
    require(re.fullmatch("[1-9][0-9]*", env["DRAFT_ID"]), "Invalid draft ID")
    api = remote.GitHub(env.pop("GH_TOKEN"))
    with tempfile.TemporaryDirectory() as tmp:
        promote(api, Path(tmp) / "candidate", env["CANDIDATE"], int(env["DRAFT_ID"]),
                env["UPDATE_SHA256"], env["GITHUB_SHA"])


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, KeyError, subprocess.SubprocessError) as exc:
        sys.exit(f"Cannot publish: {exc}")
