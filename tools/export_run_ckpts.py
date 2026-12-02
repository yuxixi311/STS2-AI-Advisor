"""Export raw and EMA variants of an e2e learner checkpoint (.pt -> .e2ew)."""

from __future__ import annotations

import argparse
import os
import sys
from pathlib import Path

ROOT = Path(r"E:\WorkSpace\STS2-AI-Advisor\STS2-AI-Advisor")
PYCLI = ROOT / "upstream" / "spire-mentor" / "sts2-pycli"
sys.path.insert(0, str(PYCLI / "python"))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--state", required=True, type=Path, help="Full/pinned/slim learner .pt")
    ap.add_argument("--out-dir", required=True, type=Path)
    ap.add_argument("--prefix", required=True)
    ap.add_argument("--variants", default="raw,ema099,ema0996")
    ap.add_argument("--version", default="v0.114.0")
    ap.add_argument("--character", default="Fool")
    args = ap.parse_args()

    os.environ["STS2_E2E_GAME_VERSION"] = args.version
    os.environ["STS2_GAME_VERSION"] = args.version
    os.environ["STS2_E2E_CHARACTER"] = args.character
    os.environ["STS2_E2E_CHARS"] = "1"

    from ppo.e2e import export_wb, update as U

    args.out_dir.mkdir(parents=True, exist_ok=True)
    for var in [v.strip() for v in args.variants.split(",") if v.strip()]:
        pt_out = args.out_dir / f"{args.prefix}_{var}.pt"
        e2ew_out = args.out_dir / f"{args.prefix}_{var}.e2ew"
        try:
            U.export_variant(str(args.state), var, str(pt_out))
            res = export_wb.export_weights(str(pt_out), str(e2ew_out))
            print(f"{var}: {res['out']} ({res['bytes']:,} B, sha={res['sha256'][:12]})", flush=True)
        except Exception as exc:
            print(f"{var}: SKIP ({exc})", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
