#!/usr/bin/env python3
"""Apply STS2-AI-Advisor v0.114.0 patches + overlays onto an upstream spire-mentor checkout.

Usage:
    python scripts/apply_patches.py --target upstream/spire-mentor [--clone]
"""

from __future__ import annotations

import argparse
import shutil
import subprocess
import sys
from pathlib import Path

UPSTREAM_URL = "https://github.com/tfriedel/spire-mentor.git"
REPO_ROOT = Path(__file__).resolve().parent.parent
PATCHES_DIR = REPO_ROOT / "patches"
PATCH_FILE = PATCHES_DIR / "spire-mentor-v0114.patch"
OVERLAY_DIR = PATCHES_DIR / "overlay"
COMMIT_FILE = PATCHES_DIR / "UPSTREAM_COMMIT.txt"


def run(cmd: list[str], cwd: Path | None = None, check: bool = True) -> subprocess.CompletedProcess[str]:
    print("+", " ".join(cmd), flush=True)
    return subprocess.run(cmd, cwd=str(cwd) if cwd else None, text=True, check=check)


def clone_upstream(target: Path, commit: str) -> None:
    if target.exists() and (target / ".git").exists():
        print(f"Target already exists: {target}")
        return
    target.parent.mkdir(parents=True, exist_ok=True)
    run(["git", "init", str(target)])
    run(["git", "-C", str(target), "remote", "add", "origin", UPSTREAM_URL])
    run(["git", "-C", str(target), "fetch", "--depth", "1", "origin", commit])
    run(["git", "-C", str(target), "checkout", "FETCH_HEAD"])


def apply_patch(target: Path) -> None:
    if not PATCH_FILE.is_file():
        raise SystemExit(f"Missing patch file: {PATCH_FILE}")
    # Check if already applied (reverse check succeeds)
    rev = subprocess.run(
        ["git", "-C", str(target), "apply", "--reverse", "--check", "--ignore-whitespace", str(PATCH_FILE)],
        capture_output=True,
        text=True,
    )
    if rev.returncode == 0:
        print("Patch already applied cleanly; refreshing overlay files.")
    else:
        run(["git", "-C", str(target), "apply", "--ignore-whitespace", str(PATCH_FILE)])
        print(f"Applied {PATCH_FILE.name}")

    if OVERLAY_DIR.is_dir():
        for src in sorted(OVERLAY_DIR.rglob("*")):
            if src.is_file():
                rel = src.relative_to(OVERLAY_DIR)
                dst = target / rel
                dst.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(src, dst)
                print(f"Copied overlay: {rel}")


def main() -> int:
    ap = argparse.ArgumentParser(description="Clone/patch upstream spire-mentor with STS2-AI-Advisor changes.")
    ap.add_argument("--target", type=Path, default=REPO_ROOT / "upstream" / "spire-mentor")
    ap.add_argument("--clone", action="store_true", help="Shallow-clone pinned upstream commit if target is missing")
    args = ap.parse_args()

    commit = COMMIT_FILE.read_text(encoding="utf-8").strip()
    target = args.target.resolve()
    if args.clone:
        clone_upstream(target, commit)
    if not (target / ".git").exists():
        raise SystemExit(f"Target is not a git repo: {target} (pass --clone to fetch {commit[:10]})")

    apply_patch(target)
    print(f"OK: patched {target} (upstream base {commit[:10]})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
