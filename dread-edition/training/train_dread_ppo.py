"""Single-GPU PPO fine-tuner for SpireNet v2.2 (e.g. FOOL) on real STS2 v0.115.0 Dread Mode.

Loads the full v2.2 checkpoint directly via spire-advisor/server/infer.py (preserving
all Calc5/Calc6/fool_control_v1/class_deck_mech/crystal_mech_v2 modules identically),
collects on-policy complete Dread trajectories from N parallel SpireHost.exe --serve --dread
processes, trains with HL-Gauss 51-bin value loss + PPO + aux heads + EMA, and writes
SpireAdvisor-compatible .pt checkpoints to D:\\SpireNetEval\\runs\\...
"""

from __future__ import annotations

import argparse
import concurrent.futures
import copy
import json
import math
import os
import random
import secrets
import struct
import subprocess
import sys
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

ADVISOR_SERVER = Path(r"E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spire-advisor\server")
VOCAB_DIR = Path(r"E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spire-advisor\vocab")
HOST_EXE = Path(r"E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spirenet\host\out\bin\SpireHost\release\SpireHost.exe")
GAME_DIR = Path(r"D:\SpireNetEval\game")
DOTNET_ROOT = Path(os.environ["USERPROFILE"]) / ".dotnet"

sys.path.insert(0, str(ADVISOR_SERVER))

import numpy as np  # noqa: E402
import torch  # noqa: E402
import torch.nn.functional as F  # noqa: E402
from infer import load_model  # noqa: E402
from spire.model import batch_fast_flags_from_encoded, hl_gauss_probs  # noqa: E402
from spire.proto import Frame, parse_frame  # noqa: E402
from spire.schema import CMD_MAGIC, CmdType, G, Result, SeatCol, Table, ViewMode  # noqa: E402
from spire.tokenize import batch_to  # noqa: E402

SEED_ALPHABET = "0123456789ABCDEFGHJKLMNPQRSTUVWXYZ"
_LEN = struct.Struct("<I")
_RESET = struct.Struct("<11i2I3i")
_STEP_MSG = struct.Struct("<I4i")
_QUIT = struct.Struct("<2i")

# Kind-specific exploration weights inspired by S54-silent-19m-dread-v01140.json.
# Kind ids: 1=MAP, 2=COMBAT, 3=CARD_SELECT, 4=REWARD, 5=CARD_REWARD, 6=EVENT, 7=SHOP, 8=REST
MACRO_HIGH_KINDS = frozenset({5, 7, 8})  # CARD_REWARD, SHOP, REST
MACRO_MID_KINDS = frozenset({1, 6})      # MAP, EVENT
CONF_EXEMPT_KINDS = frozenset({1, 5, 6, 7, 8})  # Never subsample high-leverage macro decisions
UNIFORM_KL_BY_KIND: dict[int, float] = {
    1: 0.001,   # MAP
    2: 0.0005,  # COMBAT
    3: 0.0005,  # CARD_SELECT
    5: 0.003,   # CARD_REWARD
    6: 0.001,   # EVENT
    7: 0.003,   # SHOP
    8: 0.003,   # REST
}


def random_seed_wire(rng: random.Random) -> int:
    x = 0
    for _ in range(12):
        x = x * 34 + rng.randrange(34)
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


def frame_hp_frac(fr: Frame) -> float:
    seats = fr.table(Table.SEATS)
    if seats.shape[0] == 0:
        return 0.0
    hp = max(0, int(seats[0, SeatCol.HP]))
    mhp = max(1, int(seats[0, SeatCol.MAX_HP]))
    return min(1.0, hp / mhp)


@dataclass
class StepRec:
    frame: Frame
    action: int
    logp_old: float
    v_old: float
    bans: tuple[int, ...]
    kind: int
    floor: int
    elites: int
    bosses: int
    in_combat: bool
    hp_frac: float
    n_actions: int
    combats_won: int = 0
    n_legal: int = 1
    step_temp: float = 1.0
    beh_max_p: float = 0.0
    # Filled on episode completion:
    reward: float = 0.0
    ret: float = 0.0
    adv: float = 0.0
    win: float = 0.0
    floors_left: float = 0.0
    hp_post: float = 0.0
    hp_mask: float = 0.0
    ent_coef: float = 0.0022
    uni_kl_coef: float = 0.0
    val_w: float = 1.0


@dataclass
class EpBuf:
    steps: list[StepRec] = field(default_factory=list)
    dom_seen: set[int] = field(default_factory=set)


class WorkerSlot:
    def __init__(self, wid: int, max_decisions: int, stderr_path: Path) -> None:
        self.wid = wid
        self.stderr_f = open(stderr_path, "ab")
        env = os.environ.copy()
        env["DOTNET_ROOT"] = str(DOTNET_ROOT)
        env["SPIREHOST_GAME_DIR"] = str(GAME_DIR)
        env["SPIREHOST_ALLOW_CROSS_VERSION_VOCAB"] = "1"
        # Low-memory GC tuning from spirenet configs/hosts/linux_dread.toml
        env["DOTNET_TC_QuickJit"] = "0"
        env["DOTNET_GCConserveMemory"] = "9"
        env["DOTNET_EnableDiagnostics"] = "0"
        env["DOTNET_PROCESSOR_COUNT"] = "2"
        cmd = [str(HOST_EXE), "--serve", "--dread", "--max-decisions", str(max_decisions)]
        self.proc = subprocess.Popen(
            cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self.stderr_f, env=env, bufsize=0
        )
        self.ep = EpBuf()
        self.tracker: Any = None
        self.frame: Frame | None = None
        self.errors = 0
        self.max_decisions = max_decisions
        self.seed_wire = 0
        self.replay_count = 0

    def send_reset(self, char_id: int, seed_wire: int, reset_flags: int, tracker: Any, replay_count: int = 0) -> None:
        assert self.proc.stdin is not None
        self.ep = EpBuf()
        self.tracker = tracker
        self.errors = 0
        self.seed_wire = seed_wire
        self.replay_count = replay_count
        self.proc.stdin.write(encode_reset(char_id, seed_wire, reset_flags, 10, self.max_decisions))
        self.proc.stdin.flush()

    def send_step(self, step_id: int, action: int) -> None:
        assert self.proc.stdin is not None
        self.proc.stdin.write(encode_step(step_id, action))
        self.proc.stdin.flush()

    def recv(self) -> Frame:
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
                self.ep.dom_seen.add(dom)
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


def finalize_episode(
    ep: EpBuf,
    term: Frame,
    *,
    gamma: float = 1.0,
    lam: float = 0.99,
    macro_micro: bool = True,
    lam_macro: float = 0.99,
    lam_micro: float = 0.95,
    hp_coef: float = 0.1,
    shaping_scale: float = 0.05,
    ent_combat: float = 0.0022,
    ent_macro: float = 0.008,
    ent_macro_high: float = 0.015,
    uniform_kl_scale: float = 1.0,
    seed_wire: int = 0,
    replay_count: int = 0,
) -> tuple[list[StepRec], dict[str, Any]]:
    steps = ep.steps
    won = int(term.result) == int(Result.WIN)
    term_floor = int(term.glob[G.TOTAL_FLOOR])
    term_elites = int(term.glob[G.ELITES_WON])
    term_bosses = int(term.glob[G.BOSSES_WON])
    term_reason = int(term.glob[G.TERMINAL_REASON])
    dom = int(term.glob[G.ACT_DOMINION])
    if dom:
        ep.dom_seen.add(dom)

    if not steps:
        return [], {
            "won": won,
            "floor": term_floor,
            "len": 0,
            "dom_ok": bool(ep.dom_seen),
            "term_reason": term_reason,
            "seed_wire": seed_wire,
            "replay_count": replay_count,
        }

    # Rewards matching S54-silent-19m-dread-v01140.json (shaping_end_scale=0.25 so WIN +1.0 dominates).
    n = len(steps)
    sc = shaping_scale
    for i, s in enumerate(steps):
        if i + 1 < n:
            nx = steps[i + 1]
            df = max(0, nx.floor - s.floor)
            de = max(0, nx.elites - s.elites)
            db = max(0, nx.bosses - s.bosses)
            r = sc * (0.01 * df + 0.02 * de + 0.10 * db + hp_coef * (gamma * nx.hp_frac - s.hp_frac))
        else:
            df = max(0, term_floor - s.floor)
            de = max(0, term_elites - s.elites)
            db = max(0, term_bosses - s.bosses)
            term_r = 1.0 if won else -0.1
            r = sc * (0.01 * df + 0.02 * de + 0.10 * db + hp_coef * (0.0 - s.hp_frac)) + term_r
        s.reward = r
        s.win = 1.0 if won else 0.0
        s.floors_left = max(0.0, float(term_floor - s.floor)) / 50.0
        if s.kind in MACRO_HIGH_KINDS:
            s.ent_coef = ent_macro_high
        elif s.kind in MACRO_MID_KINDS:
            s.ent_coef = ent_macro
        else:
            s.ent_coef = ent_combat
        s.uni_kl_coef = uniform_kl_scale * UNIFORM_KL_BY_KIND.get(s.kind, 0.0)

    # Post-combat HP auxiliary targets.
    i = 0
    while i < n:
        if not steps[i].in_combat:
            i += 1
            continue
        j = i
        while j < n and steps[j].in_combat and steps[j].floor == steps[i].floor and steps[j].combats_won == steps[i].combats_won:
            j += 1
        if j < n:
            hp_post = steps[j].hp_frac
        elif won:
            hp_post = steps[-1].hp_frac
        else:
            hp_post = 0.0
        for k in range(i, j):
            steps[k].hp_post = hp_post
            steps[k].hp_mask = 1.0
        i = j

    # GAE: SpireNet macro/micro semi-MDP credit assignment (rollout.py _gae_stitched)
    # Macro steps form one stream (~80-100 steps/run -> 0.99^80 = 0.45 WIN credit back to Act 1);
    # Combat steps form one local stream per combat (trace stops at post-combat macro V).
    if macro_micro:
        a_mu = s_acc = dist = hv = ha = next_v = 0.0
        have_macro = False
        for t in range(n - 1, -1, -1):
            st = steps[t]
            vt = st.v_old
            rt = st.reward
            delta = rt + gamma * next_v - vt
            same_combat = (
                (t + 1 < n)
                and st.in_combat
                and steps[t + 1].in_combat
                and (st.floor == steps[t + 1].floor)
                and (st.combats_won == steps[t + 1].combats_won)
            )
            a_mu = delta + (gamma * lam_micro * a_mu if same_combat else 0.0)
            if not st.in_combat:
                disc = gamma ** (1.0 + dist)
                a_mac = rt + gamma * s_acc + disc * hv - vt + (disc * lam_macro * ha if have_macro else 0.0)
                st.adv = a_mac
                st.ret = a_mac + vt
                s_acc = dist = 0.0
                hv, ha, have_macro = vt, a_mac, True
            else:
                st.adv = a_mu
                st.ret = a_mu + vt
                s_acc = rt + gamma * s_acc
                dist += 1.0
            next_v = vt
    else:
        gae = 0.0
        for i in range(n - 1, -1, -1):
            v_next = 0.0 if i + 1 == n else steps[i + 1].v_old
            delta = steps[i].reward + gamma * v_next - steps[i].v_old
            gae = delta + gamma * lam * gae
            steps[i].adv = gae
            steps[i].ret = gae + steps[i].v_old

    info = {
        "won": won,
        "floor": term_floor,
        "len": n,
        "dom_ok": bool(ep.dom_seen),
        "term_reason": term_reason,
        "seed_wire": seed_wire,
        "replay_count": replay_count,
    }
    return steps, info


def save_advisor_ckpt(path: Path, raw_extra: dict[str, Any], raw_cfg: dict[str, Any], ema_sd: dict[str, torch.Tensor], counters: dict[str, Any], ret_moments: Any) -> None:
    tmp = path.with_suffix(".pt.tmp")
    torch.save(
        {
            "format": "spirenet-v2-ema",
            "config": raw_cfg,
            "counters": counters,
            "extra": raw_extra,
            "ema": {k: v.detach().cpu() for k, v in ema_sd.items()},
            "ret_moments": ret_moments,
        },
        tmp,
    )
    os.replace(tmp, path)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--init", required=True)
    ap.add_argument("--char", default="FOOL")
    ap.add_argument("--out-dir", required=True)
    ap.add_argument("--workers", type=int, default=24)
    ap.add_argument("--iter-decisions", type=int, default=8192)
    ap.add_argument("--iters", type=int, default=20)
    ap.add_argument("--micro-batch", type=int, default=16)
    ap.add_argument("--accum-steps", type=int, default=16, help="Effective batch = micro_batch * accum_steps")
    ap.add_argument("--epochs", type=int, default=1)
    ap.add_argument("--lr", type=float, default=1.5e-5)
    ap.add_argument("--lr-end", type=float, default=-1.0, help="Cosine anneal target LR (<0 = constant)")
    ap.add_argument("--lr-warmup-iters", type=int, default=5, help="Linear warmup iters for trunk LR after value_only")
    ap.add_argument("--kl-lr-target", type=float, default=0.004, help="Adaptive KL LR brake target (S54=0.004, 0=off)")
    ap.add_argument("--value-only-iters", type=int, default=4)
    ap.add_argument("--clip", type=float, default=0.2)
    ap.add_argument("--vf-coef", type=float, default=0.5)
    ap.add_argument("--aux-win", type=float, default=0.25)
    ap.add_argument("--aux-floors", type=float, default=0.1)
    ap.add_argument("--aux-hp", type=float, default=0.1)
    ap.add_argument("--ent-combat", type=float, default=0.0022)
    ap.add_argument("--ent-macro", type=float, default=0.008)
    ap.add_argument("--ent-macro-high", type=float, default=0.015, help="Entropy coef for CARD_REWARD/SHOP/REST")
    ap.add_argument("--uniform-kl-scale", type=float, default=1.0, help="Scale on S54 uniform_kl_by_kind (0=off)")
    ap.add_argument("--ref-ckpt", default="", help="Frozen reference policy checkpoint for KL anchor (default=--init)")
    ap.add_argument("--ref-kl-combat", type=float, default=0.02, help="KL(pi||pi_ref) weight on combat steps (0=off)")
    ap.add_argument("--ref-kl-ooc", type=float, default=0.004, help="KL(pi||pi_ref) weight on OOC/macro steps (0=off)")
    ap.add_argument("--confident-keep", type=float, default=0.25, help="Keep prob for non-exempt beh_max_p>=tau states (1=all)")
    ap.add_argument("--confident-tau", type=float, default=0.90, help="State-only confidence threshold (max_a pi_beh)")
    ap.add_argument("--hard-replay-prob", type=float, default=0.20, help="PLR Act 2/3 lost-seed replay probability (0=off)")
    ap.add_argument("--hard-min-floor", type=int, default=17, help="Min floor of lost run to enter hard-seed pool")
    ap.add_argument("--hard-max-replays", type=int, default=2, help="Max replays per hard seed")
    ap.add_argument("--hard-pool-max", type=int, default=400, help="Max FIFO size of hard-seed pool")
    ap.add_argument("--target-kl", type=float, default=0.015)
    ap.add_argument("--ema-decay", type=float, default=0.9985)
    ap.add_argument("--shaping-scale", type=float, default=0.05, help="Scale on floor/elite/boss/hp shaping (0.05=WIN focus)")
    ap.add_argument("--gamma", type=float, default=1.0, help="GAE discount (S54 macro_micro=1.0, flat=0.9998)")
    ap.add_argument("--lam-macro", type=float, default=0.99, help="Macro semi-MDP GAE lambda")
    ap.add_argument("--lam-micro", type=float, default=0.95, help="Per-combat micro GAE lambda")
    ap.add_argument("--no-macro-micro", action="store_true", help="Disable SpireNet macro/micro GAE (use flat GAE)")
    ap.add_argument("--temp", type=float, default=1.0, help="OOC sampling temperature")
    ap.add_argument("--combat-temp", type=float, default=0.85, help="Combat sampling temperature (S54=0.85)")
    ap.add_argument("--max-decisions", type=int, default=3000)
    ap.add_argument("--save-every", type=int, default=5)
    ap.add_argument("--seed", type=int, default=20261219)
    ap.add_argument("--resume-state", default="")
    args = ap.parse_args()

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    log_dir = out_dir / "host_logs"
    log_dir.mkdir(exist_ok=True)
    device = torch.device("cuda:0")
    torch.manual_seed(args.seed)
    np.random.seed(args.seed)
    rng = random.Random(args.seed)

    # Preserve exact raw metadata for SpireAdvisor-compatible checkpoint export.
    raw_ck = torch.load(args.init, map_location="cpu", weights_only=True)
    raw_extra = copy.deepcopy(raw_ck["extra"])
    raw_cfg = copy.deepcopy(raw_ck.get("config", {}))
    counters = copy.deepcopy(raw_ck["counters"])
    ret_moments = copy.deepcopy(raw_ck.get("ret_moments"))
    del raw_ck

    m = load_model(args.init, device=device, weights="ema", vocab_dir=VOCAB_DIR)
    net = m.net
    for p in net.parameters():
        p.requires_grad_(True)
    net.train()

    ref_net: torch.nn.Module | None = None
    use_ref_kl = (args.ref_kl_combat > 0.0) or (args.ref_kl_ooc > 0.0)
    if use_ref_kl:
        ref_path = args.ref_ckpt if args.ref_ckpt else args.init
        ref_loaded = load_model(ref_path, device=device, weights="ema", vocab_dir=VOCAB_DIR)
        ref_net = ref_loaded.net
        ref_net.eval()
        for p in ref_net.parameters():
            p.requires_grad_(False)
        print(
            f"[ref-kl] loaded={Path(ref_path).name} combat={args.ref_kl_combat} ooc={args.ref_kl_ooc} "
            f"uni_kl_scale={args.uniform_kl_scale} conf_keep={args.confident_keep}@{args.confident_tau} "
            f"plr={args.hard_replay_prob}(fl>={args.hard_min_floor},max={args.hard_max_replays})",
            flush=True,
        )

    # Maintain shadow EMA in fp32 on CPU (saves VRAM, negligible overhead per iter).
    ema_sd: dict[str, torch.Tensor] = {k: v.detach().float().cpu().clone() for k, v in net.state_dict().items()}
    # Differential LR: gentle trunk LR to preserve 19.9B-sample priors; faster critic/aux LR to recalibrate to Dread.
    head_params = []
    trunk_params = []
    for name, p in net.named_parameters():
        if name.startswith("val_dist.") or name.startswith("value_head.") or name.startswith("aux_head."):
            head_params.append(p)
        else:
            trunk_params.append(p)
    opt = torch.optim.AdamW(
        [
            {"params": trunk_params, "lr": args.lr, "weight_decay": 1e-4},
            {"params": head_params, "lr": args.lr * 6.0, "weight_decay": 1e-4},
        ],
        betas=(0.9, 0.999),
        eps=1e-5,
    )

    # HL-Gauss edges matching checkpoint config (51 bins, -0.5..2.5, sigma=0.05).
    mc = raw_extra["model_config"]
    v_bins = int(mc.get("value_bins", 51))
    v_min = float(mc.get("value_vmin", -0.5))
    v_max = float(mc.get("value_vmax", 2.5))
    v_sigma = float(mc.get("value_sigma", 0.05))
    val_edges = torch.linspace(v_min, v_max, v_bins + 1, device=device, dtype=torch.float32)

    start_iter = 0
    if args.resume_state and Path(args.resume_state).is_file():
        st = torch.load(args.resume_state, map_location="cpu", weights_only=False)
        net.load_state_dict({k: v.to(device) for k, v in st["model"].items()})
        ema_sd = st["ema"]
        opt.load_state_dict(st["opt"])
        counters = st["counters"]
        start_iter = int(st["iter"]) + 1
        print(f"Resumed from {args.resume_state} at iter {start_iter}", flush=True)

    reset_flags = int(m.reset_flags)
    char_id = int(m.vocab.id("character", args.char.upper()))
    n_params = sum(p.numel() for p in net.parameters())
    print(f"[init] {args.char} params={n_params:,} flags={reset_flags} workers={args.workers} init={Path(args.init).name}", flush=True)

    slots = [WorkerSlot(w, max_decisions=args.max_decisions, stderr_path=log_dir / f"w{w}.stderr.log") for w in range(args.workers)]
    metrics_path = out_dir / "metrics.jsonl"

    try:
        with concurrent.futures.ThreadPoolExecutor(max_workers=args.workers) as pool:
            for s in slots:
                s.send_reset(char_id, random_seed_wire(rng), reset_flags, m.make_trackers())
            pending = list(slots)
            ep_infos_window: list[dict[str, Any]] = []
            ep_infos_replay_window: list[dict[str, Any]] = []
            hard_pool: list[tuple[int, int]] = []  # (seed_wire, next_replay_count)
            ready_steps: list[StepRec] = []
            kl_lr_mult = 1.0

            for it in range(start_iter, start_iter + args.iters):
                t_it0 = time.perf_counter()
                net.eval()
                torch.cuda.reset_peak_memory_stats(device)
                roll_dec = 0
                replays_launched = 0
                ep_infos_it: list[dict[str, Any]] = []
                value_only = it < args.value_only_iters

                while len(ready_steps) < args.iter_decisions:
                    list(pool.map(WorkerSlot.recv, pending))
                    live: list[WorkerSlot] = []
                    to_launch: list[WorkerSlot] = []
                    for s in pending:
                        fr = s.frame
                        assert fr is not None
                        if fr.is_obs:
                            live.append(s)
                        else:
                            fin, info = finalize_episode(
                                s.ep,
                                fr,
                                gamma=args.gamma,
                                macro_micro=not args.no_macro_micro,
                                lam_macro=args.lam_macro,
                                lam_micro=args.lam_micro,
                                shaping_scale=args.shaping_scale,
                                ent_combat=args.ent_combat,
                                ent_macro=args.ent_macro,
                                ent_macro_high=args.ent_macro_high,
                                uniform_kl_scale=args.uniform_kl_scale,
                                seed_wire=s.seed_wire,
                                replay_count=s.replay_count,
                            )
                            if info["len"] > 0:
                                ready_steps.extend(fin)
                                ep_infos_it.append(info)
                                if info["replay_count"] == 0:
                                    ep_infos_window.append(info)
                                else:
                                    ep_infos_replay_window.append(info)
                                # PLR: record Act 2/3 failures (bounded by hard_max_replays)
                                if (
                                    args.hard_replay_prob > 0.0
                                    and not info["won"]
                                    and info["floor"] >= args.hard_min_floor
                                    and info["replay_count"] < args.hard_max_replays
                                ):
                                    if len(hard_pool) >= args.hard_pool_max:
                                        hard_pool.pop(0)
                                    hard_pool.append((info["seed_wire"], info["replay_count"] + 1))
                            # Select next seed: fresh or bounded Act 2/3 hard replay (disabled during value_only warmup)
                            if (
                                not value_only
                                and args.hard_replay_prob > 0.0
                                and hard_pool
                                and rng.random() < args.hard_replay_prob
                            ):
                                pick = rng.randrange(len(hard_pool))
                                next_seed, next_rcnt = hard_pool.pop(pick)
                                replays_launched += 1
                            else:
                                next_seed, next_rcnt = random_seed_wire(rng), 0
                            s.send_reset(char_id, next_seed, reset_flags, m.make_trackers(), replay_count=next_rcnt)
                            to_launch.append(s)

                    if live:
                        frames = [s.frame for s in live]
                        assert all(fr is not None for fr in frames)
                        enc = m.tok.encode_batch(frames, sort=False)  # type: ignore[arg-type]
                        samps = enc.samples()
                        bans_list: list[tuple[int, ...]] = []
                        for s, fr, samp in zip(live, frames, samps):
                            assert fr is not None
                            cyc = s.tracker.cycle
                            if cyc is not None:
                                cyc.observe(fr, samp)
                                bans_list.append(tuple(int(b) for b in cyc.active_bans if 0 <= b < fr.n_actions))
                            else:
                                bans_list.append(())
                        batch = m.tok.collate_encoded(enc, 0, len(live))
                        r_flags = batch_fast_flags_from_encoded(enc, 0, len(live), m.tok.layout)
                        with torch.inference_mode(), torch.autocast("cuda", dtype=torch.bfloat16):
                            db = batch_to(batch, device, non_blocking=True)
                            out = net(db, flags=r_flags)
                        lg_all = out["logits"].float().cpu().numpy()
                        v_all = out["value"].float().cpu().numpy()

                        step_args = []
                        for s, fr, lg_row, v_val, bans in zip(live, frames, lg_all, v_all, bans_list):
                            assert fr is not None
                            na = int(fr.n_actions)
                            lg = lg_row[:na].astype(np.float64, copy=True)
                            for bi in bans:
                                lg[bi] = -np.inf
                            if not np.isfinite(lg).any():
                                lg[:] = 0.0
                            in_c = bool(int(fr.glob[G.IN_COMBAT]))
                            stemp = max(1e-3, args.combat_temp if in_c else args.temp)
                            scaled = lg / stemp
                            finite = np.isfinite(scaled)
                            mx = np.max(scaled[finite])
                            ex = np.where(finite, np.exp(scaled - mx), 0.0)
                            probs = ex / ex.sum()
                            beh_max_p = float(np.max(probs))
                            # Sample on-policy action
                            act = int(rng.choices(range(na), weights=probs.tolist(), k=1)[0])
                            logp = float(np.log(max(probs[act], 1e-12)))
                            if s.tracker.cycle is not None:
                                s.tracker.cycle.record(fr, act)
                            n_legal_i = int(np.count_nonzero(finite))
                            s.ep.steps.append(
                                StepRec(
                                    frame=fr,
                                    action=act,
                                    logp_old=logp,
                                    v_old=float(v_val),
                                    bans=bans,
                                    kind=int(fr.glob[G.KIND]),
                                    floor=int(fr.glob[G.TOTAL_FLOOR]),
                                    elites=int(fr.glob[G.ELITES_WON]),
                                    bosses=int(fr.glob[G.BOSSES_WON]),
                                    in_combat=in_c,
                                    hp_frac=frame_hp_frac(fr),
                                    n_actions=na,
                                    combats_won=int(fr.glob[G.COMBATS_WON]),
                                    n_legal=n_legal_i,
                                    step_temp=stemp,
                                    beh_max_p=beh_max_p,
                                )
                            )
                            roll_dec += 1
                            step_args.append((s, int(fr.step_id), act))

                        def _send(arg: tuple[WorkerSlot, int, int]) -> None:
                            arg[0].send_step(arg[1], arg[2])

                        list(pool.map(_send, step_args))
                    pending = live + to_launch

                t_roll = time.perf_counter() - t_it0
                # Use ALL completed steps collected this iteration (strictly on-policy, zero stale overflow!).
                raw_steps = ready_steps
                ready_steps = []
                opt_batch = args.micro_batch * args.accum_steps

                # State-only unbiased confident subsampling (matching S54 confident_keep + ipw_value):
                # Exempt MAP/CARD_REWARD/EVENT/SHOP/REST; subsample trivial combat states (max_a pi_beh >= tau)
                # and apply IPW weight (capped at 4.0) to value/aux losses so the critic stays unbiased.
                if not value_only and args.confident_keep < 1.0:
                    inv_keep = min(4.0, 1.0 / max(args.confident_keep, 1e-3))
                    kept: list[StepRec] = []
                    for s in raw_steps:
                        if s.kind in CONF_EXEMPT_KINDS or s.beh_max_p < args.confident_tau:
                            s.val_w = 1.0
                            kept.append(s)
                        elif rng.random() < args.confident_keep:
                            s.val_w = inv_keep
                            kept.append(s)
                    train_steps = kept if len(kept) >= opt_batch else raw_steps
                    if train_steps is raw_steps:
                        for s in train_steps:
                            s.val_w = 1.0
                else:
                    train_steps = raw_steps
                    for s in train_steps:
                        s.val_w = 1.0

                # Advantage normalization over policy-active steps (n_legal > 1, matching SpireNet)
                pol_advs = np.array([s.adv for s in train_steps if s.n_legal > 1], dtype=np.float32)
                if len(pol_advs) > 1:
                    adv_mean, adv_std = float(pol_advs.mean()), float(pol_advs.std() + 1e-8)
                else:
                    adv_mean, adv_std = 0.0, 1.0
                for s in train_steps:
                    s.adv = (s.adv - adv_mean) / adv_std if s.n_legal > 1 else 0.0

                # PPO Update with cosine LR schedule + combat/OOC sub-batching inside each shuffled
                # optimizer batch (exact same uniform random gradient, while pure-combat sub-batches hit
                # combat_fast flags and avoid padding waste).
                t_upd0 = time.perf_counter()
                net.train()
                for p in trunk_params:
                    p.requires_grad_(not value_only)
                cur_lr = args.lr
                ppo_total = max(1, args.iters - max(0, args.value_only_iters - start_iter))
                ppo_idx = max(0, it - max(start_iter, args.value_only_iters))
                if args.lr_end >= 0.0 and ppo_total > 1 and not value_only:
                    prog = min(1.0, max(0.0, ppo_idx / float(ppo_total - 1)))
                    cur_lr = args.lr_end + 0.5 * (args.lr - args.lr_end) * (1.0 + math.cos(math.pi * prog))
                warmup_frac = 1.0
                if not value_only and args.lr_warmup_iters > 1:
                    warmup_frac = min(1.0, (ppo_idx + 1) / float(args.lr_warmup_iters))
                eff_trunk_lr = 0.0 if value_only else (cur_lr * warmup_frac * kl_lr_mult)
                opt.param_groups[0]["lr"] = eff_trunk_lr
                opt.param_groups[1]["lr"] = cur_lr * 6.0
                order = list(range(len(train_steps)))
                kl_sum = 0.0
                kl_ref_c_sum = 0.0
                kl_ref_o_sum = 0.0
                n_c_mb = 0
                n_o_mb = 0
                mb0_kl: float | None = None
                pi_sum = 0.0
                v_sum = 0.0
                ent_sum = 0.0
                gn_sum = 0.0
                n_mb = 0
                n_opt = 0
                stopped_kl = False

                for ep_i in range(args.epochs):
                    rng.shuffle(order)
                    for blo in range(0, len(order) - opt_batch + 1, opt_batch):
                        bidxs = order[blo : blo + opt_batch]
                        bsteps = [train_steps[i] for i in bidxs]
                        # Partition this uniform random optimizer batch into combat vs non-combat chunks
                        # of size <= micro_batch so combat chunks hit combat_fast cleanly.
                        c_steps = [s for s in bsteps if s.in_combat]
                        o_steps = [s for s in bsteps if not s.in_combat]
                        sub_batches: list[list[StepRec]] = []
                        for grp in (c_steps, o_steps):
                            for slo in range(0, len(grp), args.micro_batch):
                                sub_batches.append(grp[slo : slo + args.micro_batch])

                        opt.zero_grad(set_to_none=True)
                        b_pol = max(1.0, float(sum(1 for s in bsteps if s.n_legal > 1)))
                        b_val_w = max(1e-6, float(sum(s.val_w for s in bsteps)))
                        b_hp_w = max(1.0, float(sum(s.hp_mask * s.val_w for s in bsteps)))
                        for mb in sub_batches:
                            mb_frames = [s.frame for s in mb]
                            enc = m.tok.encode_batch(mb_frames, sort=False)
                            m_flags = batch_fast_flags_from_encoded(enc, 0, len(mb), m.tok.layout)
                            batch = m.tok.collate_encoded(enc, 0, len(mb))
                            with torch.autocast("cuda", dtype=torch.bfloat16):
                                db = batch_to(batch, device, non_blocking=True)
                                out = net(db, flags=m_flags)
                                ref_logits_raw: torch.Tensor | None = None
                                if not value_only and ref_net is not None:
                                    with torch.no_grad():
                                        ref_logits_raw = ref_net(db, flags=m_flags)["logits"]

                            logits = out["logits"].float()
                            ref_logits = ref_logits_raw.float() if ref_logits_raw is not None else None
                            for j, s in enumerate(mb):
                                na = s.n_actions
                                if s.bans:
                                    valid_bans = [bi for bi in s.bans if 0 <= bi < na]
                                    if valid_bans and len(set(valid_bans)) < na:
                                        logits[j, valid_bans] = float("-inf")
                                        if ref_logits is not None:
                                            ref_logits[j, valid_bans] = float("-inf")
                                logits[j, na:] = float("-inf")
                                if ref_logits is not None:
                                    ref_logits[j, na:] = float("-inf")

                            legal = torch.isfinite(logits)
                            stemp_t = torch.tensor([s.step_temp for s in mb], device=device, dtype=torch.float32).unsqueeze(1)
                            logp_beh = F.log_softmax(logits / stemp_t, dim=-1)
                            logp1 = F.log_softmax(logits, dim=-1)
                            safe_logp_beh = torch.where(legal, logp_beh, 0.0)
                            safe_logp1 = torch.where(legal, logp1, 0.0)
                            p1 = torch.where(legal, safe_logp1.exp(), 0.0)
                            probs_beh = torch.where(legal, safe_logp_beh.exp(), 0.0)

                            act_t = torch.tensor([s.action for s in mb], device=device, dtype=torch.long)
                            logp = logp_beh.gather(1, act_t.unsqueeze(1)).squeeze(1)
                            logp_old_t = torch.tensor([s.logp_old for s in mb], device=device, dtype=torch.float32)
                            adv_t = torch.tensor([s.adv for s in mb], device=device, dtype=torch.float32)
                            ret_t = torch.tensor([s.ret for s in mb], device=device, dtype=torch.float32)
                            win_t = torch.tensor([s.win for s in mb], device=device, dtype=torch.float32)
                            fl_t = torch.tensor([s.floors_left for s in mb], device=device, dtype=torch.float32)
                            hp_t = torch.tensor([s.hp_post for s in mb], device=device, dtype=torch.float32)
                            hpm_t = torch.tensor([s.hp_mask for s in mb], device=device, dtype=torch.float32)
                            entc_t = torch.tensor([s.ent_coef for s in mb], device=device, dtype=torch.float32)
                            unikl_t = torch.tensor([s.uni_kl_coef for s in mb], device=device, dtype=torch.float32)
                            valw_t = torch.tensor([s.val_w for s in mb], device=device, dtype=torch.float32)

                            log_ratio = (logp - logp_old_t).clamp(-20.0, 20.0)
                            ratio = log_ratio.exp()
                            approx_kl = ((ratio - 1.0) - log_ratio).mean()
                            surr1 = ratio * adv_t
                            surr2 = ratio.clamp(1.0 - args.clip, 1.0 + args.clip) * adv_t
                            loss_pi_row = -torch.minimum(surr1, surr2)
                            ent = -(probs_beh * safe_logp_beh).sum(-1)

                            # S54 uniform_kl barrier: -mean_{a in legal} log pi(a) (keeps rare good choices alive)
                            n_legal = legal.sum(-1).clamp_min(1.0)
                            uni_ce = -(safe_logp1.sum(-1) / n_legal)

                            # Asymmetric reverse KL(pi || pi_ref) anchor at T=1.0 (NaN-proof masked log-probs)
                            if ref_logits is not None:
                                ref_logp1 = F.log_softmax(ref_logits, dim=-1)
                                safe_ref_logp1 = torch.where(legal, ref_logp1, 0.0)
                                kl_ref_row = (p1 * (safe_logp1 - safe_ref_logp1)).sum(-1)
                                refw_t = torch.tensor(
                                    [args.ref_kl_combat if s.in_combat else args.ref_kl_ooc for s in mb],
                                    device=device,
                                    dtype=torch.float32,
                                )
                                kl_ref_term = kl_ref_row * refw_t
                                with torch.no_grad():
                                    in_c_mask = torch.tensor([s.in_combat for s in mb], device=device, dtype=torch.bool)
                                    nc = int(in_c_mask.sum())
                                    no = len(mb) - nc
                                    if nc > 0:
                                        kl_ref_c_sum += float(kl_ref_row[in_c_mask].sum())
                                        n_c_mb += nc
                                    if no > 0:
                                        kl_ref_o_sum += float(kl_ref_row[~in_c_mask].sum())
                                        n_o_mb += no
                            else:
                                kl_ref_term = torch.zeros_like(loss_pi_row)

                            p_tgt = hl_gauss_probs(ret_t, val_edges, v_min, v_max, v_sigma)
                            ce_v = -(p_tgt * F.log_softmax(out["value_logits"].float(), dim=-1)).sum(-1)
                            bce_win = F.binary_cross_entropy_with_logits(out["pwin_logit"].float(), win_t, reduction="none")
                            mse_fl = (out["floors_pred"].float() - fl_t).square()
                            mse_hp = (out["hp_pred"].float() - hp_t).square()

                            # Exact accumulation over bsteps regardless of combat/OOC sub-batching
                            pm_t = torch.tensor([1.0 if s.n_legal > 1 else 0.0 for s in mb], device=device, dtype=torch.float32)
                            aux_obj = (
                                (args.vf_coef * ce_v + args.aux_win * bce_win + args.aux_floors * mse_fl) * valw_t
                            ).sum() / b_val_w + args.aux_hp * (mse_hp * hpm_t * valw_t).sum() / b_hp_w
                            if value_only:
                                obj = aux_obj
                            else:
                                pol_obj = ((loss_pi_row - ent * entc_t + uni_ce * unikl_t + kl_ref_term) * pm_t).sum() / b_pol
                                obj = pol_obj + aux_obj

                            obj.backward()
                            kl_val = float(approx_kl.detach())
                            if mb0_kl is None:
                                mb0_kl = kl_val
                            kl_sum += kl_val * len(mb)
                            pi_sum += float(loss_pi_row.detach().sum())
                            v_sum += float(ce_v.detach().sum())
                            ent_sum += float(ent.detach().sum())
                            n_mb += len(mb)

                        trainable = head_params if value_only else list(net.parameters())
                        gn = torch.nn.utils.clip_grad_norm_(trainable, 1.0)
                        if math.isfinite(float(gn)):
                            opt.step()
                            gn_sum += float(gn)
                            n_opt += 1
                            d = args.ema_decay
                            with torch.no_grad():
                                for k, v in net.state_dict().items():
                                    if k in ema_sd and v.is_floating_point():
                                        ema_sd[k].mul_(d).add_(v.detach().float().cpu(), alpha=1.0 - d)
                        else:
                            print(f"  [warn] non-finite grad_norm={gn}, skipping step", flush=True)
                        opt.zero_grad(set_to_none=True)
                        if not value_only and (kl_sum / max(1, n_mb)) > args.target_kl * 2.5:
                            stopped_kl = True
                            break
                    if stopped_kl:
                        break

                t_upd = time.perf_counter() - t_upd0
                peak_gb = torch.cuda.max_memory_allocated(device) / (1024**3)
                iter_kl = kl_sum / max(1, n_mb)
                if not value_only and args.kl_lr_target > 0.0:
                    if iter_kl > args.kl_lr_target * 1.5 or stopped_kl:
                        kl_lr_mult = max(0.15, kl_lr_mult * 0.75)
                    elif iter_kl < args.kl_lr_target * 0.5:
                        kl_lr_mult = min(1.0, kl_lr_mult * 1.08)
                counters["updates"] = int(counters.get("updates", 0)) + n_opt
                counters["samples_seen"] = int(counters.get("samples_seen", 0)) + len(raw_steps)
                counters["ema_steps"] = int(counters.get("ema_steps", 0)) + n_opt

                recent = ep_infos_window[-200:]
                wr_rec = sum(1 for e in recent if e["won"]) / max(1, len(recent))
                fl_rec = sum(e["floor"] for e in recent) / max(1, len(recent))
                rep_recent = ep_infos_replay_window[-100:]
                rep_wr = sum(1 for e in rep_recent if e["won"]) / max(1, len(rep_recent)) if rep_recent else 0.0
                dom_ok = sum(1 for e in ep_infos_it if e["dom_ok"])
                rec = {
                    "iter": it,
                    "value_only": value_only,
                    "lr_eff": round(eff_trunk_lr, 8),
                    "kl_mult": round(kl_lr_mult, 3),
                    "roll_dec": roll_dec,
                    "kept_frac": round(len(train_steps) / max(1, len(raw_steps)), 3),
                    "roll_s": round(t_roll, 2),
                    "upd_s": round(t_upd, 2),
                    "dec_per_s": round(roll_dec / max(1e-3, t_roll), 1),
                    "eps_done": len(ep_infos_it),
                    "replays": replays_launched,
                    "hard_pool": len(hard_pool),
                    "dom_ok": f"{dom_ok}/{len(ep_infos_it)}",
                    "wr_recent": round(wr_rec, 4),
                    "fl_recent": round(fl_rec, 2),
                    "rep_wr": round(rep_wr, 4),
                    "mb0_kl": round(0.0 if mb0_kl is None else mb0_kl, 6),
                    "kl": round(iter_kl, 6),
                    "kl_ref_c": round(kl_ref_c_sum / max(1, n_c_mb), 5),
                    "kl_ref_o": round(kl_ref_o_sum / max(1, n_o_mb), 5),
                    "loss_pi": round(pi_sum / max(1, n_mb), 4),
                    "loss_v": round(v_sum / max(1, n_mb), 4),
                    "ent": round(ent_sum / max(1, n_mb), 4),
                    "gn": round(gn_sum / max(1, n_opt), 3),
                    "vram_gb": round(peak_gb, 2),
                    "opt_steps": n_opt,
                    "stopped_kl": stopped_kl,
                }
                print(json.dumps(rec), flush=True)
                with open(metrics_path, "a", encoding="utf-8") as mf:
                    mf.write(json.dumps(rec) + "\n")

                if (it + 1) % args.save_every == 0 or (it + 1) == start_iter + args.iters:
                    ckpt_out = out_dir / f"{args.char}-dread-it{it+1:04d}-ema.pt"
                    save_advisor_ckpt(ckpt_out, raw_extra, raw_cfg, ema_sd, counters, ret_moments)
                    torch.save(
                        {"iter": it, "model": {k: v.detach().cpu() for k, v in net.state_dict().items()},
                         "ema": ema_sd, "opt": opt.state_dict(), "counters": counters},
                        out_dir / "train_state.pt",
                    )
                    print(f"[saved] {ckpt_out.name}", flush=True)
    finally:
        for s in slots:
            s.close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
