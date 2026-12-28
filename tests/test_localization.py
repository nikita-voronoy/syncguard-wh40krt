"""Check the source catalogs even when CI packages a prebuilt mod."""
from pathlib import Path
import re
from string import Formatter
import unittest
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
MOD = ROOT / "src" / "SyncGuard"
SETUP = ROOT / "installer" / "SyncGuard.Setup"


class LocalizationTests(unittest.TestCase):
    def read_catalog(self, path):
        root = ET.parse(path).getroot()
        self.assertEqual(root.tag, "strings", path)
        entries = {}
        for node in root:
            key = node.get("key")
            self.assertEqual(node.tag, "text", path)
            self.assertTrue(key and node.text and node.text.strip(), (path, key))
            self.assertEqual(len(node), 0, (path, key))
            self.assertNotIn(key, entries, (path, key))
            fields = {index for _, index, _, _ in Formatter().parse(node.text) if index is not None}
            self.assertEqual(fields, {str(i) for i in range(len(fields))}, (path, key))
            entries[key] = fields
        return entries

    def check_catalogs(self, project, *sources):
        folder = project / "Localization"
        english = self.read_catalog(folder / "enGB.xml")
        self.assertTrue((folder / "ruRU.xml").is_file())
        for path in folder.glob("*.xml"):
            if path.stem != "enGB":
                self.assertEqual(self.read_catalog(path), english, path)

        # Include keys chosen by a conditional, as well as direct Get and Format calls.
        code = "\n".join(p.read_text(encoding="utf-8") for root in sources
                         for p in root.rglob("*.cs") if "obj" not in p.parts)
        prefixes = "|".join(sorted({k.split(".")[0] for k in english}))
        literals = set(re.findall(r'"((?:' + prefixes + r')\.[\w.]+)"', code))
        literals.update(re.findall(r'\b(?:strings|L10n\.Current|Text)\.(?:Get|Format)\(\s*"([^"]+)"', code))
        if project == MOD:
            # Menu.Tab.Play becomes MenuText.TabPlay. Catch stale and unused members
            # in the parts of the mod that CI cannot build without the game.
            members = {}
            for key in english:
                group, *parts = key.split(".")
                name = group + "Text." + "".join(parts)
                self.assertNotIn(name, members)
                members[name] = key
            references = set(re.findall(r'\b((?:' + prefixes + r')Text\.\w+)', code))
            self.assertFalse(literals, f"Use generated localization constants for {literals}")
            self.assertSetEqual(references, set(members))
        else:
            self.assertSetEqual(literals, set(english))

    def test_mod_catalogs(self):
        self.check_catalogs(MOD, MOD, ROOT / "src" / "SyncGuard.Logic")

    def test_installer_catalogs(self):
        self.check_catalogs(SETUP, SETUP)
