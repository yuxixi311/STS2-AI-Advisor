#!/usr/bin/env bash
# Zero-dependency SteamOS / Steam Deck / Linux installer for STS2-AI-Advisor (SpireMentor v0.114.0).
#
# Supports BOTH offline local zip (recommended for private repos on Steam Deck) and online GitHub Release download.
#
# Usage:
#   bash install_steamos.sh                                          # auto-uses local zip beside script, else downloads
#   bash install_steamos.sh --zip ./STS2-AI-Advisor-v0.114.0-steamos.zip
#   STS2_GAME_DIR="/run/media/mmcblk0p1/steamapps/common/Slay the Spire 2" bash install_steamos.sh

set -euo pipefail

REPO="${STS2_ADVISOR_REPO:-yuxixi311/STS2-AI-Advisor}"
RELEASE_TAG="${STS2_ADVISOR_TAG:-v0.114.0-release}"
STEAMOS_ZIP="STS2-AI-Advisor-v0.114.0-steamos.zip"
WIN64_ZIP="STS2-AI-Advisor-v0.114.0-win64.zip"
LINUX_BIN="SimAdvisor-linux-x64"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LOCAL_ZIP="${STS2_STEAMOS_ZIP:-}"
SKIP_SMOKE=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        --zip)
            LOCAL_ZIP="${2:?--zip requires a path}"
            shift 2
            ;;
        --game-dir)
            STS2_GAME_DIR="${2:?--game-dir requires a path}"
            shift 2
            ;;
        --skip-smoke)
            SKIP_SMOKE=1
            shift
            ;;
        -h|--help)
            sed -n '2,10p' "$0"
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            exit 1
            ;;
    esac
done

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
    # Scan Steam Deck microSD mounts (/run/media/* and /run/media/deck/*)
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
        if [[ -d "$dir" ]] && {
            [[ -f "$dir/SlayTheSpire2" ]] ||
            [[ -f "$dir/SlayTheSpire2.x86_64" ]] ||
            [[ -f "$dir/SlayTheSpire2.exe" ]] ||
            [[ -d "$dir/data_sts2_linuxbsd_x86_64" ]] ||
            [[ -d "$dir/data_sts2_windows_x86_64" ]]
        }; then
            echo "$dir"
            return 0
        fi
    done
    return 1
}

# Check running game processes before overwriting binaries
if pgrep -x "SlayTheSpire2" >/dev/null 2>&1 || pgrep -f "SimAdvisor" >/dev/null 2>&1; then
    echo "ERROR: Please close Slay the Spire 2 before installing/updating." >&2
    exit 1
fi

GAME_DIR="$(find_game_dir || true)"
if [[ -z "$GAME_DIR" ]]; then
    echo "ERROR: Could not auto-detect Slay the Spire 2 directory." >&2
    echo "Re-run with: STS2_GAME_DIR=\"/path/to/Slay the Spire 2\" bash $0" >&2
    exit 1
fi
echo "[1/5] Game directory: $GAME_DIR"

if [[ -f "$GAME_DIR/release_info.json" ]]; then
    GAME_VER="$(grep -oE '"version"[[:space:]]*:[[:space:]]*"[^"]+"' "$GAME_DIR/release_info.json" | head -n 1 | sed -E 's/.*"([^"]+)"/\1/' || true)"
    echo "    Detected game version: ${GAME_VER:-unknown}"
    if [[ -n "$GAME_VER" && "$GAME_VER" != v0.114.* && "$GAME_VER" != v0.113.* ]]; then
        echo "    NOTE: For v0.114.0 specialists (Necro/Silent/Fool), switch Steam Properties -> Betas -> public-beta."
    fi
fi

if [[ -d "$GAME_DIR/data_sts2_linuxbsd_x86_64" ]]; then
    echo "    Runtime detected: Native Linux (data_sts2_linuxbsd_x86_64) — optimal!"
elif [[ -d "$GAME_DIR/data_sts2_windows_x86_64" ]]; then
    echo "    Runtime detected: Proton/Windows build (data_sts2_windows_x86_64) — SimAdvisor.exe is also bundled."
fi

TMPDIR="$(mktemp -d -t sts2-advisor-XXXXXX)"
cleanup() { rm -rf "$TMPDIR"; }
trap cleanup EXIT

download_asset() {
    local asset="$1"
    local out="$2"
    local url="https://github.com/${REPO}/releases/download/${RELEASE_TAG}/${asset}"
    if curl -fL --retry 2 "$url" -o "$out"; then
        return 0
    fi
    if command -v gh >/dev/null 2>&1; then
        gh release download "$RELEASE_TAG" --repo "$REPO" --pattern "$asset" --dir "$(dirname "$out")" --clobber
        return $?
    fi
    return 1
}

EXTRACT_DIR="$TMPDIR/extracted"
mkdir -p "$EXTRACT_DIR"

# Auto-discover offline zip beside script or in current working directory
if [[ -z "$LOCAL_ZIP" ]]; then
    for cand in \
        "$SCRIPT_DIR/$STEAMOS_ZIP" \
        "$PWD/$STEAMOS_ZIP" \
        "$SCRIPT_DIR/../releases/$STEAMOS_ZIP"; do
        if [[ -f "$cand" ]]; then
            LOCAL_ZIP="$cand"
            break
        fi
    done
fi

if [[ -n "$LOCAL_ZIP" ]]; then
    if [[ ! -f "$LOCAL_ZIP" ]]; then
        echo "ERROR: Local zip not found: $LOCAL_ZIP" >&2
        exit 1
    fi
    echo "[2/5] Using offline SteamOS bundle: $LOCAL_ZIP"
    if command -v unzip >/dev/null 2>&1; then
        unzip -q -o "$LOCAL_ZIP" -d "$EXTRACT_DIR"
    else
        python3 -m zipfile -e "$LOCAL_ZIP" "$EXTRACT_DIR"
    fi
else
    echo "[2/5] Downloading SteamOS release package from ${REPO}@${RELEASE_TAG}..."
    if download_asset "$STEAMOS_ZIP" "$TMPDIR/$STEAMOS_ZIP" 2>/dev/null; then
        if command -v unzip >/dev/null 2>&1; then
            unzip -q -o "$TMPDIR/$STEAMOS_ZIP" -d "$EXTRACT_DIR"
        else
            python3 -m zipfile -e "$TMPDIR/$STEAMOS_ZIP" "$EXTRACT_DIR"
        fi
    else
        echo "    Unified SteamOS zip unavailable; falling back to $WIN64_ZIP + $LINUX_BIN..."
        download_asset "$WIN64_ZIP" "$TMPDIR/$WIN64_ZIP"
        download_asset "$LINUX_BIN" "$TMPDIR/$LINUX_BIN"
        if command -v unzip >/dev/null 2>&1; then
            unzip -q -o "$TMPDIR/$WIN64_ZIP" -d "$EXTRACT_DIR"
        else
            python3 -m zipfile -e "$TMPDIR/$WIN64_ZIP" "$EXTRACT_DIR"
        fi
        cp "$TMPDIR/$LINUX_BIN" "$EXTRACT_DIR/mods/SpireMentor/SimAdvisor/$LINUX_BIN"
    fi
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

# Verify zero stray .json files (SpireMentor.json manifest + optional version.json updater metadata)
STRAY_JSON="$(find "$DST_MOD" -type f -name '*.json' ! -path "$DST_MOD/SpireMentor.json" ! -path "$DST_MOD/version.json" || true)"
if [[ -n "$STRAY_JSON" ]]; then
    echo "ERROR: Stray .json files detected under $DST_MOD:" >&2
    echo "$STRAY_JSON" >&2
    exit 1
fi

echo "[4/5] Checking BaseLib dependency (>= 3.4.7) & shared libraries..."
STEAMAPPS_DIR="$(dirname "$(dirname "$GAME_DIR")")"
WS_BASELIB="$(find "$STEAMAPPS_DIR/workshop/content/2868840" "$HOME/.local/share/Steam/steamapps/workshop/content/2868840" -maxdepth 3 -name 'BaseLib.json' 2>/dev/null | head -n 1 || true)"
BACKUP_ROOT="$GAME_DIR/mods_backup"
if [[ -n "$WS_BASELIB" ]]; then
    echo "    Found Steam Workshop BaseLib: $(dirname "$WS_BASELIB")"
    # Move any shadowing loose BaseLib.* or mods/BaseLib directory OUTSIDE mods/ (STS2 scans mods/ recursively)
    if [[ -f "$MODS_ROOT/BaseLib.dll" || -f "$MODS_ROOT/BaseLib.json" || -f "$MODS_ROOT/BaseLib.pck" ]]; then
        BACKUP="$BACKUP_ROOT/BaseLib-loose-$(date +%Y%m%d-%H%M%S)"
        mkdir -p "$BACKUP"
        for f in "$MODS_ROOT/BaseLib.dll" "$MODS_ROOT/BaseLib.json" "$MODS_ROOT/BaseLib.pck"; do
            [[ -f "$f" ]] && mv "$f" "$BACKUP/"
        done
        echo "    WARNING: Moved loose local mods/BaseLib.* outside mods/ to $BACKUP so Workshop BaseLib is not shadowed."
    fi
    if [[ -d "$MODS_ROOT/BaseLib" ]]; then
        BACKUP="$BACKUP_ROOT/BaseLib-dir-$(date +%Y%m%d-%H%M%S)"
        mkdir -p "$BACKUP_ROOT"
        mv "$MODS_ROOT/BaseLib" "$BACKUP"
        echo "    WARNING: Moved local mods/BaseLib outside mods/ to $BACKUP so Workshop BaseLib is not shadowed."
    fi
elif [[ -f "$MODS_ROOT/BaseLib/BaseLib.dll" || -f "$MODS_ROOT/BaseLib.dll" ]]; then
    echo "    Found local BaseLib under $MODS_ROOT"
else
    echo "    WARNING: BaseLib (>= 3.4.7) not detected! Subscribe to 'BaseLib' on the STS2 Steam Workshop."
fi

if command -v ldd >/dev/null 2>&1; then
    MISSING_LIBS="$(ldd "$DST_MOD/SimAdvisor/$LINUX_BIN" | grep "not found" || true)"
    if [[ -n "$MISSING_LIBS" ]]; then
        echo "ERROR: Missing shared libraries for $LINUX_BIN:" >&2
        echo "$MISSING_LIBS" >&2
        exit 1
    fi
    echo "    ldd shared-library check OK (zero missing deps)"
fi

if [[ "$SKIP_SMOKE" -eq 0 ]]; then
    echo "[5/5] Running native $LINUX_BIN --smoke verification..."
    "$DST_MOD/SimAdvisor/$LINUX_BIN" --smoke
else
    echo "[5/5] Skipped --smoke verification (--skip-smoke)."
fi

echo ""
echo "=== STEAMOS INSTALLATION COMPLETE ==="
echo "Installed: $DST_MOD"
echo "Binary:    $DST_MOD/SimAdvisor/$LINUX_BIN (native x86_64, glibc <= 2.35, zero Python, zero GPU)"
echo ""
echo "Next step in Slay the Spire 2:"
echo "  Main Menu -> Settings -> Modding -> enable BOTH 'BaseLib' and 'Spire Mentor', then restart the game."
echo ""
echo "Steam Deck Gamepad Controls (Hold Left Stick Press [L3] + button):"
echo "  L3 + D-Pad Left  : Toggle AI Coach on/off (F8)"
echo "  L3 + D-Pad Up    : AI plays 1 decision (F6)"
echo "  L3 + D-Pad Right : Toggle Full Autoplay (F7)"
echo "  L3 + D-Pad Down  : Toggle Combat Auto-Battle (Shift+F7)"
echo "  L3 + R3          : Show / hide HUD (F4)"
echo "  L3 + L1 / R1     : Game speed down / up (F9 / F10)"
echo "  L3 + Y           : Coach peek next move (F5)"
echo "  L3 + X           : Hide / show all mod panels (Ctrl+H)"
echo "  L3 + B           : Undo combat turn (Ctrl+Z)"
echo "  L3 + View (Back) : Toggle Help overlay (F1)"
