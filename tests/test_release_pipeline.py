"""Exercise the release protocol with disposable refs and in-memory GitHub responses."""
from contextlib import ExitStack
from functools import partial
import io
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
            cli.publish(gh, self.tmp / "done", self.source, "0.8.1", self.tmp)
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
            cli.prepare(None, self.stage, self.source, "0.8.0", self.tmp)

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

    def test_declining_never_reserves_or_signs(self):
        rc.git("update-ref", "-d", rc.RC + "0.8.1")
        gh = Mock()
        gh.tag.return_value = None
        with (patch.object(build, "build"), patch.object(build, "verify"),
              patch.object(cli, "confirm", side_effect=ValueError("Cancelled")),
              patch("sys.stdout", new_callable=io.StringIO),
              patch.object(rc, "push_once") as push, patch.object(build, "sign") as sign,
              self.assertRaisesRegex(ValueError, "Cancelled")):
            cli.publish(gh, self.tmp / "decline", self.source, "0.8.0", self.tmp)
        push.assert_not_called()
        sign.assert_not_called()

    def test_modified_bytes_at_signing_are_rejected(self):
        approved = build.fingerprints(build.payload(self.stage))
        (self.stage / rc.DIST / "SyncGuard.dll").write_bytes(b"other")
        with patch.object(build, "sign") as sign, self.assertRaisesRegex(ValueError, "approved files"):
            build.approved_update(self.stage, "0.8.1", self.source, approved, self.tmp / "cache")
        sign.assert_not_called()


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

    def test_dispatch_only_receives_identifiers_and_digest(self):
        self.gh.request.return_value = {"html_url": "run"}
        self.assertEqual(self.gh.dispatch(self.c, 12, "0" * 64), "run")
        self.gh.request.assert_called_once_with("actions/workflows/release.yml/dispatches", "POST",
            obj={"ref": "main", "inputs": {"candidate": self.c, "draft_id": "12", "update_sha256": "0" * 64}})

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
