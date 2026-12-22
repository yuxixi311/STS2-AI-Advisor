"""Tests for v2.0.4 startup & response latency optimizations in infer.py."""
from __future__ import annotations

import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import torch

_SERVER_DIR = Path(__file__).resolve().parent.parent
_REPO_DIR = _SERVER_DIR.parent
if str(_SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(_SERVER_DIR))

import infer as infer_mod
from infer import AdvisorEngine, _load_catalog_cached, _load_vocab_cached, load_model
from spire.model import ModelConfig, SpireNet, model_config_dict
from spire.tokenize import Tokenizer, TokenizerConfig
from spire.vocab import Catalog, Vocab


def _save_tiny_ckpt(path: Path, *, vocab: Vocab, catalog: Catalog, character: str, version: int) -> None:
    tok_cfg = TokenizerConfig(
        pool_children=True,
        public_history=True,
        cycle_ban=True,
        removal_rule=False,
        rules_mode="mask",
    )
    tok = Tokenizer(vocab, tok_cfg)
    mc = ModelConfig(d_model=32, n_heads=2, n_layers=1, d_ff=64)
    net = SpireNet(tok.layout, mc, catalog).eval()
    ck = {
        "ema": net.state_dict(),
        "counters": {"version": version, "samples_seen": 1000},
        "config": {"floors_scale": 50.0},
        "extra": {
            "character": character,
            "vocab": str(_REPO_DIR / "vocab" / "vocab.json"),
            "catalog": str(_REPO_DIR / "vocab" / "catalog.json"),
            "vocab_hash": int(vocab.hash),
            "catalog_hash": int(catalog.hash),
            "tokenizer": {
                "pool_children": True,
                "public_history": True,
                "cycle_ban": True,
                "removal_rule": False,
                "rules_mode": "mask",
            },
            "model_config": model_config_dict(mc),
        },
    }
    torch.save(ck, path)


class TestV204PerformanceOptimizations(unittest.TestCase):
    def test_vocab_and_catalog_in_memory_cache_hits(self) -> None:
        vp = _REPO_DIR / "vocab" / "vocab.json"
        cp = _REPO_DIR / "vocab" / "catalog.json"
        v1 = _load_vocab_cached(vp)
        v2 = _load_vocab_cached(vp)
        self.assertIs(v1, v2)
        c1 = _load_catalog_cached(cp, v1)
        c2 = _load_catalog_cached(cp, v1)
        self.assertIs(c1, c2)

    def test_mmap_load_releases_file_lock_on_windows(self) -> None:
        vocab = _load_vocab_cached(_REPO_DIR / "vocab" / "vocab.json")
        catalog = _load_catalog_cached(_REPO_DIR / "vocab" / "catalog.json", vocab)
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "IRONCLAD-test-v1-ema.pt"
            _save_tiny_ckpt(p, vocab=vocab, catalog=catalog, character="IRONCLAD", version=1)
            lm = load_model(p, device=torch.device("cpu"), vocab_dir=_REPO_DIR / "vocab")
            # Deleting the checkpoint immediately after load_model must succeed even on Windows!
            os.remove(p)
            self.assertFalse(p.exists())
            self.assertEqual(lm.version, 1)

    def test_cpu_lru_model_cache_and_last_model_persistence(self) -> None:
        vocab = _load_vocab_cached(_REPO_DIR / "vocab" / "vocab.json")
        catalog = _load_catalog_cached(_REPO_DIR / "vocab" / "catalog.json", vocab)
        with tempfile.TemporaryDirectory() as td:
            td_p = Path(td)
            p1 = td_p / "IRONCLAD-v1-ema.pt"
            p2 = td_p / "SILENT-v2-ema.pt"
            last_file = td_p / "last_model.txt"
            _save_tiny_ckpt(p1, vocab=vocab, catalog=catalog, character="IRONCLAD", version=1)
            _save_tiny_ckpt(p2, vocab=vocab, catalog=catalog, character="SILENT", version=2)

            real_load = infer_mod.load_model
            load_calls: list[str] = []

            def _counting_load(ckpt, **kw):
                load_calls.append(Path(ckpt).name)
                return real_load(ckpt, **kw)

            with mock.patch.object(infer_mod, "load_model", side_effect=_counting_load):
                eng = AdvisorEngine(
                    p1,
                    device="cpu",
                    models_dir=td_p,
                    vocab_dir=_REPO_DIR / "vocab",
                    last_model_path=last_file,
                )
                self.assertEqual(load_calls, [p1.name])
                self.assertEqual(last_file.read_text(encoding="utf-8").strip(), p1.name)

                # Switch to p2 -> misses cache, loads p2, persists p2
                eng.select_model(p2.name)
                self.assertEqual(load_calls, [p1.name, p2.name])
                self.assertEqual(last_file.read_text(encoding="utf-8").strip(), p2.name)

                # Switch back to p1 -> hits CPU 2-model LRU cache! Zero extra disk load!
                eng.select_model(p1.name)
                self.assertEqual(load_calls, [p1.name, p2.name])
                self.assertEqual(eng.model.ckpt_path.name, p1.name)
                self.assertEqual(last_file.read_text(encoding="utf-8").strip(), p1.name)

                # Explicit op='reload' bypasses cache and reloads from disk
                eng.handle_request({"op": "reload", "ckpt": p1.name}, b"")
                self.assertEqual(load_calls, [p1.name, p2.name, p1.name])

    def test_cpu_four_slot_lru_cache_instant_switching(self) -> None:
        vocab = _load_vocab_cached(_REPO_DIR / "vocab" / "vocab.json")
        catalog = _load_catalog_cached(_REPO_DIR / "vocab" / "catalog.json", vocab)
        with tempfile.TemporaryDirectory() as td:
            td_p = Path(td)
            ckpts = [
                td_p / "IRONCLAD-v1-ema.pt",
                td_p / "SILENT-v2-ema.pt",
                td_p / "DEFECT-v3-ema.pt",
                td_p / "FOOL-v4-ema.pt",
            ]
            for i, (p, ch) in enumerate(zip(ckpts, ("IRONCLAD", "SILENT", "DEFECT", "FOOL")), start=1):
                _save_tiny_ckpt(p, vocab=vocab, catalog=catalog, character=ch, version=i)

            real_load = infer_mod.load_model
            load_calls: list[str] = []

            def _counting_load(ckpt, **kw):
                load_calls.append(Path(ckpt).name)
                return real_load(ckpt, **kw)

            with mock.patch.object(infer_mod, "load_model", side_effect=_counting_load):
                eng = AdvisorEngine(
                    ckpts[0],
                    device="cpu",
                    models_dir=td_p,
                    vocab_dir=_REPO_DIR / "vocab",
                )
                for p in ckpts[1:]:
                    eng.select_model(p.name)
                self.assertEqual(len(load_calls), 4)
                # Switching back across all 4 cached models hits 0 disk reloads!
                for p in ckpts:
                    eng.select_model(p.name)
                self.assertEqual(len(load_calls), 4)


if __name__ == "__main__":
    unittest.main()
