#!/bin/sh
# SyncGuard for Warhammer 40,000: Rogue Trader running under Steam Play (Proton).
#
#   sh install.sh                        install or update
#   sh install.sh uninstall              remove
#   sh install.sh [uninstall] DATA_DIR   use this game data folder instead of searching for it;
#                                        DATA_DIR ends in "AppData/LocalLow/Owlcat Games/Warhammer 40000 Rogue Trader"
set -eu

action=install
data=
for arg in "$@"; do
    case "$arg" in
        uninstall|--uninstall|-u) action=uninstall ;;
        -h|--help|help)
            echo "Usage: sh install.sh [uninstall] [DATA_DIR]"
            exit 0
            ;;
        -*)
            echo "Unknown option: $arg" >&2
            echo "Usage: sh install.sh [uninstall] [DATA_DIR]" >&2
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
if [ -n "$running" ] && [ "$action" = uninstall ]; then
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
    rmdir "$dst" 2>/dev/null || true
    echo "SyncGuard is removed."
    exit 0
fi

if [ ! -f "$src/SyncGuard.dll" ]; then
    echo "The SyncGuard folder must be next to this script: unpack the whole archive first." >&2
    exit 1
fi

mkdir -p "$dst"
cp -f "$src/Info.json" "$dst/Info.json.new" && mv -f "$dst/Info.json.new" "$dst/Info.json"
cp -f "$src/SyncGuard.pdb" "$dst/SyncGuard.pdb.new" && mv -f "$dst/SyncGuard.pdb.new" "$dst/SyncGuard.pdb"
rm -f "$dst/SyncGuard.update"
if [ -f "$src/SyncGuard.update" ]; then
    cp -f "$src/SyncGuard.update" "$dst/SyncGuard.update.new" && mv -f "$dst/SyncGuard.update.new" "$dst/SyncGuard.update"
fi
cp -f "$src/SyncGuard.dll" "$dst/SyncGuard.dll.new" && mv -f "$dst/SyncGuard.dll.new" "$dst/SyncGuard.dll"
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
