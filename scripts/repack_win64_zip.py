#!/usr/bin/env python3
"""Repack a directory into a POSIX-path zip archive and write its SHA256SUMS file."""

from __future__ import annotations

import hashlib
import os
import sys
import zipfile
from pathlib import Path


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while chunk := f.read(1 << 20):
            h.update(chunk)
    return h.hexdigest()


def main() -> int:
    if len(sys.argv) not in (4, 5):
        raise SystemExit("Usage: repack_win64_zip.py <src_dir> <out_zip> <out_sha256> [out_bin_zip]")
    root = Path(sys.argv[1]).resolve()
    out_zip = Path(sys.argv[2]).resolve()
    out_sha = Path(sys.argv[3]).resolve()
    out_bin = Path(sys.argv[4]).resolve() if len(sys.argv) == 5 else None
    out_zip.parent.mkdir(parents=True, exist_ok=True)
    out_sha.parent.mkdir(parents=True, exist_ok=True)
    if out_zip.exists():
        out_zip.unlink()

    count = 0
    with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for dirpath, dirnames, filenames in os.walk(root):
            dirnames.sort()
            filenames.sort()
            for fn in filenames:
                p = Path(dirpath) / fn
                zf.write(p, p.relative_to(root).as_posix())
                count += 1

    digest = sha256_file(out_zip)
    sha_lines = [f"{digest}  {out_zip.name}\n"]
    print(f"Packed {count} files -> {out_zip} ({out_zip.stat().st_size:,} bytes) sha256={digest}")

    if out_bin is not None:
        out_bin.parent.mkdir(parents=True, exist_ok=True)
        if out_bin.exists():
            out_bin.unlink()
        wanted = [
            "mods/SpireMentor/SpireMentor.dll",
            "mods/SpireMentor/SpireMentor.json",
            "mods/SpireMentor/SimAdvisor/SimAdvisor.exe",
        ]
        optional_models = [
            "mods/SpireMentor/version.json",
            "mods/SpireMentor/SimAdvisor/data/e2e/fool_v0114.e2ew",
        ]
        packed_bin = 0
        with zipfile.ZipFile(out_bin, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
            for rel in wanted:
                p = root / rel
                if not p.is_file():
                    raise FileNotFoundError(f"Missing {p}")
                zf.write(p, rel)
                packed_bin += 1
            for rel in optional_models:
                p = root / rel
                if p.is_file():
                    zf.write(p, rel)
                    packed_bin += 1
        bin_digest = sha256_file(out_bin)
        sha_lines.append(f"{bin_digest}  {out_bin.name}\n")
        print(f"Packed {packed_bin} files -> {out_bin} ({out_bin.stat().st_size:,} bytes) sha256={bin_digest}")

    out_sha.write_text("".join(sha_lines), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
