"""Fast batched zero-shot Dread Mode evaluator for SpireNet v2.2 on STS2 v0.115.0.

Runs N parallel SpireHost.exe --serve --dread subprocesses and feeds all ready OBS
frames into one bf16 batched LoadedModel.forward_batch_with_trunk call per step,
maintaining per-episode CycleBan / PublicHistory / RemovalRule trackers identically
to AdvisorEngine.
"""

from __future__ import annotations

import argparse
import concurrent.futures
import json
import os
import struct
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

ADVISOR_SERVER = Path(r"E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spire-advisor\server")
VOCAB_DIR = Path(r"E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spire-advisor\vocab")
PANELS_DIR = Path(r"E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spirenet\eval\panels")
HOST_EXE = Path(r"E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spirenet\host\out\bin\SpireHost\release\SpireHost.exe")
GAME_DIR = Path(r"D:\SpireNetEval\game")
MODELS_DIR = Path(r"D:\SpireNetEval\models")
DOTNET_ROOT = Path(os.environ["USERPROFILE"]) / ".dotnet"

sys.path.insert(0, str(ADVISOR_SERVER))

import numpy as np  # noqa: E402
import torch  # noqa: E402
from infer import load_model  # noqa: E402
from spire.proto import parse_frame  # noqa: E402
from spire.schema import CMD_MAGIC, CmdType, G, Result, ViewMode  # noqa: E402

SEED_ALPHABET = "0123456789ABCDEFGHJKLMNPQRSTUVWXYZ"
_SEED_INDEX = {c: i for i, c in enumerate(SEED_ALPHABET)}

_LEN = struct.Struct("<I")
_RESET = struct.Struct("<11i2I3i")
_STEP_MSG = struct.Struct("<I4i")
_QUIT = struct.Struct("<2i")

CHAR_CKPTS = {
    "IRONCLAD": "IRONCLAD-s49r4-h18-v97070-ema.pt",
    "SILENT": "SILENT-s59r4-h18-v244774-ema.pt",
    "DEFECT": "DEFECT-s48d12-h15-v104813-ema.pt",
    "REGENT": "REGENT-s58r4-h15-v64618-ema.pt",
    "NECROBINDER": "NECROBINDER-s50r4-h12-v107696-ema.pt",
    "FOOL": "FOOL-s44fr4-h15-v255133-ema.pt",
}


def seed_to_wire(seed: str) -> int:
    s = seed.upper().replace("O", "0").replace("I", "1").strip()
    x = 0
    for c in s:
        x = x * len(SEED_ALPHABET) + _SEED_INDEX[c]
    return x


def encode_reset(char_id: int, seed_wire: int, reset_flags: int, asc: int = 10, max_decisions: int = 4000) -> bytes:
    payload = _RESET.pack(
        CMD_MAGIC, int(CmdType.RESET), 1, int(ViewMode.TEAM), -1, asc,
        char_id, 0, 0, 0, 1, seed_wire & 0xFFFFFFFF, seed_wire >> 32,
        reset_flags, max_decisions, 0,
    )
    return _LEN.pack(len(payload)) + payload


def encode_step(step_id: int, action_index: int) -> bytes:
    return _STEP_MSG.pack(16, CMD_MAGIC, int(CmdType.STEP), step_id, action_index)


def encode_quit() -> bytes:
    payload = _QUIT.pack(CMD_MAGIC, int(CmdType.QUIT))
    return _LEN.pack(len(payload)) + payload


def read_exact(stream: Any, n: int) -> bytes:
    buf = bytearray(n)
    mv = memoryview(buf)
    got = 0
    while got < n:
        k = stream.readinto(mv[got:])
        if not k:
            raise EOFError(f"SpireHost EOF after {got}/{n} bytes")
        got += k
    return bytes(buf)


def read_msg(stream: Any) -> bytes:
    (length,) = _LEN.unpack(read_exact(stream, 4))
    if length <= 0 or length > 64 * 1024 * 1024:
        raise ValueError(f"bad frame length {length}")
    return read_exact(stream, length)


class Slot:
    def __init__(self, wid: int, dread: bool, max_decisions: int, stderr_path: Path) -> None:
        self.wid = wid
        self.stderr_f = open(stderr_path, "ab")
        env = os.environ.copy()
        env["DOTNET_ROOT"] = str(DOTNET_ROOT)
        env["SPIREHOST_GAME_DIR"] = str(GAME_DIR)
        env["SPIREHOST_ALLOW_CROSS_VERSION_VOCAB"] = "1"
        env["DOTNET_TC_QuickJit"] = "0"
        env["DOTNET_GCConserveMemory"] = "9"
        env["DOTNET_EnableDiagnostics"] = "0"
        env["DOTNET_PROCESSOR_COUNT"] = "2"
        cmd = [str(HOST_EXE), "--serve", "--max-decisions", str(max_decisions)]
        if dread:
            cmd.append("--dread")
        self.proc = subprocess.Popen(
            cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self.stderr_f, env=env, bufsize=0
        )
        self.seed = ""
        self.frame: Any = None
        self.state: Any = None
        self.decisions = 0
        self.errors = 0
        self.dom_seen: set[int] = set()
        self.active = False

    def send_reset(self, char_id: int, seed_str: str, reset_flags: int, max_decisions: int, tracker: Any) -> None:
        assert self.proc.stdin is not None
        self.seed = seed_str
        self.state = tracker
        self.decisions = 0
        self.errors = 0
        self.dom_seen = set()
        self.proc.stdin.write(encode_reset(char_id, seed_to_wire(seed_str), reset_flags, 10, max_decisions))
        self.proc.stdin.flush()
        self.active = True

    def send_step(self, step_id: int, action: int) -> None:
        assert self.proc.stdin is not None
        self.proc.stdin.write(encode_step(step_id, action))
        self.proc.stdin.flush()

    def recv(self) -> Any:
        assert self.proc.stdout is not None
        raw = read_msg(self.proc.stdout)
        fr = parse_frame(raw)
        if fr.msg_type == 3:
            self.errors += 1
            raw = read_msg(self.proc.stdout)
            fr = parse_frame(raw)
        self.frame = fr
        if fr.is_obs:
            dom = int(fr.glob[G.ACT_DOMINION])
            if dom:
                self.dom_seen.add(dom)
        return fr

    def close(self) -> None:
        try:
            if self.proc.poll() is None and self.proc.stdin is not None:
                self.proc.stdin.write(encode_quit())
                self.proc.stdin.flush()
                self.proc.wait(timeout=5)
        except Exception:
            self.proc.kill()
        finally:
            self.stderr_f.close()


def eval_character(
    char_name: str, n_episodes: int, workers: int, dread: bool, max_decisions: int, out_dir: Path, seed_offset: int, ckpt_override: str = ""
) -> dict[str, Any]:
    ckpt_path = Path(ckpt_override) if ckpt_override else (MODELS_DIR / CHAR_CKPTS[char_name])
    panel_path = PANELS_DIR / f"{char_name}-a10-dread1000.json"
    seeds = json.loads(panel_path.read_text(encoding="utf-8"))["seeds"][seed_offset : seed_offset + n_episodes]

    m = load_model(ckpt_path, device=torch.device("cuda:0"), weights="ema", vocab_dir=VOCAB_DIR)
    reset_flags = int(m.reset_flags)
    char_id = int(m.vocab.id("character", char_name))
    log_dir = out_dir / "logs"
    log_dir.mkdir(parents=True, exist_ok=True)
    n_workers = min(workers, len(seeds))
    slots = [Slot(w, dread=dread, max_decisions=max_decisions, stderr_path=log_dir / f"{char_name}_w{w}.stderr.log") for w in range(n_workers)]
    print(f"[{char_name}] loaded {ckpt_path.name} flags={reset_flags} dread={dread} n={len(seeds)} workers={n_workers}", flush=True)

    next_idx = 0
    results: list[dict[str, Any]] = []
    total_dec = 0
    gpu_s = 0.0
    t_start = time.perf_counter()

    def harvest_terminal(s: Slot) -> None:
        fr = s.frame
        dom = int(fr.glob[G.ACT_DOMINION])
        if dom:
            s.dom_seen.add(dom)
        results.append({
            "seed": s.seed,
            "won": int(fr.result) == int(Result.WIN),
            "floor": int(fr.glob[G.TOTAL_FLOOR]),
            "act": int(fr.glob[G.ACT_INDEX]),
            "decisions": s.decisions,
            "errors": s.errors,
            "term_reason": int(fr.glob[49]),
            "dom_seen": sorted(s.dom_seen),
        })
        s.active = False

    def launch_next(s: Slot) -> bool:
        nonlocal next_idx
        if next_idx >= len(seeds):
            return False
        seed_str = seeds[next_idx]
        next_idx += 1
        s.send_reset(char_id, seed_str, reset_flags, max_decisions, m.make_trackers())
        return True

    try:
        with concurrent.futures.ThreadPoolExecutor(max_workers=n_workers) as pool:
            pending = [s for s in slots if launch_next(s)]
            while pending:
                # Receive replies from all workers in parallel
                list(pool.map(Slot.recv, pending))
                live: list[Slot] = []
                to_launch: list[Slot] = []
                for s in pending:
                    if s.frame.is_obs:
                        live.append(s)
                    else:
                        harvest_terminal(s)
                        if launch_next(s):
                            to_launch.append(s)

                if live:
                    frames = [s.frame for s in live]
                    states = [s.state for s in live]
                    tg0 = time.perf_counter()
                    acts, logits_list, _pw, _g, samps = m.forward_batch_with_trunk(
                        frames, states, want_g=False, use_bf16=True, mutate_states=True,
                        chunk_size=len(frames), return_samples=True,
                    )
                    gpu_s += time.perf_counter() - tg0
                    # Apply CycleBan + RemovalRule faithfully, then record & step in parallel
                    step_args = []
                    for s, fr, lg, samp, raw_act in zip(live, frames, logits_list, samps, acts):
                        cyc = s.state.cycle
                        hist = s.state.history
                        chosen = raw_act
                        if cyc is not None:
                            if cyc.rule_row is not None and 0 <= cyc.rule_row < fr.n_actions:
                                chosen = int(cyc.rule_row)
                            elif cyc.active_bans:
                                legal = np.ones(fr.n_actions, dtype=bool)
                                for bi in cyc.active_bans:
                                    if 0 <= bi < fr.n_actions:
                                        legal[bi] = False
                                if legal.any():
                                    chosen = int(np.argmax(np.where(legal, lg, -np.inf)))
                        if hist is not None:
                            hist.record(fr, samp, chosen)
                        if cyc is not None:
                            cyc.record(fr, chosen)
                        s.decisions += 1
                        total_dec += 1
                        step_args.append((s, int(fr.step_id), chosen))

                    def _send(arg: tuple[Slot, int, int]) -> None:
                        arg[0].send_step(arg[1], arg[2])

                    list(pool.map(_send, step_args))

                pending = live + to_launch

                if total_dec and (len(results) in (5, 25, 50, 75, 100) or (len(results) % 25 == 0 and len(results) > 0)):
                    pass
                # Periodic progress print every ~10s of wall time
                if len(results) == len(seeds) or (total_dec % 5000 < len(live) and total_dec > 0):
                    wall = time.perf_counter() - t_start
                    done = len(results)
                    if done > 0:
                        wins = sum(1 for r in results if r["won"])
                        print(
                            f"  [{char_name}] {done}/{len(seeds)} WR={wins/done*100:.1f}% ({wins}/{done}) "
                            f"floor={sum(r['floor'] for r in results)/done:.1f} "
                            f"dec={sum(r['decisions'] for r in results)/done:.1f} "
                            f"rate={total_dec/wall:.1f}dec/s gpu={gpu_s:.1f}s wall={wall:.1f}s",
                            flush=True,
                        )
                    else:
                        print(f"  [{char_name}] active={len(pending)} dec={total_dec} rate={total_dec/wall:.1f}dec/s wall={wall:.1f}s", flush=True)
    finally:
        for s in slots:
            s.close()

    wall = time.perf_counter() - t_start
    n = len(results)
    wins = sum(1 for r in results if r["won"])
    dom_ok = sum(1 for r in results if r["dom_seen"])
    errs = sum(r["errors"] for r in results)
    summary = {
        "character": char_name,
        "checkpoint": ckpt_path.name,
        "game_version": "v0.115.0",
        "dread": dread,
        "reset_flags": reset_flags,
        "seed_offset": seed_offset,
        "episodes": n,
        "wins": wins,
        "win_rate": wins / n if n else 0.0,
        "avg_floor": sum(r["floor"] for r in results) / n if n else 0.0,
        "avg_decisions": sum(r["decisions"] for r in results) / n if n else 0.0,
        "dominion_confirmed_episodes": dom_ok,
        "protocol_errors": errs,
        "total_decisions": total_dec,
        "dec_per_s": total_dec / wall if wall else 0.0,
        "gpu_s": gpu_s,
        "wall_s": wall,
        "episodes_detail": results,
    }
    out_file = out_dir / f"{char_name}_{'dread' if dread else 'std'}_{n}.json"
    out_file.write_text(json.dumps(summary, indent=2), encoding="utf-8")
    del m
    torch.cuda.empty_cache()
    return {k: v for k, v in summary.items() if k != "episodes_detail"}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--chars", default="FOOL,NECROBINDER,SILENT,REGENT,DEFECT,IRONCLAD")
    ap.add_argument("--episodes", type=int, default=100)
    ap.add_argument("--workers", type=int, default=20)
    ap.add_argument("--seed-offset", type=int, default=0)
    ap.add_argument("--ckpt", default="")
    ap.add_argument("--max-decisions", type=int, default=4000)
    ap.add_argument("--std", action="store_true")
    ap.add_argument("--out-dir", default=r"D:\SpireNetEval\results")
    args = ap.parse_args()

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    dread = not args.std
    summaries = []
    for ch in [c.strip().upper() for c in args.chars.split(",") if c.strip()]:
        summaries.append(eval_character(ch, args.episodes, args.workers, dread, args.max_decisions, out_dir, args.seed_offset, ckpt_override=args.ckpt))
    print("\n=== SUMMARY ===", flush=True)
    for s in summaries:
        print(
            f"{s['character']:12s} WR={s['win_rate']*100:5.1f}% ({s['wins']:3d}/{s['episodes']}) "
            f"floor={s['avg_floor']:4.1f} dec={s['avg_decisions']:5.1f} "
            f"dom_ok={s['dominion_confirmed_episodes']}/{s['episodes']} err={s['protocol_errors']} "
            f"rate={s['dec_per_s']:.1f}dec/s wall={s['wall_s']:.1f}s",
            flush=True,
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
