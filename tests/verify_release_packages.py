"""Negative controls for CI. Work on copies, never execute the packaged binaries."""
from pathlib import Path
import json
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
PACK = ROOT / "tools/SyncGuard.Pack/bin/Release/SyncGuard.Pack.dll"


def exercise(folder):
    mod = folder / "dist/SyncGuard"
    version = json.loads((mod / "Info.json").read_bytes())["Version"]
    exe = folder / f"dist/SyncGuard-{version}-Setup.exe"
    update = mod / "SyncGuard.update"
    mode = "signed-installer" if update.is_file() else "installer"

    def check(problem=""):
        result = subprocess.run(["dotnet", PACK, "verify", folder, version, "-", mode],
                                capture_output=True, text=True, timeout=30)
        if (result.returncode == 0) != (not problem) or problem not in result.stderr:
            raise RuntimeError(f"Expected {problem or 'success'}, got {result.returncode} {result.stderr}")
        if problem:
            print("Rejected:", problem)

    def edit(path, before, after, problem):
        original = path.read_bytes()
        # A signed installer contains both the raw files and a second copy inside the update.
        searchable = original
        if path == exe and update.exists() and before != update.read_bytes():
            blob = update.read_bytes()
            searchable = original.replace(blob, bytes(len(blob)))
        if searchable.count(before) != 1:
            raise RuntimeError(f"Cannot locate unique test data in {path.name}")
        start = searchable.index(before)
        path.write_bytes(original[:start] + after + original[start + len(before):])
        check(problem)
        path.write_bytes(original)

    check()
    dll = mod / "SyncGuard.dll"
    symbols = mod / "SyncGuard.pdb"
    # Change one embedded payload byte without damaging the PE structure.
    for path in (dll, symbols, mod / "Info.json"):
        data = path.read_bytes()
        edit(exe, data, data[:-1] + bytes([data[-1] ^ 1]), "mismatched resource: payload/" + path.name)
    if update.is_file():
        data = update.read_bytes()
        changed = data[:-1] + bytes([data[-1] ^ 1])
        edit(update, data, changed, "invalid update")
        edit(exe, data, changed, "mismatched resource: payload/SyncGuard.update")
        update.unlink()
        check("missing signed update")
        update.write_bytes(data)
    check()


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp)
        shutil.copytree(ROOT / "dist", folder / "dist")
        shutil.copy(ROOT / "LICENSE", folder)
        name = "installer/SyncGuard.Setup/Localization"
        shutil.copytree(ROOT / name, folder / name)
        exercise(folder)
