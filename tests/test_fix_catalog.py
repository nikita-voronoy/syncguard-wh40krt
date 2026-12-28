"""Check the mod's registrations even in CI without the game's assemblies."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

MOD = Path(__file__).resolve().parents[1] / "src" / "SyncGuard"
FIXES = MOD / "Fixes"


class FixCatalogTests(unittest.TestCase):
    def setUp(self):
        self.fixes = ET.parse(FIXES / "FixCatalog.xml").getroot()

    def test_every_fix_has_one_registration_and_a_unique_revisioned_id(self):
        files = sorted(FIXES.glob("*Fix.cs"))
        self.assertCountEqual([f.stem for f in files], [e.attrib["type"] for e in self.fixes])
        ids = set()
        for path in files:
            code = path.read_text(encoding="utf-8")
            match = re.search(r'public const string Id = "([^"]+)";', code)
            self.assertIsNotNone(match, path)
            self.assertRegex(match[1], r"^[\w.-]+/[1-9]\d*$", path)
            self.assertNotIn(match[1], ids, path)
            ids.add(match[1])

    def test_every_switch_belongs_to_one_fix_in_the_right_menu_section(self):
        settings = (MOD / "Core/Settings.cs").read_text(encoding="utf-8")
        switches = re.findall(r"public bool (Fix[A-Z]\w*|AskSkipSpaceCombat)\b", settings)
        self.assertCountEqual(switches, [e.attrib["setting"] for e in self.fixes])

        menu = (MOD / "Core/SettingsMenu.cs").read_text(encoding="utf-8")
        shared, local = menu.split("MenuText.LocalFixes")
        for scope, section in (("shared", shared), ("local", local)):
            # The Play tab contains the space battle switch, also negotiated by all peers.
            visible = re.findall(r"Toggle\(ref settings\.(Fix[A-Z]\w*|AskSkipSpaceCombat),", section)
            self.assertCountEqual(visible, [e.attrib["setting"] for e in self.fixes.findall(scope)])
