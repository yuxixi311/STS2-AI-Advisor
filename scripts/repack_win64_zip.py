#!/usr/bin/env python3
"""Repack a directory into a POSIX-path zip archive and write its SHA256SUMS file."""

from __future__ import annotations

import hashlib
import os
import sys
import zipfile
from pathlib import Path


def main() -> int:
    if len(sys.argv) != 4:
        raise SystemExit("Usage: repack_win64_zip.py <src_dir> <out_zip> <out_sha256>")
    root = Path(sys.argv[1]).resolve()
    out_zip = Path(sys.argv[2]).resolve()
    out_sha = Path(sys.argv[3]).resolve()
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

    h = hashlib.sha256()
    with out_zip.open("rb") as f:
        while chunk := f.read(1 << 20):
            h.update(chunk)
    digest = h.hexdigest()
    out_sha.write_text(f"{digest}  {out_zip.name}\n", encoding="utf-8")
    print(f"Packed {count} files -> {out_zip} ({out_zip.stat().st_size:,} bytes) sha256={digest}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
