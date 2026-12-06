"""Ironclad v0.114.0 fine-tune driver (from allchar_v0114_init.pt).

Fixes the two v0.111.0 -> v0.114.0 Ironclad card divergences natively inside the
neural policy:
  1. FORGOTTEN_RITUAL: v0.111.0 was unconditional +3/+4 energy; v0.113+/v0.114.0
     reverted it to require `WasCardExhaustedThisTurn` (otherwise 1-energy no-op).
  2. EXPECT_A_FIGHT: v0.111.0 was Strength-scaled block; v0.113+/v0.114.0 became
     flat 15(20) block + reduce hand Attacks cost by 1 until played.
"""

from __future__ import annotations

import argparse
import json
import subprocess
import time
from pathlib import Path

ROOT = Path(r"E:\WorkSpace\STS2-AI-Advisor\STS2-AI-Advisor")
PYCLI = ROOT / "upstream" / "spire-mentor" / "sts2-pycli"
PY = PYCLI / ".venv" / "Scripts" / "python.exe"
LAUNCHER = ROOT / "tools" / "launch_e2e_train.py"

INIT_CKPT = ROOT / "experiments" / "necro_v0114" / "allchar_v0114_init.pt"
SAVE_DIR = ROOT / "experiments" / "ironclad_v0114" / "run1_v0114"

PRACTICE_MIX = {
    "share": 0.15,
    "boss": 1.0,
    "boss_mix": {
        "BOSS_ACT3_DOUBLE": 0.70,
        "BOSS_ACT2": 0.20,
        "BOSS_ACT1": 0.10,
    },
}

FORCED = {
    "p": 0.06,
    "cards": {
        "Ironclad": [
            "FORGOTTEN_RITUAL",
            "EXPECT_A_FIGHT",
        ]
    },
}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--max-iters", type=int, default=400)
    ap.add_argument("--resume", action="store_true")
    args = ap.parse_args()

    now = int(time.time())
    cmd = [
        str(PY),
        "-u",
        str(LAUNCHER),
        "--save-dir",
        str(SAVE_DIR),
        "--character",
        "Ironclad",
        "--version",
        "v0.114.0",
        "--ascensions",
        "10",
        "--filled",
        "WP-ENG-1,chars,content-prior,ooc-potion,fool",
        "--workers",
        "16",
        "--n-envs",
        "64",
        "--serve-groups",
        "2",
        "--iter-decisions",
        "65536",
        "--minibatch",
        "8192",
        "--update-chunk",
        "1536",
        "--fwd-chunk",
        "1536",
        "--no-packed-serve",
        "--no-packed-update",
        "--lr-trunk",
        "2.5e-5",
        "--lr-value",
        "9.0e-5",
        "--kl-low",
        "0.004",
        "--kl-high",
        "0.014",
        "--kl-stop",
        "0.045",
        "--kl-m-max",
        "1.0",
        "--anneal-start",
        str(now + 1800),
        "--anneal-hours",
        "2.5",
        "--anneal-drop",
        "0.80",
        "--kl-freeze-at",
        str(now - 60),
        "--value-only-iters",
        "4",
        "--lr-warmup-iters",
        "10",
        "--ent-combat",
        "0.0020",
        "--ent-combat-end",
        "0.0010",
        "--ent-ooc",
        "0.0045",
        "--ent-ooc-end",
        "0.0025",
        "--ent-end",
        "26000000",
        "--ema-decays",
        "0.99,0.996,0.999",
        "--practice-mix",
        json.dumps(PRACTICE_MIX),
        "--forced",
        json.dumps(FORCED),
        "--budget-decisions",
        "200000000",
        "--state-every",
        "5000000",
        "--full-every",
        "10000000",
        "--pin-every",
        "5000000",
        "--slim-every",
        "5000000",
        "--max-iters",
        str(args.max_iters),
        "--seed",
        "819",
        "--seed-offset",
        "260000000",
    ]
    state_pt = SAVE_DIR / "state.pt"
    if args.resume and state_pt.is_file():
        done = SAVE_DIR / "DONE"
        if done.exists():
            done.unlink()
        cmd.extend(["--resume", str(state_pt)])
    else:
        cmd.extend(["--init", str(INIT_CKPT)])

    print(f"Launching Ironclad v0.114.0 fine-tune ({args.max_iters} iters)...", flush=True)
    return subprocess.run(cmd).returncode


if __name__ == "__main__":
    raise SystemExit(main())
