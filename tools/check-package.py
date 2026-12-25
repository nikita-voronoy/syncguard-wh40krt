#!/usr/bin/env python3
"""Check the ZIP against the tracked package inputs and reject stray local files."""
import argparse
from pathlib import Path
import subprocess
import json
import zipfile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--signed", action="store_true", help="require a verified SyncGuard.update")
parser.add_argument("--revision", default="-", help="also check the source commit, PDB documents and embedded translations")
args = parser.parse_args()
root = Path(__file__).resolve().parents[1]
dist = root / "dist"
mod = dist / "SyncGuard"
version = json.loads((mod / "Info.json").read_text(encoding="utf-8"))["Version"]
expected = {"LICENSE": root / "LICENSE"}
for name in ("install.sh", "install.bat", "uninstall.bat", "README.txt"):
    expected[name] = root / "installer" / "package" / name
for name in ("Info.json", "SyncGuard.dll", "SyncGuard.pdb", "SyncGuard.update"):
    if name != "SyncGuard.update" or args.signed:
        expected["SyncGuard/" + name] = mod / name

with zipfile.ZipFile(dist / f"SyncGuard-{version}.zip") as archive:
    if sorted(archive.namelist()) != sorted(expected):
        raise SystemExit("Unexpected ZIP contents: " + repr(archive.namelist()))
    for entry, path in expected.items():
        if archive.read(entry) != path.read_bytes():
            raise SystemExit(f"Packaged file differs from source: {entry}")

subprocess.run(["dotnet", "run", "--project", str(root / "tools/SyncGuard.Pack"), "-c", "Release", "--",
                "verify", str(root), version, args.revision, "signed-installer" if args.signed else "installer"],
               check=True)
print(f"Verified {len(expected)} files in the SyncGuard {version} ZIP and matching EXE resources.")
