"""Counterfactual win-rate attribution for SpireAdvisor (exact batched Leave-One-Out on SpireNet).

Runs strictly on-demand (when the user hovers/clicks/toggles the Win-Rate breakdown popup) with zero
overhead during normal gameplay. Constructs up to ``max_candidates`` (default 32) counterfactual
variants of the current tokenized ``Sample`` (dropping each owned relic, owned potion, grouped deck/hand
card, active combat power, or resetting HP / MaxHP / Gold to neutral baselines) and evaluates the entire
batch in ONE ``SpireNet`` forward pass (~162 ms on CUDA, ~230-290 ms on CPU).
"""
from __future__ import annotations

import math
import time
from collections import OrderedDict
from dataclasses import dataclass
from typing import Any, Mapping, Sequence

import numpy as np
import torch

from spire.proto import Frame
from spire.schema import (
    CardCol,
    CreatureCol,
    CreatureKind,
    G,
    ItemZone,
    PotionCol,
    PowerCol,
    RelicCol,
    SeatCol,
    Zone,
)
from spire.tokenize import Ent, Sample, TokenLayout

_STARTER_MAX_HP: Mapping[str, int] = {
    "IRONCLAD": 80,
    "SILENT": 70,
    "DEFECT": 75,
    "NECROBINDER": 66,
    "REGENT": 75,
    "FOOL": 70,
}

_OWNED_COMBAT_ZONES: frozenset[int] = frozenset(
    {int(Zone.HAND), int(Zone.DRAW), int(Zone.DISCARD), int(Zone.EXHAUST), int(Zone.PLAY)}
)
_OWNED_ALL_ZONES: frozenset[int] = _OWNED_COMBAT_ZONES | frozenset({int(Zone.DECK)})

# Thresholds for suppressing trivial attribution noise (neither padded nor forced to 5 items).
MIN_ABS_LOGIT: float = 0.045
MIN_ABS_PWIN: float = 0.005


@dataclass(frozen=True)
class _Candidate:
    kind: str  # "relic" | "card" | "potion" | "power" | "hp" | "max_hp" | "gold"
    item_id: str
    sample: Sample
    upgraded: int = 0
    enchant_id: str = ""
    count: int = 1
    val: int = 0
    max_val: int = 0
    ref_val: int = 0


def _safe_vocab_name(vocab: Any, cat: str, idx: int) -> str:
    if idx <= 1:  # 0 = <PAD>, 1 = <UNK>
        return ""
    try:
        name = vocab.name(cat, int(idx))
    except Exception:
        return ""
    return "" if name in ("<PAD>", "<UNK>") else str(name)


def _clamp_i16(x: int) -> int:
    if x < -32768:
        return -32768
    if x > 32767:
        return 32767
    return int(x)


def _slot_or(layout: TokenLayout, ent: Ent, col: int) -> int:
    try:
        return layout.slot(ent, col)
    except KeyError:
        return -1


def _drop_rows_from_sample(
    base: Sample,
    drop_rows: set[int],
    *,
    seat_tok_idx: int = -1,
    seat_slot_deltas: Mapping[int, int] | None = None,
    creature_tok_idx: int = -1,
    creature_slot_deltas: Mapping[int, int] | None = None,
    deck_count_slot: int = -1,
) -> Sample:
    """Create a schema-consistent counterfactual Sample with ``drop_rows`` (and their children/vars) removed."""
    n_tok, n_kid, n_var, n_act = base.counts
    n_total = len(base.types)
    act_start = n_tok + n_kid + n_var

    # Never drop GLOBAL(0), DECISION(1), SEAT, or ACTION rows.
    drop = {r for r in drop_rows if 2 <= r < act_start and int(base.types[r]) != int(Ent.SEAT)}
    if seat_tok_idx in drop:
        drop.discard(seat_tok_idx)

    # Transitively drop kids/vars whose owner row (rel[:, 0]) is dropped (2 passes covers token -> kid -> var).
    if drop:
        for _ in range(2):
            added = False
            for r in range(n_tok, act_start):
                if r not in drop and int(base.rel[r, 0]) in drop:
                    drop.add(r)
                    added = True
            if not added:
                break

    keep_mask = np.ones(n_total, dtype=np.bool_)
    for r in drop:
        keep_mask[r] = False
    kept = np.flatnonzero(keep_mask)

    old_to_new = np.full(n_total, -1, dtype=np.int16)
    old_to_new[kept] = np.arange(len(kept), dtype=np.int16)

    t1 = n_tok
    k1 = t1 + n_kid
    v1 = k1 + n_var
    new_counts = (
        int(keep_mask[0:t1].sum()),
        int(keep_mask[t1:k1].sum()),
        int(keep_mask[k1:v1].sum()),
        int(keep_mask[v1:n_total].sum()),
    )

    new_types = base.types[kept].copy()
    new_raw = base.raw[kept].copy()

    src_rel = base.rel[kept]
    valid_rel = (src_rel >= 0) & (src_rel < n_total)
    safe_idx = np.where(valid_rel, src_rel, 0)
    new_rel = np.where(valid_rel, old_to_new[safe_idx], np.int16(-1)).astype(np.int16)

    if base.edges.shape[0] > 0:
        e0 = old_to_new[base.edges[:, 0]]
        e1 = old_to_new[base.edges[:, 1]]
        ok = (e0 >= 0) & (e1 >= 0)
        if bool(ok.any()):
            new_edges = np.column_stack([e0[ok], e1[ok], base.edges[ok, 2]]).astype(np.int16)
        else:
            new_edges = np.zeros((0, 3), dtype=np.int16)
    else:
        new_edges = base.edges

    if seat_tok_idx >= 0 and seat_slot_deltas:
        new_seat = int(old_to_new[seat_tok_idx])
        if new_seat >= 0:
            for slot, delta in seat_slot_deltas.items():
                if slot >= 0 and delta != 0:
                    cur = int(new_raw[new_seat, slot])
                    if cur >= 0:  # preserve -1 missing sentinel
                        floor_v = 1 if slot == deck_count_slot else 0
                        new_raw[new_seat, slot] = np.int16(_clamp_i16(max(floor_v, cur + delta)))

    if creature_tok_idx >= 0 and creature_slot_deltas:
        new_cr = int(old_to_new[creature_tok_idx])
        if new_cr >= 0:
            for slot, delta in creature_slot_deltas.items():
                if slot >= 0 and delta != 0:
                    cur = int(new_raw[new_cr, slot])
                    if cur >= 0:
                        new_raw[new_cr, slot] = np.int16(_clamp_i16(max(0, cur + delta)))

    return Sample(
        new_types,
        new_raw,
        new_rel,
        new_edges,
        base.cond.copy(),
        new_counts,
        base.history.copy(),
        None if base.ban_cards is None else base.ban_cards.copy(),
    )


def _perturb_raw_sample(base: Sample, edits: Sequence[tuple[int, int, int]]) -> Sample:
    """Create a counterfactual Sample with specific ``(row_idx, slot_idx, new_val)`` edits on ``raw``."""
    new_raw = base.raw.copy()
    for row_idx, slot_idx, val in edits:
        if 0 <= row_idx < new_raw.shape[0] and 0 <= slot_idx < new_raw.shape[1]:
            new_raw[row_idx, slot_idx] = np.int16(_clamp_i16(val))
    return Sample(
        base.types.copy(),
        new_raw,
        base.rel.copy(),
        base.edges.copy(),
        base.cond.copy(),
        base.counts,
        base.history.copy(),
        None if base.ban_cards is None else base.ban_cards.copy(),
    )


def _card_priority(
    vocab: Any,
    catalog: Any,
    card_id: int,
    card_name: str,
    upgrade_level: int,
    enchant_id: int,
    count: int,
) -> tuple[int, int, int, int]:
    """Higher tuple = more likely to significantly move P(Win) when budgeting large Act-3 decks."""
    tier = 1
    up = card_name.upper()
    if catalog is not None:
        try:
            entry = catalog.raw.get("card", {}).get(card_name)
            if isinstance(entry, Mapping):
                ctype = str(entry.get("type", "")).upper()
                rarity = str(entry.get("rarity", "")).upper()
                is_basic_sd = bool(entry.get("is_basic_strike_or_defend", False))
                if ctype in ("CURSE", "STATUS") or rarity == "CURSE":
                    tier = 5
                elif is_basic_sd:
                    tier = 4
                elif rarity == "RARE":
                    tier = 4
                elif rarity in ("UNCOMMON", "ANCIENT", "EVENT"):
                    tier = 3
                elif rarity == "COMMON":
                    tier = 2
        except Exception:
            pass
    elif up.startswith("STRIKE_") or up.startswith("DEFEND_"):
        tier = 4
    if enchant_id > 1:
        tier += 1
    return (tier, int(upgrade_level > 0), count, -card_id)


def _relic_priority(catalog: Any, relic_name: str, pos: int) -> tuple[int, int]:
    tier = 2
    if catalog is not None:
        try:
            entry = catalog.raw.get("relic", {}).get(relic_name)
            if isinstance(entry, Mapping):
                rarity = str(entry.get("rarity", "")).upper()
                if rarity in ("BOSS", "ANCIENT"):
                    tier = 5
                elif rarity == "RARE":
                    tier = 4
                elif rarity in ("SHOP", "UNCOMMON", "EVENT"):
                    tier = 3
                elif rarity == "STARTER":
                    tier = 3
                else:
                    tier = 2
        except Exception:
            pass
    return (tier, pos)


def build_counterfactual_candidates(
    layout: TokenLayout,
    vocab: Any,
    catalog: Any,
    frame: Frame,
    base_sample: Sample,
    *,
    max_candidates: int = 32,
) -> list[_Candidate]:
    """Extract prioritized counterfactual candidates (HP, MaxHP, Gold, Potions, Powers, Relics, Cards)."""
    n_tok, n_kid, _, _ = base_sample.counts
    types = base_sample.types
    raw = base_sample.raw
    rel = base_sample.rel

    acting_seat = int(frame.gvals[G.ACTING_SEAT])
    in_combat = bool(frame.gvals[G.IN_COMBAT])

    # Slot lookups
    s_seat = _slot_or(layout, Ent.SEAT, SeatCol.SEAT)
    s_char = _slot_or(layout, Ent.SEAT, SeatCol.CHARACTER_ID)
    s_hp = _slot_or(layout, Ent.SEAT, SeatCol.HP)
    s_maxhp = _slot_or(layout, Ent.SEAT, SeatCol.MAX_HP)
    s_gold = _slot_or(layout, Ent.SEAT, SeatCol.GOLD)
    s_hand = _slot_or(layout, Ent.SEAT, SeatCol.HAND_COUNT)
    s_draw = _slot_or(layout, Ent.SEAT, SeatCol.DRAW_COUNT)
    s_disc = _slot_or(layout, Ent.SEAT, SeatCol.DISCARD_COUNT)
    s_exh = _slot_or(layout, Ent.SEAT, SeatCol.EXHAUST_COUNT)
    s_deck = _slot_or(layout, Ent.SEAT, SeatCol.DECK_COUNT)

    cr_kind = _slot_or(layout, Ent.CREATURE, CreatureCol.KIND)
    cr_seat = _slot_or(layout, Ent.CREATURE, CreatureCol.SEAT)
    cr_hp = _slot_or(layout, Ent.CREATURE, CreatureCol.HP)
    cr_maxhp = _slot_or(layout, Ent.CREATURE, CreatureCol.MAX_HP)
    cr_pcnt = _slot_or(layout, Ent.CREATURE, CreatureCol.POWER_CNT)

    r_seat = _slot_or(layout, Ent.RELIC, RelicCol.SEAT)
    r_zone = _slot_or(layout, Ent.RELIC, RelicCol.ZONE)
    r_id = _slot_or(layout, Ent.RELIC, RelicCol.RELIC_ID)
    r_pos = _slot_or(layout, Ent.RELIC, RelicCol.POS)

    p_seat = _slot_or(layout, Ent.POTION, PotionCol.SEAT)
    p_zone = _slot_or(layout, Ent.POTION, PotionCol.ZONE)
    p_id = _slot_or(layout, Ent.POTION, PotionCol.POTION_ID)

    c_zone = _slot_or(layout, Ent.CARD, CardCol.ZONE)
    c_seat = _slot_or(layout, Ent.CARD, CardCol.SEAT)
    c_count = _slot_or(layout, Ent.CARD, CardCol.COUNT)
    c_id = _slot_or(layout, Ent.CARD, CardCol.CARD_ID)
    c_upg = _slot_or(layout, Ent.CARD, CardCol.UPGRADE_LEVEL)
    c_ench = _slot_or(layout, Ent.CARD, CardCol.ENCHANT_ID)

    pw_id = _slot_or(layout, Ent.POWER, PowerCol.POWER_ID)
    pw_amt = _slot_or(layout, Ent.POWER, PowerCol.AMOUNT)

    # Locate acting SEAT & acting player CREATURE tokens
    seat_tok_idx = -1
    player_cr_idx = -1
    char_name = ""
    for i in range(n_tok):
        t = int(types[i])
        if t == int(Ent.SEAT):
            if seat_tok_idx < 0 or (s_seat >= 0 and int(raw[i, s_seat]) == acting_seat):
                seat_tok_idx = i
                if s_char >= 0:
                    char_name = _safe_vocab_name(vocab, "character", int(raw[i, s_char])).upper()
        elif t == int(Ent.CREATURE):
            if (
                cr_kind >= 0
                and int(raw[i, cr_kind]) == int(CreatureKind.PLAYER)
                and (player_cr_idx < 0 or (cr_seat >= 0 and int(raw[i, cr_seat]) == acting_seat))
            ):
                player_cr_idx = i

    candidates: list[_Candidate] = []

    # 1. Numeric state counterfactuals: HP, MaxHP, Gold
    if seat_tok_idx >= 0 and s_hp >= 0 and s_maxhp >= 0:
        cur_hp = int(raw[seat_tok_idx, s_hp])
        cur_maxhp = int(raw[seat_tok_idx, s_maxhp])
        if cur_maxhp > 0 and cur_hp > 0:
            ref_hp = max(1, int(round(cur_maxhp * 0.75)))
            if abs(cur_hp - ref_hp) >= max(3, int(round(cur_maxhp * 0.06))):
                edits = [(seat_tok_idx, s_hp, ref_hp)]
                if player_cr_idx >= 0 and cr_hp >= 0 and int(raw[player_cr_idx, cr_hp]) > 0:
                    edits.append((player_cr_idx, cr_hp, ref_hp))
                candidates.append(
                    _Candidate(
                        kind="hp",
                        item_id="HP",
                        sample=_perturb_raw_sample(base_sample, edits),
                        val=cur_hp,
                        max_val=cur_maxhp,
                        ref_val=ref_hp,
                    )
                )

            ref_maxhp = _STARTER_MAX_HP.get(char_name, 75)
            if abs(cur_maxhp - ref_maxhp) >= 10:
                scaled_hp = max(1, min(ref_maxhp, int(round(ref_maxhp * (cur_hp / float(cur_maxhp))))))
                edits = [(seat_tok_idx, s_maxhp, ref_maxhp), (seat_tok_idx, s_hp, scaled_hp)]
                if player_cr_idx >= 0 and cr_maxhp >= 0 and cr_hp >= 0:
                    edits.append((player_cr_idx, cr_maxhp, ref_maxhp))
                    edits.append((player_cr_idx, cr_hp, scaled_hp))
                candidates.append(
                    _Candidate(
                        kind="max_hp",
                        item_id="MAX_HP",
                        sample=_perturb_raw_sample(base_sample, edits),
                        val=cur_maxhp,
                        max_val=ref_maxhp,
                        ref_val=ref_maxhp,
                    )
                )

    if seat_tok_idx >= 0 and s_gold >= 0:
        cur_gold = int(raw[seat_tok_idx, s_gold])
        ref_gold = 120
        if cur_gold >= 0 and abs(cur_gold - ref_gold) >= 60:
            candidates.append(
                _Candidate(
                    kind="gold",
                    item_id="GOLD",
                    sample=_perturb_raw_sample(base_sample, [(seat_tok_idx, s_gold, ref_gold)]),
                    val=cur_gold,
                    ref_val=ref_gold,
                )
            )

    # 2. Owned Potions (grouped by potion_id)
    pot_groups: OrderedDict[int, list[int]] = OrderedDict()
    if p_id >= 0:
        for i in range(n_tok):
            if int(types[i]) != int(Ent.POTION):
                continue
            if p_seat >= 0 and int(raw[i, p_seat]) != acting_seat:
                continue
            if p_zone >= 0 and int(raw[i, p_zone]) != int(ItemZone.OWNED):
                continue
            pid = int(raw[i, p_id])
            if pid > 1:
                pot_groups.setdefault(pid, []).append(i)
    for pid, rows in pot_groups.items():
        pname = _safe_vocab_name(vocab, "potion", pid)
        if not pname:
            continue
        candidates.append(
            _Candidate(
                kind="potion",
                item_id=pname,
                sample=_drop_rows_from_sample(base_sample, set(rows), seat_tok_idx=seat_tok_idx),
                count=len(rows),
            )
        )

    # 3. Active Player Combat Powers (in combat only; Ent.POWER may live in kids or tokens)
    if in_combat and player_cr_idx >= 0 and pw_id >= 0:
        power_entries: list[tuple[int, int, str, int, list[int]]] = []
        pw_groups: OrderedDict[int, tuple[int, list[int]]] = OrderedDict()
        for r in range(0, n_tok + n_kid):
            if int(types[r]) != int(Ent.POWER):
                continue
            if int(rel[r, 0]) != player_cr_idx:
                continue
            pid = int(raw[r, pw_id])
            if pid <= 1:
                continue
            amt = int(raw[r, pw_amt]) if pw_amt >= 0 else 0
            if pid in pw_groups:
                prev_amt, prev_rows = pw_groups[pid]
                prev_rows.append(r)
                pw_groups[pid] = (prev_amt + amt, prev_rows)
            else:
                pw_groups[pid] = (amt, [r])
        for pid, (amt, rows) in pw_groups.items():
            pwname = _safe_vocab_name(vocab, "power", pid)
            if not pwname:
                continue
            power_entries.append((abs(amt), pid, pwname, amt, rows))
        power_entries.sort(key=lambda x: (-x[0], x[1]))
        for _, _, pwname, amt, rows in power_entries[:6]:
            candidates.append(
                _Candidate(
                    kind="power",
                    item_id=pwname,
                    sample=_drop_rows_from_sample(
                        base_sample,
                        set(rows),
                        seat_tok_idx=seat_tok_idx,
                        creature_tok_idx=player_cr_idx,
                        creature_slot_deltas={cr_pcnt: -len(rows)} if cr_pcnt >= 0 else None,
                    ),
                    val=amt,
                    count=len(rows),
                )
            )

    # 4. Owned Relics (grouped by relic_id)
    relic_groups: OrderedDict[int, tuple[int, list[int]]] = OrderedDict()
    if r_id >= 0:
        for i in range(n_tok):
            if int(types[i]) != int(Ent.RELIC):
                continue
            if r_seat >= 0 and int(raw[i, r_seat]) != acting_seat:
                continue
            if r_zone >= 0 and int(raw[i, r_zone]) != int(ItemZone.OWNED):
                continue
            rid = int(raw[i, r_id])
            if rid <= 1:
                continue
            pos = int(raw[i, r_pos]) if r_pos >= 0 else i
            if rid in relic_groups:
                relic_groups[rid][1].append(i)
            else:
                relic_groups[rid] = (pos, [i])

    relic_items: list[tuple[tuple[int, int], str, list[int]]] = []
    for rid, (pos, rows) in relic_groups.items():
        rname = _safe_vocab_name(vocab, "relic", rid)
        if not rname:
            continue
        relic_items.append((_relic_priority(catalog, rname, pos), rname, rows))

    # 5. Owned Cards (grouped by card_id, upgrade_level, enchant_id)
    has_deck_rows = False
    has_combat_pile_rows = False
    if c_id >= 0 and c_zone >= 0:
        for i in range(n_tok):
            if int(types[i]) != int(Ent.CARD):
                continue
            if c_seat >= 0 and int(raw[i, c_seat]) != acting_seat:
                continue
            z = int(raw[i, c_zone])
            if z == int(Zone.DECK):
                has_deck_rows = True
            elif z in _OWNED_COMBAT_ZONES:
                has_combat_pile_rows = True

    allowed_zones = _OWNED_ALL_ZONES if in_combat else ({int(Zone.DECK)} if has_deck_rows else _OWNED_ALL_ZONES)
    card_groups: dict[tuple[int, int, int], list[tuple[int, int, int]]] = {}
    if c_id >= 0 and c_zone >= 0:
        for i in range(n_tok):
            if int(types[i]) != int(Ent.CARD):
                continue
            if c_seat >= 0 and int(raw[i, c_seat]) != acting_seat:
                continue
            z = int(raw[i, c_zone])
            if z not in allowed_zones:
                continue
            cid = int(raw[i, c_id])
            if cid <= 1:
                continue
            upg = max(0, int(raw[i, c_upg])) if c_upg >= 0 else 0
            ench = max(0, int(raw[i, c_ench])) if c_ench >= 0 else 0
            cnt = max(1, int(raw[i, c_count])) if c_count >= 0 else 1
            card_groups.setdefault((cid, upg, ench), []).append((i, z, cnt))

    card_items: list[tuple[tuple[int, int, int, int], str, int, str, int, list[tuple[int, int, int]]]] = []
    for (cid, upg, ench), entries in card_groups.items():
        cname = _safe_vocab_name(vocab, "card", cid)
        if not cname:
            continue
        ename = _safe_vocab_name(vocab, "enchantment", ench) if ench > 1 else ""
        # Avoid double-counting display copies if both DECK and combat piles exist in the same frame.
        if in_combat and has_combat_pile_rows and has_deck_rows:
            disp_cnt = sum(cnt for _, z, cnt in entries if z in _OWNED_COMBAT_ZONES)
            if disp_cnt <= 0:
                disp_cnt = sum(cnt for _, _, cnt in entries)
        else:
            disp_cnt = sum(cnt for _, _, cnt in entries)
        prio = _card_priority(vocab, catalog, cid, cname, upg, ench, disp_cnt)
        card_items.append((prio, cname, upg, ename, disp_cnt, entries))

    # Budget remaining slots cleanly between relics and cards (total <= max_candidates)
    rem_budget = max(0, max_candidates - len(candidates))
    if len(relic_items) + len(card_items) > rem_budget:
        # Reserve up to half (at most 14) for relics when many relics exist, leaving generous room for cards
        relic_cap = min(len(relic_items), max(min(len(relic_items), 14), rem_budget - len(card_items)))
        if len(relic_items) > relic_cap:
            relic_items.sort(key=lambda x: x[0], reverse=True)
            relic_items = relic_items[:relic_cap]
        card_cap = max(0, rem_budget - len(relic_items))
        if len(card_items) > card_cap:
            card_items.sort(key=lambda x: x[0], reverse=True)
            card_items = card_items[:card_cap]

    for _, rname, rows in relic_items:
        candidates.append(
            _Candidate(
                kind="relic",
                item_id=rname,
                sample=_drop_rows_from_sample(base_sample, set(rows), seat_tok_idx=seat_tok_idx),
                count=len(rows),
            )
        )

    for _, cname, upg, ename, disp_cnt, entries in card_items:
        drop_set = {row_i for row_i, _, _ in entries}
        slot_deltas: dict[int, int] = {}
        hand_d = sum(cnt for _, z, cnt in entries if z == int(Zone.HAND))
        draw_d = sum(cnt for _, z, cnt in entries if z == int(Zone.DRAW))
        disc_d = sum(cnt for _, z, cnt in entries if z == int(Zone.DISCARD))
        exh_d = sum(cnt for _, z, cnt in entries if z == int(Zone.EXHAUST))
        deck_d = disp_cnt
        if s_deck >= 0 and deck_d > 0:
            slot_deltas[s_deck] = -deck_d
        if in_combat:
            if s_hand >= 0 and hand_d > 0:
                slot_deltas[s_hand] = -hand_d
            if s_draw >= 0 and draw_d > 0:
                slot_deltas[s_draw] = -draw_d
            if s_disc >= 0 and disc_d > 0:
                slot_deltas[s_disc] = -disc_d
            if s_exh >= 0 and exh_d > 0:
                slot_deltas[s_exh] = -exh_d
        candidates.append(
            _Candidate(
                kind="card",
                item_id=cname,
                sample=_drop_rows_from_sample(
                    base_sample,
                    drop_set,
                    seat_tok_idx=seat_tok_idx,
                    seat_slot_deltas=slot_deltas,
                    deck_count_slot=s_deck,
                ),
                upgraded=upg,
                enchant_id=ename,
                count=disp_cnt,
            )
        )

    return candidates[:max_candidates]


def _finite_float(x: float, default: float = 0.0) -> float:
    return x if math.isfinite(x) else default


def summarize_pwin_attribution(
    model: Any,
    frame: Frame,
    candidates: Sequence[_Candidate],
    out: Mapping[str, torch.Tensor] | None,
    *,
    max_items: int = 5,
    elapsed_ms: float = 0.0,
    pwin_logits_np: np.ndarray | None = None,
    floors_pred_val: float | None = None,
    hp_pred_val: float | None = None,
) -> dict[str, Any]:
    """Build the ranked positive/negative attribution response from a batched forward output ``[base, *candidates]``."""
    in_combat = bool(frame.gvals[G.IN_COMBAT])
    if pwin_logits_np is not None:
        logits_np = np.asarray(pwin_logits_np, dtype=np.float32)
        floors_pred = _finite_float(0.0 if floors_pred_val is None else float(floors_pred_val), 0.0)
        hp_pred = _finite_float(float(hp_pred_val), 0.0) if (in_combat and hp_pred_val is not None) else None
    else:
        assert out is not None
        # Single packed D2H transfer (avoids 4 separate Windows WDDM GPU sync round-trips).
        n_b = int(out["pwin_logit"].shape[0])
        packed_cpu = torch.cat(
            [
                out["floors_pred"][0:1].detach().float(),
                out["hp_pred"][0:1].detach().float(),
                out["pwin_logit"][:n_b].detach().float(),
            ]
        ).cpu().numpy()
        floors_pred = _finite_float(float(packed_cpu[0]) * model.floors_scale, 0.0)
        hp_pred = _finite_float(float(packed_cpu[1]), 0.0) if in_combat else None
        logits_np = packed_cpu[2 : 2 + n_b]

    clipped = np.clip(logits_np, -40.0, 40.0)
    pwins_np = 1.0 / (1.0 + np.exp(-clipped))

    base_logit = _finite_float(float(logits_np[0]), 0.0)
    base_pwin = _finite_float(float(pwins_np[0]), 0.5)

    positives: list[dict[str, Any]] = []
    negatives: list[dict[str, Any]] = []

    for idx, cand in enumerate(candidates, start=1):
        cf_logit = _finite_float(float(logits_np[idx]), base_logit)
        cf_pwin = _finite_float(float(pwins_np[idx]), base_pwin)
        # Positive delta means the current state has HIGHER win rate than the counterfactual (good factor!).
        # Negative delta means removing/normalizing this factor RAISES win rate (bad/drag factor!).
        d_logit = base_logit - cf_logit
        d_pwin = base_pwin - cf_pwin
        if abs(d_logit) < MIN_ABS_LOGIT and abs(d_pwin) < MIN_ABS_PWIN:
            continue

        item: dict[str, Any] = {
            "kind": cand.kind,
            "id": cand.item_id,
            "delta_pwin": round(d_pwin, 5),
            "delta_logit": round(d_logit, 4),
            "count": cand.count,
        }
        if cand.kind == "card":
            item["upgraded"] = cand.upgraded
            if cand.enchant_id:
                item["enchant_id"] = cand.enchant_id
        elif cand.kind in ("hp", "max_hp", "gold", "power"):
            item["val"] = cand.val
            if cand.max_val > 0:
                item["max_val"] = cand.max_val
            if cand.ref_val > 0:
                item["ref_val"] = cand.ref_val

        if d_logit > 0.0:
            positives.append(item)
        elif d_logit < 0.0:
            negatives.append(item)

    positives.sort(key=lambda x: (-float(x["delta_logit"]), -float(x["delta_pwin"])))
    negatives.sort(key=lambda x: (float(x["delta_logit"]), float(x["delta_pwin"])))

    top_n = max(1, min(int(max_items), 10))
    return {
        "ok": True,
        "op": "explain_pwin",
        "pwin": base_pwin,
        "pwin_logit": round(base_logit, 4),
        "floors_pred": round(floors_pred, 2),
        "hp_pred": round(hp_pred, 4) if hp_pred is not None else None,
        "evaluated": len(candidates),
        "explain_ms": round(elapsed_ms, 1),
        "model_file": model.ckpt_path.name,
        "positives": positives[:top_n],
        "negatives": negatives[:top_n],
    }


def explain_pwin_for_sample(
    model: Any,
    frame: Frame,
    base_sample: Sample,
    *,
    batch_to_fn: Any,
    bf16_enabled: bool,
    max_items: int = 5,
    max_candidates: int = 32,
    forward_fn: Any = None,
) -> dict[str, Any]:
    """Run one batched counterfactual forward pass on ``model`` and return ranked top positive/negative factors."""
    t0 = time.perf_counter_ns()
    candidates = build_counterfactual_candidates(
        model.tok.layout,
        model.vocab,
        model.catalog,
        frame,
        base_sample,
        max_candidates=max_candidates,
    )

    samples = [base_sample, *(c.sample for c in candidates)]
    if forward_fn is not None:
        out = forward_fn(samples)
    else:
        batch = model.tok.collate(samples)
        model.raw_score_box[0] = None
        try:
            with torch.inference_mode(), torch.autocast(
                model.device.type, dtype=torch.bfloat16, enabled=bf16_enabled
            ):
                dev_batch = batch_to_fn(batch, model.device, non_blocking=False)
                out = model.net(dev_batch)
        finally:
            model.raw_score_box[0] = None

    elapsed_ms = (time.perf_counter_ns() - t0) / 1e6
    return summarize_pwin_attribution(
        model,
        frame,
        candidates,
        out,
        max_items=max_items,
        elapsed_ms=elapsed_ms,
    )
