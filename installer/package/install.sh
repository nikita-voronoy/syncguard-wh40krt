#!/bin/sh
# SyncGuard for Warhammer 40,000: Rogue Trader running under Steam Play (Proton).
#
#   sh install.sh                        install or update
#   sh install.sh uninstall              remove
#   sh install.sh restore                restore the last mod and settings backup
#   sh install.sh [uninstall|restore] DATA_DIR   use this game data folder instead of searching for it;
#                                        DATA_DIR ends in "AppData/LocalLow/Owlcat Games/Warhammer 40000 Rogue Trader"
set -eu

action=install
data=
for arg in "$@"; do
    case "$arg" in
        uninstall|--uninstall|-u|restore|--restore)
            if [ "$action" != install ]; then
                echo "Choose either restore or uninstall." >&2
                exit 1
            fi
            case "$arg" in
                restore|--restore) action=restore ;;
                *) action=uninstall ;;
            esac
            ;;
        -h|--help|help)
            echo "Usage: sh install.sh [uninstall|restore] [DATA_DIR]"
            exit 0
            ;;
        -*)
            echo "Unknown option: $arg" >&2
            echo "Usage: sh install.sh [uninstall|restore] [DATA_DIR]" >&2
            exit 1
            ;;
        *) data=$arg ;;
    esac
done

here=$(cd "$(dirname "$0")" && pwd)
src="$here/SyncGuard"
inside='steamapps/compatdata/2186680/pfx/drive_c/users/steamuser/AppData/LocalLow/Owlcat Games/Warhammer 40000 Rogue Trader'

# Prints the game's data folder for Steam libraries: first those with the game manifest installed, then any remaining prefix.
candidates() {
    for require_manifest in 1 0; do
        for steam in \
            "$HOME/.local/share/Steam" \
            "$HOME/.steam/steam" \
            "$HOME/.steam/root" \
            "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam" \
            "$HOME/.var/app/com.valvesoftware.Steam/data/Steam" \
            "$HOME/snap/steam/common/.local/share/Steam"
        do
            [ -d "$steam/steamapps" ] || continue
            {
                printf '%s\n' "$steam"
                # Libraries on other disks are listed as:  "path"  "/mnt/games/SteamLibrary"
                sed -n 's/^[[:space:]]*"path"[[:space:]]*"\(.*\)"[[:space:]]*$/\1/p' "$steam/steamapps/libraryfolders.vdf" 2>/dev/null || true
            } | while IFS= read -r library; do
                if [ "$require_manifest" = 1 ] && [ ! -f "$library/steamapps/appmanifest_2186680.acf" ]; then
                    continue
                fi
                if [ -d "$library/$inside" ]; then
                    printf '%s\n' "$library/$inside"
                fi
            done
        done
    done
}

if [ -z "$data" ]; then
    data=$(candidates | head -n 1)
fi
if [ -z "$data" ] || [ ! -d "$data" ]; then
    echo "The game's data folder was not found." >&2
    echo "Start the game once, or pass the folder that ends in" >&2
    echo "  AppData/LocalLow/Owlcat Games/Warhammer 40000 Rogue Trader" >&2
    exit 1
fi

running=
if command -v pgrep >/dev/null 2>&1 && pgrep -f 'WH40KRT\.exe' >/dev/null 2>&1; then
    running=1
fi
if [ -n "$running" ] && [ "$action" != install ]; then
    echo "The game is running. Close it and run this again." >&2
    exit 1
fi

case "${data%/}" in
    */UnityModManager/SyncGuard) dst="${data%/}" ;;
    */UnityModManager) dst="${data%/}/SyncGuard" ;;
    *) dst="${data%/}/UnityModManager/SyncGuard" ;;
esac

if [ "$action" = uninstall ]; then
    rm -f "$dst/SyncGuard.dll"* "$dst/SyncGuard.pdb"* "$dst/Info.json"* "$dst/SyncGuard.update"* "$dst/Settings.xml" "$dst"/SyncGuard.dll.*.cache*
    for backup in "$dst/PreviousVersion" "$dst/PreviousVersion.new" "$dst/PreviousVersion.old"; do
        if [ -d "$backup" ] && [ ! -L "$backup" ]; then
            rm -f "$backup/SyncGuard.dll" "$backup/SyncGuard.pdb" "$backup/Info.json" "$backup/SyncGuard.update" "$backup/Settings.xml" "$backup/SHA256SUMS"
            rmdir "$backup" 2>/dev/null || true
        fi
    done
    rmdir "$dst" 2>/dev/null || true
    echo "SyncGuard is removed."
    exit 0
fi

if [ "$action" = restore ]; then
    src="$dst/PreviousVersion"
    # Compare the exact allowlist and order used by UpdateBackup.cs. Never use filenames from the manifest.
    if ! (
        cd "$src" || exit 1
        set -- Info.json
        if [ -f SyncGuard.pdb ]; then set -- "$@" SyncGuard.pdb; fi
        set -- "$@" SyncGuard.dll
        if [ -f SyncGuard.update ]; then set -- "$@" SyncGuard.update; fi
        sha256sum "$@" Settings.xml | cmp -s - SHA256SUMS
    ); then
        echo "No intact SyncGuard backup found. Nothing was changed." >&2
        exit 1
    fi
fi

if [ ! -f "$src/SyncGuard.dll" ]; then
    echo "The SyncGuard folder must be next to this script: unpack the whole archive first." >&2
    exit 1
fi

mkdir -p "$dst"
# Stage every file on the destination filesystem before switching versions. Keep the
# previous files until the last move succeeds, including Settings.xml on restore.
stage=$(mktemp -d "$dst/.install.XXXXXXXX")
moved=
placed=
rollback() {
    for name in $placed; do rm -f "$dst/$name"; done
    for name in $moved; do mv -f "$stage/$name.old" "$dst/$name"; done
    rm -rf "$stage"
}
trap rollback EXIT
trap 'exit 1' HUP INT TERM
set -- Info.json
if [ "$action" = install ] || [ -f "$src/SyncGuard.pdb" ]; then set -- "$@" SyncGuard.pdb; fi
if [ -f "$src/SyncGuard.update" ]; then set -- "$@" SyncGuard.update; fi
if [ "$action" = restore ]; then set -- "$@" Settings.xml; fi
set -- "$@" SyncGuard.dll
for name in "$@"; do
    cp "$src/$name" "$stage/$name"
done
for name in Info.json SyncGuard.pdb SyncGuard.update Settings.xml SyncGuard.dll; do
    if [ "$name" = Settings.xml ] && [ "$action" != restore ]; then continue; fi
    if [ -d "$dst/$name" ]; then echo "File path is a directory: $name" >&2; exit 1; fi
    if [ -f "$dst/$name" ]; then
        mv -f "$dst/$name" "$stage/$name.old"
        moved="$moved $name"
    fi
    if [ -f "$stage/$name" ]; then
        mv -f "$stage/$name" "$dst/$name"
        placed="$placed $name"
    fi
done
trap - EXIT HUP INT TERM
rm -rf "$stage"
rm -f "$dst"/SyncGuard.dll.*.cache*
echo "SyncGuard is installed in:"
echo "  $dst"
if [ -n "$running" ]; then
    echo "The game is running. A mod of version 0.6.3 or newer loads the new files by itself"
    echo "within a few seconds, or as soon as you leave the co-op room. If the mod in the game"
    echo "is older than that, restart the game."
else
    echo "It loads the next time the game starts."
fi
echo "Every player of the session needs the mod."
