"""Exercise the release protocol with disposable refs and in-memory GitHub responses."""
from contextlib import ExitStack
from functools import partial
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
import urllib.error

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import promote_release as ci
import release as cli
import release_api as api
import release_build as build
import release_candidate as rc


class CandidateTest(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.tmp = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        self.repo = self.tmp / "repo"
        self.repo.mkdir()
        stack.enter_context(patch.object(rc, "ROOT", self.repo))
        stack.enter_context(patch.object(rc.versions, "ROOT", self.repo))
        stack.enter_context(patch.dict(os.environ, {"GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": os.devnull}))
        rc.git("init", "-q", "-b", "main")
        rc.git("config", "user.email", "tests@example.invalid")
        rc.git("config", "user.name", "Release tests")
        rc.git("init", "--bare", "-q", "-b", "main", str(self.tmp / "bare"))
        rc.git("remote", "add", "origin", str(self.tmp / "bare"))
        (self.repo / rc.DIST).mkdir(parents=True)
        (self.repo / "src/SyncGuard/Core").mkdir(parents=True)
        (self.repo / "src/SyncGuard/Core/UpdateKey.cs").write_text("public test marker")
        (self.repo / "src/SyncGuard/Info.template.json").write_text('{"Version":"@VERSION@"}\n')
        for f in rc.FILES:
            (self.repo / rc.DIST / f).write_text('{"Version":"0.8.0"}\n')
        (self.repo / "Directory.Build.props").write_text("<ModVersion>0.8.0</ModVersion>")
        (self.repo / "CHANGELOG.md").write_text("# SyncGuard changelog\n\n## 0.8.0\n")
        rc.git("add", ".")
        rc.git("commit", "-qm", "chore: base")
        rc.git("tag", "v0.8.0")
        self.source = self.change("first")
        self.stage = self.tmp / "staging"
        rc.export(self.source, self.stage)
        v, commits = rc.plan(self.source, "0.8.0")
        self.assertEqual(v, "0.8.1")
        rc.render(self.stage, "0.8.0", v, commits, "2026-12-24")
        for f in rc.FILES[:2]:
            (self.stage / rc.DIST / f).write_bytes(b"tested " + f.encode())
        self.sha = rc.commit_candidate(self.stage, self.source, "0.8.0", v, "2026-12-24")
        rc.push_once(v, self.sha)
        cli.refresh()

    def change(self, note):
        (self.repo / "code").write_text(note)
        rc.git("add", "code")
        rc.git("commit", "-qm", "fix: " + note)
        rc.git("push", "-q", "origin", "main", "--tags")
        return rc.git("rev-parse", "HEAD")

    def test_refresh_and_resume_dont_change_main_or_index(self):
        self.assertEqual(rc.git("rev-parse", "HEAD"), self.source)
        self.assertEqual(rc.git("status", "--porcelain"), "")
        restored = self.tmp / "rc"
        rc.restore(restored, "0.8.1", self.sha, "0.8.0", self.source)
        self.assertEqual(build.payload(self.stage), build.payload(restored))
        self.assertFalse((restored / rc.DIST / rc.UPDATE).exists())
        self.assertFalse((restored / ".git").exists())

    def add_nexus(self):
        (self.repo / rc.NEXUS_TEMPLATE).write_text('{"Version":"@VERSION@","DisplayName":"SyncGuard (Nexus)"}\n')
        rc.git("add", rc.NEXUS_TEMPLATE)
        return self.change("build Nexus alongside the regular mod")

    def test_legacy_candidate_uses_its_source_even_after_main_adds_nexus(self):
        newer = self.add_nexus()
        restored = self.tmp / "legacy"
        rc.restore(restored, "0.8.1", self.sha, "0.8.0", newer)
        self.assertFalse(rc.has_nexus(restored))
        self.assertFalse((restored / rc.NEXUS_DIST).exists())
        self.assertNotIn("nexus_sha256", json.loads((restored / "docs/releases/0.8.1.json").read_bytes()))
        with patch.object(build, "isolated") as verify:
            build.verify(restored, "0.8.1", self.source)
        self.assertEqual([call.args[1][-1] for call in verify.call_args_list], ["payload"])

    def test_offline_check_rebuilds_both_editions_at_the_same_revision(self):
        source = self.add_nexus()
        game = self.tmp / "game"
        for file in ("Managed/Code.dll", "StreamingAssets/OwlcatUnityModManager.zip"):
            path = game / "WH40KRT_Data" / file
            path.parent.mkdir(parents=True)
            path.touch()

        def compile_copy(mounts, command):
            copy = mounts[1]
            self.assertFalse((copy / "dist").exists())
            self.assertEqual(command[-1], source)
            builds = [step for step in command[2].splitlines() if "dotnet build src/SyncGuard" in step]
            self.assertEqual(len(builds), 2)
            for step in builds:
                self.assertIn("-t:Rebuild", step)
                self.assertIn("-p:SourceRevisionId=$1", step)
            self.assertNotIn("NexusEdition", builds[0])
            self.assertIn("-p:NexusEdition=true", builds[1])
            for dist, template in ((rc.DIST, "src/SyncGuard/Info.template.json"), (rc.NEXUS_DIST, rc.NEXUS_TEMPLATE)):
                target = copy / dist
                target.mkdir(parents=True)
                (target / "Info.json").write_text((copy / template).read_text().replace("@VERSION@", "0.8.0"))
                for name in rc.FILES[:2]:
                    (target / name).write_bytes(f"{dist}/{name}".encode())

        folder = self.tmp / "preflight"
        with (patch.dict(os.environ, RT_GAME_DIR=str(game)), patch.object(build, "isolated", side_effect=compile_copy),
              patch.object(build, "verify") as verify, patch("sys.stdout", new_callable=io.StringIO)):
            cli.check(folder)
        verify.assert_called_once_with(folder, "0.8.0", source)
        self.assertEqual((folder / rc.NEXUS_DIST / "SyncGuard.dll").read_bytes(), b"dist/Nexus/SyncGuard/SyncGuard.dll")
        self.assertEqual((folder / rc.DIST / "SyncGuard.dll").read_bytes(), b"dist/SyncGuard/SyncGuard.dll")
        self.assertFalse((self.repo / rc.NEXUS_DIST).exists())

    def reserve_nexus(self):
        rc.git("tag", "v0.8.1", self.sha)
        source = self.add_nexus()
        stage = self.tmp / "both"
        rc.export(source, stage)
        version, commits = rc.plan(source, "0.8.1")
        self.assertEqual(version, "0.8.2")
        rc.render(stage, "0.8.1", version, commits, "2026-12-27")
        for dist in (rc.DIST, rc.NEXUS_DIST):
            for f in rc.FILES[:2]:
                (stage / dist / f).write_bytes(f"{dist}/{f}".encode())
        candidate = rc.commit_candidate(stage, source, "0.8.1", version, "2026-12-27")
        rc.git("update-ref", rc.RC + version, candidate)
        return source, stage, candidate

    def test_nexus_reservation_restores_both_editions_without_changing_the_signed_payload(self):
        source, stage, candidate = self.reserve_nexus()
        gh = Mock()
        gh.latest.return_value = "0.8.1"
        gh.tag.side_effect = lambda v: self.sha if v == "0.8.1" else None
        restored = self.tmp / "resumed"
        with (patch.object(build, "isolated") as verify, patch.object(build, "build") as compile_mod,
              patch("sys.stdout", new_callable=io.StringIO) as output):
            self.assertEqual(cli.prepare(gh, restored, source, "0.8.1"), ("0.8.2", candidate))
        compile_mod.assert_not_called()
        self.assertEqual([call.args[1][-3:] for call in verify.call_args_list],
                         [["0.8.2", source, "payload"], ["0.8.2", source, "nexus"],
                          ["python3", "tests/verify_nexus_packages.py", source]])
        info = json.loads((restored / "docs/releases/0.8.2.json").read_bytes())
        for dist, key in ((rc.DIST, "sha256"), (rc.NEXUS_DIST, "nexus_sha256")):
            self.assertEqual(set(info[key]), set(rc.FILES))
            for name in rc.FILES:
                data = (stage / dist / name).read_bytes()
                self.assertEqual((restored / dist / name).read_bytes(), data)
                self.assertEqual(info[key][name], rc.sha256(data))
                self.assertIn(f"{rc.sha256(data)} {dist}/{name}", output.getvalue())
        self.assertEqual(json.loads((restored / rc.NEXUS_DIST / "Info.json").read_bytes()),
                         {"Version": "0.8.2", "DisplayName": "SyncGuard (Nexus)"})
        self.assertNotEqual(info["sha256"], info["nexus_sha256"])
        signed = ci.message(restored, "0.8.2")
        for name in rc.FILES:
            (restored / rc.NEXUS_DIST / name).unlink()
        self.assertEqual(ci.message(restored, "0.8.2"), signed)

    def test_nexus_candidate_requires_only_the_reviewed_files_and_hashes(self):
        source, _, candidate = self.reserve_nexus()
        for name, replacement in (("SyncGuard.dll", b"changed"), ("SyncGuard.pdb", None),
                                  ("Info.json", b"{}"), ("other.dll", b"extra"), (rc.UPDATE, b"update")):
            with self.subTest(name=name):
                rc.git("checkout", "-q", "--detach", candidate)
                path = self.repo / rc.NEXUS_DIST / name
                if replacement is None:
                    path.unlink()
                else:
                    path.write_bytes(replacement)
                rc.git("add", "-f", "--", str(path))
                rc.git("commit", "-q", "--amend", "--no-edit")
                changed = rc.git("rev-parse", "HEAD")
                rc.git("update-ref", rc.RC + "0.8.2", changed)
                rc.git("checkout", "-q", "main")
                with self.assertRaises(ValueError):
                    rc.restore(self.tmp / name, "0.8.2", changed, "0.8.1", source)

    def test_two_fixes_before_tag_and_immutable_reservation(self):
        newer = self.change("second")
        self.assertEqual(rc.plan(newer, "0.8.0")[0], "0.8.1")
        with (patch.object(subprocess, "check_output", partial(subprocess.check_output, stderr=subprocess.PIPE)),
              self.assertRaises(subprocess.CalledProcessError)):
            rc.push_once("0.8.1", newer)
        cli.refresh()
        self.assertEqual(rc.pending("0.8.0"), {"0.8.1": self.sha})
        rc.restore(self.tmp / "rc", "0.8.1", self.sha, "0.8.0", newer)
        rc.git("tag", "v0.8.1", self.sha)
        v, commits = rc.plan(newer, "0.8.1")
        self.assertEqual(v, "0.8.2")
        self.assertEqual([c["description"] for c in commits], ["second"])

    def test_clean_rerun_after_publish_does_not_issue_another_update(self):
        rc.git("tag", "v0.8.1", self.sha)
        gh = Mock()
        with patch("sys.stdout", new_callable=io.StringIO) as out:
            cli.publish(gh, self.tmp / "done", self.source, "0.8.1")
        self.assertIn("No changes", out.getvalue())
        self.assertEqual(gh.mock_calls, [])

    def test_retired_number_is_never_reused(self):
        rc.push_once("0.8.1", self.sha, abandon=True)
        cli.refresh()
        self.assertEqual(rc.pending("0.8.0"), {})
        self.assertEqual(rc.plan(self.source, "0.8.0")[0], "0.8.2")
        with self.assertRaisesRegex(ValueError, "retired"):
            rc.restore(self.tmp / "rc", "0.8.1", self.sha, "0.8.0", self.source)

    def test_more_than_one_pending_is_not_implicitly_published(self):
        rc.git("update-ref", rc.RC + "0.9.0", self.source)
        with self.assertRaisesRegex(ValueError, "Multiple pending"):
            cli.prepare(None, self.stage, self.source, "0.8.0")

    def test_rejects_candidate_outside_main(self):
        with self.assertRaisesRegex(ValueError, "reviewed main"):
            rc.restore(self.tmp / "rc", "0.8.1", self.sha, "0.8.0", rc.git("rev-parse", "v0.8.0"))

    def test_unreviewed_files_or_tampered_notes_are_rejected(self):
        for path in ("code", "docs/releases/0.8.1.md", "docs/releases/0.8.1.json", rc.DIST + "/SyncGuard.dll"):
            with self.subTest(path=path):
                rc.git("checkout", "-q", "--detach", self.sha)
                with (self.repo / path).open("a") as f:
                    f.write("modified")
                rc.git("add", path)
                rc.git("commit", "-q", "--amend", "--no-edit")
                changed = rc.git("rev-parse", "HEAD")
                rc.git("update-ref", rc.RC + "0.8.1", changed)
                rc.git("checkout", "-q", "main")
                with tempfile.TemporaryDirectory() as tmp, self.assertRaises(ValueError):
                    rc.restore(Path(tmp) / "rc", "0.8.1", changed, "0.8.0", self.source)

    def test_invalid_environment_never_reserves(self):
        rc.git("update-ref", "-d", rc.RC + "0.8.1")
        gh = Mock()
        gh.check_environment.side_effect = ValueError("missing approval")
        with (patch.object(build, "build"), patch.object(build, "verify"),
              patch.object(rc, "push_once") as push, self.assertRaisesRegex(ValueError, "missing approval")):
            cli.publish(gh, self.tmp / "decline", self.source, "0.8.0")
        push.assert_not_called()

    def configure_api(self):
        gh = Mock()
        gh.latest.return_value = "0.8.0"
        previous = rc.git("rev-parse", "v0.8.0")
        gh.tag.side_effect = lambda version: previous if version == "0.8.0" else None
        gh.candidate.return_value = self.sha
        gh.request.return_value = {"workflow_runs": [{
            "head_sha": self.sha, "head_branch": "rc/0.8.1", "path": ".github/workflows/ci.yml",
            "event": "push", "conclusion": "success", "actor": {"login": rc.REPO.split("/")[0]},
            "head_repository": {"full_name": rc.REPO},
        }]}
        return gh

    def test_manual_retry_cannot_bypass_failed_or_unrelated_ci(self):
        gh = self.configure_api()
        for field, value in (("conclusion", "failure"), ("head_sha", self.source),
                             ("event", "pull_request"), ("head_branch", "main")):
            with self.subTest(field=field):
                run = gh.request.return_value["workflow_runs"][0]
                with patch.dict(run, {field: value}), self.assertRaisesRegex(ValueError, "successful owner CI"):
                    ci.require_ci(gh, self.sha, "0.8.1")
        gh.request.return_value = {"workflow_runs": []}
        with self.assertRaisesRegex(ValueError, "successful owner CI"):
            ci.require_ci(gh, self.sha, "0.8.1")

    def test_repeated_local_command_reuses_branch_without_upload_or_credentials(self):
        gh = self.configure_api()
        with (patch.object(build, "verify"), patch.object(build, "build") as compile_mod,
              patch.object(rc, "push_once") as push, patch("sys.stdout", new_callable=io.StringIO)):
            cli.publish(gh, self.tmp / "repeat", self.source, "0.8.0")
        compile_mod.assert_not_called()
        push.assert_not_called()
        gh.draft.assert_not_called()
        gh.put.assert_not_called()
        gh.check_environment.assert_called_once_with()

    def test_summary_and_signature_are_bound_to_verified_bytes(self):
        gh = self.configure_api()
        summary = io.StringIO()
        with patch.object(ci, "ROOT", self.repo), patch.object(ci, "run") as verify:
            info = ci.inspect_release(gh, self.tmp / "approval", self.sha, self.source, summary)
            self.assertEqual(verify.call_args.args[-1], "payload")
            self.assertEqual(info["digest"], rc.sha256(ci.message(self.stage, "0.8.1")))
            for expected in (self.sha, self.source, info["digest"], *rc.FILES):
                self.assertIn(expected, summary.getvalue())
            with self.assertRaisesRegex(ValueError, "approved update changed"):
                ci.stage(gh, self.tmp / "different", self.sha, self.source, "0" * 64, "")
            verify.side_effect = ValueError("client signature verification failed")
            with self.assertRaisesRegex(ValueError, "client signature"):
                ci.stage(gh, self.tmp / "invalid", self.sha, self.source, info["digest"], "A" * 512)
            gh.draft.assert_not_called()
            gh.put.assert_not_called()

    def test_retirement_while_waiting_blocks_publication(self):
        gh = self.configure_api()
        gh.candidate.side_effect = ValueError("Release has been retired")
        with self.assertRaisesRegex(ValueError, "retired"):
            ci.stage(gh, self.tmp / "cancel", self.sha, self.source, "0" * 64, "")
        gh.draft.assert_not_called()

    def test_only_an_owner_push_from_the_canonical_repo_is_eligible(self):
        owner = rc.REPO.split("/")[0]
        env = dict(GITHUB_REPOSITORY=rc.REPO, GITHUB_EVENT_NAME="workflow_run",
                   GITHUB_ACTOR=owner, GITHUB_TRIGGERING_ACTOR=owner, GITHUB_REF="refs/heads/main",
                   GITHUB_SHA=self.source)
        run = dict(event="push", conclusion="success", path=".github/workflows/ci.yml",
                   head_repository={"full_name": rc.REPO}, actor={"login": owner},
                   head_branch="rc/0.8.1", head_sha=self.sha)
        event = {"workflow_run": run}
        self.assertEqual(ci.validate_run(env, event, self.source), self.sha)
        for key, value in [("event", "pull_request"), ("conclusion", "failure"), ("path", "other.yml"),
                           ("head_repository", {"full_name": "fork/repo"}), ("actor", {"login": "someone"}),
                           ("head_branch", "rc/abandoned-0.8.1"), ("head_sha", self.source)]:
            with self.subTest(key=key), self.assertRaises(ValueError):
                ci.validate_run(env, {"workflow_run": {**run, key: value}}, self.source)
        for key in ("GITHUB_ACTOR", "GITHUB_TRIGGERING_ACTOR", "GITHUB_REPOSITORY", "GITHUB_REF", "GITHUB_SHA"):
            with self.subTest(key=key), self.assertRaises(ValueError):
                ci.validate_run({**env, key: "other"}, event, self.source)
        env["GITHUB_EVENT_NAME"] = "workflow_dispatch"
        self.assertEqual(ci.validate_run(env, {"inputs": {"candidate": self.sha}}, self.source), self.sha)
        with self.assertRaises(ValueError):
            ci.validate_run(env, {"inputs": {"candidate": "main"}}, self.source)


class DraftTest(unittest.TestCase):
    def setUp(self):
        self.gh = api.GitHub("test-only")
        self.gh.request = Mock()
        self.c = "a" * 40
        self.update = b"tested update"
        self.asset = {"id": 31, "state": "uploaded", "name": rc.UPDATE, "size": len(self.update)}
        self.item = {"id": 12, "tag_name": "v0.8.1", "target_commitish": self.c, "prerelease": False,
                     "draft": True, "assets": [self.asset]}

    def test_unprotected_candidate_is_not_eligible(self):
        rules = ["creation", "deletion", "non_fast_forward", "update"]
        for missing in rules:
            self.gh.request.return_value = [{"type": name} for name in rules if name != missing]
            with self.subTest(missing=missing), self.assertRaisesRegex(ValueError, "protections"):
                self.gh.check_reservation_rules("0.8.1")
        self.gh.request.return_value = [{"type": name} for name in rules]
        self.gh.check_reservation_rules("0.8.1")

    def test_owner_review_main_only_and_no_bypass_are_all_required(self):
        owner = {"type": "User", "reviewer": {"login": rc.REPO.split("/")[0]}}
        gate = {"type": "required_reviewers", "prevent_self_review": False, "reviewers": [owner]}
        policy = {"protected_branches": False, "custom_branch_policies": True}
        env = {"name": "release", "protection_rules": [gate], "can_admins_bypass": False,
               "deployment_branch_policy": policy}
        branch = {"type": "branch", "name": "main"}
        rules = {"total_count": 1, "branch_policies": [branch]}
        self.gh.request.side_effect = [env, rules]
        self.gh.check_environment()
        for settings in (dict(env, can_admins_bypass=True), dict(env, protection_rules=[]),
                         dict(env, protection_rules=[dict(gate, reviewers=[owner, owner])]),
                         dict(env, deployment_branch_policy=None),
                         dict(env, protection_rules=[dict(gate, prevent_self_review=True)])):
            self.gh.request.side_effect = [settings, rules]
            with self.assertRaises(ValueError):
                self.gh.check_environment()
        for entry in (dict(branch, name="*"), dict(branch, type="tag")):
            self.gh.request.side_effect = [env, dict(rules, branch_policies=[entry])]
            with self.assertRaisesRegex(ValueError, "main branch"):
                self.gh.check_environment()

    def test_local_api_never_sends_a_token_or_mutates(self):
        gh = api.GitHub()
        with patch.object(gh._client, "open", return_value=io.BytesIO(b'{}')) as send:
            gh.request("environments/release")
            self.assertFalse(send.call_args.args[0].has_header("Authorization"))
            with self.assertRaises(ValueError):
                gh.request("releases", "POST", obj={})
            self.assertEqual(send.call_count, 1)

    def test_matching_draft_and_asset_are_reused(self):
        self.gh.request.side_effect = [[self.item], self.item, self.update]
        self.assertIs(self.gh.draft("0.8.1", self.c, "notes"), self.item)
        self.gh.put(12, rc.UPDATE, self.update)
        self.assertTrue(all(len(c.args) == 1 for c in self.gh.request.call_args_list))

    def test_conflict_does_not_overwrite(self):
        self.gh.request.side_effect = [self.item, b"x" * len(self.update)]
        with self.assertRaisesRegex(ValueError, "Mismatched"):
            self.gh.put(12, rc.UPDATE, self.update)
        self.assertEqual(self.gh.request.call_count, 2)

    def test_completed_upload_never_replaces_published_files(self):
        self.item["draft"] = False
        self.gh.request.return_value = self.item
        with self.assertRaisesRegex(ValueError, "published"):
            self.gh.put(12, rc.UPDATE, self.update)
        self.gh.request.assert_called_once_with("releases/12")

    def test_only_an_empty_interrupted_upload_can_be_retried(self):
        self.item["assets"] = [dict(self.asset, state="starter", size=0)]
        self.gh.request.side_effect = [self.item, None, self.asset, self.update]
        self.gh.put(12, rc.UPDATE, self.update)
        self.assertEqual(self.gh.request.call_args_list[1].args, ("releases/assets/31", "DELETE"))

    def test_tag_conflict_and_wrong_digest_block_build(self):
        self.gh.get = Mock(return_value=self.item)
        self.gh.tag = Mock(return_value="b" * 40)
        with patch.object(ci, "package") as package:
            with self.assertRaisesRegex(ValueError, "tag points"):
                ci.promote(self.gh, None, self.c, 12, "0" * 64, self.c)
            self.gh.tag.return_value = None
            self.gh.read = Mock(return_value=self.update)
            with self.assertRaisesRegex(ValueError, "digest"):
                ci.promote(self.gh, None, self.c, 12, "0" * 64, self.c)
            package.assert_not_called()

    def test_unexpected_or_duplicate_assets_stop_release(self):
        self.gh.tag = Mock(return_value=None)
        for name in (rc.UPDATE, "extra.dll"):
            self.item["assets"] = [self.asset, dict(self.asset, name=name)]
            with self.assertRaises(ValueError):
                api.check_target(self.gh, self.item, self.c, "0.8.1")

    def test_asset_redirect_has_no_credentials(self):
        gh = api.GitHub("test-only")
        for host in ("release-assets.githubusercontent.com", "invalid.example"):
            error = urllib.error.HTTPError("api", 302, "", {"Location": "https://" + host + "/file"}, None)
            with patch.object(gh._client, "open", side_effect=[error, io.BytesIO(b"ok")]) as opened:
                if host.startswith("invalid"):
                    with self.assertRaises(ValueError):
                        gh.read(self.asset)
                    self.assertEqual(opened.call_count, 1)
                else:
                    self.assertEqual(gh.read(self.asset), b"ok")
                    self.assertFalse(opened.call_args.args[0].has_header("Authorization"))
                self.assertTrue(error.closed)

    def test_partial_upload_resumes_and_publishes_exactly_once(self):
        installer = "SyncGuard-0.8.1-Setup.exe"
        archive = "SyncGuard-0.8.1.zip"
        files = {rc.UPDATE: self.update, installer: b"exe", archive: b"zip"}
        files["SHA256SUMS.txt"] = ci.checksums(files)
        stored = {rc.UPDATE: self.update}
        attempted = []

        def upload(path, method, *, upload):
            self.assertEqual(method, "POST")
            name = path.split("?name=")[1]
            self.assertNotIn(name, stored)
            attempted.append(name)
            if name == archive and attempted.count(name) == 1:
                raise OSError("connection lost")
            stored[name] = upload
            asset = dict(self.asset, name=name, id=31 + len(attempted), size=len(upload))
            self.item["assets"].append(asset)
            return asset

        def tag(version):
            if version == "0.8.0":
                return "b" * 40
            return None if self.item["draft"] else self.c

        self.gh.get = Mock(return_value=self.item)
        self.gh.tag = tag
        self.gh.latest = Mock(return_value="0.8.0")
        self.gh.check_reservation_rules = Mock()
        self.gh.check_environment = Mock()
        self.gh.candidate = Mock(return_value=self.c)
        self.gh.read = lambda asset: stored[asset["name"]]
        self.gh.request.side_effect = upload
        self.gh.publish = Mock(side_effect=lambda *args: self.item.update(draft=False))
        with tempfile.TemporaryDirectory() as tmp, ExitStack() as stack:
            folder = Path(tmp)
            for name in ("src/SyncGuard/Core/UpdateKey.cs", "docs/releases/0.8.1.md"):
                (folder / name).parent.mkdir(parents=True, exist_ok=True)
                (folder / name).write_bytes(b"fixture")
            stack.enter_context(patch.object(ci, "ROOT", folder))
            stack.enter_context(patch.object(ci, "git", side_effect=["b" * 40, b"fixture"] * 2))
            stack.enter_context(patch.object(rc, "restore", return_value="f" * 40))
            stack.enter_context(patch.object(ci, "package", return_value=files))
            stack.enter_context(patch("sys.stdout", new_callable=io.StringIO))
            run = partial(ci.promote, self.gh, folder, self.c, 12, rc.sha256(self.update), self.c)
            with self.assertRaisesRegex(OSError, "connection lost"):
                run()
            self.gh.publish.assert_not_called()
            self.assertEqual(set(stored), {rc.UPDATE, installer})
            run()
            run()
        self.assertEqual(attempted, [installer, archive, archive, "SHA256SUMS.txt"])
        self.assertEqual(stored, files)
        self.gh.publish.assert_called_once_with(12, self.c, "0.8.1", "fixture")

    def test_successful_publish_with_lost_response_is_not_repeated(self):
        self.item["draft"] = False
        files = {rc.UPDATE: self.update, "SyncGuard-0.8.1.zip": b"zip", "SyncGuard-0.8.1-Setup.exe": b"exe"}
        files["SHA256SUMS.txt"] = ci.checksums(files)
        self.item["assets"] = [dict(self.asset, name=n, size=len(b)) for n, b in files.items()]
        self.gh.get = Mock(return_value=self.item)
        self.gh.tag = Mock(return_value=self.c)
        self.gh.read = lambda asset: files[asset["name"]]
        with patch("sys.stdout", new_callable=io.StringIO):
            ci.promote(self.gh, None, self.c, 12, rc.sha256(self.update), self.c)
        self.gh.request.assert_not_called()
        files["SyncGuard-0.8.1.zip"] = b"bad"
        with self.assertRaisesRegex(ValueError, "checksums"):
            ci.promote(self.gh, None, self.c, 12, rc.sha256(self.update), self.c)
