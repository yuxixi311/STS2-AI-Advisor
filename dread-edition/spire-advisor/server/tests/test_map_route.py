"""Unit tests for SpireNet neural Act-map route projection (map_route.py)."""
from __future__ import annotations

import struct
import sys
from pathlib import Path

import numpy as np

_SERVER_DIR = Path(__file__).resolve().parents[1]
if str(_SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(_SERVER_DIR))

from map_route import build_map_fork_frame, project_hp_after_room, project_map_route
from spire.proto import parse_frame
from spire.schema import (
    ActionCol,
    DATA_OFFSET,
    DIR_STRIDE,
    FRAME_MAGIC,
    G,
    GLOBAL_LEN,
    H,
    HEADER_LEN,
    Kind,
    MapEdgeCol,
    MapNodeCol,
    MapNodeFlag,
    MapNodeState,
    MsgType,
    N_COLS,
    N_TABLES,
    SCHEMA_VERSION,
    SeatCol,
    Table,
    Verb,
    WORD,
)
from spire.vocab import Vocab, make_synthetic_vocab


def _fnv1a32(data: bytes) -> int:
    h = 2166136261
    for b in data:
        h ^= b
        h = (h * 16777619) & 0xFFFFFFFF
    return h


def _make_map_frame(vocab) -> tuple:
    pt_cat = vocab.categories["enum:MapPointType"].index
    pt_monster = pt_cat.get("Monster", 1)
    pt_elite = pt_cat.get("Elite", 2)
    pt_rest = pt_cat.get("RestSite", 3)
    pt_boss = pt_cat.get("Boss", 4)

    # DAG:
    #   node 0: (row=1, col=1, Monster, REACHABLE) -> [node 1 (row=2, col=0, Elite), node 2 (row=2, col=2, RestSite)]
    #   node 1: (row=2, col=0, Elite) -> [node 3 (row=3, col=1, Monster)]
    #   node 2: (row=2, col=2, RestSite) -> [node 3 (row=3, col=1, Monster)]
    #   node 3: (row=3, col=1, Monster) -> [node 4 (row=4, col=1, Boss, BOSS)]
    #   node 4: (row=4, col=1, Boss, BOSS)
    map_nodes = np.array(
        [
            [1, 1, pt_monster, int(MapNodeState.REACHABLE), 0, 0],
            [2, 0, pt_elite, int(MapNodeState.NORMAL), 0, 0],
            [2, 2, pt_rest, int(MapNodeState.NORMAL), 0, 0],
            [3, 1, pt_monster, int(MapNodeState.NORMAL), 0, 0],
            [4, 1, pt_boss, int(MapNodeState.NORMAL), 0, int(MapNodeFlag.BOSS)],
        ],
        dtype="<i4",
    )
    map_edges = np.array(
        [
            [0, 1],
            [0, 2],
            [1, 3],
            [2, 3],
            [3, 4],
        ],
        dtype="<i4",
    )
    seats = np.zeros((1, int(N_COLS[int(Table.SEATS)])), dtype="<i4")
    seats[0, int(SeatCol.SEAT)] = 0
    seats[0, int(SeatCol.ALIVE)] = 1
    seats[0, int(SeatCol.HP)] = 50
    seats[0, int(SeatCol.MAX_HP)] = 80

    actions = np.zeros((1, int(N_COLS[int(Table.ACTIONS)])), dtype="<i4")
    actions[0, int(ActionCol.VERB)] = int(Verb.TRAVEL)
    actions[0, int(ActionCol.SEAT)] = 0
    actions[0, int(ActionCol.SRC_TABLE)] = int(Table.MAP_NODES)
    actions[0, int(ActionCol.SRC_ROW)] = 0
    actions[0, int(ActionCol.TGT_ROW)] = -1

    gvals = np.zeros(int(GLOBAL_LEN), dtype="<i4")
    gvals[int(G.KIND)] = int(Kind.MAP)
    gvals[int(G.N_SEATS)] = 1
    gvals[int(G.ACTING_SEAT)] = 0
    gvals[int(G.ACT_INDEX)] = 0
    gvals[int(G.ACT_FLOOR)] = 1
    gvals[int(G.TOTAL_FLOOR)] = 1
    gvals[int(G.CUR_ROW)] = 0
    gvals[int(G.CUR_COL)] = 1

    tables = {}
    for tid in range(int(N_TABLES)):
        if tid == int(Table.SEATS):
            tables[tid] = seats
        elif tid == int(Table.MAP_NODES):
            tables[tid] = map_nodes
        elif tid == int(Table.MAP_EDGES):
            tables[tid] = map_edges
        elif tid == int(Table.ACTIONS):
            tables[tid] = actions
        else:
            tables[tid] = np.zeros((0, int(N_COLS[tid])), dtype="<i4")

    dir_arr = np.zeros((int(N_TABLES), int(DIR_STRIDE)), dtype="<i4")
    cur_off = int(DATA_OFFSET)
    v1_bytes = []
    for tid in range(int(N_TABLES)):
        raw = np.ascontiguousarray(tables[tid], dtype="<i4").tobytes()
        h32 = _fnv1a32(raw)
        h_i32 = h32 - (1 << 32) if h32 >= (1 << 31) else h32
        dir_arr[tid] = [tid, tables[tid].shape[0], int(N_COLS[tid]), cur_off, h_i32]
        v1_bytes.append(raw)
        cur_off += len(raw)

    hdr = np.zeros(int(HEADER_LEN), dtype="<i4")
    hdr[int(H.MAGIC)] = int(FRAME_MAGIC)
    hdr[int(H.SCHEMA_VERSION)] = int(SCHEMA_VERSION)
    hdr[int(H.MSG_TYPE)] = int(MsgType.OBS)
    hdr[int(H.N_TABLES)] = int(N_TABLES)
    hdr[int(H.GLOBAL_LEN)] = int(GLOBAL_LEN)
    hdr[int(H.FRAME_BYTES)] = cur_off
    hdr[int(H.N_ACTIONS)] = len(actions)
    hdr[int(H.STEP_ID)] = 1

    buf = bytearray(cur_off)
    buf[0:64] = hdr.tobytes()
    buf[64:320] = gvals.tobytes()
    buf[320:640] = dir_arr.tobytes()
    p = int(DATA_OFFSET)
    for raw in v1_bytes:
        buf[p : p + len(raw)] = raw
        p += len(raw)

    return parse_frame(bytes(buf), verify_hashes=False)


def test_project_hp_after_room_scales_by_act_and_clamps() -> None:
    assert project_hp_after_room(50.0, 80.0, "Monster", 0) == 44.0
    assert project_hp_after_room(50.0, 80.0, "Elite", 2) == 24.0
    assert project_hp_after_room(70.0, 80.0, "RestSite", 0) == 80.0
    assert project_hp_after_room(5.0, 80.0, "Elite", 2) == 1.0


def test_project_map_route_queries_forks_and_reaches_boss() -> None:
    vocab = Vocab(make_synthetic_vocab())
    frame = _make_map_frame(vocab)

    fork_calls = []

    def fake_score(fork_frame):
        fork_calls.append(fork_frame)
        # Expect 2 children at row=2: col=0 (Elite, idx 0) and col=2 (RestSite, idx 1).
        # Verify synthetic frame updated CUR_ROW/CUR_COL, HP (50 - 6 = 44), and MAP_NODES states.
        assert int(fork_frame.gvals[int(G.CUR_ROW)]) == 1
        assert int(fork_frame.gvals[int(G.CUR_COL)]) == 1
        assert int(fork_frame.tables[int(Table.SEATS)][0, int(SeatCol.HP)]) == 44
        mn = fork_frame.tables[int(Table.MAP_NODES)]
        assert int(mn[0, int(MapNodeCol.STATE)]) == int(MapNodeState.CURRENT)
        assert int(mn[1, int(MapNodeCol.STATE)]) == int(MapNodeState.REACHABLE)
        assert int(mn[2, int(MapNodeCol.STATE)]) == int(MapNodeState.REACHABLE)
        assert fork_frame.n_actions == 2
        # Prefer child 1 (RestSite at row=2, col=2)
        return np.array([0.2, 1.5], dtype=np.float32)

    path = project_map_route(frame, 0, vocab=vocab, score_fn=fake_score, max_budget_ms=500.0)
    assert len(fork_calls) == 1  # Only the 1 fork queried; single-child hops used 0 model calls!
    assert [(s["row"], s["col"]) for s in path] == [(1, 1), (2, 2), (3, 1), (4, 1)]
    # HP walk: start 50 -> after Monster (-6) = 44 -> after Rest (+24) = 68 -> after Monster (-6) = 62
    assert [s["hp"] for s in path] == [50, 44, 68, 62]


def test_project_map_route_returns_empty_for_non_map() -> None:
    vocab = Vocab(make_synthetic_vocab())
    frame = _make_map_frame(vocab)
    g = np.array(frame.gvals, dtype="<i4", copy=True)
    g[int(G.KIND)] = int(Kind.COMBAT)
    buf = bytearray(bytes(frame.payload))
    buf[64:320] = g.tobytes()
    combat_frame = parse_frame(bytes(buf), verify_hashes=False)
    assert project_map_route(combat_frame, 0, vocab=vocab, score_fn=lambda _: None) == []
