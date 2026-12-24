import importlib.util
import pathlib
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


if __name__ == "__main__":
    unittest.main()
