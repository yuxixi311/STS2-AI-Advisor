#!/usr/bin/env bash
# Zero-dependency SteamOS / Steam Deck / Linux installer for STS2-AI-Advisor (SpireMentor v0.114.0).
#
# Usage:
#   bash scripts/install_steamos.sh
#   STS2_GAME_DIR="/run/media/mmcblk0p1/steamapps/common/Slay the Spire 2" bash scripts/install_steamos.sh

set -euo pipefail

REPO="${STS2_ADVISOR_REPO:-yuxixi311/STS2-AI-Advisor}"
RELEASE_TAG="${STS2_ADVISOR_TAG:-v0.114.0-release}"
STEAMOS_ZIP="STS2-AI-Advisor-v0.114.0-steamos.zip"
WIN64_ZIP="STS2-AI-Advisor-v0.114.0-win64.zip"
LINUX_BIN="SimAdvisor-linux-x64"

echo "=== STS2-AI-Advisor (v0.114.0) SteamOS / Linux Installer ==="

find_game_dir() {
    if [[ -n "${STS2_GAME_DIR:-}" && -d "${STS2_GAME_DIR}" ]]; then
        echo "${STS2_GAME_DIR}"
        return 0
    fi
    local candidates=(
        "$HOME/.local/share/Steam/steamapps/common/Slay the Spire 2"
        "$HOME/.steam/steam/steamapps/common/Slay the Spire 2"
        "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/Slay the Spire 2"
    )
    # Also scan Steam Deck microSD mounts (/run/media/*)
    for mnt in /run/media/* /run/media/*/*; do
        [[ -d "$mnt" ]] || continue
        candidates+=(
            "$mnt/steamapps/common/Slay the Spire 2"
            "$mnt/SteamLibrary/steamapps/common/Slay the Spire 2"
        )
    done
    # Parse libraryfolders.vdf if present
    local vdf="$HOME/.local/share/Steam/steamapps/libraryfolders.vdf"
    if [[ -f "$vdf" ]]; then
        while IFS= read -r lib; do
            candidates+=("$lib/steamapps/common/Slay the Spire 2")
        done < <(grep -oE '"path"[[:space:]]+"[^"]+"' "$vdf" | sed -E 's/"path"[[:space:]]+"([^"]+)"/\1/')
    fi

    for dir in "${candidates[@]}"; do
        if [[ -d "$dir" ]] && { [[ -f "$dir/SlayTheSpire2" ]] || [[ -f "$dir/SlayTheSpire2.x86_64" ]] || [[ -f "$dir/SlayTheSpire2.exe" ]] || [[ -d "$dir/data_sts2_linuxbsd_x86_64" ]] || [[ -d "$dir/data_sts2_windows_x86_64" ]]; }; then
            echo "$dir"
            return 0
        fi
    done
    return 1
}

GAME_DIR="$(find_game_dir || true)"
if [[ -z "$GAME_DIR" ]]; then
    echo "ERROR: Could not auto-detect Slay the Spire 2 directory." >&2
    echo "Re-run with: STS2_GAME_DIR=\"/path/to/Slay the Spire 2\" bash scripts/install_steamos.sh" >&2
    exit 1
fi
echo "[1/5] Game directory: $GAME_DIR"

TMPDIR="$(mktemp -d -t sts2-advisor-XXXXXX)"
cleanup() { rm -rf "$TMPDIR"; }
trap cleanup EXIT

download_asset() {
    local asset="$1"
    local out="$2"
    if command -v gh >/dev/null 2>&1; then
        gh release download "$RELEASE_TAG" --repo "$REPO" --pattern "$asset" --dir "$(dirname "$out")" --clobber
    else
        curl -fL "https://github.com/${REPO}/releases/download/${RELEASE_TAG}/${asset}" -o "$out"
    fi
}

echo "[2/5] Downloading SteamOS release package from ${REPO}@${RELEASE_TAG}..."
EXTRACT_DIR="$TMPDIR/extracted"
mkdir -p "$EXTRACT_DIR"

if download_asset "$STEAMOS_ZIP" "$TMPDIR/$STEAMOS_ZIP" 2>/dev/null; then
    unzip -q -o "$TMPDIR/$STEAMOS_ZIP" -d "$EXTRACT_DIR"
else
    echo "    Unified SteamOS zip not found; falling back to $WIN64_ZIP + $LINUX_BIN..."
    download_asset "$WIN64_ZIP" "$TMPDIR/$WIN64_ZIP"
    download_asset "$LINUX_BIN" "$TMPDIR/$LINUX_BIN"
    unzip -q -o "$TMPDIR/$WIN64_ZIP" -d "$EXTRACT_DIR"
    cp "$TMPDIR/$LINUX_BIN" "$EXTRACT_DIR/mods/SpireMentor/SimAdvisor/$LINUX_BIN"
fi

SRC_MOD="$EXTRACT_DIR/mods/SpireMentor"
if [[ ! -f "$SRC_MOD/SpireMentor.dll" ]]; then
    echo "ERROR: Invalid archive (missing mods/SpireMentor/SpireMentor.dll)" >&2
    exit 1
fi
if [[ ! -f "$SRC_MOD/SimAdvisor/$LINUX_BIN" ]]; then
    echo "ERROR: Missing Linux native advisor binary ($LINUX_BIN)" >&2
    exit 1
fi
chmod +x "$SRC_MOD/SimAdvisor/$LINUX_BIN"

echo "[3/5] Installing into $GAME_DIR/mods/SpireMentor..."
MODS_ROOT="$GAME_DIR/mods"
DST_MOD="$MODS_ROOT/SpireMentor"
mkdir -p "$MODS_ROOT"

SAVED_CONF=""
if [[ -f "$DST_MOD/SpireMentor.conf" ]]; then
    SAVED_CONF="$TMPDIR/SpireMentor.conf.bak"
    cp "$DST_MOD/SpireMentor.conf" "$SAVED_CONF"
fi

rm -rf "$DST_MOD"
cp -a "$SRC_MOD" "$DST_MOD"
chmod +x "$DST_MOD/SimAdvisor/$LINUX_BIN"
rm -f "$DST_MOD/SimAdvisor.cmd"

if [[ -n "$SAVED_CONF" ]]; then
    cp "$SAVED_CONF" "$DST_MOD/SpireMentor.conf"
    echo "    Preserved existing SpireMentor.conf"
fi

# Verify zero stray .json files
STRAY_JSON="$(find "$DST_MOD" -type f -name '*.json' ! -path "$DST_MOD/SpireMentor.json" || true)"
if [[ -n "$STRAY_JSON" ]]; then
    echo "ERROR: Stray .json files detected under $DST_MOD:" >&2
    echo "$STRAY_JSON" >&2
    exit 1
fi

echo "[4/5] Checking BaseLib dependency (>= 3.4.7) & glibc compatibility..."
STEAMAPPS_DIR="$(dirname "$(dirname "$GAME_DIR")")"
WS_BASELIB="$(find "$STEAMAPPS_DIR/workshop/content/2868840" -maxdepth 3 -name 'BaseLib.json' 2>/dev/null | head -n 1 || true)"
if [[ -n "$WS_BASELIB" ]]; then
    echo "    Found Steam Workshop BaseLib: $(dirname "$WS_BASELIB")"
    if [[ -d "$MODS_ROOT/BaseLib" ]]; then
        BACKUP="$MODS_ROOT/BaseLib.shadow-backup-$(date +%Y%m%d-%H%M%S)"
        mv "$MODS_ROOT/BaseLib" "$BACKUP"
        echo "    WARNING: Moved local mods/BaseLib to $BACKUP so Steam Workshop BaseLib is not shadowed."
    fi
elif [[ -f "$MODS_ROOT/BaseLib/BaseLib.dll" ]]; then
    echo "    Found local mods/BaseLib"
else
    echo "    WARNING: BaseLib (>= 3.4.7) not detected! Subscribe to 'BaseLib' on the STS2 Steam Workshop."
fi

echo "[5/5] Running native $LINUX_BIN --smoke verification..."
"$DST_MOD/SimAdvisor/$LINUX_BIN" --smoke

echo ""
echo "=== STEAMOS INSTALLATION COMPLETE ==="
echo "Installed: $DST_MOD"
echo "Binary:    $DST_MOD/SimAdvisor/$LINUX_BIN (native x86_64, zero Python, zero GPU)"
echo ""
echo "Steam Deck Gamepad Controls (Hold Left Stick Press [L3] + button):"
echo "  L3 + Y       : Toggle AI Coach on/off"
echo "  L3 + A       : AI plays 1 step"
echo "  L3 + X       : Toggle Autoplay (AI plays run)"
echo "  L3 + B       : Toggle Auto-Battle (AI finishes current fight)"
echo "  L3 + LB / RB : Step game speed down / up"
echo "  L3 + D-Up    : Toggle HUD overlay"
echo "  L3 + D-Down  : Hide / show all mod overlays"
echo "  L3 + D-Left  : Undo turn"
echo "  L3 + D-Right : Peek (temporarily hide panels)"
echo "  L3 + Menu    : Toggle Help overlay"
