"""Negative controls for both release builds made with the /build path map.

Run python3 tests/verify_nexus_packages.py <source-sha> after building SyncGuard.Pack.
Only edit temporary copies. Never load or execute the mod.
"""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
PACK = ROOT / "tools/SyncGuard.Pack/bin/Release/SyncGuard.Pack.dll"
NEXUS = Path("dist/Nexus/SyncGuard")


def exercise(folder, revision):
    mod = folder / NEXUS
    info = mod / "Info.json"
    version = json.loads(info.read_bytes())["Version"]

    def check(problem="", source=revision):
        result = subprocess.run(["dotnet", PACK, "verify", folder, version, source, "nexus"],
                                capture_output=True, text=True, timeout=30)
        if (result.returncode == 0) != (not problem) or problem not in result.stderr:
            raise RuntimeError(f"Expected {problem or 'success'}, got {result.returncode} {result.stderr}")
        if problem:
            print("Rejected:", problem)

    def edit(path, data, problem, source=revision):
        original = path.read_bytes()
        path.write_bytes(data)
        check(problem, source)
        path.write_bytes(original)

    check()
    check(source="-")
    check("different source commit", "0" * 40 if revision != "0" * 40 else "1" * 40)
    for name in ("SyncGuard.update", "other.dll"):
        (mod / name).write_bytes(b"unexpected")
        check("unexpected Nexus entry: " + name)
        (mod / name).unlink()

    (mod / "extra").mkdir()
    check("unexpected Nexus entry: extra")
    (mod / "extra").rmdir()
    manifest = json.loads(info.read_bytes())
    manifest["DisplayName"] = "SyncGuard"
    edit(info, json.dumps(manifest).encode(), "wrong Nexus manifest")

    # The local verification mode still checks source hashes and embedded resources.
    main = folder / "src/SyncGuard/Main.cs"
    edit(main, main.read_bytes() + b"\n", "changed source:", "-")
    catalog = folder / "src/SyncGuard/Fixes/FixCatalog.xml"
    edit(catalog, catalog.read_bytes().replace(b"<shared ", b"<local ", 1).replace(b"</shared>", b"</local>", 1),
         "changed generated source:", "-")
    hidden = catalog.with_suffix(".hidden")
    catalog.rename(hidden)
    check("unexpected generated PDB source:", "-")
    hidden.rename(catalog)
    license_file = folder / "LICENSE"
    edit(license_file, b"changed", "mismatched resource: SyncGuard.LICENSE", "-")
    language = folder / "src/SyncGuard/Localization/enGB.xml"
    edit(language, b"changed", "mismatched resource: SyncGuard.Localization.enGB.xml")

    regular = ROOT / "dist/SyncGuard"
    edit(mod / "SyncGuard.pdb", (regular / "SyncGuard.pdb").read_bytes(), "PDB does not belong")
    edit(mod / "SyncGuard.dll", (regular / "SyncGuard.dll").read_bytes(), "update or web client type")
    check()


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("usage: python3 tests/verify_nexus_packages.py <source-sha>")
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp)
        shutil.copytree(ROOT / NEXUS, folder / NEXUS)
        shutil.copytree(ROOT / "src", folder / "src", ignore=shutil.ignore_patterns("bin", "obj"))
        shutil.copy(ROOT / "LICENSE", folder)
        exercise(folder, sys.argv[1])
