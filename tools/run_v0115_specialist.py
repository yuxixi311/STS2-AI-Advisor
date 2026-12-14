"""Unified v0.115.0 A10 specialist fine-tune driver for Necrobinder, Fool, Regent, and Defect.

Supports:
  - Native GameVersion::V0_115_0 mechanics (Necrobinder 5-card rework, Fool 17-card + 4-power rework).
  - Track A on-policy Clone-engine exposure via `CLONE:<CARD>` entries in `--forced`
    (implemented in sts2-py `force_add_card`), alongside v0.115.0 reworked cards.
  - Proven single-GPU RTX 4070 Ti PPO settings with Act 3 boss practice focus and cosine/linear LR annealing.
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
INIT_DIR = ROOT / "experiments" / "v0115" / "init"

PRACTICE_MIX = {
    "share": 0.15,
    "boss": 1.0,
    "boss_mix": {
        "BOSS_ACT3_DOUBLE": 0.70,
        "BOSS_ACT2": 0.20,
        "BOSS_ACT1": 0.10,
    },
}

CHAR_SPECS: dict[str, dict] = {
    "Necrobinder": {
        "slug": "necro_v0115",
        "init": INIT_DIR / "necro_v0115_init.pt",
        "filled": "WP-ENG-1,chars,content-prior,ooc-potion,fool",
        "lr_trunk": 3.0e-5,
        "lr_value": 1.1e-4,
        "kl_m_max": 1.15,
        "freeze_kl": False,
        "ent_combat": 0.0024,
        "ent_combat_end": 0.0009,
        "ent_ooc": 0.0050,
        "ent_ooc_end": 0.0018,
        "forced_p": 0.05,
        "forced_cards": [
            # v0.115.0 reworked Necrobinder cards
            "FEAR",
            "DEATH_MARCH",
            "SCULPTING_STRIKE",
            "BLIGHT_STRIKE",
            "SOW",
            # Track A: exponential Clone engine exposure
            "CLONE:FLASH_OF_STEEL",
            "CLONE:FINESSE",
            "CLONE:MASTER_OF_STRATEGY",
        ],
        "seed": 1151,
        "seed_offset": 310_000_000,
    },
    "Fool": {
        "slug": "fool_v0115",
        "init": INIT_DIR / "fool_v0115_init.pt",
        "filled": "WP-ENG-1,chars,content-prior,fool",
        "lr_trunk": 4.5e-5,
        "lr_value": 1.5e-4,
        "kl_m_max": 1.35,
        "freeze_kl": False,
        "ent_combat": 0.0038,
        "ent_combat_end": 0.0012,
        "ent_ooc": 0.0080,
        "ent_ooc_end": 0.0025,
        "forced_p": 0.08,
        "forced_cards": [
            # v0.115.0 major Fool reworked cards
            "SHOW_OFF",
            "STEADY_CADENCE",
            "HARMONIC_SHIELD",
            "TUNE",
            "VIOLENT_CHORD",
            "LULLABY",
            "LOCKED_IN",
            "OPTIMISM",
            "EPIC_RETRIEVAL",
            "HOBBLING_SHOT",
            # Track A: exponential Clone engine exposure
            "CLONE:FLASH_OF_STEEL",
            "CLONE:WHISTLING_ARROWS",
            "CLONE:FINESSE",
        ],
        "seed": 1152,
        "seed_offset": 320_000_000,
    },
    "Regent": {
        "slug": "regent_v0115",
        "init": INIT_DIR / "allchar_v0115_init.pt",
        "filled": "WP-ENG-1,chars,content-prior,ooc-potion,fool",
        "lr_trunk": 2.2e-5,
        "lr_value": 8.0e-5,
        "kl_m_max": 1.0,
        "freeze_kl": True,
        "ent_combat": 0.0018,
        "ent_combat_end": 0.0008,
        "ent_ooc": 0.0040,
        "ent_ooc_end": 0.0018,
        "forced_p": 0.03,
        "forced_cards": [
            "CLONE:FLASH_OF_STEEL",
            "CLONE:FINESSE",
            "CLONE:MASTER_OF_STRATEGY",
        ],
        "seed": 1153,
        "seed_offset": 330_000_000,
    },
    "Defect": {
        "slug": "defect_v0115",
        "init": INIT_DIR / "allchar_v0115_init.pt",
        "filled": "WP-ENG-1,chars,content-prior,ooc-potion,fool",
        "lr_trunk": 2.2e-5,
        "lr_value": 8.0e-5,
        "kl_m_max": 1.0,
        "freeze_kl": True,
        "ent_combat": 0.0018,
        "ent_combat_end": 0.0008,
        "ent_ooc": 0.0040,
        "ent_ooc_end": 0.0018,
        "forced_p": 0.04,
        "forced_cards": [
            "CLONE:FLASH_OF_STEEL",
            "CLONE:CLAW",
            "CLONE:FINESSE",
            "CLONE:MASTER_OF_STRATEGY",
        ],
        "seed": 1154,
        "seed_offset": 340_000_000,
    },
}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--character", required=True, choices=sorted(CHAR_SPECS.keys()))
    ap.add_argument("--run-name", default="run1_v0115")
    ap.add_argument("--max-iters", type=int, default=400)
    ap.add_argument("--lr-trunk", type=float, default=None)
    ap.add_argument("--lr-value", type=float, default=None)
    ap.add_argument("--forced-p", type=float, default=None)
    ap.add_argument("--anneal-delay-s", type=int, default=1200)
    ap.add_argument("--anneal-hours", type=float, default=2.0)
    ap.add_argument("--init-override", default="")
    ap.add_argument("--seed-offset-add", type=int, default=0)
    ap.add_argument("--resume", action="store_true")
    args = ap.parse_args()

    spec = CHAR_SPECS[args.character]
    save_dir = ROOT / "experiments" / "v0115" / spec["slug"] / args.run_name
    init_ckpt = Path(args.init_override) if args.init_override else spec["init"]
    lr_trunk = args.lr_trunk if args.lr_trunk is not None else spec["lr_trunk"]
    lr_value = args.lr_value if args.lr_value is not None else spec["lr_value"]
    forced_p = args.forced_p if args.forced_p is not None else spec["forced_p"]
    ent_end = max(args.max_iters * 65536, 20_000_000)

    forced = {
        "p": forced_p,
        "cards": {args.character: spec["forced_cards"]},
    }

    now = int(time.time())
    cmd = [
        str(PY),
        "-u",
        str(LAUNCHER),
        "--save-dir",
        str(save_dir),
        "--character",
        args.character,
        "--version",
        "v0.115.0",
        "--ascensions",
        "10",
        "--filled",
        spec["filled"],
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
        str(lr_trunk),
        "--lr-value",
        str(lr_value),
        "--kl-low",
        "0.004",
        "--kl-high",
        "0.014",
        "--kl-stop",
        "0.045",
        "--kl-m-max",
        str(spec.get("kl_m_max", 1.0)),
        "--anneal-start",
        str(now + args.anneal_delay_s),
        "--anneal-hours",
        str(args.anneal_hours),
        "--anneal-drop",
        "0.80",
        "--kl-freeze-at",
        str((now - 60) if spec.get("freeze_kl", False) else (now + args.anneal_delay_s)),
        "--value-only-iters",
        "4",
        "--lr-warmup-iters",
        "10",
        "--ent-combat",
        str(spec["ent_combat"]),
        "--ent-combat-end",
        str(spec["ent_combat_end"]),
        "--ent-ooc",
        str(spec["ent_ooc"]),
        "--ent-ooc-end",
        str(spec["ent_ooc_end"]),
        "--ent-end",
        str(ent_end),
        "--ema-decays",
        "0.99,0.996,0.999",
        "--practice-mix",
        json.dumps(PRACTICE_MIX),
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
        str(spec["seed"]),
        "--seed-offset",
        str(spec["seed_offset"] + args.seed_offset_add),
    ]
    if forced_p > 0:
        cmd.extend(["--forced", json.dumps(forced)])

    state_pt = save_dir / "state.pt"
    if args.resume and state_pt.is_file():
        done = save_dir / "DONE"
        if done.exists():
            done.unlink()
        cmd.extend(["--resume", str(state_pt)])
    else:
        cmd.extend(["--init", str(init_ckpt)])

    print(
        f"Launching {args.character} v0.115.0 specialist ({args.run_name}, {args.max_iters} iters, forced_p={forced_p})...",
        flush=True,
    )
    return subprocess.run(cmd).returncode


if __name__ == "__main__":
    raise SystemExit(main())
