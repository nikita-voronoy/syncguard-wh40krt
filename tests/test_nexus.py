"""No credentials or network. Exercise the published tag, review gate and Vortex file mapping."""
from contextlib import ExitStack
import io
import json
import os
from pathlib import Path, PureWindowsPath
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import nexus
import release_candidate as rc


class VortexPackageTest(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.tmp = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        self.repo = self.tmp / "repo"
        self.repo.mkdir()
        template = (rc.ROOT / rc.NEXUS_TEMPLATE).read_text()
        stack.enter_context(patch.object(rc, "ROOT", self.repo))
        stack.enter_context(patch.dict(os.environ, dict(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull)))
        rc.git("init", "-q", "-b", "main")
        rc.git("config", "user.email", "vortex@example.invalid")
        rc.git("config", "user.name", "Vortex tests")
        rc.git("commit", "-qm", "reviewed", "--allow-empty")
        self.head = rc.git("rev-parse", "HEAD")
        self.mod = self.repo / rc.NEXUS_DIST
        self.mod.mkdir(parents=True)
        self.version = "1.2.3"
        (self.mod / "Info.json").write_text(template.replace("@VERSION@", self.version))
        for name in rc.FILES[:2]:
            (self.mod / name).write_bytes(name.encode())
        metadata = self.repo / "docs/releases/1.2.3.json"
        metadata.parent.mkdir(parents=True)
        metadata.write_text(json.dumps(dict(source=self.head, version=self.version, nexus_sha256={
            name: rc.sha256((self.mod / name).read_bytes()) for name in rc.FILES})))

    def reserve(self):
        rc.git("add", ".")
        rc.git("commit", "-qm", "chore(release): v1.2.3")
        return rc.git("rev-parse", "HEAD")

    def test_umm_plugin_maps_to_one_folder_and_repeats_byte_for_byte(self):
        candidate = self.reserve()
        with patch.object(nexus, "verify") as inspect:
            def build(folder, check):
                return nexus.published_zip(self.tmp / folder, self.head, self.version, candidate, inspect=check)
            data = build("review", True)
            self.assertEqual(data, build("approved", False))
            inspect.assert_called_once_with(self.tmp / "review", self.version, self.head)
        epoch = int(rc.git("show", "-s", "--format=%ct", candidate))
        self.assertEqual(nexus.archive(self.repo, self.version, epoch), data)
        with zipfile.ZipFile(io.BytesIO(data)) as package:
            self.assertIsNone(package.testzip())
            files = list(map(PureWindowsPath, package.namelist()))
            dll, = (f for f in files if f.suffix.lower() == ".dll")
            # Rogue Trader extension 1.0.3, installPlugin: take the DLL directory,
            # strip its prefix, then prepend the DLL stem under UnityModManager.
            paths = [PureWindowsPath(dll.stem) / f.relative_to(dll.parent) for f in files]
            expected = [PureWindowsPath("SyncGuard") / name for name in rc.FILES]
            self.assertEqual(files, expected)
            self.assertEqual(paths, expected)
            for f in files:
                self.assertEqual(package.read(f.as_posix()), (self.mod / f.name).read_bytes())

    def test_equal_size_upgrade_still_changes_the_hot_reload_timestamp(self):
        def signature(epoch):
            data = nexus.archive(self.repo, self.version, epoch)
            with zipfile.ZipFile(io.BytesIO(data)) as package:
                dll = package.getinfo("SyncGuard/SyncGuard.dll")
                return dll.file_size, dll.date_time

        old = signature(1798404000)
        (self.mod / "SyncGuard.dll").write_bytes(b"X" * old[0])
        new = signature(1798404060)
        self.assertEqual(old[0], new[0])
        self.assertNotEqual(old[1], new[1])

    def test_reject_changed_payload_unreviewed_parent_and_extra_release_files(self):
        for name, data, reason in (("SyncGuard.dll", b"other", "Changed Nexus"),
                                   (rc.UPDATE, b"extra", "Unexpected Nexus")):
            with self.subTest(name=name):
                path = self.mod / name
                path.write_bytes(data)
                candidate = self.reserve()
                with self.assertRaisesRegex(ValueError, reason):
                    nexus.published_zip(self.tmp / "copy", self.head, self.version, candidate, inspect=False)
                if name == "SyncGuard.dll":
                    rc.git("reset", "--soft", self.head)
                    path.write_bytes(name.encode())
        with self.assertRaisesRegex(ValueError, "Unreviewed"):
            nexus.published_zip(self.tmp / "copy", candidate, self.version, self.head, inspect=False)

    def test_no_installers_or_github_edition_in_manager_zip(self):
        for name in ("Setup.exe", "install.bat", "install.sh", rc.UPDATE, "other.dll"):
            path = self.mod / name
            path.touch()
            with self.assertRaisesRegex(ValueError, "Unexpected Nexus"):
                nexus.archive(self.repo, self.version)
            path.unlink()
        with self.assertRaisesRegex(ValueError, "Wrong edition or version"):
            nexus.archive(self.repo, "1.2.4")
        info = self.mod / "Info.json"
        info.write_text(info.read_text().replace("SyncGuard (Nexus)", "SyncGuard"))
        with self.assertRaisesRegex(ValueError, "Wrong edition or version"):
            nexus.archive(self.repo, self.version)


class NexusGateTest(unittest.TestCase):
    def setUp(self):
        owner = rc.REPO.split("/")[0]
        self.head, self.candidate = "a" * 40, "b" * 40
        self.env = dict(GITHUB_ACTOR=owner, GITHUB_TRIGGERING_ACTOR=owner, GITHUB_REF="refs/heads/main",
                        GITHUB_REPOSITORY=rc.REPO, GITHUB_SHA=self.head, GITHUB_EVENT_NAME="workflow_run",
                        GITHUB_RUN_ATTEMPT="1", NEXUSMODS_FILE_ID="example-123")
        self.run = dict(path=".github/workflows/release.yml", head_branch="main", actor=dict(login=owner),
                        head_repository=dict(full_name=rc.REPO), event="workflow_run", conclusion="success",
                        display_title="Release rc/1.2.3", id=42, run_attempt=1)
        self.api = Mock()
        self.api.latest.return_value = "1.2.3"
        self.api.tag.return_value = self.api.candidate.return_value = self.candidate
        self.api.request.return_value = {"jobs": [dict(name="Publish release", conclusion="success")]}

    def target(self):
        return nexus.target(self.api, self.env, {"workflow_run": self.run}, self.head)

    def test_upload_is_opt_in_requires_separate_owner_review_and_cannot_be_replayed(self):
        self.assertEqual(self.target(), ("1.2.3", self.candidate, "example-123"))
        self.api.request.assert_called_once_with("actions/runs/42/attempts/1/jobs")
        self.api.check_environment.assert_called_once_with("nexus")
        self.api.check_environment.side_effect = ValueError("no reviewer")
        with self.assertRaisesRegex(ValueError, "no reviewer"):
            self.target()
        self.env["GITHUB_RUN_ATTEMPT"] = "2"
        with self.assertRaisesRegex(ValueError, "manual upload"):
            self.target()
        self.env.pop("NEXUSMODS_FILE_ID")
        self.assertEqual(self.target()[2], "")

    def test_reconciled_release_does_not_request_another_upload(self):
        self.api.request.return_value["jobs"][0]["conclusion"] = "skipped"
        self.assertEqual(self.target()[2], "")
        self.api.check_environment.assert_not_called()

    def test_reject_wrong_run_stale_tag_test_and_non_owner(self):
        for key, value in (("display_title", "Draft-only signing test of published v0.8.0"),
                           ("display_title", "Release rc/1.2.2"), ("head_branch", "rc/1.2.3"),
                           ("path", "other.yml"), ("actor", {"login": "guest"}), ("conclusion", "failure")):
            with self.subTest(key=key), patch.dict(self.run, {key: value}), self.assertRaises(ValueError):
                self.target()
        with patch.dict(self.env, GITHUB_TRIGGERING_ACTOR="guest"), self.assertRaises(ValueError):
            self.target()
        self.api.tag.return_value = self.head
        with self.assertRaises(ValueError):
            self.target()
        self.api.check_environment.assert_not_called()

    def test_manual_recovery_defaults_to_package_only(self):
        self.env["GITHUB_EVENT_NAME"] = "workflow_dispatch"
        event = {"inputs": {"version": "1.2.3"}}
        self.assertFalse(nexus.target(self.api, self.env, event, self.head)[2])
        event["inputs"]["upload"] = "true"
        self.assertEqual(nexus.target(self.api, self.env, event, self.head)[2], "example-123")
        event["inputs"]["version"] = "1.2.2"
        with self.assertRaises(ValueError):
            nexus.target(self.api, self.env, event, self.head)

    def test_approval_pins_destination_release_and_bytes(self):
        values = dict(version="1.2.3", candidate=self.candidate, digest="c" * 64, file_id="example-123")
        env = {"APPROVED_" + k.upper(): v for k, v in values.items()}
        nexus.review(env, values)
        for key in values:
            with self.subTest(key=key), self.assertRaises(ValueError):
                nexus.review(env, {**values, key: "changed"})

    def test_secret_only_reaches_the_pinned_manager_upload_step(self):
        workflow = (rc.ROOT / ".github/workflows/nexus.yml").read_text()
        before, after = workflow.split("\n  upload:\n")
        self.assertNotIn("secrets.", before)
        self.assertNotIn("contents: write", workflow)
        self.assertIn("name: nexus", after)
        self.assertIn("needs.prepare.outputs.file_id != ''", after)
        self.assertLess(after.index("tools/nexus.py approved"), after.index("secrets.NEXUSMODS_API_KEY"))
        self.assertEqual(workflow.count("secrets."), 1)
        self.assertRegex(after, r"Nexus-Mods/upload-action@[0-9a-f]{40} ")
        for name in ("allow_mod_manager_download", "primary_mod_manager_download", "update_mod_version"):
            self.assertIn(name + ": 'true'", after)
