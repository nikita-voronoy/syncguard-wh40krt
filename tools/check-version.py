#!/usr/bin/env python3
"""Checks that the source version, the packaged mod Info.json and an optional tag agree."""
import argparse
import json
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent


def source_version():
    props = (ROOT / "Directory.Build.props").read_text(encoding="utf-8")
    match = re.search(r"<ModVersion>([^<]+)</ModVersion>", props)
    if not match:
        raise SystemExit("ModVersion not found in Directory.Build.props")
    return match.group(1).strip()


def bundled_version():
    info = ROOT / "dist" / "SyncGuard" / "Info.json"
    if not info.exists():
        raise SystemExit("dist/SyncGuard/Info.json is missing; build the mod first")
    return str(json.loads(info.read_text(encoding="utf-8"))["Version"]).strip()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--tag", help="tag to verify, with or without leading v")
    parser.add_argument("--print", action="store_true", dest="print_only")
    args = parser.parse_args()

    version = source_version()
    packaged = bundled_version()
    if args.print_only:
        print(version)
        return
    if packaged != version:
        raise SystemExit(f"version mismatch: Directory.Build.props={version}, dist Info.json={packaged}")
    if args.tag is not None:
        tag = args.tag[1:] if args.tag.startswith("v") else args.tag
        if tag != version:
            raise SystemExit(f"tag {args.tag} does not match ModVersion {version}")
    required = ["SyncGuard.dll", "SyncGuard.pdb", "Info.json", "SyncGuard.update"]
    missing = [name for name in required if not (ROOT / "dist" / "SyncGuard" / name).is_file()]
    if missing:
        raise SystemExit("missing packaged files: " + ", ".join(missing))
    print(f"version OK: {version}")


if __name__ == "__main__":
    main()
