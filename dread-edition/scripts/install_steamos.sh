#!/bin/sh
# One-click Steam Deck / SteamOS native Linux installer for STS2-AI-Advisor v2.0.0
# (Unified Standard A0-A10 + Dread A10 + 2-4P Co-op + Gamepad L3 Chords + One-Click Auto-Updater).
# Zero sudo required; preserves SpireAdvisor.config.json and ~/.spireadvisor venv.
set -eu

PKG_ROOT=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
GAME_DIR="${1:-}"

find_game_dir() {
    for cand in \
        "$HOME/.local/share/Steam/steamapps/common/Slay the Spire 2" \
        "$HOME/.steam/steam/steamapps/common/Slay the Spire 2" \
        "/run/media/mmcblk0p1/steamapps/common/Slay the Spire 2"
    do
        if [ -d "$cand" ]; then
            printf '%s\n' "$cand"
            return 0
        fi
    done
    # Also scan Steam libraryfolders.vdf if present
    VDF="$HOME/.local/share/Steam/steamapps/libraryfolders.vdf"
    if [ -f "$VDF" ]; then
        for lib in $(sed -n 's/.*"path"[[:space:]]*"\([^"]*\)".*/\1/p' "$VDF"); do
            if [ -d "$lib/steamapps/common/Slay the Spire 2" ]; then
                printf '%s\n' "$lib/steamapps/common/Slay the Spire 2"
                return 0
            fi
        done
    fi
    return 1
}

if [ -z "$GAME_DIR" ]; then
    GAME_DIR=$(find_game_dir || true)
fi
if [ -z "$GAME_DIR" ] || [ ! -d "$GAME_DIR" ]; then
    echo "Could not auto-detect Slay the Spire 2 directory." >&2
    echo "Usage: sh install_steamos.sh \"/path/to/Slay the Spire 2\"" >&2
    exit 1
fi

SRC_MOD="$PKG_ROOT/mod/SpireAdvisor"
if [ ! -f "$SRC_MOD/SpireAdvisor.dll" ]; then
    echo "Error: missing $SRC_MOD/SpireAdvisor.dll" >&2
    exit 1
fi

DST_MOD="$GAME_DIR/mods/SpireAdvisor"
mkdir -p "$DST_MOD"

echo "[1/2] Installing SpireAdvisor v2.0.0 -> $DST_MOD (preserving SpireAdvisor.config.json)..."
(
    cd "$SRC_MOD"
    find . -type f | while IFS= read -r rel; do
        clean="${rel#./}"
        base=$(basename "$clean")
        if [ "$base" = "SpireAdvisor.config.json" ] && [ -f "$DST_MOD/$clean" ]; then
            continue
        fi
        mkdir -p "$DST_MOD/$(dirname "$clean")"
        cp -f "$SRC_MOD/$clean" "$DST_MOD/$clean"
    done
)
if [ -f "$DST_MOD/server/start_server.sh" ]; then
    chmod +x "$DST_MOD/server/start_server.sh"
fi

DST_MODELS="$HOME/.local/share/SpireAdvisor/models"
if [ -d "$PKG_ROOT/models" ]; then
    COUNT=0
    mkdir -p "$DST_MODELS"
    for pt in "$PKG_ROOT/models"/*.pt; do
        if [ -f "$pt" ]; then
            cp -f "$pt" "$DST_MODELS/"
            COUNT=$((COUNT + 1))
        fi
    done
    if [ "$COUNT" -gt 0 ]; then
        echo "[2/2] Copied $COUNT fp16 dual-mode weights -> $DST_MODELS"
    else
        echo "[2/2] ModOnly package: preserved existing weights in $DST_MODELS"
    fi
fi

echo ""
echo "Done! Launch Slay the Spire 2 (Native Linux / SteamOS), enable SpireAdvisor in Settings -> Mods."
echo "First run auto-installs portable Python 3.11 + CPU-only PyTorch (~180 MB) into ~/.spireadvisor."
echo "Steam Deck L3 chords: L3+Up (assist), L3+Right (auto), L3+Down (fight-only), L3+L1/R1 (speed), L3+Y (1x), L3+Back (Settings), L3+LT (Quick Update)."
echo "Future updates can be installed in one click right inside Gaming Mode!"
