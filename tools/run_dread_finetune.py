"""Dread Mode (v0.115.0 A10) PPO fine-tune driver for all 6 characters.

Key features:
  - Uses native GameVersion::V0_115_0 and GameMode::Dread (STS2_E2E_GAME_MODE=dread).
  - Includes on-policy Wuppy exposure (`RELIC:WUPPY` via ppo.e2e.env forced hook)
    so the policy observes live Wuppy ALLY tokens and learns to save block/HP naturally.
  - Writes all training runs, checkpoints, and milestones to D:\\SpireMentorTrain\\runs\\
    (never E:\\, which is tight on disk space).
  - Supports Fool starting from upstream fool_e2e_v0115_d330_ema0999.pt (with deck-select
    + ooc-potion + fool filled events matching its exact stamps).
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
LOCAL_INIT = ROOT / "experiments" / "v0115" / "init"
DL_INIT = Path(r"D:\SpireMentorTrain\init")
RUNS_ROOT = Path(r"D:\SpireMentorTrain\runs")

PRACTICE_MIX = {
    "share": 0.15,
    "boss": 1.0,
    "boss_mix": {
        "BOSS_ACT3_DOUBLE": 0.60,
        "BOSS_ACT2": 0.25,
        "BOSS_ACT1": 0.15,
    },
}

CHAR_SPECS: dict[str, dict] = {
    "Fool": {
        "slug": "fool_dread_v0115",
        "init": DL_INIT / "fool_e2e_v0115_d330_ema0999.pt",
        "filled": "WP-ENG-1,chars,content-prior,deck-select,fool,ooc-potion",
        "lr_trunk": 3.0e-5,
        "lr_value": 1.2e-4,
        "kl_m_max": 1.25,
        "ent_combat": 0.0032,
        "ent_combat_end": 0.0010,
        "ent_ooc": 0.0065,
        "ent_ooc_end": 0.0020,
        "forced_p": 0.08,
        "forced_cards": [
            "RELIC:WUPPY",
            "RELIC:WUPPY",
            "SHOW_OFF",
            "STEADY_CADENCE",
            "HARMONIC_SHIELD",
            "TUNE",
            "VIOLENT_CHORD",
            "LULLABY",
            "LOCKED_IN",
            "CLONE:FLASH_OF_STEEL",
        ],
        "seed": 2152,
        "seed_offset": 520_000_000,
    },
    "Necrobinder": {
        "slug": "necro_dread_v0115",
        "init": LOCAL_INIT / "necro_v0115_init.pt",
        "filled": "WP-ENG-1,chars,content-prior,fool,ooc-potion",
        "lr_trunk": 2.5e-5,
        "lr_value": 1.0e-4,
        "kl_m_max": 1.15,
        "ent_combat": 0.0024,
        "ent_combat_end": 0.0009,
        "ent_ooc": 0.0050,
        "ent_ooc_end": 0.0018,
        "forced_p": 0.06,
        "forced_cards": [
            "RELIC:WUPPY",
            "RELIC:WUPPY",
            "FEAR",
            "DEATH_MARCH",
            "SCULPTING_STRIKE",
            "BLIGHT_STRIKE",
            "SOW",
            "CLONE:FLASH_OF_STEEL",
            "CLONE:FINESSE",
            "CLONE:MASTER_OF_STRATEGY",
        ],
        "seed": 2151,
        "seed_offset": 510_000_000,
    },
    "Silent": {
        "slug": "silent_dread_v0115",
        "init": LOCAL_INIT / "allchar_v0115_init.pt",
        "filled": "WP-ENG-1,chars,content-prior,fool,ooc-potion",
        "lr_trunk": 2.2e-5,
        "lr_value": 8.0e-5,
        "kl_m_max": 1.10,
        "ent_combat": 0.0020,
        "ent_combat_end": 0.0008,
        "ent_ooc": 0.0045,
        "ent_ooc_end": 0.0018,
        "forced_p": 0.04,
        "forced_cards": [
            "RELIC:WUPPY",
            "CLONE:FLASH_OF_STEEL",
            "CLONE:FINESSE",
            "CLONE:MASTER_OF_STRATEGY",
        ],
        "seed": 2155,
        "seed_offset": 550_000_000,
    },
    "Regent": {
        "slug": "regent_dread_v0115",
        "init": LOCAL_INIT / "allchar_v0115_init.pt",
        "filled": "WP-ENG-1,chars,content-prior,fool,ooc-potion",
        "lr_trunk": 2.2e-5,
        "lr_value": 8.0e-5,
        "kl_m_max": 1.10,
        "ent_combat": 0.0020,
        "ent_combat_end": 0.0008,
        "ent_ooc": 0.0045,
        "ent_ooc_end": 0.0018,
        "forced_p": 0.04,
        "forced_cards": [
            "RELIC:WUPPY",
            "CLONE:FLASH_OF_STEEL",
            "CLONE:FINESSE",
            "CLONE:MASTER_OF_STRATEGY",
        ],
        "seed": 2153,
        "seed_offset": 530_000_000,
    },
    "Defect": {
        "slug": "defect_dread_v0115",
        "init": LOCAL_INIT / "allchar_v0115_init.pt",
        "filled": "WP-ENG-1,chars,content-prior,fool,ooc-potion",
        "lr_trunk": 2.2e-5,
        "lr_value": 8.0e-5,
        "kl_m_max": 1.10,
        "ent_combat": 0.0020,
        "ent_combat_end": 0.0008,
        "ent_ooc": 0.0045,
        "ent_ooc_end": 0.0018,
        "forced_p": 0.04,
        "forced_cards": [
            "RELIC:WUPPY",
            "CLONE:FLASH_OF_STEEL",
            "CLONE:CLAW",
            "CLONE:FINESSE",
        ],
        "seed": 2154,
        "seed_offset": 540_000_000,
    },
    "Ironclad": {
        "slug": "ironclad_dread_v0115",
        "init": LOCAL_INIT / "allchar_v0115_init.pt",
        "filled": "WP-ENG-1,chars,content-prior,fool,ooc-potion",
        "lr_trunk": 2.2e-5,
        "lr_value": 8.0e-5,
        "kl_m_max": 1.10,
        "ent_combat": 0.0020,
        "ent_combat_end": 0.0008,
        "ent_ooc": 0.0045,
        "ent_ooc_end": 0.0018,
        "forced_p": 0.04,
        "forced_cards": [
            "RELIC:WUPPY",
            "CLONE:FLASH_OF_STEEL",
            "CLONE:FINESSE",
            "CLONE:MASTER_OF_STRATEGY",
        ],
        "seed": 2156,
        "seed_offset": 560_000_000,
    },
}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--character", required=True, choices=sorted(CHAR_SPECS.keys()))
    ap.add_argument("--run-name", default="dread1")
    ap.add_argument("--max-iters", type=int, default=200)
    ap.add_argument("--max-wall-s", type=float, default=0.0)
    ap.add_argument("--workers", type=int, default=16)
    ap.add_argument("--n-envs", type=int, default=64)
    ap.add_argument("--lr-trunk", type=float, default=None)
    ap.add_argument("--lr-value", type=float, default=None)
    ap.add_argument("--forced-p", type=float, default=None)
    ap.add_argument("--init-override", default="")
    ap.add_argument("--anneal-delay-s", type=int, default=900)
    ap.add_argument("--anneal-hours", type=float, default=1.5)
    ap.add_argument("--resume", action="store_true")
    ap.add_argument("--dry-run", action="store_true")
    args = ap.parse_args()

    spec = CHAR_SPECS[args.character]
    save_dir = RUNS_ROOT / spec["slug"] / args.run_name
    init_ckpt = Path(args.init_override) if args.init_override else spec["init"]
    if not args.resume and not init_ckpt.is_file():
        raise FileNotFoundError(f"init checkpoint not found: {init_ckpt}")

    lr_trunk = args.lr_trunk if args.lr_trunk is not None else spec["lr_trunk"]
    lr_value = args.lr_value if args.lr_value is not None else spec["lr_value"]
    forced_p = args.forced_p if args.forced_p is not None else spec["forced_p"]
    ent_end = max(args.max_iters * 65536, 12_000_000)
    forced = {"p": forced_p, "cards": {args.character: spec["forced_cards"]}}
    now = int(time.time())

    cmd = [
        str(PY), "-u", str(LAUNCHER),
        "--save-dir", str(save_dir),
        "--character", args.character,
        "--version", "v0.115.0",
        "--game-mode", "dread",
        "--ascensions", "10",
        "--filled", spec["filled"],
        "--workers", str(args.workers),
        "--n-envs", str(args.n_envs),
        "--serve-groups", "2",
        "--iter-decisions", "65536",
        "--minibatch", "8192",
        "--update-chunk", "1536",
        "--fwd-chunk", "1536",
        "--no-packed-serve",
        "--no-packed-update",
        "--lr-trunk", str(lr_trunk),
        "--lr-value", str(lr_value),
        "--kl-low", "0.004",
        "--kl-high", "0.014",
        "--kl-stop", "0.045",
        "--kl-m-max", str(spec["kl_m_max"]),
        "--anneal-start", str(now + args.anneal_delay_s),
        "--anneal-hours", str(args.anneal_hours),
        "--anneal-drop", "0.80",
        "--kl-freeze-at", str(now + args.anneal_delay_s),
        "--value-only-iters", "4",
        "--lr-warmup-iters", "10",
        "--ent-combat", str(spec["ent_combat"]),
        "--ent-combat-end", str(spec["ent_combat_end"]),
        "--ent-ooc", str(spec["ent_ooc"]),
        "--ent-ooc-end", str(spec["ent_ooc_end"]),
        "--ent-end", str(ent_end),
        "--ema-decays", "0.99,0.996,0.999",
        "--practice-mix", json.dumps(PRACTICE_MIX),
        "--budget-decisions", "200000000",
        "--state-every", "3000000",
        "--full-every", "6000000",
        "--pin-every", "3000000",
        "--slim-every", "3000000",
        "--max-iters", str(args.max_iters),
        "--max-wall-s", str(args.max_wall_s),
        "--seed", str(spec["seed"]),
        "--seed-offset", str(spec["seed_offset"]),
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

    if args.dry_run:
        print("DRY RUN:", " ".join(cmd))
        return 0
    print(f"Launching {args.character} Dread v0.115.0 -> {save_dir}", flush=True)
    return subprocess.run(cmd).returncode


if __name__ == "__main__":
    raise SystemExit(main())
