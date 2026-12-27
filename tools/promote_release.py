"""GitHub-side verification and publication. The private key never reaches this runner."""
from __future__ import annotations

import base64
import json
import os
from pathlib import Path
import re
import struct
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
    files = {UPDATE: update, setup.name: setup.read_bytes(), archive.name: archive.read_bytes()}
    files["SHA256SUMS.txt"] = checksums(files)
    return files


def review(api, item, candidate, version, files):
    names = remote.check_target(api, item, candidate, version)
    found = remote.assets(item)
    require(set(found) == set(files) == names, "Release asset set is incomplete")
    for name, data in files.items():
        remote.verify_asset(api, found[name], data)


def message(folder, version):
    """The exact SGUP1 payload verified by UpdatePackage.Open on installed clients."""
    def block(data):
        return struct.pack("<I", len(data)) + data

    rc.number(version)
    body = block(version.encode()) + struct.pack("<I", len(rc.FILES))
    for name in rc.FILES:
        body += block(name.encode()) + block((folder / DIST / name).read_bytes())
    require(len(body) + len(b"SGUP1") + 4 + 384 <= 4 * 1024 * 1024, "Update too large")
    return body


def is_owner_ci(run):
    return (run["event"] == "push" and run["conclusion"] == "success"
            and run["path"] == ".github/workflows/ci.yml" and run["head_repository"]["full_name"] == REPO
            and run["actor"]["login"] == REPO.split("/")[0])


def require_ci(api, candidate, version):
    # A manual retry must meet the same conditions as the automatic trigger.
    rc.number(version)
    require(rc.SHA.fullmatch(candidate), "Invalid CI commit")
    result = api.request(f"actions/workflows/ci.yml/runs?branch=rc%2F{version}&head_sha={candidate}&event=push&per_page=1")
    runs = result["workflow_runs"]
    require(runs and is_owner_ci(runs[0]) and runs[0]["head_sha"] == candidate
            and runs[0]["head_branch"] == "rc/" + version, "No successful owner CI run for this candidate")


def load_candidate(api, folder, candidate, main):
    require(rc.SHA.fullmatch(candidate), "Invalid candidate SHA")
    versions = [v for v, sha in rc.reservations()[0].items() if sha == candidate]
    require(len(versions) == 1, "Expected exactly one reserved release for this commit")
    version = versions[0]
    require(api.candidate(version) == candidate, "Wrong or retired reservation")
    previous = api.latest()
    if rc.number(version) <= rc.number(previous):
        # A successful publish can be followed by a timeout. Verify it without signing again.
        require(api.tag(version) == candidate, "Another release superseded the candidate")
        item = api.request("releases/tags/v" + version)
        require(not item["draft"], "Unexpected draft for a released version")
        published(api, item, candidate, version)
        return None
    api.check_environment()
    api.check_reservation_rules(version)
    require_ci(api, candidate, version)
    require(api.tag(version) is None, "Tag already exists without a corresponding published release")
    require(api.tag(previous) == git("rev-parse", f"v{previous}^{{commit}}"), "Previous tag changed")
    source = rc.restore(folder, version, candidate, previous, main)
    key = "src/SyncGuard/Core/UpdateKey.cs"
    require(git("show", f"v{previous}:{key}", raw=True) == (ROOT / key).read_bytes() == (folder / key).read_bytes(),
            "Update trust key changed")
    return version, source, message(folder, version)


def inspect_release(api, folder, candidate, main, summary):
    release = load_candidate(api, folder, candidate, main)
    if release is None:
        return {}
    version, source, body = release
    # Only reviewed main provides the verifier. Candidate binaries are treated as data.
    run(ROOT, "dotnet", "run", "--project", "tools/SyncGuard.Pack", "-c", "Release", "--",
        "verify", str(folder), version, source, "payload")
    if rc.has_nexus(folder):
        run(ROOT, "dotnet", "run", "--project", "tools/SyncGuard.Pack", "-c", "Release", "--",
            "verify", str(folder), version, source, "nexus")
    digest = sha256(body)
    summary.write(f"## Review SyncGuard {version}\n\n")
    for name, commit in (("Source", source), ("Reserved build", candidate), ("Workflow", main)):
        summary.write(f"- [{name} `{commit}`](https://github.com/{REPO}/commit/{commit})\n")
    summary.write(f"- [Release notes](https://github.com/{REPO}/blob/{candidate}/docs/releases/{version}.md)\n")
    summary.write("\n| File | SHA-256 |\n|---|---|\n")
    for name in rc.FILES:
        summary.write(f"| {name} | `{sha256((folder / DIST / name).read_bytes())}` |\n")
    if rc.has_nexus(folder):
        for name in rc.FILES:
            summary.write(f"| Nexus/{name} | `{sha256((folder / rc.NEXUS_DIST / name).read_bytes())}` |\n")
    summary.write(f"| Update body | `{digest}` |\n\n")
    summary.write("Approval authorizes this exact update, including lobby transfers. "
                  "Its detached signature can be public before the installers are published.\n")
    return {"candidate": candidate, "version": version, "digest": digest}


def assemble(body, digest, encoded):
    require(sha256(body) == digest, "The approved update changed")
    signature = base64.b64decode(encoded, validate=True)
    require(len(signature) == 384, "Expected the SyncGuard RSA-3072 signature")
    return b"SGUP1" + struct.pack("<I", len(signature)) + signature + body


def stage(api, folder, candidate, main, digest, encoded):
    release = load_candidate(api, folder, candidate, main)
    if release is None:
        return None
    version, source, body = release
    update = assemble(body, digest, encoded)
    (folder / DIST / UPDATE).write_bytes(update)
    # Reject a wrong key, corrupt signature or stale DLL before writing anything to GitHub.
    run(ROOT, "dotnet", "run", "--project", "tools/SyncGuard.Pack", "-c", "Release", "--",
        "verify", str(folder), version, source, "signed")
    require(api.candidate(version) == candidate, "Retired release")
    notes = (folder / f"docs/releases/{version}.md").read_text(encoding="utf-8")
    item = api.draft(version, candidate, notes)
    remote.check_target(api, item, candidate, version)
    api.put(item["id"], UPDATE, update)
    return item["id"], sha256(update)


def published(api, item, candidate, version):
    names = remote.check_target(api, item, candidate, version)
    found = remote.assets(item)
    require(set(found) == names, "Incomplete published release")
    files = {n: api.read(found[n]) for n in names if n != "SHA256SUMS.txt"}
    require(api.read(found["SHA256SUMS.txt"]) == checksums(files), "Published files conflict with the checksums")
    print(f"Release {version} is already published.")


def promote(api, folder, candidate, release_id, digest, main):
    require(rc.SHA.fullmatch(candidate) and re.fullmatch(r"[0-9a-f]{64}", digest), "Invalid promotion inputs")
    item = api.get(release_id)
    version = item["tag_name"].removeprefix("v")
    rc.number(version)
    remote.check_target(api, item, candidate, version)
    update = remote.download_update(api, item, digest)
    if not item["draft"]:
        return published(api, item, candidate, version)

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
    api.check_environment()
    require(api.latest() == previous and api.candidate(version) == candidate, "Superseded candidate")
    notes = (folder / f"docs/releases/{version}.md").read_text(encoding="utf-8")
    # GitHub creates a missing tag at the exact target commit when the draft is published.
    api.publish(release_id, candidate, version, notes)
    final = api.get(release_id)
    require(not final["draft"], "Release still in draft")
    review(api, final, candidate, version, files)
    print(f"Published https://github.com/{REPO}/releases/tag/v{version}")


def require_owner(env, head):
    owner = REPO.split("/")[0]
    require(env["GITHUB_REPOSITORY"] == REPO and env["GITHUB_REF"] == "refs/heads/main"
            and env["GITHUB_SHA"] == head and env["GITHUB_ACTOR"] == env["GITHUB_TRIGGERING_ACTOR"] == owner,
            "Expected the owner's release run on main")


def validate_run(env, event, head):
    require_owner(env, head)
    if env["GITHUB_EVENT_NAME"] == "workflow_run":
        run = event["workflow_run"]
        require(is_owner_ci(run) and re.fullmatch(r"rc/[0-9]+\.[0-9]+\.[0-9]+", run["head_branch"]),
                "Expected successful CI on an owner-created release branch")
        candidate = run["head_sha"]
        require(git("rev-parse", "refs/remotes/origin/" + run["head_branch"]) == candidate,
                "CI did not run on the reserved commit")
    else:
        require(env["GITHUB_EVENT_NAME"] == "workflow_dispatch", "Unexpected release trigger")
        candidate = event["inputs"]["candidate"]
    require(rc.SHA.fullmatch(candidate), "Invalid candidate SHA")
    return candidate


def main():
    env = os.environ
    head = git("rev-parse", "HEAD")
    event = json.loads(Path(env["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8"))
    candidate = validate_run(env, event, head)
    api = remote.GitHub(env.pop("GH_TOKEN"))
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp) / "candidate"
        if sys.argv[1:] == ["verify"]:
            with open(env["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
                outputs = inspect_release(api, folder, candidate, head, summary)
            with open(env["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                for name, value in outputs.items():
                    print(f"{name}={value}", file=output)
        else:
            require(sys.argv[1:] == ["publish"] and candidate == env["APPROVED_CANDIDATE"],
                    "Wrong publication target")
            draft = stage(api, folder, candidate, head, env["BODY_SHA256"], env.pop("SIGNATURE"))
            if draft is not None:
                promote(api, Path(tmp) / "publish", candidate, *draft, head)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, KeyError, subprocess.SubprocessError) as exc:
        sys.exit(f"Cannot publish: {exc}")
