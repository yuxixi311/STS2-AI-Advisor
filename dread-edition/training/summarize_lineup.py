"""Summarize 200-300 seed Dread A10 benchmarks and compute exact fixed cyclic rotation rankings."""

from __future__ import annotations

import json
import math
from pathlib import Path
from typing import Any


def wilson(k: int, n: int, z: float = 1.96) -> tuple[float, float]:
    p = k / n
    den = 1.0 + z * z / n
    c = (p + z * z / (2.0 * n)) / den
    h = z * math.sqrt((p * (1.0 - p) + z * z / (4.0 * n)) / n) / den
    return max(0.0, c - h), min(1.0, c + h)


def load_eps(paths: list[str]) -> list[dict[str, Any]]:
    eps: list[dict[str, Any]] = []
    seen: set[str] = set()
    for p in paths:
        d = json.loads(Path(p).read_text(encoding="utf-8"))
        for e in d["episodes_detail"]:
            sd = e["seed"]
            assert sd not in seen, f"duplicate seed {sd} in {p}"
            seen.add(sd)
            eps.append(e)
    return eps


ORDER = ["IRONCLAD", "SILENT", "REGENT", "NECROBINDER", "DEFECT", "FOOL"]

SOURCES: dict[str, tuple[list[str], str, str]] = {
    "IRONCLAD": (
        [
            r"D:\SpireNetEval\results_50\IRONCLAD_dread_50.json",
            r"D:\SpireNetEval\eval_base_200\ironclad_50_199\IRONCLAD_dread_150.json",
        ],
        r"D:\SpireNetEval\models\IRONCLAD-s49r4-h18-v97070-ema.pt",
        "SpireNet v2.2 zero-shot baseline",
    ),
    "SILENT": (
        [
            r"D:\SpireNetEval\results_50\SILENT_dread_50.json",
            r"D:\SpireNetEval\eval_silent_200\base_50_199\SILENT_dread_150.json",
        ],
        r"D:\SpireNetEval\models\SILENT-s59r4-h18-v244774-ema.pt",
        "SpireNet v2.2 zero-shot baseline (r1 it0040 79/200 tie, not promoted)",
    ),
    "REGENT": (
        [
            r"D:\SpireNetEval\results_50\REGENT_dread_50.json",
            r"D:\SpireNetEval\eval_base_200\regent_50_199\REGENT_dread_150.json",
        ],
        r"D:\SpireNetEval\models\REGENT-s58r4-h15-v64618-ema.pt",
        "SpireNet v2.2 zero-shot baseline",
    ),
    "NECROBINDER": (
        [
            r"D:\SpireNetEval\eval_necro_r3_200\it0042\NECROBINDER_dread_200.json",
            r"D:\SpireNetEval\eval_necro_blind100\r3_it0042\NECROBINDER_dread_100.json",
        ],
        r"D:\SpireNetEval\runs\necro_dread_r3\NECROBINDER-dread-it0042-ema.pt",
        "fine-tuned (r2 ref-KL + r3 macro_micro GAE + shaping=0.05 + Act2/3 PLR; +3.0pp / +1.84 fl vs 77/300 base)",
    ),
    "DEFECT": (
        [
            r"D:\SpireNetEval\results_50\DEFECT_dread_50.json",
            r"D:\SpireNetEval\eval_base_200\defect_50_199\DEFECT_dread_150.json",
        ],
        r"D:\SpireNetEval\models\DEFECT-s48d12-h15-v104813-ema.pt",
        "SpireNet v2.2 zero-shot baseline",
    ),
    "FOOL": (
        [r"D:\SpireNetEval\eval_fool_r2_300\FOOL_dread_300.json"],
        r"D:\SpireNetEval\runs\fool_dread_r2\FOOL-dread-it0035-ema.pt",
        "fine-tuned (r1 1M + r2 0.9M S54 recipe; +4.3pp / +3.25 fl vs 76/300 base)",
    ),
}


def main() -> int:
    stats: dict[str, dict[str, Any]] = {}
    print("=== 6-ROLE DREAD A10 (v0.115.0, 200-300 SEEDS EACH) ===")
    for ch in ORDER:
        paths, ckpt, src = SOURCES[ch]
        eps = load_eps(paths)
        n = len(eps)
        w = sum(1 for e in eps if e["won"])
        p = w / n
        lo, hi = wilson(w, n)
        fl = sum(e["floor"] for e in eps) / n
        dec = sum(e["decisions"] for e in eps) / n
        dec_win = sum(e["decisions"] for e in eps if e["won"]) / max(1, w)
        dec_loss = sum(e["decisions"] for e in eps if not e["won"]) / max(1, n - w)
        losses = [e for e in eps if not e["won"]]
        d_act1 = sum(1 for e in losses if e["act"] == 0)
        d_act2 = sum(1 for e in losses if e["act"] == 1)
        d_act3 = sum(1 for e in losses if e["act"] >= 2)
        d_fl_ge17 = sum(1 for e in losses if e["floor"] >= 17)
        dom_ok = sum(1 for e in eps if e["dom_seen"])
        errs = sum(e["errors"] for e in eps)
        mult5 = (p + 0.05) / p
        stats[ch] = {
            "path": ckpt,
            "source": src,
            "eval_n": n,
            "wins": w,
            "win_rate": round(p, 4),
            "wilson_95": [round(lo, 4), round(hi, 4)],
            "avg_floor": round(fl, 2),
            "avg_dec": round(dec, 1),
            "dec_win": round(dec_win, 1),
            "dec_loss": round(dec_loss, 1),
            "losses_by_act": [d_act1, d_act2, d_act3],
            "losses_fl_ge17": d_fl_ge17,
            "mult_plus5pp": round(mult5, 3),
        }
        print(
            f"{ch:12s} {w:3d}/{n:3d} = {p*100:5.1f}% (95%CI {lo*100:4.1f}-{hi*100:4.1f}%) "
            f"fl={fl:4.1f} dec={dec:5.1f} dom={dom_ok}/{n} err={errs} | "
            f"deaths A1/A2/A3={d_act1:2d}/{d_act2:2d}/{d_act3:2d} (fl>=17:{d_fl_ge17:3d}) | +5pp->x{mult5:.3f}"
        )

    P = 1.0
    for ch in ORDER:
        P *= stats[ch]["wins"] / stats[ch]["eval_n"]
    print(f"\n6-role streak P = {P:.7f} (1 in {1.0 / P:.1f})")

    print("\n=== FIXED CYCLIC RIGHTWARD ROTATION (IRONCLAD->SILENT->REGENT->NECROBINDER->DEFECT->FOOL) ===")
    rot_table = []
    for s in range(6):
        er_att = 0.0
        ed_att = 0.0
        pref = 1.0
        seq = []
        for k in range(6):
            ch = ORDER[(s + k) % 6]
            seq.append(ch)
            er_att += pref
            ed_att += pref * stats[ch]["avg_dec"]
            pref *= stats[ch]["wins"] / stats[ch]["eval_n"]
        er = er_att / P
        ed = ed_att / P
        rot_table.append((er, ed, ORDER[s], seq))

    rot_table.sort()
    for rank, (er, ed, start_ch, seq) in enumerate(rot_table, 1):
        tag = "->".join(c[:2] for c in seq)
        print(f"#{rank} Start={start_ch:12s} E[runs]={er:6.1f}  E[dec]={ed/1000:6.1f}k  seq={tag}")

    # Also compute true expected decisions using win vs loss decision length (exact!)
    print("\n=== EXACT E[DECISIONS] ACCOUNTING FOR WIN vs LOSS RUN LENGTHS ===")
    rot_exact = []
    for s in range(6):
        ed_att = 0.0
        er_att = 0.0
        pref = 1.0
        for k in range(6):
            ch = ORDER[(s + k) % 6]
            p_ch = stats[ch]["wins"] / stats[ch]["eval_n"]
            er_att += pref
            ed_att += pref * (p_ch * stats[ch]["dec_win"] + (1.0 - p_ch) * stats[ch]["dec_loss"])
            pref *= p_ch
        rot_exact.append((ed_att / P, er_att / P, ORDER[s]))
    rot_exact.sort()
    for rank, (ed, er, start_ch) in enumerate(rot_exact, 1):
        print(f"#{rank} Start={start_ch:12s} E[dec]={ed/1000:6.1f}k  E[runs]={er:6.1f}")

    best_er, best_ed, best_start, _ = rot_table[0]
    lineup = {
        "game_version": "v0.115.0",
        "mode": "dread_a10",
        "rotation_order": ORDER,
        "optimal_start": best_start,
        "streak_6role_prob": round(P, 7),
        "streak_6role_1_in": round(1.0 / P, 1),
        "optimal_start_expected_runs": round(best_er, 1),
        "optimal_start_expected_decisions": round(best_ed),
        "models": stats,
    }
    Path(r"D:\SpireNetEval\DREAD_BEST_LINEUP.json").write_text(json.dumps(lineup, indent=2), encoding="utf-8")
    print("\nUpdated D:\\SpireNetEval\\DREAD_BEST_LINEUP.json")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
