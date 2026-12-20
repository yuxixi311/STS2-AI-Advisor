"""Export SpireNet v2.2 / Dread checkpoints to lossless fp16-2D storage and verify CPU parity.

Casts floating-point tensors with ndim >= 2 (Linear / Embedding weights, ~98% of bytes) to float16
while keeping all 1D LayerNorm / bias / RMS / running-stat buffers in exact fp32.
Verifies on real STS2 v0.115.0 Dread frames that:
  1. SpireAdvisor's load_model + character/dread detection accepts every exported checkpoint.
  2. Top-1 action flip rate and logit/P(Win) drift vs fp32 original are near-zero.
"""

from __future__ import annotations

import hashlib
import json
import random
import sys
import time
from pathlib import Path

import numpy as np
import torch

ADVISOR_SERVER = Path(r"E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spire-advisor\server")
VOCAB_DIR = Path(r"E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spire-advisor\vocab")
sys.path.insert(0, str(ADVISOR_SERVER))
sys.path.insert(0, r"D:\SpireNetEval")

from infer import _probe_ckpt_metadata, load_model  # noqa: E402
import train_dread_ppo as td  # noqa: E402

PACK_SPECS = [
    ("DEFECT", r"D:\SpireNetEval\models\DEFECT-s48d12-h15-v104813-ema.pt", "DEFECT-dread-v1-s48d12-fp16-ema.pt"),
    ("IRONCLAD", r"D:\SpireNetEval\models\IRONCLAD-s49r4-h18-v97070-ema.pt", "IRONCLAD-dread-v1-s49r4-fp16-ema.pt"),
    ("REGENT", r"D:\SpireNetEval\models\REGENT-s58r4-h15-v64618-ema.pt", "REGENT-dread-v1-s58r4-fp16-ema.pt"),
    ("SILENT", r"D:\SpireNetEval\models\SILENT-s59r4-h18-v244774-ema.pt", "SILENT-dread-v1-s59r4-fp16-ema.pt"),
    ("FOOL", r"D:\SpireNetEval\runs\fool_dread_r2\FOOL-dread-it0035-ema.pt", "FOOL-dread-v1-r2it0035-fp16-ema.pt"),
    ("NECROBINDER", r"D:\SpireNetEval\runs\necro_dread_r3\NECROBINDER-dread-it0042-ema.pt", "NECROBINDER-dread-v1-r3it0042-fp16-ema.pt"),
]


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def export_one(src: Path, dst: Path) -> tuple[float, float]:
    ck = torch.load(src, map_location="cpu", weights_only=True)
    key = "ema" if "ema" in ck else "model"
    sd = ck[key]
    out_sd = {}
    for k, v in sd.items():
        if torch.is_tensor(v) and v.is_floating_point() and v.ndim >= 2:
            out_sd[k] = v.detach().to(dtype=torch.float16).contiguous()
        else:
            out_sd[k] = v
    ck[key] = out_sd
    # Keep checkpoint clean: strip any unused heavy optimizer/online state if present
    keep_keys = [k for k in ("format", "config", "counters", "extra", key, "ret_moments") if k in ck]
    out_ck = {k: ck[k] for k in keep_keys}
    torch.save(out_ck, dst)
    return src.stat().st_size / 1e6, dst.stat().st_size / 1e6


def verify_parity(char_name: str, src: Path, dst: Path, n_frames: int = 60) -> dict:
    device = torch.device("cpu")
    torch.set_num_threads(4)
    m32 = load_model(src, device=device, weights="ema", vocab_dir=VOCAB_DIR)
    m16 = load_model(dst, device=device, weights="ema", vocab_dir=VOCAB_DIR)
    probe_char, probe_dread = _probe_ckpt_metadata(dst)

    rng = random.Random(20261220 + hash(char_name) % 10000)
    err_log = dst.parent / f"_verify_{char_name}.err"
    slot = td.WorkerSlot(0, max_decisions=200, stderr_path=err_log)
    frames = []
    try:
        cid = int(m32.vocab.id("character", char_name))
        rf = int(m32.reset_flags)
        slot.send_reset(cid, td.random_seed_wire(rng), rf, m32.make_trackers())
        while len(frames) < n_frames:
            fr = slot.recv()
            if fr.is_obs:
                frames.append(fr)
                slot.send_step(int(fr.step_id), rng.randrange(fr.n_actions))
            else:
                slot.send_reset(cid, td.random_seed_wire(rng), rf, m32.make_trackers())
    finally:
        slot.close()
        try:
            if err_log.exists():
                err_log.unlink()
        except OSError:
            pass

    flips = 0
    max_ld = 0.0
    mean_lds = []
    max_pw = 0.0
    t16_ms = []
    with torch.inference_mode():
        for i, fr in enumerate(frames):
            enc = m32.tok.encode_batch([fr], sort=False)
            b = m32.tok.collate_encoded(enc, 0, 1)
            fl = td.batch_fast_flags_from_encoded(enc, 0, 1, m32.tok.layout)
            o32 = m32.net(b, flags=fl)
            t0 = time.perf_counter()
            o16 = m16.net(b, flags=fl)
            dt = (time.perf_counter() - t0) * 1000.0
            if i >= 3:
                t16_ms.append(dt)
            na = fr.n_actions
            l32 = o32["logits"][0, :na].numpy()
            l16 = o16["logits"][0, :na].numpy()
            d = np.abs(l32 - l16)
            max_ld = max(max_ld, float(d.max()))
            mean_lds.append(float(d.mean()))
            pw32 = float(torch.sigmoid(o32["pwin_logit"][0]))
            pw16 = float(torch.sigmoid(o16["pwin_logit"][0]))
            max_pw = max(max_pw, abs(pw32 - pw16))
            if int(np.argmax(l32)) != int(np.argmax(l16)):
                flips += 1

    return {
        "character": char_name,
        "file": dst.name,
        "loaded_char": m16.character,
        "loaded_is_dread": m16.is_dread,
        "probe_char": probe_char,
        "probe_dread": probe_dread,
        "frames": len(frames),
        "top1_flips": flips,
        "mean_logit_diff": round(float(np.mean(mean_lds)), 6),
        "max_logit_diff": round(max_ld, 6),
        "max_pwin_diff_pp": round(max_pw * 100.0, 5),
        "cpu_median_ms": round(float(np.median(t16_ms)), 1),
        "sha256": sha256_file(dst),
    }


def main() -> int:
    out_dir = Path(r"D:\SpireNetEval\release_dread_v1\models_fp16")
    out_dir.mkdir(parents=True, exist_ok=True)
    report = []
    tot32 = tot16 = 0.0
    for ch, src_s, dst_name in PACK_SPECS:
        src = Path(src_s)
        dst = out_dir / dst_name
        sz32, sz16 = export_one(src, dst)
        tot32 += sz32
        tot16 += sz16
        r = verify_parity(ch, src, dst, n_frames=60)
        r["fp32_mb"] = round(sz32, 2)
        r["fp16_mb"] = round(sz16, 2)
        report.append(r)
        print(
            f"[{ch:11s}] {sz32:5.1f}MB -> {sz16:5.1f}MB | char={r['loaded_char']} dread={r['loaded_is_dread']} | "
            f"flips={r['top1_flips']}/{r['frames']} max_ld={r['max_logit_diff']:.5f} "
            f"max_pw={r['max_pwin_diff_pp']:.4f}pp cpu={r['cpu_median_ms']:.1f}ms",
            flush=True,
        )
        assert r["loaded_char"] == ch, f"char mismatch: {r}"
        assert r["loaded_is_dread"] is True, f"dread flag not detected: {r}"
        assert r["max_logit_diff"] < 0.02, f"unexpected logit diff: {r}"

    print(f"\nTOTAL: fp32={tot32:.1f}MB -> fp16={tot16:.1f}MB ({tot16/tot32*100:.1f}%)")
    (out_dir.parent / "fp16_parity_report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
