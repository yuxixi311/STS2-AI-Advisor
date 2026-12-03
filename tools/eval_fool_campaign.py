"""Export newest checkpoint from Fool campaign and evaluate on exact 300-seed A10 paired panel."""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import time
from pathlib import Path

ROOT = Path(r"E:\WorkSpace\STS2-AI-Advisor\STS2-AI-Advisor")
PYCLI = ROOT / "upstream" / "spire-mentor" / "sts2-pycli"
PY = PYCLI / ".venv" / "Scripts" / "python.exe"
EXPORTER = ROOT / "tools" / "export_run_ckpts.py"
BENCH = ROOT / "tools" / "e2e-bench" / "target" / "release" / "e2e-bench.exe"


def find_latest_ckpt(run_dir: Path) -> Path:
    ckpt_dir = run_dir / "ckpt"
    cands: list[Path] = []
    if ckpt_dir.is_dir():
        cands.extend(ckpt_dir.rglob("slim_*.pt"))
        cands.extend(ckpt_dir.rglob("pinned_*.pt"))
    if cands:
        cands.sort(key=lambda p: p.stat().st_mtime)
        return cands[-1]
    state = run_dir / "state.pt"
    if state.is_file():
        return state
    raise SystemExit(f"No checkpoint found in {run_dir}")


def bench_block(e2ew: Path, seed_start: int, runs: int, threads: int) -> dict:
    cmd = [
        str(BENCH),
        "--weights",
        str(e2ew),
        "--character",
        "Fool",
        "--version",
        "v0.114.0",
        "--ascension",
        "10",
        "--seed-start",
        str(seed_start),
        "--runs",
        str(runs),
        "--threads",
        str(threads),
    ]
    res = subprocess.run(cmd, capture_output=True, text=True, check=True)
    for line in reversed(res.stdout.splitlines()):
        line = line.strip()
        if line.startswith("{") and line.endswith("}"):
            return json.loads(line)
    raise RuntimeError(f"Could not parse e2e-bench JSON from:\n{res.stdout}\n{res.stderr}")


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--run-dir", type=Path, default=ROOT / "experiments" / "fool_v0114" / "campaign_50pct")
    ap.add_argument("--state", type=Path, default=None)
    ap.add_argument("--variants", default="ema099,ema0996,ema0999")
    ap.add_argument("--threads", type=int, default=8, help="Use 8 threads if training is still running concurrently")
    ap.add_argument("--quick", action="store_true", help="Only run 100-seed 170M block instead of full 300-seed panel")
    args = ap.parse_args()

    state = args.state or find_latest_ckpt(args.run_dir)
    tag = state.stem
    eval_dir = args.run_dir / "eval" / tag
    eval_dir.mkdir(parents=True, exist_ok=True)

    env = os.environ.copy()
    env["STS2_E2E_OOC_POTION"] = "1"
    subprocess.run(
        [
            str(PY),
            str(EXPORTER),
            "--state",
            str(state),
            "--out-dir",
            str(eval_dir),
            "--prefix",
            tag,
            "--variants",
            args.variants,
            "--version",
            "v0.114.0",
            "--character",
            "Fool",
        ],
        env=env,
        check=True,
    )

    blocks = [(170_000_000, 100)] if args.quick else [(170_000_000, 100), (170_001_000, 200)]
    results = []
    for var in [v.strip() for v in args.variants.split(",") if v.strip()]:
        e2ew = eval_dir / f"{tag}_{var}.e2ew"
        if not e2ew.is_file():
            continue
        tot_w = tot_r = 0
        floors = []
        per_block = {}
        for s0, n in blocks:
            b = bench_block(e2ew, s0, n, args.threads)
            tot_w += b["wins"]
            tot_r += b["runs"]
            floors.append((b["avg_floor"], b["runs"]))
            per_block[f"{s0}+{n}"] = {"wins": b["wins"], "runs": b["runs"], "pct": b["win_rate_pct"], "floor": b["avg_floor"]}
        avg_fl = sum(f * n for f, n in floors) / tot_r
        pct = 100.0 * tot_w / tot_r
        rec = {
            "ts": time.strftime("%Y-%m-%d %H:%M:%S"),
            "ckpt": state.name,
            "variant": var,
            "wins": tot_w,
            "runs": tot_r,
            "win_rate_pct": round(pct, 2),
            "avg_floor": round(avg_fl, 2),
            "delta_vs_base_pp": round(pct - 23.33, 2),
            "delta_vs_r5_pp": round(pct - 27.33, 2),
            "blocks": per_block,
            "e2ew": str(e2ew),
        }
        results.append(rec)
        print(
            f"EVAL {tag} [{var:7s}]: {tot_w:3d}/{tot_r} ({pct:5.2f}%) avg_floor={avg_fl:.1f} "
            f"(vs base {rec['delta_vs_base_pp']:+.2f}pp, vs r5 {rec['delta_vs_r5_pp']:+.2f}pp)",
            flush=True,
        )

    hist = args.run_dir / "eval_history.jsonl"
    with hist.open("a", encoding="utf-8") as f:
        for rec in results:
            f.write(json.dumps(rec, ensure_ascii=False) + "\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
