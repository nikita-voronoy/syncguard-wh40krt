#!/usr/bin/env python3
"""Check the ZIP against the tracked package inputs and reject stray local files."""
from pathlib import Path
import json
import zipfile

root = Path(__file__).resolve().parents[1]
dist = root / "dist"
mod = dist / "SyncGuard"
version = json.loads((mod / "Info.json").read_text(encoding="utf-8"))["Version"]
expected = {"LICENSE": root / "LICENSE"}
for name in ("install.sh", "install.bat", "uninstall.bat", "README.txt"):
    expected[name] = root / "installer" / "package" / name
for name in ("Info.json", "SyncGuard.dll", "SyncGuard.pdb", "SyncGuard.update"):
    if name != "SyncGuard.update" or (mod / name).is_file():
        expected["SyncGuard/" + name] = mod / name

with zipfile.ZipFile(dist / f"SyncGuard-{version}.zip") as archive:
    if sorted(archive.namelist()) != sorted(expected):
        raise SystemExit("Unexpected ZIP contents: " + repr(archive.namelist()))
    for entry, path in expected.items():
        if archive.read(entry) != path.read_bytes():
            raise SystemExit(f"Packaged file differs from source: {entry}")

if not (dist / f"SyncGuard-{version}-Setup.exe").stat().st_size:
    raise SystemExit("Empty Windows installer")
print(f"Verified {len(expected)} files in the SyncGuard {version} ZIP and found the installer.")
