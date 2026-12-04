"""Multi-day Fool v0.114.0 A10 breakthrough campaign driver (Day 1 -> Day 3).

Recipe improvements over the 1.5h 13.1M-step run5_act3 (27.3% A10):
  1. Match live mod & fool_e2e_d850 fill flags exactly (NO ooc-potion: live mod does not send ooc-potion,
     and enabling it on fool_r5 caused untrained DISCARD_POTION to throw away all potions, -18.5pp).
  2. Fix Boss practice blindspot: 25% Act 1 Boss (20% of all losses!) / 15% Act 2 Boss / 60% Act 3 Double Boss.
  3. Unfreeze OOC card-reward exploration: ent_ooc 0.0095 -> 0.0050, ent_combat 0.0040 -> 0.0020 over 350M steps.
  4. Healthy PPO update steps: lr_trunk=5.5e-5, kl_m_max=1.25 (max 6.875e-5), value_only_iters=7, warmup=12.
  5. High-upside reworked v0.114.0 Fool forced card pool (p=0.06, top 13 cards incl. TRICK_SHOT/MELODIC_SHOT).
  6. Dense reward mix in Day 1: 80% A10 / 20% A9 (10,10,10,10,9).
  7. Disk-safe checkpointing (<2.5 GB/day): state_every=10M, full_every=20M, pin_every=25M, slim_every=15M.
"""

from __future__ import annotations

import argparse
import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(r"E:\WorkSpace\STS2-AI-Advisor\STS2-AI-Advisor")
PYCLI = ROOT / "upstream" / "spire-mentor" / "sts2-pycli"
PY = PYCLI / ".venv" / "Scripts" / "python.exe"
LAUNCHER = ROOT / "tools" / "launch_e2e_train.py"
EXPORTER = ROOT / "tools" / "export_run_ckpts.py"
BENCH = ROOT / "tools" / "e2e-bench" / "target" / "release" / "e2e-bench.exe"

INIT_CKPT = ROOT / "experiments" / "fool_v0114" / "eval_r5" / "fool_r5_13.1M_ema099.pt"
CAMPAIGN_DIR = ROOT / "experiments" / "fool_v0114" / "campaign_50pct"
PREFLIGHT_DIR = ROOT / "experiments" / "fool_v0114" / "preflight_50pct"

PRACTICE_MIX_DAY1 = {
    "share": 0.18,
    "boss": 1.0,
    "boss_mix": {
        "BOSS_ACT3_DOUBLE": 0.60,
        "BOSS_ACT1": 0.25,
        "BOSS_ACT2": 0.15,
    },
}

PRACTICE_MIX_DAY2 = {
    "share": 0.20,
    "boss": 1.0,
    "boss_mix": {
        "BOSS_ACT3_DOUBLE": 0.65,
        "BOSS_ACT1": 0.20,
        "BOSS_ACT2": 0.15,
    },
}

FORCED_DAY1 = {
    "p": 0.06,
    "cards": {
        "Fool": [
            "TRICK_SHOT",
            "MELODIC_SHOT",
            "EXPLOSIVE_ARROWS",
            "PUNCH_OF_JOY",
            "WAH_KI",
            "CHO_CHORUS",
            "RECALL",
            "TWIN_SHOT",
            "THE_SHOT",
            "GROWTH",
            "CHO_BARBS",
            "SHOW_OFF",
            "OPTIMISM",
        ]
    },
}

FORCED_DAY2 = {
    "p": 0.03,
    "cards": FORCED_DAY1["cards"],
}


def build_train_cmd(
    save_dir: Path,
    max_iters: int,
    seed: int,
    seed_offset: int,
    resume: bool = False,
    day: int = 1,
) -> list[str]:
    is_day2 = day >= 2
    ascensions = "10" if is_day2 else "10,10,10,10,9"
    lr_trunk = "4.8e-5" if is_day2 else "5.5e-5"
    lr_value = "1.6e-4" if is_day2 else "1.8e-4"
    ent_c_start = "0.0040"
    ent_c_end = "0.0012" if is_day2 else "0.0020"
    ent_o_start = "0.0095"
    ent_o_end = "0.0030" if is_day2 else "0.0050"
    ent_end = "500000000" if is_day2 else "350000000"
    practice_mix = PRACTICE_MIX_DAY2 if is_day2 else PRACTICE_MIX_DAY1
    forced = FORCED_DAY2 if is_day2 else FORCED_DAY1

    cmd = [
        str(PY),
        "-u",
        str(LAUNCHER),
        "--save-dir",
        str(save_dir),
        "--character",
        "Fool",
        "--version",
        "v0.114.0",
        "--ascensions",
        ascensions,
        "--filled",
        "WP-ENG-1,chars,content-prior,fool",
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
        lr_trunk,
        "--lr-value",
        lr_value,
        "--kl-low",
        "0.004",
        "--kl-high",
        "0.014",
        "--kl-stop",
        "0.045",
        "--kl-m-max",
        "1.25",
        "--value-only-iters",
        "7",
        "--lr-warmup-iters",
        "12",
        "--ent-combat",
        ent_c_start,
        "--ent-combat-end",
        ent_c_end,
        "--ent-ooc",
        ent_o_start,
        "--ent-ooc-end",
        ent_o_end,
        "--ent-end",
        ent_end,
        "--ema-decays",
        "0.99,0.996,0.999",
        "--practice-mix",
        json.dumps(practice_mix),
        "--forced",
        json.dumps(forced),
        "--budget-decisions",
        "800000000",
        "--state-every",
        "10000000",
        "--full-every",
        "20000000",
        "--pin-every",
        "25000000",
        "--slim-every",
        "15000000",
        "--max-iters",
        str(max_iters),
        "--seed",
        str(seed),
        "--seed-offset",
        str(seed_offset),
    ]
    state_pt = save_dir / "state.pt"
    if resume and state_pt.is_file():
        done_file = save_dir / "DONE"
        if done_file.exists():
            done_file.unlink()
        cmd.extend(["--resume", str(state_pt)])
    else:
        cmd.extend(["--init", str(INIT_CKPT)])
    return cmd


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--mode", choices=["preflight", "day1", "day2"], required=True)
    ap.add_argument("--max-iters", type=int, default=0)
    ap.add_argument("--resume", action="store_true")
    args = ap.parse_args()

    if args.mode == "preflight":
        iters = args.max_iters or 14
        cmd = build_train_cmd(PREFLIGHT_DIR, max_iters=iters, seed=701, seed_offset=200_000_000, resume=False, day=1)
    elif args.mode == "day1":
        iters = args.max_iters or 3050  # ~200M decisions (~24 hours at ~2350 dec/s)
        cmd = build_train_cmd(CAMPAIGN_DIR, max_iters=iters, seed=777, seed_offset=210_000_000, resume=args.resume, day=1)
    else:
        # Day 2: pure A10, Act 3 Double Boss focus, 200M -> ~450M decisions (+3800 iters)
        iters = args.max_iters or 6850
        cmd = build_train_cmd(CAMPAIGN_DIR, max_iters=iters, seed=778, seed_offset=220_000_000, resume=True, day=2)

    print("Running mode:", args.mode, "iters:", iters, flush=True)
    return subprocess.run(cmd).returncode


if __name__ == "__main__":
    raise SystemExit(main())
