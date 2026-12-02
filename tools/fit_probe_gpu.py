"""Train a standard e2e-probe/1 Win Probe on RTX 4070 Ti from Rust probe-collect data
and embed it directly into an .e2ew weight file via ppo.e2e.export_wb.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import struct
import sys
from pathlib import Path

import numpy as np
import torch
from torch.nn import functional as F

ROOT = Path(r"E:\WorkSpace\STS2-AI-Advisor\STS2-AI-Advisor")
PYCLI = ROOT / "upstream" / "spire-mentor" / "sts2-pycli"
sys.path.insert(0, str(PYCLI / "python"))

from ppo.e2e import export_wb, probe as P  # noqa: E402

META_DTYPE = np.dtype(
    [
        ("seed", "<i8"),
        ("hp_loss", "<f4"),
        ("won", "u1"),
        ("fight_won", "u1"),
        ("is_combat", "u1"),
        ("act", "u1"),
        ("floor", "u1"),
        ("room", "u1"),
        ("ascension", "u1"),
        ("char_idx", "u1"),
        ("hp", "<i2"),
        ("max_hp", "<i2"),
    ]
)
assert META_DTYPE.itemsize == 24


def compute_loss(
    out: dict[str, torch.Tensor],
    won: torch.Tensor,
    combat: torch.Tensor,
    fight_won: torch.Tensor,
    hp_loss: torch.Tensor,
    q_tensor: torch.Tensor,
) -> dict[str, torch.Tensor]:
    l_run = F.binary_cross_entropy_with_logits(out["run"], won)
    if combat.any():
        l_fight = F.binary_cross_entropy_with_logits(out["fight"][combat], fight_won[combat])
        err = hp_loss[combat, None] - out["hp_q"][combat]
        l_hp = torch.maximum(q_tensor * err, (q_tensor - 1.0) * err).mean() / P.Probe.HP_SCALE
    else:
        zero = l_run * 0.0
        l_fight = zero
        l_hp = zero
    return {"total": l_run + l_fight + l_hp, "run": l_run, "fight": l_fight, "hp": l_hp}


def embed_probe_into_e2ew(base_e2ew: Path, out_e2ew: Path, probe_path: Path) -> dict:
    raw = base_e2ew.read_bytes()
    assert raw[:4] == export_wb.MAGIC, f"bad magic in {base_e2ew}"
    version, hlen = struct.unpack_from("<II", raw, 4)
    assert version == export_wb.VERSION, f"unsupported e2ew version {version}"
    header = json.loads(raw[12 : 12 + hlen].decode("utf-8"))
    data_start = 12 + hlen
    data = memoryview(raw)[data_start:]

    pm, pmeta = P.load_probe(str(probe_path))
    net_dim = int(header["net"]["dim"])
    if int(pmeta["dim"]) != net_dim:
        raise SystemExit(f"probe dim {pmeta['dim']} != net dim {net_dim}")

    # Copy all non-probe tensors verbatim, then append probe.* tensors.
    tensors = []
    blobs = []
    off = 0
    for entry in header["tensors"]:
        name = entry["name"]
        if name.startswith("probe."):
            continue
        shape = entry["shape"]
        nbytes = int(np.prod(shape)) * 4
        src_off = int(entry["offset"])
        blob = bytes(data[src_off : src_off + nbytes])
        tensors.append({"name": name, "shape": shape, "offset": off})
        blobs.append(blob)
        off += nbytes

    for k, v in pm.state_dict().items():
        a = np.ascontiguousarray(v.detach().cpu().numpy().astype("<f4"))
        tensors.append({"name": f"probe.{k}", "shape": list(a.shape), "offset": off})
        blobs.append(a.tobytes())
        off += a.nbytes

    header["probe"] = export_wb.probe_header(pmeta)
    header["tensors"] = tensors
    header["data_bytes"] = off
    hb = json.dumps(header, sort_keys=True).encode("utf-8")
    out_e2ew.parent.mkdir(parents=True, exist_ok=True)
    with out_e2ew.open("wb") as f:
        f.write(export_wb.MAGIC + struct.pack("<II", export_wb.VERSION, len(hb)) + hb)
        for b in blobs:
            f.write(b)
    sha = hashlib.sha256(out_e2ew.read_bytes()).hexdigest()
    return {"out": str(out_e2ew), "bytes": out_e2ew.stat().st_size, "sha256": sha, "tensors": len(tensors)}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--data-dir", required=True, type=Path)
    ap.add_argument("--ckpt", type=Path, default=None)
    ap.add_argument("--base-e2ew", type=Path, default=None)
    ap.add_argument("--out-probe", required=True, type=Path)
    ap.add_argument("--out-e2ew", required=True, type=Path)
    ap.add_argument("--val-frac", type=float, default=0.15)
    ap.add_argument("--hidden", type=int, default=256)
    ap.add_argument("--epochs", type=int, default=25)
    ap.add_argument("--batch", type=int, default=8192)
    ap.add_argument("--lr", type=float, default=1e-3)
    ap.add_argument("--weight-decay", type=float, default=5e-3)
    ap.add_argument("--dropout", type=float, default=0.2)
    ap.add_argument("--seed", type=int, default=0)
    args = ap.parse_args()
    if args.ckpt is None and args.base_e2ew is None:
        raise SystemExit("Pass either --base-e2ew or --ckpt")

    info = json.loads((args.data_dir / "info.json").read_text(encoding="utf-8"))
    dim = int(info["dim"])
    n_rows = int(info["rows"])
    print(f"Loading {n_rows:,} rows (dim={dim}) from {args.data_dir} ...", flush=True)

    h_f16 = np.memmap(args.data_dir / "h_f16.bin", dtype=np.float16, mode="r", shape=(n_rows, dim))
    meta = np.memmap(args.data_dir / "meta.bin", dtype=META_DTYPE, mode="r", shape=(n_rows,))

    # Strict seed split: no run leaks between train and val.
    unique_seeds = np.unique(meta["seed"])
    n_val = max(1, int(round(len(unique_seeds) * args.val_frac)))
    val_cutoff = int(unique_seeds[-n_val])
    val_mask = meta["seed"] >= val_cutoff
    tr_mask = ~val_mask

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    print(
        f"Split: train={int(tr_mask.sum()):,} rows ({len(unique_seeds)-n_val} seeds), "
        f"val={int(val_mask.sum()):,} rows ({n_val} seeds), device={device}",
        flush=True,
    )

    def to_tensors(mask: np.ndarray) -> dict[str, torch.Tensor]:
        return {
            "h": torch.from_numpy(np.array(h_f16[mask], dtype=np.float32)).to(device),
            "won": torch.from_numpy(np.array(meta["won"][mask], dtype=np.float32)).to(device),
            "combat": torch.from_numpy(np.array(meta["is_combat"][mask], dtype=bool)).to(device),
            "fight_won": torch.from_numpy(np.array(meta["fight_won"][mask], dtype=np.float32)).to(
                device
            ),
            "hp_loss": torch.from_numpy(np.array(meta["hp_loss"][mask], dtype=np.float32)).to(
                device
            ),
        }

    tr = to_tensors(tr_mask)
    va = to_tensors(val_mask)

    torch.manual_seed(args.seed)
    model = P.Probe(dim, args.hidden).to(device)
    q_tensor = torch.tensor(P.QUANTILES, dtype=torch.float32, device=device)
    opt = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=args.weight_decay)
    n_tr = tr["h"].shape[0]
    steps = args.epochs * math.ceil(n_tr / args.batch)
    sched = torch.optim.lr_scheduler.OneCycleLR(opt, max_lr=args.lr, total_steps=steps)

    def forward_train(h: torch.Tensor) -> dict[str, torch.Tensor]:
        z = F.silu(model.l1(h))
        if args.dropout > 0.0:
            z = F.dropout(z, p=args.dropout, training=True)
        z = F.silu(model.l2(z))
        if args.dropout > 0.0:
            z = F.dropout(z, p=args.dropout, training=True)
        o = model.out(z)
        q = o[:, 2:3] + torch.cat(
            [torch.zeros_like(o[:, 2:3]), torch.cumsum(F.softplus(o[:, 3:]), -1)], -1
        )
        return {"run": o[:, 0], "fight": o[:, 1], "hp_q": q * model.HP_SCALE}

    best_loss = math.inf
    best_ep = 0
    best_state = None
    for ep in range(args.epochs):
        model.train()
        perm = torch.randperm(n_tr, device=device)
        for i in range(0, n_tr, args.batch):
            ix = perm[i : i + args.batch]
            out = forward_train(tr["h"][ix])
            lo = compute_loss(
                out, tr["won"][ix], tr["combat"][ix], tr["fight_won"][ix], tr["hp_loss"][ix], q_tensor
            )
            opt.zero_grad(set_to_none=True)
            lo["total"].backward()
            opt.step()
            sched.step()
        model.eval()
        with torch.no_grad():
            vo = model(va["h"])
            vl = compute_loss(vo, va["won"], va["combat"], va["fight_won"], va["hp_loss"], q_tensor)
            vtot = float(vl["total"])
        if vtot < best_loss:
            best_loss = vtot
            best_ep = ep + 1
            best_state = {k: v.detach().cpu().clone() for k, v in model.state_dict().items()}
        if (ep + 1) % 5 == 0 or ep == 0 or ep + 1 == args.epochs:
            print(
                f"ep {ep+1:2d}/{args.epochs}: val total={vtot:.4f} "
                f"(run={float(vl['run']):.4f} fight={float(vl['fight']):.4f} hp={float(vl['hp']):.4f})",
                flush=True,
            )
    print(f"Best epoch: {best_ep} (val total={best_loss:.4f})", flush=True)

    assert best_state is not None
    model.cpu().load_state_dict(best_state)
    model.eval()

    # Calibration report on held-out val seeds
    with torch.no_grad():
        vo = model(va["h"].cpu())
        p_run = torch.sigmoid(vo["run"]).numpy()
        p_fight = torch.sigmoid(vo["fight"]).numpy()
        hp_q = vo["hp_q"].numpy()

    y_won = va["won"].cpu().numpy()
    c_mask = va["combat"].cpu().numpy()
    y_fw = va["fight_won"].cpu().numpy()[c_mask]
    y_hl = va["hp_loss"].cpu().numpy()[c_mask]

    cal = {
        "run_ece": round(P.ece(p_run, y_won), 4),
        "run_brier": round(P._brier(p_run, y_won), 4),
        "run_auc": round(P._auc(p_run, y_won), 4),
        "fight_ece": round(P.ece(p_fight[c_mask], y_fw), 4),
        "fight_auc": round(P._auc(p_fight[c_mask], y_fw), 4),
        "hp_mae_q50": round(float(np.mean(np.abs(y_hl - hp_q[c_mask, 2]))), 2),
        "hp_q50_cov": round(float(np.mean(y_hl <= hp_q[c_mask, 2])), 3),
        "hp_q90_cov": round(float(np.mean(y_hl <= hp_q[c_mask, 4])), 3),
    }
    print("Calibration (val overall):", json.dumps(cal, indent=2), flush=True)

    # Per-character and per-ascension breakdown on val seeds.
    val_chars = np.array(meta["char_idx"][val_mask])
    val_ascs = np.array(meta["ascension"][val_mask])
    char_names = info.get("characters") or []
    for ci, cname in enumerate(char_names):
        m = val_chars == ci
        if m.any():
            print(
                f"  val {cname:12s}: rows={int(m.sum()):7,d} win={float(y_won[m].mean()):.3f} "
                f"pred={float(p_run[m].mean()):.3f} ece={P.ece(p_run[m], y_won[m]):.4f} "
                f"auc={P._auc(p_run[m], y_won[m]):.4f}",
                flush=True,
            )
    for asc in sorted(set(int(a) for a in val_ascs)):
        m = val_ascs == asc
        if m.any():
            print(
                f"  val A{asc:<11d}: rows={int(m.sum()):7,d} win={float(y_won[m].mean()):.3f} "
                f"pred={float(p_run[m].mean()):.3f} ece={P.ece(p_run[m], y_won[m]):.4f} "
                f"auc={P._auc(p_run[m], y_won[m]):.4f}",
                flush=True,
            )

    pmeta = {
        "format": P.FORMAT,
        "dim": dim,
        "hidden": args.hidden,
        "quantiles": list(P.QUANTILES),
        "hp_scale": P.Probe.HP_SCALE,
        "train_seeds": [int(unique_seeds[0]), int(val_cutoff)],
        "val_seeds": [int(val_cutoff), int(unique_seeds[-1]) + 1],
        "train_rows": int(n_tr),
        "w_distil": 0.0,
        "epochs": args.epochs,
        "calibration": cal,
    }
    args.out_probe.parent.mkdir(parents=True, exist_ok=True)
    torch.save({"meta": pmeta, "state_dict": best_state}, args.out_probe)
    print(f"Saved probe: {args.out_probe}", flush=True)

    if args.base_e2ew is not None:
        res = embed_probe_into_e2ew(args.base_e2ew, args.out_e2ew, args.out_probe)
    else:
        res = export_wb.export_weights(str(args.ckpt), str(args.out_e2ew), str(args.out_probe))
    print("Exported probed .e2ew:", json.dumps(res), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
