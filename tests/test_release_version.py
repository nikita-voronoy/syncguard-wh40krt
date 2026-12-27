import importlib.util
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parent.parent
SPEC = importlib.util.spec_from_file_location("release_version", ROOT / "tools" / "release_version.py")
release_version = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(release_version)


class ReleaseVersionTests(unittest.TestCase):
    def test_parse_conventional(self):
        parsed = release_version.parse_conventional("feat(ui): add three-language switcher")
        self.assertEqual(parsed["type"], "feat")
        self.assertEqual(parsed["scope"], "ui")
        self.assertEqual(parsed["description"], "add three-language switcher")
        self.assertFalse(parsed["breaking"])

    def test_bump_rules(self):
        self.assertEqual(release_version.bump_for(release_version.parse_conventional("docs: update readme")), "none")
        self.assertEqual(release_version.bump_for(release_version.parse_conventional("fix(core): rollback patches")), "patch")
        self.assertEqual(release_version.bump_for(release_version.parse_conventional("perf: reduce allocations")), "patch")
        self.assertEqual(release_version.bump_for(release_version.parse_conventional("feat(sync): add reveal fix")), "minor")
        self.assertEqual(release_version.bump_for(release_version.parse_conventional("feat!: drop old protocol")), "major")
        self.assertEqual(release_version.bump_for(release_version.parse_conventional("fix: change api", "BREAKING CHANGE: removed")), "major")

    def test_decide_picks_highest_bump(self):
        commits = [
            release_version.parse_conventional("docs: docs"),
            release_version.parse_conventional("fix: bug"),
            release_version.parse_conventional("feat: feature"),
        ]
        self.assertEqual(release_version.decide(commits), "minor")

    def test_next_version(self):
        self.assertEqual(release_version.next_version("0.6.27", "patch"), "0.6.28")
        self.assertEqual(release_version.next_version("0.6.27", "minor"), "0.7.0")
        self.assertEqual(release_version.next_version("0.6.27", "major"), "1.0.0")
        self.assertEqual(release_version.next_version("0.6.27", "none"), "0.6.27")

    def test_changelog_prefers_manual_corrections(self):
        previous = "## 0.8.0 - yesterday\n\n- New\n\n## 0.7.1\n\n- Old\n\n## 0.7.0\n"
        current = "## 0.7.1 - edited\n\n- Corrected\n\n## 0.7.0\n"
        self.assertEqual(release_version.missing_release_sections(current, previous), ["## 0.8.0 - yesterday\n\n- New"])

    def test_install_and_update_notes_depend_on_the_running_version(self):
        for version in ("0.8.2", "0.8.10", "0.10.0", "1.0.0"):
            with self.subTest(version=version):
                notes = release_version.release_notes(version, [])
                install, updates = notes.split("## Updates\n\n")
                self.assertIn("**every player**", install)
                self.assertIn("Close the game for the first install", install)
                self.assertIn(f"`SyncGuard-{version}-Setup.exe`", install)
                self.assertIn(f"`SyncGuard-{version}.zip`", install)
                self.assertIn("`install.bat`", install)
                self.assertIn("`sh install.sh`", install)
                self.assertIn("**0.6.3 or later** is already running", updates)
                self.assertIn("**Setup or the install script** while the game is open", updates)
                self.assertIn("in the lobby or outside an active co-op session", updates)
                self.assertIn("Ctrl+F10 → SyncGuard → Updates", updates)
                self.assertIn("**0.8.0 or 0.8.1**, quit the game normally", updates)
                self.assertIn("**0.8.2 or later**, SyncGuard uses hot reload for signed upgrades when safe", updates)
                self.assertIn("If hot reload is off or unavailable", updates)
                self.assertIn("Rollbacks and backup restores always wait for exit", updates)


class DetachedReleaseTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.repo = pathlib.Path(temporary.name)
        self.outputs = self.repo / ".git" / "outputs"
        self.env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        self.env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull, GITHUB_OUTPUT=str(self.outputs))
        self.git("init", "-q", "-b", "main")
        self.git("config", "user.name", "Release test")
        self.git("config", "user.email", "test@example.invalid")
        (self.repo / "tools").mkdir()
        shutil.copyfile(ROOT / "tools/release_version.py", self.repo / "tools/release_version.py")
        self.props = self.repo / "Directory.Build.props"
        self.info = self.repo / "dist/SyncGuard/Info.json"
        self.info.parent.mkdir(parents=True)
        self.changelog = self.repo / "CHANGELOG.md"
        self.props.write_text("<ModVersion>0.7.0</ModVersion>", encoding="utf-8")
        self.info.write_text('{"Version":"0.7.0"}', encoding="utf-8")
        self.changelog.write_text("# SyncGuard changelog\n\n## 0.7.0\n\n- Original\n", encoding="utf-8")
        self.commit("feat: historical release")
        self.git("tag", "-a", "v0.7.0", "-m", "Initial release")

    def git(self, *args):
        return subprocess.check_output(["git", *args], cwd=self.repo, env=self.env, text=True).strip()

    def commit(self, subject):
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", subject)

    def run_release(self, option="--apply"):
        self.outputs.unlink(missing_ok=True)
        subprocess.check_output([sys.executable, "tools/release_version.py", option], cwd=self.repo, env=self.env)
        return dict(line.split("=", 1) for line in self.outputs.read_text(encoding="utf-8").splitlines())

    def publish(self, version):
        self.git("checkout", "-q", "--detach")
        tag = f"v{version}"
        self.assertEqual(self.run_release()["tag"], tag)
        self.assertEqual(self.props.read_text(encoding="utf-8"), f"<ModVersion>{version}</ModVersion>")
        self.assertEqual(json.loads(self.info.read_text(encoding="utf-8"))["Version"], version)
        self.commit(f"chore(release): {tag}")
        self.git("tag", "-a", tag, "-m", tag)
        self.git("checkout", "-q", "main")
        self.assertEqual(self.git("rev-parse", f"{tag}^"), self.git("rev-parse", "HEAD"))
        self.assertEqual(self.run_release(), {"changed": "false", "version": version, "tag": ""})
        self.assertEqual(self.git("status", "--porcelain"), "")

    def test_two_releases_keep_main_unchanged_and_use_only_new_commits(self):
        (self.repo / "mod").write_text("feature", encoding="utf-8")
        self.commit("feat: first feature")
        self.publish("0.8.0")
        self.changelog.write_text("# SyncGuard changelog\n\n## 0.7.0\n\n- Corrected\n", encoding="utf-8")
        self.commit("docs: correct old entry")
        self.assertEqual(self.run_release()["changed"], "false")
        (self.repo / "mod").write_text("fixed", encoding="utf-8")
        self.commit("fix: second change")
        self.assertEqual(self.run_release("--dry-run")["version"], "0.8.1")
        self.assertEqual(self.git("status", "--porcelain"), "")
        self.publish("0.8.1")
        self.assertEqual(self.props.read_text(encoding="utf-8"), "<ModVersion>0.7.0</ModVersion>")
        notes = self.git("show", "v0.8.1:docs/releases/0.8.1.md")
        self.assertIn("second change", notes)
        self.assertNotIn("first feature", notes)
        self.assertIn("2. Close the game and install the mod.", notes)
        self.assertNotIn("## Updates", notes)
        history = self.git("show", "v0.8.1:CHANGELOG.md")
        self.assertLess(history.index("## 0.8.1"), history.index("## 0.8.0"))
        self.assertEqual(history.count("first feature"), 1)
        self.assertEqual(history.count("## 0.7.0"), 1)
        self.assertIn("Corrected", history)
        self.assertNotIn("Original", history)

    def test_unrelated_tags_do_not_select_the_release_base(self):
        self.git("checkout", "-q", "--detach")
        self.props.write_text("<ModVersion>9.0.0</ModVersion>", encoding="utf-8")
        self.commit("feat: experimental side branch")
        self.git("tag", "v9.0.0")
        self.props.write_text("<ModVersion>9.0.1</ModVersion>", encoding="utf-8")
        self.commit("chore(release): v9.0.1")
        self.git("tag", "v9.0.1")
        self.git("checkout", "-q", "main")
        self.commit("fix: legitimate change")
        self.git("tag", "v7.1.0-rc.2")
        self.git("tag", "v8.0.0")
        self.assertEqual(self.run_release("--dry-run")["tag"], "v0.7.1")


if __name__ == "__main__":
    unittest.main()
