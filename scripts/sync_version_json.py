#!/usr/bin/env python3
"""Synchronize version.json asset SHA-256 hashes, sizes, and optional build bump.

Used by both GitHub Actions (build-steamos.yml publish-steamos job) and local
release scripts (build_release_zip.ps1) so the in-game SimUpdater on Windows PC
and Steam Deck always sees exact SHA-256 hashes and never misses a new release.
"""

from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import math
from pathlib import Path
from typing import Any


ASSET_FILENAMES = {
    "win64_bin": "STS2-AI-Advisor-v0.114.0-win64-bin.zip",
    "win64_full": "STS2-AI-Advisor-v0.114.0-win64.zip",
    "steamos_full": "STS2-AI-Advisor-v0.114.0-steamos.zip",
}


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while chunk := f.read(1 << 20):
            h.update(chunk)
    return h.hexdigest()


def parse_sha256sums(path: Path) -> dict[str, str]:
    out: dict[str, str] = {}
    if not path.is_file():
        return out
    for raw in path.read_text(encoding="utf-8-sig").splitlines():
        line = raw.strip()
        if not line:
            continue
        parts = line.split()
        if len(parts) >= 2 and len(parts[0]) == 64:
            digest = parts[0].lower()
            name = Path(parts[-1].lstrip("*")).name
            out[name] = digest
    return out


def parse_release_asset_sizes(path: Path) -> dict[str, int]:
    """Parse `gh release view --json assets` output into {filename: size_mb}."""
    out: dict[str, int] = {}
    if not path.is_file():
        return out
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    assets = data.get("assets", []) if isinstance(data, dict) else []
    for item in assets:
        if not isinstance(item, dict):
            continue
        name = item.get("name")
        size = item.get("size")
        if isinstance(name, str) and isinstance(size, (int, float)) and size > 0:
            out[name] = max(1, int(round(size / (1024 * 1024))))
    return out


def compare_build(a: str, b: str) -> int:
    """Mirror UpdateRules.CompareBuild segment-wise numeric comparison."""
    sa, sb = a.strip(), b.strip()
    if sa.lower() == sb.lower():
        return 0
    pa = [seg for seg in sa.split(".") if seg]
    pb = [seg for seg in sb.split(".") if seg]
    n = max(len(pa), len(pb))
    for i in range(n):
        xa = pa[i] if i < len(pa) else "0"
        xb = pb[i] if i < len(pb) else "0"
        if xa.isdigit() and xb.isdigit():
            ia, ib = int(xa), int(xb)
            if ia != ib:
                return -1 if ia < ib else 1
        else:
            la, lb = xa.lower(), xb.lower()
            if la != lb:
                return -1 if la < lb else 1
    return 0


def next_build_id(current_build: str, now_cst: dt.datetime | None = None) -> str:
    """Bump YYYY.MM.DD.N -> YYYY.MM.DD.(N+1) on same UTC+8 date, else today.1."""
    tz_cst = dt.timezone(dt.timedelta(hours=8))
    now = now_cst or dt.datetime.now(tz_cst)
    today_prefix = now.strftime("%Y.%m.%d")
    parts = [p for p in current_build.strip().split(".") if p]
    if len(parts) == 4 and ".".join(parts[:3]) == today_prefix and parts[3].isdigit():
        return f"{today_prefix}.{int(parts[3]) + 1}"
    if compare_build(f"{today_prefix}.1", current_build) > 0:
        return f"{today_prefix}.1"
    # Fallback if clock/date is behind current_build: increment trailing segment.
    if parts and parts[-1].isdigit():
        parts[-1] = str(int(parts[-1]) + 1)
        return ".".join(parts)
    return f"{current_build}.1"


def sync_manifest(
    manifest: dict[str, Any],
    prev_manifest: dict[str, Any] | None,
    sha_by_filename: dict[str, str],
    size_mb_by_filename: dict[str, int],
    auto_bump_build: bool = False,
    now_cst: dt.datetime | None = None,
) -> tuple[dict[str, Any], list[str]]:
    """Return (updated_manifest, list_of_change_descriptions)."""
    updated = json.loads(json.dumps(manifest))
    assets = updated.setdefault("assets", {})
    prev_assets = (prev_manifest or manifest).get("assets", {})
    changes: list[str] = []
    any_hash_changed = False

    for key, filename in ASSET_FILENAMES.items():
        entry = assets.get(key)
        if not isinstance(entry, dict):
            continue
        if filename in sha_by_filename:
            new_sha = sha_by_filename[filename].lower()
            old_sha = str(entry.get("sha256", "")).strip().lower()
            prev_sha = str(prev_assets.get(key, {}).get("sha256", "")).strip().lower()
            if new_sha != old_sha:
                entry["sha256"] = new_sha
                changes.append(f"assets.{key}.sha256: {old_sha[:12] or '<empty>'} -> {new_sha[:12]}")
            if prev_sha and new_sha != prev_sha:
                any_hash_changed = True
            elif not prev_sha and new_sha != old_sha:
                any_hash_changed = True
        if filename in size_mb_by_filename:
            new_mb = size_mb_by_filename[filename]
            old_mb = entry.get("size_mb")
            if new_mb != old_mb:
                entry["size_mb"] = new_mb
                changes.append(f"assets.{key}.size_mb: {old_mb} -> {new_mb}")

    if auto_bump_build and any_hash_changed:
        cur_build = str(updated.get("build", "")).strip()
        prev_build = str((prev_manifest or {}).get("build", "")).strip()
        if not prev_build or compare_build(cur_build, prev_build) <= 0:
            tz_cst = dt.timezone(dt.timedelta(hours=8))
            now = now_cst or dt.datetime.now(tz_cst)
            bumped = next_build_id(prev_build or cur_build, now)
            updated["build"] = bumped
            updated["published_at"] = now.replace(microsecond=0).isoformat()
            changes.append(f"build: {cur_build} -> {bumped} (auto-bumped on asset hash change)")

    return updated, changes


def run_self_test() -> None:
    base = {
        "schema": 1,
        "build": "2026.12.05.2",
        "model_version": "fool-325m-43.33",
        "published_at": "2026-12-05T11:00:00+08:00",
        "assets": {
            "win64_bin": {"url": "u1", "sha256": "a" * 64, "size_mb": 34},
            "win64_full": {"url": "u2", "sha256": "b" * 64, "size_mb": 143},
            "steamos_full": {"url": "u3", "sha256": "c" * 64, "size_mb": 159},
        },
    }
    t_same = dt.datetime(2026, 12, 5, 18, 30, 0, tzinfo=dt.timezone(dt.timedelta(hours=8)))
    # 1. No hash change -> no bump
    m1, c1 = sync_manifest(base, base, {ASSET_FILENAMES["steamos_full"]: "c" * 64}, {}, auto_bump_build=True, now_cst=t_same)
    assert not c1 and m1["build"] == "2026.12.05.2", f"unexpected change: {c1}"
    # 2. Hash changed & build NOT bumped -> auto-bump same day .2 -> .3
    m2, c2 = sync_manifest(base, base, {ASSET_FILENAMES["steamos_full"]: "d" * 64}, {ASSET_FILENAMES["steamos_full"]: 160}, auto_bump_build=True, now_cst=t_same)
    assert m2["build"] == "2026.12.05.3", f"expected .3, got {m2['build']}"
    assert m2["assets"]["steamos_full"]["sha256"] == "d" * 64
    assert m2["assets"]["steamos_full"]["size_mb"] == 160
    # 3. Hash changed & author ALREADY bumped build -> preserve author's build
    bumped_by_author = json.loads(json.dumps(base))
    bumped_by_author["build"] = "2026.12.06.1"
    m3, _ = sync_manifest(bumped_by_author, base, {ASSET_FILENAMES["steamos_full"]: "e" * 64}, {}, auto_bump_build=True, now_cst=t_same)
    assert m3["build"] == "2026.12.06.1", f"author bump overwritten: {m3['build']}"
    # 4. Next day auto-bump -> 2026.12.06.1
    t_next = dt.datetime(2026, 12, 6, 9, 0, 0, tzinfo=dt.timezone(dt.timedelta(hours=8)))
    m4, _ = sync_manifest(base, base, {ASSET_FILENAMES["win64_bin"]: "f" * 64}, {}, auto_bump_build=True, now_cst=t_next)
    assert m4["build"] == "2026.12.06.1", f"expected next-day .1, got {m4['build']}"
    print("sync_version_json.py self-test OK (4/4)")


def main() -> int:
    ap = argparse.ArgumentParser(description="Sync SHA-256 hashes & sizes into version.json.")
    ap.add_argument("--manifest", type=Path, default=Path("version.json"))
    ap.add_argument("--prev-manifest", type=Path, default=None)
    ap.add_argument("--win64-sha", type=Path, default=None)
    ap.add_argument("--steamos-sha", type=Path, default=None)
    ap.add_argument("--win64-zip", type=Path, default=None)
    ap.add_argument("--win64-bin-zip", type=Path, default=None)
    ap.add_argument("--steamos-zip", type=Path, default=None)
    ap.add_argument("--release-assets", type=Path, default=None, help="JSON from `gh release view --json assets`")
    ap.add_argument("--auto-bump-build", action="store_true")
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()

    if args.self_test:
        run_self_test()
        return 0

    if not args.manifest.is_file():
        raise SystemExit(f"Missing manifest: {args.manifest}")

    manifest = json.loads(args.manifest.read_text(encoding="utf-8-sig"))
    prev_manifest = None
    if args.prev_manifest and args.prev_manifest.is_file():
        try:
            prev_manifest = json.loads(args.prev_manifest.read_text(encoding="utf-8-sig"))
        except Exception:
            prev_manifest = None

    sha_map: dict[str, str] = {}
    size_map: dict[str, int] = {}
    if args.win64_sha:
        sha_map.update(parse_sha256sums(args.win64_sha))
    if args.steamos_sha:
        sha_map.update(parse_sha256sums(args.steamos_sha))
    if args.release_assets:
        size_map.update(parse_release_asset_sizes(args.release_assets))

    for key, zpath in [
        ("win64_full", args.win64_zip),
        ("win64_bin", args.win64_bin_zip),
        ("steamos_full", args.steamos_zip),
    ]:
        if zpath and zpath.is_file():
            fn = ASSET_FILENAMES[key]
            sha_map[fn] = sha256_file(zpath)
            size_map[fn] = max(1, int(round(zpath.stat().st_size / (1024 * 1024))))

    updated, changes = sync_manifest(
        manifest=manifest,
        prev_manifest=prev_manifest,
        sha_by_filename=sha_map,
        size_mb_by_filename=size_map,
        auto_bump_build=args.auto_bump_build,
    )

    if not changes:
        print(f"version.json already up to date (build={updated.get('build')}).")
        return 0

    text = json.dumps(updated, indent=2, ensure_ascii=False) + "\n"
    args.manifest.write_text(text, encoding="utf-8", newline="\n")
    print(f"Updated {args.manifest}:")
    for c in changes:
        print(f"  - {c}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
