"""Regression tests for 2P-4P co-op SEAT-view OBS frames (obs erratum H5)."""
from __future__ import annotations

import struct
import sys
from pathlib import Path

import pytest
import torch

_SERVER_DIR = Path(__file__).resolve().parents[1]
_REPO_DIR = _SERVER_DIR.parent
if str(_SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(_SERVER_DIR))

from infer import AdvisorEngine, _load_catalog_cached, _load_vocab_cached
from spire.model import ModelConfig, SpireNet, model_config_dict
from spire.schema import G, HEADER_LEN, Kind, Verb
from spire.tokenize import Tokenizer, TokenizerConfig

from test_server import _pack_obs_frame


def _save_coop_ckpt(path: Path, *, vocab, catalog, character: str) -> None:
    tok_cfg = TokenizerConfig(
        pool_children=True,
        public_history=True,
        cycle_ban=True,
        removal_rule=False,
        rules_mode="mask",
        coop_features=True,
    )
    tok = Tokenizer(vocab, tok_cfg)
    mc = ModelConfig(d_model=32, n_heads=2, n_layers=1, d_ff=64, seat_symmetry=True)
    net = SpireNet(tok.layout, mc, catalog).eval()
    ck = {
        "ema": net.state_dict(),
        "counters": {"version": 1, "samples_seen": 1000},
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
                "coop_features": True,
            },
            "model_config": model_config_dict(mc),
        },
    }
    torch.save(ck, path)


def _patch_multiseat_globals(
    raw: bytes,
    *,
    n_seats: int,
    acting_seat: int,
    view_mode: int = 1,
    seat_screens: tuple[int, ...] = (),
    seat_statuses: tuple[int, ...] = (),
) -> bytes:
    buf = bytearray(raw)
    g_off = HEADER_LEN * 4
    struct.pack_into("<i", buf, g_off + int(G.N_SEATS) * 4, int(n_seats))
    struct.pack_into("<i", buf, g_off + int(G.VIEW_MODE) * 4, int(view_mode))
    struct.pack_into("<i", buf, g_off + int(G.VIEW_SEAT) * 4, int(acting_seat if view_mode == 1 else -1))
    struct.pack_into("<i", buf, g_off + int(G.ACTING_SEAT) * 4, int(acting_seat))
    struct.pack_into("<i", buf, g_off + int(G.PLAYERS_ALIVE) * 4, int(n_seats))
    for s, scr in enumerate(seat_screens[:4]):
        struct.pack_into("<i", buf, g_off + (int(G.SEAT_SCREEN0) + s) * 4, int(scr))
    for s, st in enumerate(seat_statuses[:4]):
        struct.pack_into("<i", buf, g_off + (int(G.SEAT_STATUS0) + s) * 4, int(st))
    return bytes(buf)


@pytest.mark.parametrize(
    ("n_seats", "chars", "acting_seat"),
    [
        (2, ("IRONCLAD", "SILENT"), 0),
        (2, ("IRONCLAD", "SILENT"), 1),
        (4, ("IRONCLAD", "SILENT", "DEFECT", "FOOL"), 3),
    ],
)
def test_coop_seat_view_infer_with_h5_seat_screen_and_status(
    tmp_path: Path, n_seats: int, chars: tuple[str, ...], acting_seat: int
) -> None:
    vocab_dir = _REPO_DIR / "vocab"
    vocab = _load_vocab_cached(vocab_dir / "vocab.json")
    catalog = _load_catalog_cached(vocab_dir / "catalog.json", vocab)
    ckpt_dir = tmp_path / "models"
    ckpt_dir.mkdir()

    ckpts: dict[str, Path] = {}
    for ch in set(chars):
        p = ckpt_dir / f"{ch}-std-mock.pt"
        _save_coop_ckpt(p, vocab=vocab, catalog=catalog, character=ch)
        ckpts[ch] = p

    eng = AdvisorEngine(
        ckpt=ckpts[chars[0]],
        models_dir=ckpt_dir,
        vocab_dir=vocab_dir,
        device="cpu",
        allow_auto_switch=True,
    )
    rf = int(eng.model.reset_flags)

    seats = [(s, vocab.id("character", ch), 5) for s, ch in enumerate(chars)]
    creatures = [(s, 1, 60, 0) for s in range(n_seats)] + [(-1, 3, 25, 0)]
    raw = _pack_obs_frame(
        vocab_hash=vocab.hash,
        catalog_hash=int(catalog.hash),
        episode_id=42 + acting_seat,
        step_id=1,
        kind=int(Kind.COMBAT),
        in_combat=True,
        seats=seats,
        creatures=creatures,
        map_nodes=2,
        actions=[(int(Verb.END_TURN), 0)],
    )
    frame = _patch_multiseat_globals(
        raw,
        n_seats=n_seats,
        acting_seat=acting_seat,
        view_mode=1,
        seat_screens=tuple(int(Kind.COMBAT) for _ in range(n_seats)),
        seat_statuses=tuple(1 if s == 0 else 0 for s in range(n_seats)),
    )

    resp = eng.infer(
        req_id=1,
        game=f"coop-{n_seats}-{acting_seat}",
        frame_bytes=frame,
        reset_flags=rf,
        game_mode="Standard",
    )
    assert resp["ok"] is True
    assert resp["frame_character"] == chars[acting_seat]
    assert resp["model_character"] == chars[acting_seat]
    assert 0.0 <= float(resp["pwin"]) <= 1.0
    assert len(resp["actions"]) == 1
