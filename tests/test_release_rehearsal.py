"""No test can sign new input, publish, or reuse an existing draft."""
import base64
import io
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import rehearse_release as test_run
import release_candidate as rc
from test_release_signer import REF_SCRIPT


HEAD = "a" * 40
OWNER = rc.REPO.split("/")[0]
TAG = "syncguard-test-12-1"


class RehearsalTest(unittest.TestCase):
    def test_only_an_explicit_owner_dispatch_on_main_is_accepted(self):
        env = dict(GITHUB_REPOSITORY=rc.REPO, GITHUB_REF="refs/heads/main", GITHUB_SHA=HEAD,
                   GITHUB_ACTOR=OWNER, GITHUB_TRIGGERING_ACTOR=OWNER, GITHUB_EVENT_NAME="workflow_dispatch")
        event = {"inputs": {"candidate": "test"}}
        test_run.validate(env, event, HEAD)
        for key in env:
            with self.subTest(key=key), self.assertRaises(ValueError):
                test_run.validate({**env, key: "other"}, event, HEAD)
        with self.assertRaises(ValueError):
            test_run.validate(env, {"inputs": {"candidate": HEAD}}, HEAD)
        with self.assertRaises(ValueError):
            test_run.ci.validate_run(env, event, HEAD)

    @unittest.skipUnless(sys.platform == "linux", "GitHub runner shell")
    def test_signer_rechecks_only_the_published_body_after_approval(self):
        with tempfile.TemporaryDirectory() as tmp:
            fake = Path(tmp) / "git"
            fake.write_text('#!/bin/sh\nprintf "%s\\n" "$TAG_LINE"\n')
            fake.chmod(0o700)
            env = dict(PATH=tmp, RELEASE_MODE="test", GITHUB_EVENT_NAME="workflow_dispatch",
                       CANDIDATE=test_run.COMMIT, VERSION=test_run.VERSION,
                       TAG_LINE=test_run.COMMIT + "\trefs/tags/v0.8.0^{}",
                       BODY_SHA256=test_run.BODY_SHA)
            for change in ({}, {"GITHUB_EVENT_NAME": "workflow_run"}, {"VERSION": "0.8.1"},
                           {"CANDIDATE": HEAD}, {"BODY_SHA256": "0" * 64}, {"TAG_LINE": ""}):
                with self.subTest(change=change):
                    p = subprocess.run(["/bin/bash", "-ec", REF_SCRIPT], cwd=tmp, env={**env, **change},
                                       capture_output=True)
                    self.assertEqual(p.returncode == 0, not change)

    def test_wrong_reference_or_signature_stops_before_draft(self):
        api = Mock()
        api.tag.return_value = HEAD
        with self.assertRaisesRegex(ValueError, "tag"):
            test_run.reference(api, None, HEAD)
        api.request.assert_not_called()
        body = b"reference"
        env = dict(BODY_SHA256=rc.sha256(body), SIGNATURE=base64.b64encode(b"x" * 384).decode(),
                   APPROVED_CANDIDATE=test_run.COMMIT)
        with (patch.object(test_run, "reference", return_value=(body, b"different")),
              patch.object(test_run.ci, "package") as package, self.assertRaisesRegex(ValueError, "Signature")):
            test_run.rehearse(api, None, HEAD, env, io.StringIO(), "draft")
        api.request.assert_not_called()
        package.assert_not_called()

    def test_reference_is_checked_before_export_or_approval(self):
        api = Mock()
        api.tag.return_value = test_run.COMMIT
        asset = dict(name=rc.UPDATE, state="uploaded", digest="sha256:" + test_run.UPDATE_SHA)
        item = dict(tag_name="v" + test_run.VERSION, draft=False, prerelease=False, assets=[asset])
        with patch.object(rc, "export") as export:
            for change in (dict(draft=True), dict(prerelease=True), dict(tag_name="v0.8.1"),
                           dict(assets=[dict(asset, digest="sha256:" + "a" * 64)])):
                api.request.return_value = dict(item, **change)
                with self.subTest(change=change), self.assertRaisesRegex(ValueError, "reference"):
                    test_run.reference(api, None, HEAD)
            export.assert_not_called()


class DraftTest(unittest.TestCase):
    def setUp(self):
        self.api = Mock()
        self.api.latest.return_value = "0.8.0"
        self.files = {rc.UPDATE: b"data", "installer.zip": b"zip"}
        self.item = {}
        self.writes = []
        self.summary = io.StringIO()

        def request(path, method="GET", *, obj=None, optional=False):
            if method == "GET":
                self.assertTrue(optional)
                self.assertIn(path, ("git/ref/tags/" + TAG, "releases/81"))
                return None
            self.writes.append((method, path))
            if (method, path) == ("POST", "releases"):
                self.assertTrue(obj["draft"] and obj["prerelease"])
                self.assertEqual(obj["tag_name"], TAG)
                self.assertEqual(obj["target_commitish"], HEAD)
                self.item.update(obj, id=81, assets=[])
                return self.item
            self.assertEqual((method, path), ("DELETE", "releases/81"))

        def put(release_id, name, data):
            self.assertEqual(release_id, 81)
            self.item["assets"].append({"state": "uploaded", "size": len(data), "name": name})

        self.api.request.side_effect = request
        self.api.put.side_effect = put
        self.api.get.return_value = self.item
        self.api.read.side_effect = lambda asset: self.files[asset["name"]]
        self.api.publish.side_effect = AssertionError("must never publish a test")
        self.api.draft.side_effect = AssertionError("must never reuse a release draft")

    def exercise(self):
        with patch("sys.stdout", new_callable=io.StringIO):
            test_run.exercise(self.api, HEAD, "12", "1", self.files, self.summary)

    def test_upload_verify_and_delete_own_draft(self):
        self.exercise()
        self.assertEqual(self.api.read.call_count, len(self.files))
        self.assertEqual(self.writes, [("POST", "releases"), ("DELETE", "releases/81")])
        for value in self.files.values():
            self.assertIn(rc.sha256(value), self.summary.getvalue())

    def test_existing_tag_blocks_creation(self):
        self.api.request.side_effect = None
        self.api.request.return_value = {"ref": "refs/tags/" + TAG}
        with self.assertRaisesRegex(ValueError, "already exists"):
            self.exercise()
        self.api.request.assert_called_once_with("git/ref/tags/" + TAG, optional=True)
        self.api.put.assert_not_called()

    def test_upload_failure_still_removes_own_draft(self):
        self.api.put.side_effect = OSError("interrupted")
        with self.assertRaises(OSError):
            self.exercise()
        self.assertEqual(self.writes[-1], ("DELETE", "releases/81"))

    def test_corrupt_download_is_detected(self):
        self.api.read.side_effect = lambda _: b"wrong"
        with self.assertRaisesRegex(ValueError, "Mismatched"):
            self.exercise()
        self.assertEqual(self.writes[-1], ("DELETE", "releases/81"))

    def test_changed_or_published_draft_is_never_deleted(self):
        for change in (dict(draft=False), dict(tag_name="v0.8.0"), dict(id=99), dict(target_commitish="main"),
                       dict(assets=[{"name": "someone-elses-file"}])):
            self.api.get.side_effect = lambda _: dict(self.item, **change)
            self.writes.clear()
            with self.subTest(change=change), self.assertRaisesRegex(ValueError, "draft changed"):
                self.exercise()
            self.assertEqual(self.writes, [("POST", "releases")])
