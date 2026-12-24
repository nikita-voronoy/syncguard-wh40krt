"""Exercise the Linux recovery command with temporary mod folders only."""
from hashlib import sha256
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


@unittest.skipUnless(all(shutil.which(tool) for tool in ("sh", "sha256sum", "cmp")), "POSIX installer")
class RestoreTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.data = Path(temp.name) / "Game data"
        self.mod = self.data / "UnityModManager" / "SyncGuard"
        self.backup = self.mod / "PreviousVersion"
        self.backup.mkdir(parents=True)
        self.script = Path(__file__).resolve().parents[1] / "installer" / "package" / "install.sh"
        self.names = ["Info.json", "SyncGuard.pdb", "SyncGuard.dll", "Settings.xml"]
        for name in self.names:
            (self.mod / name).write_text("current")
            (self.backup / name).write_text("previous")
        (self.mod / "SyncGuard.update").write_text("new package")
        (self.mod / "unrelated.txt").write_text("keep")
        self.write_sums()

    def write_sums(self):
        lines = [f"{sha256((self.backup / name).read_bytes()).hexdigest()}  {name}\n" for name in self.names]
        (self.backup / "SHA256SUMS").write_text("".join(lines))

    def restore(self, *extra):
        return subprocess.run(["sh", self.script, "restore", *extra, self.data], capture_output=True, text=True)

    def test_restore_checksums_and_settings(self):
        result = self.restore()
        self.assertEqual(result.returncode, 0, result.stderr)
        for name in self.names:
            self.assertEqual((self.mod / name).read_text(), "previous")
        self.assertFalse((self.mod / "SyncGuard.update").exists())
        self.assertEqual((self.mod / "unrelated.txt").read_text(), "keep")

    def test_minimal_copy_and_signed_package(self):
        (self.backup / "SyncGuard.pdb").unlink()
        self.names.remove("SyncGuard.pdb")
        self.names.insert(-1, "SyncGuard.update")
        (self.backup / "SyncGuard.update").write_text("previous package")
        self.write_sums()
        result = self.restore()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertFalse((self.mod / "SyncGuard.pdb").exists())
        self.assertEqual((self.mod / "SyncGuard.update").read_text(), "previous package")

    def test_corruption_or_conflicting_arguments_leave_live_files_intact(self):
        self.assertNotEqual(self.restore("--uninstall").returncode, 0)
        (self.backup / "SyncGuard.dll").write_text("wrong")
        self.assertNotEqual(self.restore().returncode, 0)
        for name in self.names:
            self.assertEqual((self.mod / name).read_text(), "current")

    def test_failure_on_last_move_restores_earlier_files(self):
        dll = self.mod / "SyncGuard.dll"
        dll.unlink()
        dll.mkdir()
        self.assertNotEqual(self.restore().returncode, 0)
        self.assertEqual((self.mod / "Settings.xml").read_text(), "current")
        self.assertEqual((self.mod / "SyncGuard.update").read_text(), "new package")
        self.assertEqual((self.mod / "Info.json").read_text(), "current")
        self.assertEqual(list(self.mod.glob(".install.*")), [])
