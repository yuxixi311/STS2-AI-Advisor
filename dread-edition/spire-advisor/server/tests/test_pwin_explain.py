"""Unit & integration tests for counterfactual win-rate attribution (pwin_explain.py + op='explain_pwin')."""
from __future__ import annotations

import struct
import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np
import torch

_SERVER_DIR = Path(__file__).resolve().parent.parent
_REPO_DIR = _SERVER_DIR.parent
if str(_SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(_SERVER_DIR))

from infer import AdvisorEngine, _load_catalog_cached, _load_vocab_cached
from pwin_explain import build_counterfactual_candidates
from spire.model import ModelConfig, SpireNet, model_config_dict
from spire.proto import parse_frame
from spire.schema import (
    ActionCol,
    CardCol,
    DATA_OFFSET,
    DIR_STRIDE,
    FRAME_MAGIC,
    G,
    GLOBAL_LEN,
    H,
    HEADER_LEN,
    ItemZone,
    Kind,
    MapNodeCol,
    MapNodeState,
    MsgType,
    N_COLS,
    N_TABLES,
    PotionCol,
    RelicCol,
    SCHEMA_VERSION,
    SeatCol,
    Table,
    Verb,
    Zone,
)
from spire.tokenize import Tokenizer, TokenizerConfig


def _save_tiny_ckpt(path: Path, *, vocab, catalog, character: str = "SILENT") -> None:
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
        "counters": {"version": 7, "samples_seen": 1000},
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


def _pack_rich_map_frame(vocab, catalog, *, hp: int = 20, max_hp: int = 70, gold: int = 400) -> bytes:
    glob = np.zeros(GLOBAL_LEN, dtype=np.int32)
    glob[G.KIND] = int(Kind.MAP)
    glob[G.N_SEATS] = 1
    glob[G.ASCENSION] = 10
    glob[G.ACT_INDEX] = 1
    glob[G.ACT_FLOOR] = 6
    glob[G.TOTAL_FLOOR] = 23
    glob[G.PLAYERS_ALIVE] = 1

    seats = np.zeros((1, N_COLS[Table.SEATS]), dtype=np.int32)
    seats[0, SeatCol.SEAT] = 0
    seats[0, SeatCol.CHARACTER_ID] = vocab.id("character", "SILENT")
    seats[0, SeatCol.CREATURE_ROW] = -1
    seats[0, SeatCol.PRIVATE_VISIBLE] = 1
    seats[0, SeatCol.ALIVE] = 1
    seats[0, SeatCol.HP] = hp
    seats[0, SeatCol.MAX_HP] = max_hp
    seats[0, SeatCol.GOLD] = gold
    seats[0, SeatCol.POTION_SLOTS] = 3
    seats[0, SeatCol.MAX_ENERGY] = 3
    seats[0, SeatCol.DECK_COUNT] = 12

    card_specs = [
        ("STRIKE_SILENT", 0, 5),
        ("DEFEND_SILENT", 0, 4),
        ("FOOTWORK", 1, 1),
        ("WELL_LAID_PLANS", 1, 1),
        ("ACROBATICS", 1, 1),
    ]
    cards = np.zeros((len(card_specs), N_COLS[Table.CARDS]), dtype=np.int32)
    for i, (cn, upg, cnt) in enumerate(card_specs):
        cards[i, CardCol.ZONE] = int(Zone.DECK)
        cards[i, CardCol.SEAT] = 0
        cards[i, CardCol.POS] = -1
        cards[i, CardCol.COUNT] = cnt
        cards[i, CardCol.CARD_ID] = vocab.id("card", cn)
        cards[i, CardCol.UPGRADE_LEVEL] = upg
        cards[i, CardCol.ENERGY_COST] = 1
        cards[i, CardCol.LINK_ROW] = -1

    relics = np.zeros((3, N_COLS[Table.RELICS]), dtype=np.int32)
    for i, rn in enumerate(("RING_OF_THE_SNAKE", "ANCHOR", "BAG_OF_PREPARATION")):
        relics[i, RelicCol.SEAT] = 0
        relics[i, RelicCol.ZONE] = int(ItemZone.OWNED)
        relics[i, RelicCol.POS] = i
        relics[i, RelicCol.RELIC_ID] = vocab.id("relic", rn)

    pots = np.zeros((2, N_COLS[Table.POTIONS]), dtype=np.int32)
    for i, pn in enumerate(("FAIRY_IN_A_BOTTLE", "BLOCK_POTION")):
        pots[i, PotionCol.SEAT] = 0
        pots[i, PotionCol.ZONE] = int(ItemZone.OWNED)
        pots[i, PotionCol.SLOT] = i
        pots[i, PotionCol.POTION_ID] = vocab.id("potion", pn)

    nodes = np.zeros((2, N_COLS[Table.MAP_NODES]), dtype=np.int32)
    nodes[0, MapNodeCol.ROW] = 6
    nodes[0, MapNodeCol.COL] = 2
    nodes[0, MapNodeCol.STATE] = int(MapNodeState.CURRENT)
    nodes[1, MapNodeCol.ROW] = 7
    nodes[1, MapNodeCol.COL] = 2
    nodes[1, MapNodeCol.STATE] = int(MapNodeState.REACHABLE)

    acts = np.zeros((1, N_COLS[Table.ACTIONS]), dtype=np.int32)
    acts[0, ActionCol.VERB] = int(Verb.TRAVEL)
    acts[0, ActionCol.SEAT] = 0
    acts[0, ActionCol.SRC_TABLE] = int(Table.MAP_NODES)
    acts[0, ActionCol.SRC_ROW] = 1
    acts[0, ActionCol.TGT_ROW] = -1

    tbl_map = {
        Table.SEATS: seats,
        Table.CARDS: cards,
        Table.RELICS: relics,
        Table.POTIONS: pots,
        Table.MAP_NODES: nodes,
        Table.ACTIONS: acts,
    }
    dir_words: list[int] = []
    data_chunks: list[bytes] = []
    off = DATA_OFFSET
    for t in range(N_TABLES):
        arr = tbl_map.get(Table(t), np.zeros((0, N_COLS[t]), dtype=np.int32))
        raw_b = arr.astype("<i4").tobytes()
        dir_words.extend([t, arr.shape[0], N_COLS[t], off, 0])
        data_chunks.append(raw_b)
        off += len(raw_b)

    hdr = np.zeros(HEADER_LEN, dtype=np.int32)
    hdr[H.MAGIC] = FRAME_MAGIC
    hdr[H.SCHEMA_VERSION] = SCHEMA_VERSION
    hdr[H.MSG_TYPE] = int(MsgType.OBS)
    hdr[H.VOCAB_HASH] = int(vocab.hash)
    hdr[H.CATALOG_HASH] = int(catalog.hash)
    hdr[H.EPISODE_ID] = 1
    hdr[H.STEP_ID] = 1
    hdr[H.FRAME_BYTES] = off
    hdr[H.N_TABLES] = N_TABLES
    hdr[H.GLOBAL_LEN] = GLOBAL_LEN
    hdr[H.N_ACTIONS] = 1

    return (
        hdr.astype("<i4").tobytes()
        + glob.astype("<i4").tobytes()
        + struct.pack(f"<{len(dir_words)}i", *dir_words)
        + b"".join(data_chunks)
    )


class TestPwinExplain(unittest.TestCase):
    def test_candidate_extraction_and_explain_pwin_cache(self) -> None:
        vocab = _load_vocab_cached(_REPO_DIR / "vocab" / "vocab.json")
        catalog = _load_catalog_cached(_REPO_DIR / "vocab" / "catalog.json", vocab)
        with tempfile.TemporaryDirectory() as td:
            ckpt = Path(td) / "SILENT-test-v7-ema.pt"
            _save_tiny_ckpt(ckpt, vocab=vocab, catalog=catalog, character="SILENT")
            eng = AdvisorEngine(ckpt, device="cpu", models_dir=Path(td), vocab_dir=_REPO_DIR / "vocab")

            payload = _pack_rich_map_frame(vocab, catalog, hp=20, max_hp=70, gold=400)
            fr = parse_frame(payload)
            sample = eng.model.tok.encode_batch([fr], sort=True).samples()[0]
            cands = build_counterfactual_candidates(eng.model.tok.layout, vocab, catalog, fr, sample, max_candidates=32)

            kinds = {c.kind for c in cands}
            self.assertIn("hp", kinds)
            self.assertIn("gold", kinds)
            self.assertIn("relic", kinds)
            self.assertIn("potion", kinds)
            self.assertIn("card", kinds)
            # 1 HP + 1 Gold + 2 Potions + 3 Relics + 5 Card groups = 12 candidates
            self.assertEqual(len(cands), 12)
            # Every counterfactual keeps valid actions & non-empty tokens
            for c in cands:
                self.assertGreaterEqual(c.sample.counts[0], 2)
                self.assertEqual(c.sample.counts[3], sample.counts[3])

            # First explain_pwin request runs model and populates cache
            r1 = eng.handle_request({"op": "explain_pwin", "frame_hash": "ABCD1234", "max_items": 5}, payload)
            self.assertTrue(r1["ok"])
            self.assertEqual(r1["op"], "explain_pwin")
            self.assertEqual(r1["frame_hash"], "ABCD1234")
            self.assertFalse(r1["cached"])
            self.assertEqual(r1["evaluated"], 12)
            self.assertLessEqual(len(r1["positives"]), 5)
            self.assertLessEqual(len(r1["negatives"]), 5)
            for item in r1["positives"]:
                self.assertGreater(item["delta_logit"], 0.0)
            for item in r1["negatives"]:
                self.assertLess(item["delta_logit"], 0.0)

            # Second identical explain_pwin hits LRU cache cleanly
            r2 = eng.handle_request({"op": "explain_pwin", "frame_hash": "ABCD1234", "max_items": 5}, payload)
            self.assertTrue(r2["ok"])
            self.assertTrue(r2["cached"])
            self.assertEqual(r2["pwin"], r1["pwin"])

    def test_joint_single_pass_infer_with_explain_matches_plain_infer(self) -> None:
        vocab = _load_vocab_cached(_REPO_DIR / "vocab" / "vocab.json")
        catalog = _load_catalog_cached(_REPO_DIR / "vocab" / "catalog.json", vocab)
        with tempfile.TemporaryDirectory() as td:
            ckpt = Path(td) / "SILENT-joint-v7-ema.pt"
            _save_tiny_ckpt(ckpt, vocab=vocab, catalog=catalog, character="SILENT")
            eng = AdvisorEngine(ckpt, device="cpu", models_dir=Path(td), vocab_dir=_REPO_DIR / "vocab")
            payload = _pack_rich_map_frame(vocab, catalog, hp=20, max_hp=70, gold=400)

            r_plain = eng.handle_request(
                {"op": "infer", "id": 1, "game": "g-plain", "peek": True},
                payload,
            )
            self.assertTrue(r_plain["ok"])
            self.assertNotIn("explain", r_plain)

            r_joint = eng.handle_request(
                {
                    "op": "infer",
                    "id": 2,
                    "game": "g-joint",
                    "peek": True,
                    "with_explain": True,
                    "explain_max_items": 5,
                    "frame_hash": "FACE0001",
                },
                payload,
            )
            self.assertTrue(r_joint["ok"])
            self.assertIn("explain", r_joint)
            exp = r_joint["explain"]
            self.assertTrue(exp["ok"])
            self.assertFalse(exp["cached"])
            self.assertEqual(exp["frame_hash"], "FACE0001")
            self.assertEqual(exp["evaluated"], 12)
            # Joint batching must preserve bit-close identical policy & pwin on sample 0!
            self.assertAlmostEqual(r_joint["pwin"], r_plain["pwin"], places=4)
            self.assertEqual(r_joint["actions"][0]["row"], r_plain["actions"][0]["row"])

            # Repeat joint infer hits explain cache cleanly
            r_joint2 = eng.handle_request(
                {
                    "op": "infer",
                    "id": 3,
                    "game": "g-joint",
                    "peek": True,
                    "with_explain": True,
                    "explain_max_items": 5,
                    "frame_hash": "FACE0001",
                },
                payload,
            )
            self.assertTrue(r_joint2["explain"]["cached"])

            # explain_cached_only attaches cached explain in 0ms, and want_map_route=False defers to op='map_route'
            r_fast = eng.handle_request(
                {
                    "op": "infer",
                    "id": 4,
                    "game": "g-fast",
                    "peek": True,
                    "explain_cached_only": True,
                    "want_map_route": False,
                    "frame_hash": "FACE0002",
                },
                payload,
            )
            self.assertTrue(r_fast["ok"])
            self.assertIn("device", r_fast)
            self.assertTrue(r_fast["explain"]["cached"])
            r_mr = eng.handle_request(
                {
                    "op": "map_route",
                    "game": "g-fast",
                    "best_row": int(r_fast["actions"][0]["row"]),
                    "frame_hash": "FACE0002",
                },
                payload,
            )
            self.assertTrue(r_mr["ok"])
            self.assertEqual(r_mr["op"], "map_route")
            self.assertEqual(r_mr["frame_hash"], "FACE0002")
            self.assertIsInstance(r_mr["projected_path"], list)

    def test_enriched_combat_and_coop_dimensions_context_and_rollup(self) -> None:
        from spire.schema import CreatureCol, CreatureKind, IntentCol, OrbCol, PowerCol

        vocab = _load_vocab_cached(_REPO_DIR / "vocab" / "vocab.json")
        catalog = _load_catalog_cached(_REPO_DIR / "vocab" / "catalog.json", vocab)
        with tempfile.TemporaryDirectory() as td:
            ckpt = Path(td) / "DEFECT-rich-v7-ema.pt"
            _save_tiny_ckpt(ckpt, vocab=vocab, catalog=catalog, character="DEFECT")
            eng = AdvisorEngine(ckpt, device="cpu", models_dir=Path(td), vocab_dir=_REPO_DIR / "vocab")

            glob = np.zeros(GLOBAL_LEN, dtype=np.int32)
            glob[G.KIND] = int(Kind.COMBAT)
            glob[G.IN_COMBAT] = 1
            glob[G.N_SEATS] = 2
            glob[G.ASCENSION] = 10
            glob[G.ACT_INDEX] = 1
            glob[G.ACT_FLOOR] = 7
            glob[G.TOTAL_FLOOR] = 24
            glob[G.PLAYERS_ALIVE] = 2

            seats = np.zeros((2, N_COLS[Table.SEATS]), dtype=np.int32)
            seats[0, SeatCol.SEAT] = 0
            seats[0, SeatCol.CHARACTER_ID] = vocab.id("character", "DEFECT")
            seats[0, SeatCol.CREATURE_ROW] = 0
            seats[0, SeatCol.PRIVATE_VISIBLE] = 1
            seats[0, SeatCol.ALIVE] = 1
            seats[0, SeatCol.HP] = 55
            seats[0, SeatCol.MAX_HP] = 75
            seats[0, SeatCol.BLOCK] = 18
            seats[0, SeatCol.GOLD] = 100
            seats[0, SeatCol.ENERGY] = 3
            seats[0, SeatCol.MAX_ENERGY] = 4
            seats[0, SeatCol.STARS] = 3
            seats[0, SeatCol.POTION_SLOTS] = 3
            seats[0, SeatCol.HAND_COUNT] = 2
            seats[0, SeatCol.DECK_COUNT] = 10

            seats[1, SeatCol.SEAT] = 1
            seats[1, SeatCol.CHARACTER_ID] = vocab.id("character", "SILENT")
            seats[1, SeatCol.CREATURE_ROW] = 1
            seats[1, SeatCol.ALIVE] = 1
            seats[1, SeatCol.HP] = 14
            seats[1, SeatCol.MAX_HP] = 70
            seats[1, SeatCol.MAX_ENERGY] = 3

            creatures = np.zeros((3, N_COLS[Table.CREATURES]), dtype=np.int32)
            creatures[0, CreatureCol.KIND] = int(CreatureKind.PLAYER)
            creatures[0, CreatureCol.SEAT] = 0
            creatures[0, CreatureCol.HP] = 55
            creatures[0, CreatureCol.MAX_HP] = 75
            creatures[0, CreatureCol.BLOCK] = 18
            creatures[0, CreatureCol.ALIVE] = 1

            creatures[1, CreatureCol.KIND] = int(CreatureKind.PLAYER)
            creatures[1, CreatureCol.SEAT] = 1
            creatures[1, CreatureCol.HP] = 14
            creatures[1, CreatureCol.MAX_HP] = 70
            creatures[1, CreatureCol.ALIVE] = 1

            creatures[2, CreatureCol.KIND] = int(CreatureKind.ENEMY)
            creatures[2, CreatureCol.SEAT] = -1
            creatures[2, CreatureCol.HP] = 120
            creatures[2, CreatureCol.MAX_HP] = 150
            creatures[2, CreatureCol.ALIVE] = 1
            creatures[2, CreatureCol.POWER_OFF] = 0
            creatures[2, CreatureCol.POWER_CNT] = 1
            creatures[2, CreatureCol.INTENT_OFF] = 0
            creatures[2, CreatureCol.INTENT_CNT] = 1

            pow_id = vocab.id("power", "STRENGTH_POWER")
            powers = np.zeros((1, N_COLS[Table.POWERS]), dtype=np.int32)
            powers[0, PowerCol.OWNER_ROW] = 2
            powers[0, PowerCol.POWER_ID] = pow_id
            powers[0, PowerCol.AMOUNT] = 5
            powers[0, PowerCol.APPLIER_ROW] = -1
            powers[0, PowerCol.VISIBLE_MASK] = 0xF

            intents = np.zeros((1, N_COLS[Table.INTENTS]), dtype=np.int32)
            intents[0, IntentCol.OWNER_ROW] = 2
            intents[0, IntentCol.INTENT_TYPE] = 1
            intents[0, IntentCol.DMG_SEAT0] = 18
            intents[0, IntentCol.HITS] = 2

            orbs = np.zeros((2, N_COLS[Table.ORBS]), dtype=np.int32)
            frost_id = vocab.id("orb", "FROST_ORB")
            for oi in range(2):
                orbs[oi, OrbCol.SEAT] = 0
                orbs[oi, OrbCol.POS] = oi
                orbs[oi, OrbCol.ORB_ID] = frost_id

            cards = np.zeros((2, N_COLS[Table.CARDS]), dtype=np.int32)
            c0 = vocab.id("card", "ZAP") or 2
            c1 = vocab.id("card", "DUALCAST") or 3
            for idx_c, cid in enumerate((c0, c1)):
                cards[idx_c, CardCol.ZONE] = int(Zone.HAND)
                cards[idx_c, CardCol.SEAT] = 0
                cards[idx_c, CardCol.POS] = idx_c
                cards[idx_c, CardCol.COUNT] = 1
                cards[idx_c, CardCol.CARD_ID] = cid
                cards[idx_c, CardCol.UPGRADE_LEVEL] = 1 if idx_c == 0 else 0
                cards[idx_c, CardCol.LINK_ROW] = -1

            acts = np.zeros((1, N_COLS[Table.ACTIONS]), dtype=np.int32)
            acts[0, ActionCol.VERB] = int(Verb.END_TURN)
            acts[0, ActionCol.SEAT] = 0
            acts[0, ActionCol.SRC_TABLE] = -1
            acts[0, ActionCol.SRC_ROW] = -1
            acts[0, ActionCol.TGT_ROW] = -1

            tbl_map = {
                Table.SEATS: seats,
                Table.CREATURES: creatures,
                Table.POWERS: powers,
                Table.INTENTS: intents,
                Table.ORBS: orbs,
                Table.CARDS: cards,
                Table.ACTIONS: acts,
            }
            dir_words: list[int] = []
            data_chunks: list[bytes] = []
            off = DATA_OFFSET
            for t in range(N_TABLES):
                arr = tbl_map.get(Table(t), np.zeros((0, N_COLS[t]), dtype=np.int32))
                raw_b = arr.astype("<i4").tobytes()
                dir_words.extend([t, arr.shape[0], N_COLS[t], off, 0])
                data_chunks.append(raw_b)
                off += len(raw_b)
            hdr = np.zeros(HEADER_LEN, dtype=np.int32)
            hdr[H.MAGIC] = FRAME_MAGIC
            hdr[H.SCHEMA_VERSION] = SCHEMA_VERSION
            hdr[H.MSG_TYPE] = int(MsgType.OBS)
            hdr[H.VOCAB_HASH] = int(vocab.hash)
            hdr[H.CATALOG_HASH] = int(catalog.hash)
            hdr[H.EPISODE_ID] = 2
            hdr[H.STEP_ID] = 1
            hdr[H.FRAME_BYTES] = off
            hdr[H.N_TABLES] = N_TABLES
            hdr[H.GLOBAL_LEN] = GLOBAL_LEN
            hdr[H.N_ACTIONS] = 1
            payload = (
                hdr.astype("<i4").tobytes()
                + glob.astype("<i4").tobytes()
                + struct.pack(f"<{len(dir_words)}i", *dir_words)
                + b"".join(data_chunks)
            )

            fr = parse_frame(payload)
            samp = eng.model.tok.encode_batch([fr], sort=True).samples()[0]
            cands = build_counterfactual_candidates(eng.model.tok.layout, vocab, catalog, fr, samp, max_candidates=30)
            kinds = {c.kind for c in cands}
            for want_k in ("max_energy", "block", "stars", "ally_hp", "enemy_intent", "enemy_power", "orb", "card"):
                self.assertIn(want_k, kinds, f"missing enriched dimension {want_k} in {kinds}")

            resp = eng.handle_request({"op": "explain_pwin", "frame_hash": "RICH0001", "max_items": 5}, payload)
            self.assertTrue(resp["ok"])
            self.assertIn("context", resp)
            self.assertEqual(resp["context"]["incoming_dmg"], 36)
            self.assertEqual(resp["context"]["upgrade_count"], 1)
            self.assertEqual(resp["context"]["n_seats"], 2)
            self.assertIn("category_impacts", resp)
            self.assertIsInstance(resp["category_impacts"], list)


if __name__ == "__main__":
    unittest.main()
