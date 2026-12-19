"""Clean Windows launcher for ppo.e2e.learner on single GPU (RTX 4070 Ti)."""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
from pathlib import Path

ROOT = Path(r"E:\WorkSpace\STS2-AI-Advisor\STS2-AI-Advisor")
PYCLI = ROOT / "upstream" / "spire-mentor" / "sts2-pycli"
PY = PYCLI / ".venv" / "Scripts" / "python.exe"


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--save-dir", required=True)
    ap.add_argument("--init", default="")
    ap.add_argument("--resume", default="")
    ap.add_argument("--character", default="Fool")
    ap.add_argument("--version", default="v0.114.0")
    ap.add_argument("--game-mode", default="standard", choices=["standard", "dread", "blitz"])
    ap.add_argument("--ascensions", default="", help="Optional comma-separated ascension pool, e.g. 10,10,10,10,0,3,6")
    ap.add_argument("--filled", default="WP-ENG-1,chars,content-prior,fool")
    ap.add_argument("--workers", type=int, default=12)
    ap.add_argument("--n-envs", type=int, default=32)
    ap.add_argument("--iter-decisions", type=int, default=65536)
    ap.add_argument("--minibatch", type=int, default=4096)
    ap.add_argument("--update-chunk", type=int, default=1024)
    ap.add_argument("--fwd-chunk", type=int, default=1024)
    ap.add_argument("--max-iters", type=int, default=3)
    ap.add_argument("--max-wall-s", type=float, default=0.0)
    ap.add_argument("--state-every", type=int, default=500_000)
    ap.add_argument("--pin-every", type=int, default=2_000_000)
    ap.add_argument("--full-every", type=int, default=0, help="0 = max(state_every*2, 1M)")
    ap.add_argument("--slim-every", type=int, default=0, help="0 = max(state_every, 500k)")
    ap.add_argument("--budget-decisions", type=int, default=800_000_000)
    ap.add_argument("--lr-trunk", type=float, default=5e-5)
    ap.add_argument("--lr-value", type=float, default=1.5e-4)
    ap.add_argument("--lr-input", type=float, default=None)
    ap.add_argument("--kl-low", type=float, default=0.005)
    ap.add_argument("--kl-high", type=float, default=0.02)
    ap.add_argument("--kl-stop", type=float, default=0.06)
    ap.add_argument("--kl-m-max", type=float, default=1.0)
    ap.add_argument("--anneal-start", type=float, default=1893456000.0)
    ap.add_argument("--anneal-hours", type=float, default=24.0)
    ap.add_argument("--anneal-drop", type=float, default=0.7)
    ap.add_argument("--kl-freeze-at", type=float, default=1893456000.0)
    ap.add_argument("--floor-coef", type=float, default=0.0)
    ap.add_argument("--floor-ramp", type=int, default=2_000_000)
    ap.add_argument("--value-only-iters", type=int, default=2)
    ap.add_argument("--lr-warmup-iters", type=int, default=5)
    ap.add_argument("--ent-combat", type=float, default=0.003)
    ap.add_argument("--ent-combat-end", type=float, default=-1.0, help="<0 uses --ent-combat")
    ap.add_argument("--ent-ooc", type=float, default=0.006)
    ap.add_argument("--ent-ooc-end", type=float, default=-1.0, help="<0 uses --ent-ooc")
    ap.add_argument("--ent-end", type=int, default=4_000_000_000)
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--seed-offset", type=int, default=0)
    ap.add_argument("--serve-groups", type=int, default=4)
    ap.add_argument("--practice", action="store_true", default=True)
    ap.add_argument("--no-practice", dest="practice", action="store_false")
    ap.add_argument("--practice-mix", default="", help="Optional JSON dict for --practice-mix")
    ap.add_argument("--forced", default="", help="Optional JSON dict for --forced (GH #1541)")
    ap.add_argument("--ema-decays", default="0.99,0.996")
    ap.add_argument("--packed-serve", action="store_true", default=False)
    ap.add_argument("--no-packed-serve", dest="packed_serve", action="store_false")
    ap.add_argument("--packed-update", action="store_true", default=False)
    ap.add_argument("--no-packed-update", dest="packed_update", action="store_false")
    args = ap.parse_args()

    save_dir = Path(args.save_dir)
    save_dir.mkdir(parents=True, exist_ok=True)

    filled = [s.strip() for s in args.filled.split(",") if s.strip()]
    ent_c_end = args.ent_combat if args.ent_combat_end < 0 else args.ent_combat_end
    ent_o_end = args.ent_ooc if args.ent_ooc_end < 0 else args.ent_ooc_end
    sched = {
        "lr_trunk": args.lr_trunk,
        "lr_value": args.lr_value,
        "lr_hold_decisions": 0,
        "value_only_iters": args.value_only_iters,
        "lr_warmup_iters": args.lr_warmup_iters,
        "u0_end": 1,
        "ks_end": 2,
        "ent_combat": [args.ent_combat, ent_c_end],
        "ent_ooc": [args.ent_ooc, ent_o_end],
        "ent_end": args.ent_end,
        "kl_low": args.kl_low,
        "kl_high": args.kl_high,
        "kl_stop": args.kl_stop,
        "kl_m_max": args.kl_m_max,
        "floor_coef": args.floor_coef,
        "floor_start": 1 if args.floor_coef > 0 else 0,
        "floor_ramp": args.floor_ramp,
        "anneal_start": args.anneal_start,
        "anneal_hours": args.anneal_hours,
        "anneal_drop": args.anneal_drop,
        "kl_freeze_at": args.kl_freeze_at,
        "budget_decisions": args.budget_decisions,
    }
    if args.lr_input is not None:
        sched["lr_input"] = args.lr_input

    cmd = [
        str(PY),
        "-u",
        "-m",
        "ppo.e2e.learner",
        "train",
        "--save-dir",
        str(save_dir),
        "--sampler-seed-offset",
        str(args.seed_offset),
        "--seed",
        str(args.seed),
        "--character",
        args.character,
        "--filled",
        json.dumps(filled),
        "--rust-env",
        "true",
        "--pipe-reader",
        "false",
        "--infer-device",
        "cuda:0",
        "--update-devices",
        "cuda:0",
        "--updater",
        "local",
        "--bf16",
        "true",
        "--serve-groups",
        str(args.serve_groups),
        "--ema-decays",
        json.dumps([float(x) for x in args.ema_decays.split(",") if x.strip()]),
        "--packed-serve",
        "true" if args.packed_serve else "false",
        "--compile-serve",
        "false",
        "--packed-prepass",
        "false",
        "--packed-update",
        "true" if args.packed_update else "false",
        "--prepass-reuse",
        "true",
        "--workers",
        str(args.workers),
        "--n-envs",
        str(args.n_envs),
        "--iter-decisions",
        str(args.iter_decisions),
        "--minibatch",
        str(args.minibatch),
        "--update-chunk",
        str(args.update_chunk),
        "--fwd-chunk",
        str(args.fwd_chunk),
        "--action-logs",
        "false",
        "--eval-cmd",
        "",
        "--max-iters",
        str(args.max_iters),
        "--max-wall-s",
        str(args.max_wall_s),
        "--state-every",
        str(args.state_every),
        "--pin-every",
        str(args.pin_every),
        "--full-every",
        str(args.full_every if args.full_every > 0 else max(args.state_every * 2, 1_000_000)),
        "--slim-every",
        str(args.slim_every if args.slim_every > 0 else max(args.state_every, 500_000)),
        "--sched",
        json.dumps(sched),
    ]
    if not args.practice:
        cmd.extend(["--practice", "false"])
    elif args.practice_mix:
        cmd.extend(["--practice-mix", args.practice_mix])
    if args.forced:
        cmd.extend(["--forced", args.forced])
    if args.resume:
        cmd.extend(["--resume", args.resume])
    elif args.init:
        cmd.extend(["--init", args.init])

    env = os.environ.copy()
    env["PYTHONPATH"] = str(PYCLI / "python")
    env["STS2_E2E_GAME_VERSION"] = args.version
    env["STS2_GAME_VERSION"] = args.version
    env["STS2_E2E_GAME_MODE"] = args.game_mode
    env["STS2_E2E_CHARACTER"] = args.character
    env["STS2_E2E_CHARS"] = "1"
    if args.ascensions:
        env["STS2_E2E_ASCENSIONS"] = args.ascensions
    if "ooc-potion" in filled:
        env["STS2_E2E_OOC_POTION"] = "1"
    if "deck-select" in filled:
        env["STS2_E2E_DECK_SELECT"] = "1"
    if "#1069" in filled or "reward-screen" in filled:
        env["STS2_E2E_REWARD_SCREEN"] = "1"
    env["PYTHONUTF8"] = "1"

    print("Launching:", " ".join(cmd[:12]), "...", flush=True)
    proc = subprocess.run(cmd, cwd=str(PYCLI), env=env)
    return proc.returncode


if __name__ == "__main__":
    raise SystemExit(main())
