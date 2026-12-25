"""Exercise the real signer and draft storage with the already public v0.8.0 payload only."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import promote_release as ci
import release_api as remote
import release_candidate as rc
from release_candidate import DIST, REPO, UPDATE, git, require, sha256


VERSION = "0.8.0"
COMMIT = "d95846b89b607ae353d45f80b7d4647d14c2bf69"
BODY_SHA = "fe5640ece1612ae1751f03926bc4eed3643296ccbc32c84eed60663610a880a2"
UPDATE_SHA = "91a5fbcaf9f5e79838f5ce2db180b5acedd4224db98657c3b04c468ded324f29"


def validate(env, event, head):
    ci.require_owner(env, head)
    require(env["GITHUB_EVENT_NAME"] == "workflow_dispatch" and event["inputs"]["candidate"] == "test",
            "Draft test requires an explicit manual request")


def reference(api, folder, head):
    api.check_environment()
    require(api.tag(VERSION) == COMMIT, "The reference tag has changed")
    release = api.request("releases/tags/v" + VERSION)
    asset = remote.assets(release)[UPDATE]
    require(not release["draft"] and not release["prerelease"] and release["tag_name"] == "v" + VERSION
            and asset["state"] == "uploaded" and asset["digest"] == "sha256:" + UPDATE_SHA,
            "The public reference has changed")

    # Only data comes from the old tag. All tools run from reviewed main.
    rc.export(head, folder)
    for name in rc.FILES:
        (folder / DIST / name).write_bytes(git("show", f"{COMMIT}:{DIST}/{name}", raw=True))
    body = ci.message(folder, VERSION)
    signature = git("show", f"{COMMIT}:signatures/{VERSION}.sig")
    update = ci.assemble(body, BODY_SHA, signature)
    require(sha256(update) == UPDATE_SHA, "Reference package does not match the published update")
    return body, update


def check_draft(item, release_id, spec, files):
    require(item["id"] == release_id and all(item[k] == v for k, v in spec.items())
            and set(remote.assets(item)) <= set(files), "Test draft changed. Inspect it manually.")


def exercise(api, head, run_id, attempt, files, summary):
    require(all(re.fullmatch(r"[1-9][0-9]*", value) for value in (run_id, attempt)), "Invalid run identifier")
    tag = f"syncguard-test-{run_id}-{attempt}"
    spec = {"draft": True, "prerelease": True, "target_commitish": head, "tag_name": tag,
            "name": "Temporary signing test " + tag,
            "body": f"Do not publish. Temporary draft for https://github.com/{REPO}/actions/runs/{run_id}."}
    ref = "git/ref/tags/" + tag
    before = api.latest()
    require(api.request(ref, optional=True) is None, "Test tag already exists")
    item = api.request("releases", "POST", obj=spec)
    release_id = int(item["id"])
    print(f"Temporary draft {release_id} ({tag})", flush=True)
    check_draft(item, release_id, spec, files)
    require(not item["assets"], "Expected a new, empty draft")
    path = f"releases/{release_id}"
    try:
        summary.write(f"## Draft test {release_id} ({tag})\n\n")
        for name, data in files.items():
            api.put(release_id, name, data)
        current = api.get(release_id)
        check_draft(current, release_id, spec, files)
        assets = remote.assets(current)
        require(set(assets) == set(files), "Draft assets are incomplete")
        for name, data in files.items():
            remote.verify_asset(api, assets[name], data)
            summary.write(f"- Verified {name} ({len(data)} bytes) `{sha256(data)}`\n")
    finally:
        # No search, draft reuse, tag writes or publish call. Only remove this run's own draft.
        check_draft(api.get(release_id), release_id, spec, files)
        api.request(path, "DELETE")
        require(api.request(path, optional=True) is None, "Temporary draft still exists")
        require(api.request(ref, optional=True) is None and api.latest() == before,
                "Unexpected change to the tag or stable release")
        summary.write(f"\nTemporary draft removed. No test tag. Latest release is still v{before}.\n")


def rehearse(api, folder, head, env, summary, action):
    body, reference_update = reference(api, folder, head)
    digest = sha256(body)
    if action == "verify":
        (folder / DIST / UPDATE).write_bytes(reference_update)
        ci.run(ci.ROOT, "dotnet", "run", "--project", "tools/SyncGuard.Pack", "-c", "Release", "--",
               "verify", str(folder), VERSION, "-", "signed")
        summary.write(f"## Draft-only signing test of [v{VERSION}](https://github.com/{REPO}/releases/tag/v{VERSION})\n\n"
                      f"Published commit `{COMMIT}`  \nWorkflow `{head}`  \n"
                      f"Body SHA-256 `{digest}`  \nUpdate SHA-256 `{UPDATE_SHA}`\n\n"
                      "Approve only to reproduce this public signature, verify four draft assets and remove the draft. "
                      "No version will be reserved or published.\n")
        with open(env["GITHUB_OUTPUT"], "a", encoding="ascii") as output:
            print(f"candidate={COMMIT}\nversion={VERSION}\ndigest={digest}", file=output)
        return

    require(action == "draft" and env["APPROVED_CANDIDATE"] == COMMIT, "Unexpected test target")
    update = ci.assemble(body, env["BODY_SHA256"], env.pop("SIGNATURE"))
    require(update == reference_update, "Signature differs from the published reference")
    # Keep using the fixture even if the development assembly version has since advanced.
    props = folder / "Directory.Build.props"
    text, count = re.subn(r"<ModVersion>[^<]+</ModVersion>", f"<ModVersion>{VERSION}</ModVersion>",
                          props.read_text(encoding="utf-8"))
    require(count == 1, "Expected one installer version")
    props.write_text(text, encoding="utf-8")
    # v0.8.0 predates embedded source revisions. The pinned byte digest above identifies it.
    files = ci.package(folder, "-", VERSION, update)
    exercise(api, head, env["GITHUB_RUN_ID"], env["GITHUB_RUN_ATTEMPT"], files, summary)


def main():
    env = os.environ
    require(sys.argv[1:] in (["verify"], ["draft"]), "Expected verify or draft")
    head = git("rev-parse", "HEAD")
    validate(env, json.loads(Path(env["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8")), head)
    api = remote.GitHub(env.pop("GH_TOKEN"))
    with tempfile.TemporaryDirectory() as tmp, open(env["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
        rehearse(api, Path(tmp) / "reference", head, env, summary, sys.argv[1])


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, KeyError, subprocess.SubprocessError) as exc:
        sys.exit(f"Draft test failed: {exc}")
