"""Average `net_state` tensors across multiple e2e `.pt` checkpoints (Model Soup) and export `.e2ew`."""

from __future__ import annotations

import argparse
import os
import sys
from pathlib import Path

import torch

ROOT = Path(r"E:\WorkSpace\STS2-AI-Advisor\STS2-AI-Advisor")
PYCLI = ROOT / "upstream" / "spire-mentor" / "sts2-pycli"
sys.path.insert(0, str(PYCLI / "python"))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--inputs", nargs="+", required=True, type=Path)
    ap.add_argument("--out-pt", required=True, type=Path)
    ap.add_argument("--out-e2ew", required=True, type=Path)
    ap.add_argument("--version", default="v0.115.0")
    ap.add_argument("--character", required=True)
    args = ap.parse_args()

    os.environ["STS2_E2E_GAME_VERSION"] = args.version
    os.environ["STS2_GAME_VERSION"] = args.version
    os.environ["STS2_E2E_CHARACTER"] = args.character
    os.environ["STS2_E2E_CHARS"] = "1"

    from ppo.e2e import export_wb

    ckpts = [torch.load(str(p), map_location="cpu", weights_only=True) for p in args.inputs]
    base = ckpts[0]
    key = "state_dict" if "state_dict" in base else "net_state"
    ns_list = [c[key] for c in ckpts]
    avg: dict[str, torch.Tensor] = {}
    for k, v0 in ns_list[0].items():
        if torch.is_floating_point(v0):
            acc = v0.to(torch.float64)
            for ns in ns_list[1:]:
                acc = acc + ns[k].to(torch.float64)
            avg[k] = (acc / len(ns_list)).to(v0.dtype)
        else:
            avg[k] = v0.clone()

    out = dict(base)
    out[key] = avg
    args.out_pt.parent.mkdir(parents=True, exist_ok=True)
    args.out_e2ew.parent.mkdir(parents=True, exist_ok=True)
    torch.save(out, str(args.out_pt))
    res = export_wb.export_weights(str(args.out_pt), str(args.out_e2ew))
    print(f"Soup ({len(ckpts)} ckpts) -> {res['out']} ({res['bytes']:,} B, sha={res['sha256'][:12]})", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
