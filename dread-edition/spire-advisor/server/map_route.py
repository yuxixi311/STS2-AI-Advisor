"""SpireNet neural lookahead route projection for Act Map decisions.

Given a live MAP OBS Frame and the recommended top-1 TRAVEL action, walks forward along
the Act's MAP_NODES / MAP_EDGES DAG all the way to the Act Boss:
  - Single-child hops advance immediately with zero model calls.
  - At every multi-child fork, synthesizes a schema-valid child MAP Frame (updating
    CUR_ROW/CUR_COL/floors, MAP_NODES states, projected arrival HP, and TRAVEL ACTIONS
    while preserving all v1 tables & extension trailers untouched) and re-asks the
    loaded SpireNet model for argmax child.
  - Strictly read-only, bounded by a tight wall-clock budget (default 220 ms) so even
    slow CPUs / Steam Deck never lag.
"""
from __future__ import annotations

import math
import struct
import time
from typing import Any, Callable

import numpy as np

from spire.proto import Frame, parse_frame
from spire.schema import (
    ActionCol,
    DATA_OFFSET,
    DIR_STRIDE,
    FrameFlag,
    G,
    H,
    Kind,
    MapEdgeCol,
    MapNodeCol,
    MapNodeFlag,
    MapNodeState,
    N_COLS,
    N_TABLES,
    SeatCol,
    Table,
    Verb,
    WORD,
)

MAX_PROJECTED_HOPS = 32

# Per-act flat HP expectations matching legacy route.rs projection tables (Act 1 / 2 / 3).
_MONSTER_HP_LOSS = (6.0, 10.0, 14.0)
_ELITE_HP_LOSS = (14.0, 20.0, 26.0)
_UNKNOWN_HP_LOSS = 4.0
_ANCIENT_HP_LOSS = 4.0
_REST_HEAL_FRAC = 0.30


def _fnv1a32_bytes(data: bytes) -> int:
    h = 2166136261
    for b in data:
        h ^= b
        h = (h * 16777619) & 0xFFFFFFFF
    return h


def _point_type_name(vocab: Any, pt_id: int) -> str:
    if vocab is None:
        return ""
    cat = vocab.categories.get("enum:MapPointType")
    if cat is None or not (0 <= pt_id < len(cat.entries)):
        return ""
    return str(cat.entries[pt_id])


def project_hp_after_room(hp: float, max_hp: float, point_type: str, act_index: int) -> float:
    """Expected HP after resolving a room of ``point_type`` in ``act_index`` (0-based)."""
    slot = max(0, min(2, int(act_index)))
    kind = (point_type or "").lower().replace("_", "")
    if kind == "monster":
        hp = hp - _MONSTER_HP_LOSS[slot]
    elif kind == "elite":
        hp = hp - _ELITE_HP_LOSS[slot]
    elif kind == "ancient":
        hp = hp - _ANCIENT_HP_LOSS
    elif kind == "unknown":
        hp = hp - _UNKNOWN_HP_LOSS
    elif kind == "restsite":
        hp = hp + math.floor(max(0.0, max_hp) * _REST_HEAL_FRAC)
    if max_hp > 0.0:
        hp = min(hp, max_hp)
    return max(1.0, hp)


def build_map_fork_frame(
    base_frame: Frame,
    *,
    cur_node_row: int,
    walked_node_rows: set[int],
    child_node_rows: list[int],
    projected_hp: int,
    floor_delta: int,
    acting_seat: int,
) -> Frame | None:
    """Synthesize a schema-valid MAP Frame placed at ``cur_node_row`` offering ``child_node_rows``."""
    raw_payload = getattr(base_frame, "payload", None)
    if raw_payload is None:
        return None
    raw_bytes = bytes(raw_payload)

    map_nodes = np.array(base_frame.tables[int(Table.MAP_NODES)], dtype="<i4", copy=True)
    if cur_node_row < 0 or cur_node_row >= len(map_nodes):
        return None

    # Update MAP_NODES state column: old CURRENT/walked -> VISITED, cur -> CURRENT, children -> REACHABLE.
    st_col = int(MapNodeCol.STATE)
    cur_mask = map_nodes[:, st_col] == int(MapNodeState.CURRENT)
    map_nodes[cur_mask, st_col] = int(MapNodeState.VISITED)
    reach_mask = map_nodes[:, st_col] == int(MapNodeState.REACHABLE)
    map_nodes[reach_mask, st_col] = int(MapNodeState.NORMAL)
    for w in walked_node_rows:
        if 0 <= w < len(map_nodes):
            map_nodes[w, st_col] = int(MapNodeState.VISITED)
    map_nodes[cur_node_row, st_col] = int(MapNodeState.CURRENT)
    for ch in child_node_rows:
        if 0 <= ch < len(map_nodes):
            map_nodes[ch, st_col] = int(MapNodeState.REACHABLE)

    # Update acting seat HP.
    seats = np.array(base_frame.tables[int(Table.SEATS)], dtype="<i4", copy=True)
    if 0 <= acting_seat < len(seats):
        max_hp = int(seats[acting_seat, int(SeatCol.MAX_HP)])
        clamped_hp = max(1, min(projected_hp, max_hp)) if max_hp > 0 else max(1, projected_hp)
        seats[acting_seat, int(SeatCol.HP)] = clamped_hp

    # Update GLOBAL vector (CUR_ROW, CUR_COL, ACT_FLOOR, TOTAL_FLOOR).
    gvals = np.array(base_frame.gvals, dtype="<i4", copy=True)
    gvals[int(G.CUR_ROW)] = int(map_nodes[cur_node_row, int(MapNodeCol.ROW)])
    gvals[int(G.CUR_COL)] = int(map_nodes[cur_node_row, int(MapNodeCol.COL)])
    if floor_delta > 0:
        gvals[int(G.ACT_FLOOR)] = int(gvals[int(G.ACT_FLOOR)]) + floor_delta
        gvals[int(G.TOTAL_FLOOR)] = int(gvals[int(G.TOTAL_FLOOR)]) + floor_delta

    # Build canonical ACTIONS table: one Verb.TRAVEL row per child, sorted by (row, col).
    ordered_children = sorted(
        child_node_rows,
        key=lambda r: (int(map_nodes[r, int(MapNodeCol.ROW)]), int(map_nodes[r, int(MapNodeCol.COL)])),
    )
    act_ncols = int(N_COLS[int(Table.ACTIONS)])
    actions = np.zeros((len(ordered_children), act_ncols), dtype="<i4")
    for i, ch in enumerate(ordered_children):
        actions[i, int(ActionCol.VERB)] = int(Verb.TRAVEL)
        actions[i, int(ActionCol.SEAT)] = int(acting_seat)
        actions[i, int(ActionCol.SRC_TABLE)] = int(Table.MAP_NODES)
        actions[i, int(ActionCol.SRC_ROW)] = int(ch)
        actions[i, int(ActionCol.TGT_ROW)] = -1
        actions[i, int(ActionCol.AUX)] = 0
        actions[i, int(ActionCol.FLAGS)] = 0

    # Repack v1 tables (0..15) and adjust extension trailer offsets cleanly.
    n_v1 = int(N_TABLES)
    dir_arr = np.zeros((n_v1, int(DIR_STRIDE)), dtype="<i4")
    v1_bytes: list[bytes] = []
    cur_off = int(DATA_OFFSET)
    for tid in range(n_v1):
        if tid == int(Table.SEATS):
            arr = seats
        elif tid == int(Table.MAP_NODES):
            arr = map_nodes
        elif tid == int(Table.ACTIONS):
            arr = actions
        else:
            arr = base_frame.tables[tid]
        arr_c = np.ascontiguousarray(arr, dtype="<i4")
        raw_b = arr_c.tobytes()
        h32 = _fnv1a32_bytes(raw_b)
        h_i32 = h32 - (1 << 32) if h32 >= (1 << 31) else h32
        dir_arr[tid, 0] = tid
        dir_arr[tid, 1] = int(arr_c.shape[0])
        dir_arr[tid, 2] = int(N_COLS[tid])
        dir_arr[tid, 3] = cur_off
        dir_arr[tid, 4] = h_i32
        v1_bytes.append(raw_b)
        cur_off += len(raw_b)

    new_x0 = cur_off
    orig_hdr = np.array(base_frame.header, dtype="<i4", copy=True)
    n_tab_total = int(orig_hdr[int(H.N_TABLES)])
    trailer_bytes = bytearray()
    if n_tab_total > n_v1:
        old_x0 = int(DATA_OFFSET) + sum(
            int(r) * int(c) * int(WORD) for r, c in zip(base_frame.rows, N_COLS) if int(r) > 0
        )
        pos = old_x0
        dir_sz = int(DIR_STRIDE) * int(WORD)
        while pos + dir_sz <= len(raw_bytes):
            tid, nr, nc, _off, h_i32 = struct.unpack_from("<5i", raw_bytes, pos)
            data_len = nr * nc * int(WORD)
            if pos + dir_sz + data_len > len(raw_bytes):
                break
            new_off = new_x0 + len(trailer_bytes) + dir_sz
            trailer_bytes.extend(struct.pack("<5i", tid, nr, nc, new_off, h_i32))
            trailer_bytes.extend(raw_bytes[pos + dir_sz : pos + dir_sz + data_len])
            pos += dir_sz + data_len

    total_bytes = new_x0 + len(trailer_bytes)
    orig_hdr[int(H.STEP_ID)] = int(base_frame.step_id) + max(1, floor_delta)
    orig_hdr[int(H.FRAME_BYTES)] = total_bytes
    orig_hdr[int(H.FLAGS)] = int(orig_hdr[int(H.FLAGS)]) & ~int(FrameFlag.ELIDED)
    orig_hdr[int(H.N_ACTIONS)] = len(ordered_children)
    orig_hdr[int(H.AUTO_STEPS)] = 0

    buf = bytearray(total_bytes)
    buf[0:64] = np.ascontiguousarray(orig_hdr, dtype="<i4").tobytes()
    buf[64:320] = np.ascontiguousarray(gvals, dtype="<i4").tobytes()
    buf[320:640] = np.ascontiguousarray(dir_arr, dtype="<i4").tobytes()
    p = int(DATA_OFFSET)
    for raw_b in v1_bytes:
        n_b = len(raw_b)
        buf[p : p + n_b] = raw_b
        p += n_b
    if trailer_bytes:
        buf[p:] = trailer_bytes

    return parse_frame(bytes(buf), verify_hashes=False)


def project_map_route(
    frame: Frame,
    best_action_row: int,
    *,
    vocab: Any,
    score_fn: Callable[[Frame], np.ndarray | None],
    max_budget_ms: float = 220.0,
) -> list[dict[str, Any]]:
    """Project the full Act route from the recommended top-1 TRAVEL action to the Act Boss."""
    if int(frame.gvals[int(G.KIND)]) != int(Kind.MAP):
        return []
    actions = frame.tables[int(Table.ACTIONS)]
    map_nodes = frame.tables[int(Table.MAP_NODES)]
    map_edges = frame.tables[int(Table.MAP_EDGES)]
    seats = frame.tables[int(Table.SEATS)]
    if len(actions) == 0 or len(map_nodes) == 0 or not (0 <= best_action_row < len(actions)):
        return []
    if (
        int(actions[best_action_row, int(ActionCol.VERB)]) != int(Verb.TRAVEL)
        or int(actions[best_action_row, int(ActionCol.SRC_TABLE)]) != int(Table.MAP_NODES)
    ):
        return []

    start_node = int(actions[best_action_row, int(ActionCol.SRC_ROW)])
    n_nodes = len(map_nodes)
    if not (0 <= start_node < n_nodes):
        return []

    # Build adjacency list sorted by (row, col).
    adj: list[list[int]] = [[] for _ in range(n_nodes)]
    for i in range(len(map_edges)):
        u = int(map_edges[i, int(MapEdgeCol.FROM_NODE_ROW)])
        v = int(map_edges[i, int(MapEdgeCol.TO_NODE_ROW)])
        if 0 <= u < n_nodes and 0 <= v < n_nodes and u != v and v not in adj[u]:
            adj[u].append(v)

    boss_node = -1
    second_boss_node = -1
    max_regular_row = -1
    min_post_start_row = 1 << 30
    for r in range(n_nodes):
        flags = int(map_nodes[r, int(MapNodeCol.FLAGS)])
        nrow = int(map_nodes[r, int(MapNodeCol.ROW)])
        if (flags & int(MapNodeFlag.BOSS)) != 0:
            boss_node = r
        elif (flags & int(MapNodeFlag.SECOND_BOSS)) != 0:
            second_boss_node = r
        else:
            if nrow > max_regular_row:
                max_regular_row = nrow
            if (flags & int(MapNodeFlag.START)) == 0 and nrow < min_post_start_row:
                min_post_start_row = nrow

    # Fill implicit links matching STS2 map travel rules:
    #   - Start node (row 0) -> all nodes on first regular row if no explicit edges
    #   - Last regular row -> BossMapPoint if no explicit edge
    #   - BossMapPoint -> SecondBossMapPoint on A10 double boss
    for r in range(n_nodes):
        flags = int(map_nodes[r, int(MapNodeCol.FLAGS)])
        nrow = int(map_nodes[r, int(MapNodeCol.ROW)])
        if not adj[r]:
            if (flags & int(MapNodeFlag.START)) != 0 and min_post_start_row < (1 << 29):
                adj[r] = [
                    k
                    for k in range(n_nodes)
                    if int(map_nodes[k, int(MapNodeCol.ROW)]) == min_post_start_row
                    and (int(map_nodes[k, int(MapNodeCol.FLAGS)]) & (int(MapNodeFlag.BOSS) | int(MapNodeFlag.SECOND_BOSS))) == 0
                ]
            elif nrow == max_regular_row and boss_node >= 0 and (flags & (int(MapNodeFlag.BOSS) | int(MapNodeFlag.SECOND_BOSS))) == 0:
                adj[r] = [boss_node]
            elif r == boss_node and second_boss_node >= 0:
                adj[r] = [second_boss_node]
        adj[r].sort(key=lambda k: (int(map_nodes[k, int(MapNodeCol.ROW)]), int(map_nodes[k, int(MapNodeCol.COL)])))

    acting_seat = int(frame.gvals[int(G.ACTING_SEAT)])
    if acting_seat < 0 or acting_seat >= len(seats):
        acting_seat = 0
    hp = float(seats[acting_seat, int(SeatCol.HP)]) if len(seats) > 0 else 60.0
    max_hp = float(seats[acting_seat, int(SeatCol.MAX_HP)]) if len(seats) > 0 else hp
    act_index = int(frame.gvals[int(G.ACT_INDEX)])

    t0 = time.perf_counter()
    budget_s = max(0.02, float(max_budget_ms) / 1000.0)
    path: list[dict[str, Any]] = []
    seen: set[int] = set()
    walked_before_cur: set[int] = set()
    cur = start_node

    for hop in range(MAX_PROJECTED_HOPS):
        if cur in seen or not (0 <= cur < n_nodes):
            break
        seen.add(cur)
        row_i = int(map_nodes[cur, int(MapNodeCol.ROW)])
        col_i = int(map_nodes[cur, int(MapNodeCol.COL)])
        pt_name = _point_type_name(vocab, int(map_nodes[cur, int(MapNodeCol.POINT_TYPE)]))
        path.append(
            {
                "col": col_i,
                "row": row_i,
                "hop": hop,
                "hp": int(round(hp)),
                "type": pt_name,
            }
        )
        hp = project_hp_after_room(hp, max_hp, pt_name, act_index)
        children = [c for c in adj[cur] if c not in seen]
        if not children:
            break
        if len(children) == 1:
            walked_before_cur.add(cur)
            cur = children[0]
            continue

        # Multi-child fork: ask SpireNet unless wall-clock budget is exhausted.
        if (time.perf_counter() - t0) >= budget_s:
            # Ultra-slow CPU fallback: complete the remaining hops cleanly to Boss so the drawn
            # map line never terminates abruptly mid-act.
            def _fallback_key(node_row: int) -> tuple[float, int]:
                pt = _point_type_name(vocab, int(map_nodes[node_row, int(MapNodeCol.POINT_TYPE)])).lower().replace("_", "")
                low_hp = max_hp > 0 and (hp / max_hp) < 0.45
                score = {
                    "boss": 100.0,
                    "treasure": 8.0,
                    "restsite": 9.0 if low_hp else 4.0,
                    "shop": 5.0,
                    "elite": 1.0 if low_hp else 6.0,
                    "unknown": 4.5,
                    "monster": 3.5,
                }.get(pt, 3.0)
                return (-score, int(map_nodes[node_row, int(MapNodeCol.COL)]))

            walked_before_cur.add(cur)
            cur = min(children, key=_fallback_key)
            continue

        fork_frame = build_map_fork_frame(
            frame,
            cur_node_row=cur,
            walked_node_rows=walked_before_cur,
            child_node_rows=children,
            projected_hp=int(round(hp)),
            floor_delta=hop + 1,
            acting_seat=acting_seat,
        )
        if fork_frame is None:
            break
        logits = score_fn(fork_frame)
        if logits is None or len(logits) != len(children):
            break
        best_child_idx = int(np.argmax(logits))
        if not (0 <= best_child_idx < len(children)):
            break
        walked_before_cur.add(cur)
        cur = children[best_child_idx]

    return path
