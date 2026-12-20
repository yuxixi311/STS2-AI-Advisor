"""Paired statistical comparison (McNemar, paired floor t-test, 50-seed blocks, death-stage breakdown)."""

from __future__ import annotations

import argparse
import json
import math
from collections import Counter
from pathlib import Path
from typing import Any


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


def stage_hist(eps: list[dict[str, Any]]) -> Counter[str]:
    c: Counter[str] = Counter()
    for e in eps:
        if e["won"]:
            continue
        f = e["floor"]
        if f <= 8:
            c["A1e"] += 1
        elif f <= 15:
            c["A1m"] += 1
        elif f <= 18:
            c["A1b"] += 1
        elif f <= 31:
            c["A2m"] += 1
        elif f <= 35:
            c["A2b"] += 1
        elif f <= 47:
            c["A3m"] += 1
        else:
            c["A3b"] += 1
    return c


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--base", nargs="+", required=True)
    ap.add_argument("--cand", nargs="+", required=True)
    ap.add_argument("--char", default="", help="Optional character name to sort blocks by official dread1000 panel order")
    ap.add_argument("--label", default="cand")
    args = ap.parse_args()

    base = load_eps(args.base)
    cand = load_eps(args.cand)
    bm = {e["seed"]: e for e in base}
    cm = {e["seed"]: e for e in cand}
    if args.char:
        panel = json.loads(
            Path(rf"E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spirenet\eval\panels\{args.char.upper()}-a10-dread1000.json").read_text(encoding="utf-8")
        )["seeds"]
        common = [s for s in panel if s in bm and s in cm]
    else:
        common = [e["seed"] for e in base if e["seed"] in cm]
    n = len(common)
    assert n > 0, "no overlapping seeds"

    ww = wl = lw = ll = 0
    dfl: list[float] = []
    for s in common:
        bw, cw = bm[s]["won"], cm[s]["won"]
        if bw and cw:
            ww += 1
        elif bw and not cw:
            wl += 1
        elif not bw and cw:
            lw += 1
        else:
            ll += 1
        dfl.append(float(cm[s]["floor"] - bm[s]["floor"]))

    mean_dfl = sum(dfl) / n
    sd_dfl = math.sqrt(sum((x - mean_dfl) ** 2 for x in dfl) / max(1, n - 1))
    se_dfl = sd_dfl / math.sqrt(n)
    t_dfl = mean_dfl / se_dfl if se_dfl > 0 else 0.0

    k = lw + wl
    lo_m = min(lw, wl)
    p_mc = min(1.0, 2.0 * sum(math.comb(k, i) for i in range(lo_m + 1)) / (2**k)) if k > 0 else 1.0

    bf_all = sum(bm[s]["floor"] for s in common) / n
    cf_all = sum(cm[s]["floor"] for s in common) / n
    print(f"PAIRED N={n}: base={ww+wl}/{n} ({(ww+wl)/n*100:.1f}%)  {args.label}={ww+lw}/{n} ({(ww+lw)/n*100:.1f}%)  delta={(lw-wl)/n*100:+.2f}pp")
    print(f"McNemar: WW={ww} WL(regressed)={wl} LW(gained)={lw} LL={ll}  two-sided p={p_mc:.4f}")
    print(f"Floor:   base={bf_all:.2f}  {args.label}={cf_all:.2f}  dFloor={mean_dfl:+.2f} +- {se_dfl:.2f}  t={t_dfl:+.2f}")

    for blk in range(0, n, 50):
        sub = common[blk : blk + 50]
        m = len(sub)
        bw = sum(bm[s]["won"] for s in sub)
        cw = sum(cm[s]["won"] for s in sub)
        bf = sum(bm[s]["floor"] for s in sub) / m
        cf = sum(cm[s]["floor"] for s in sub) / m
        print(f"  blk {blk:3d}..{blk+m-1:3d}: base={bw:2d}/{m} ({bf:4.1f}fl) -> {args.label}={cw:2d}/{m} ({cf:4.1f}fl)  dW={cw-bw:+d} dF={cf-bf:+.1f}")

    for name, eps_list in [("base", [bm[s] for s in common]), (args.label, [cm[s] for s in common])]:
        c = stage_hist(eps_list)
        tot_l = sum(c.values())
        print(
            f"  {name:10s} losses={tot_l:3d}: A1e={c['A1e']:2d} A1m={c['A1m']:2d} A1b={c['A1b']:2d} | "
            f"A2m={c['A2m']:2d} A2b={c['A2b']:2d} | A3m={c['A3m']:2d} A3b={c['A3b']:2d}"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
