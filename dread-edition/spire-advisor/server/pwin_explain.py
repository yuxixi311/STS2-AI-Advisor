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
    ActDominionFlag,
    CardCol,
    CreatureCol,
    CreatureKind,
    G,
    IntentCol,
    ItemZone,
    OrbCol,
    PotionCol,
    PowerCol,
    RelicCol,
    SeatCol,
    Table,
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
    kind: str  # "relic"|"card"|"potion"|"power"|"enemy_power"|"enemy_intent"|"orb"|"stars"|"ally_hp"|"hp"|"max_hp"|"gold"|"max_energy"|"block"
    item_id: str
    sample: Sample
    upgraded: int = 0
    enchant_id: str = ""
    count: int = 1
    val: int = 0
    max_val: int = 0
    ref_val: int = 0


_KIND_TO_GROUP: Mapping[str, str] = {
    "relic": "relic",
    "card": "card",
    "potion": "potion",
    "power": "power",
    "orb": "orb",
    "stars": "orb",
    "enemy_power": "enemy",
    "enemy_intent": "enemy",
    "ally_hp": "ally",
    "hp": "state",
    "max_hp": "state",
    "gold": "state",
    "max_energy": "state",
    "block": "state",
}


def _extract_run_context(frame: Frame, vocab: Any, catalog: Any) -> dict[str, Any]:
    """Extract zero-cost run & combat snapshot metadata for the popup context bar."""
    gvals = frame.gvals
    in_combat = bool(gvals[int(G.IN_COMBAT)])
    acting_seat = int(gvals[int(G.ACTING_SEAT)])
    act_idx = int(gvals[int(G.ACT_INDEX)]) + 1
    total_floor = int(gvals[int(G.TOTAL_FLOOR)])
    ascension = int(gvals[int(G.ASCENSION)])
    is_dread = False
    if len(gvals) > int(G.ACT_DOMINION_FLAGS):
        is_dread = (int(gvals[int(G.ACT_DOMINION_FLAGS)]) & int(ActDominionFlag.IS_DREAD_RUN)) != 0

    seats = frame.tables[int(Table.SEATS)]
    cards = frame.tables[int(Table.CARDS)]
    relics = frame.tables[int(Table.RELICS)]
    potions = frame.tables[int(Table.POTIONS)]
    intents = frame.tables[int(Table.INTENTS)]

    deck_cnt = 0
    upg_cnt = 0
    curse_cnt = 0
    has_deck = False
    for i in range(len(cards)):
        if int(cards[i, int(CardCol.SEAT)]) != acting_seat:
            continue
        if int(cards[i, int(CardCol.ZONE)]) == int(Zone.DECK):
            has_deck = True
            break
    target_zones = {int(Zone.DECK)} if (not in_combat and has_deck) else (_OWNED_COMBAT_ZONES if in_combat else _OWNED_ALL_ZONES)
    for i in range(len(cards)):
        if int(cards[i, int(CardCol.SEAT)]) != acting_seat:
            continue
        if int(cards[i, int(CardCol.ZONE)]) not in target_zones:
            continue
        cnt = max(1, int(cards[i, int(CardCol.COUNT)]))
        deck_cnt += cnt
        if int(cards[i, int(CardCol.UPGRADE_LEVEL)]) > 0:
            upg_cnt += cnt
        cid = int(cards[i, int(CardCol.CARD_ID)])
        cname = _safe_vocab_name(vocab, "card", cid)
        if cname and catalog is not None:
            entry = catalog.raw.get("card", {}).get(cname)
            if isinstance(entry, Mapping) and str(entry.get("type", "")).upper() in ("CURSE", "STATUS"):
                curse_cnt += cnt

    if deck_cnt == 0 and len(seats) > 0:
        s_row = acting_seat if 0 <= acting_seat < len(seats) else 0
        deck_cnt = max(0, int(seats[s_row, int(SeatCol.DECK_COUNT)]))

    relic_cnt = sum(
        1
        for i in range(len(relics))
        if int(relics[i, int(RelicCol.SEAT)]) == acting_seat and int(relics[i, int(RelicCol.ZONE)]) == int(ItemZone.OWNED)
    )
    potion_cnt = sum(
        1
        for i in range(len(potions))
        if int(potions[i, int(PotionCol.SEAT)]) == acting_seat and int(potions[i, int(PotionCol.ZONE)]) == int(ItemZone.OWNED)
    )

    incoming_dmg = 0
    if in_combat and len(intents) > 0:
        dmg_col = int(IntentCol.DMG_SEAT0) + max(0, min(acting_seat, 3))
        for i in range(len(intents)):
            dmg = int(intents[i, dmg_col])
            if dmg > 0:
                hits = max(1, int(intents[i, int(IntentCol.HITS)]))
                incoming_dmg += dmg * hits

    return {
        "act": act_idx,
        "floor": total_floor,
        "ascension": ascension,
        "is_dread": is_dread,
        "in_combat": in_combat,
        "deck_count": deck_cnt,
        "upgrade_count": upg_cnt,
        "curse_count": curse_cnt,
        "relic_count": relic_cnt,
        "potion_count": potion_cnt,
        "incoming_dmg": incoming_dmg,
        "n_seats": max(1, int(gvals[int(G.N_SEATS)])),
    }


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
    s_alive = _slot_or(layout, Ent.SEAT, SeatCol.ALIVE)
    s_hp = _slot_or(layout, Ent.SEAT, SeatCol.HP)
    s_maxhp = _slot_or(layout, Ent.SEAT, SeatCol.MAX_HP)
    s_block = _slot_or(layout, Ent.SEAT, SeatCol.BLOCK)
    s_gold = _slot_or(layout, Ent.SEAT, SeatCol.GOLD)
    s_energy = _slot_or(layout, Ent.SEAT, SeatCol.ENERGY)
    s_max_energy = _slot_or(layout, Ent.SEAT, SeatCol.MAX_ENERGY)
    s_stars = _slot_or(layout, Ent.SEAT, SeatCol.STARS)
    s_hand = _slot_or(layout, Ent.SEAT, SeatCol.HAND_COUNT)
    s_draw = _slot_or(layout, Ent.SEAT, SeatCol.DRAW_COUNT)
    s_disc = _slot_or(layout, Ent.SEAT, SeatCol.DISCARD_COUNT)
    s_exh = _slot_or(layout, Ent.SEAT, SeatCol.EXHAUST_COUNT)
    s_deck = _slot_or(layout, Ent.SEAT, SeatCol.DECK_COUNT)

    cr_kind = _slot_or(layout, Ent.CREATURE, CreatureCol.KIND)
    cr_seat = _slot_or(layout, Ent.CREATURE, CreatureCol.SEAT)
    cr_alive = _slot_or(layout, Ent.CREATURE, CreatureCol.ALIVE)
    cr_hp = _slot_or(layout, Ent.CREATURE, CreatureCol.HP)
    cr_maxhp = _slot_or(layout, Ent.CREATURE, CreatureCol.MAX_HP)
    cr_block = _slot_or(layout, Ent.CREATURE, CreatureCol.BLOCK)
    cr_pcnt = _slot_or(layout, Ent.CREATURE, CreatureCol.POWER_CNT)

    r_seat = _slot_or(layout, Ent.RELIC, RelicCol.SEAT)
    r_zone = _slot_or(layout, Ent.RELIC, RelicCol.ZONE)
    r_id = _slot_or(layout, Ent.RELIC, RelicCol.RELIC_ID)
    r_pos = _slot_or(layout, Ent.RELIC, RelicCol.POS)

    p_seat = _slot_or(layout, Ent.POTION, PotionCol.SEAT)
    p_zone = _slot_or(layout, Ent.POTION, PotionCol.ZONE)
    p_id = _slot_or(layout, Ent.POTION, PotionCol.POTION_ID)

    o_seat = _slot_or(layout, Ent.ORB, OrbCol.SEAT)
    o_id = _slot_or(layout, Ent.ORB, OrbCol.ORB_ID)

    in_dmg_slots = [
        _slot_or(layout, Ent.INTENT, IntentCol.DMG_SEAT0),
        _slot_or(layout, Ent.INTENT, IntentCol.DMG_SEAT1),
        _slot_or(layout, Ent.INTENT, IntentCol.DMG_SEAT2),
        _slot_or(layout, Ent.INTENT, IntentCol.DMG_SEAT3),
    ]
    in_hits = _slot_or(layout, Ent.INTENT, IntentCol.HITS)

    c_zone = _slot_or(layout, Ent.CARD, CardCol.ZONE)
    c_seat = _slot_or(layout, Ent.CARD, CardCol.SEAT)
    c_count = _slot_or(layout, Ent.CARD, CardCol.COUNT)
    c_id = _slot_or(layout, Ent.CARD, CardCol.CARD_ID)
    c_upg = _slot_or(layout, Ent.CARD, CardCol.UPGRADE_LEVEL)
    c_ench = _slot_or(layout, Ent.CARD, CardCol.ENCHANT_ID)

    pw_id = _slot_or(layout, Ent.POWER, PowerCol.POWER_ID)
    pw_amt = _slot_or(layout, Ent.POWER, PowerCol.AMOUNT)

    # Locate acting SEAT, ally SEATS, acting player CREATURE, and alive enemy CREATURES
    seat_tok_idx = -1
    player_cr_idx = -1
    char_name = ""
    ally_seats: list[tuple[int, int, str]] = []  # (tok_idx, seat_id, char_name)
    seat_to_cr: dict[int, int] = {}
    enemy_cr_indices: set[int] = set()
    for i in range(n_tok):
        t = int(types[i])
        if t == int(Ent.SEAT):
            sid = int(raw[i, s_seat]) if s_seat >= 0 else 0
            cname_s = _safe_vocab_name(vocab, "character", int(raw[i, s_char])).upper() if s_char >= 0 else ""
            if sid == acting_seat and seat_tok_idx < 0:
                seat_tok_idx = i
                char_name = cname_s
            elif sid != acting_seat:
                ally_seats.append((i, sid, cname_s))
        elif t == int(Ent.CREATURE):
            ck = int(raw[i, cr_kind]) if cr_kind >= 0 else -1
            if ck == int(CreatureKind.PLAYER):
                csid = int(raw[i, cr_seat]) if cr_seat >= 0 else 0
                seat_to_cr[csid] = i
                if csid == acting_seat and player_cr_idx < 0:
                    player_cr_idx = i
            elif ck == int(CreatureKind.ENEMY):
                alive_e = int(raw[i, cr_alive]) if cr_alive >= 0 else 1
                hp_e = int(raw[i, cr_hp]) if cr_hp >= 0 else 1
                if alive_e > 0 and hp_e > 0:
                    enemy_cr_indices.add(i)
    if seat_tok_idx < 0:
        for i in range(n_tok):
            if int(types[i]) == int(Ent.SEAT):
                seat_tok_idx = i
                if s_char >= 0:
                    char_name = _safe_vocab_name(vocab, "character", int(raw[i, s_char])).upper()
                break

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

    # 1b. Max Energy (e.g. Boss energy relic giving 4/5 max energy vs baseline 3)
    if seat_tok_idx >= 0 and s_max_energy >= 0:
        cur_max_e = int(raw[seat_tok_idx, s_max_energy])
        if cur_max_e > 0 and cur_max_e != 3:
            edits = [(seat_tok_idx, s_max_energy, 3)]
            if in_combat and s_energy >= 0:
                cur_e = int(raw[seat_tok_idx, s_energy])
                if cur_e > 0:
                    edits.append((seat_tok_idx, s_energy, max(0, cur_e + (3 - cur_max_e))))
            candidates.append(
                _Candidate(
                    kind="max_energy",
                    item_id="MAX_ENERGY",
                    sample=_perturb_raw_sample(base_sample, edits),
                    val=cur_max_e,
                    ref_val=3,
                )
            )

    # 1c. Current Combat Block (when player holds >= 6 block)
    if in_combat and seat_tok_idx >= 0:
        cur_blk = 0
        if player_cr_idx >= 0 and cr_block >= 0:
            cur_blk = max(cur_blk, int(raw[player_cr_idx, cr_block]))
        if s_block >= 0:
            cur_blk = max(cur_blk, int(raw[seat_tok_idx, s_block]))
        if cur_blk >= 6:
            edits = []
            if player_cr_idx >= 0 and cr_block >= 0:
                edits.append((player_cr_idx, cr_block, 0))
            if s_block >= 0:
                edits.append((seat_tok_idx, s_block, 0))
            if edits:
                candidates.append(
                    _Candidate(
                        kind="block",
                        item_id="BLOCK",
                        sample=_perturb_raw_sample(base_sample, edits),
                        val=cur_blk,
                        ref_val=0,
                    )
                )

    # 1d. Regent Stars (in combat, when holding >= 2 stars)
    if in_combat and seat_tok_idx >= 0 and s_stars >= 0:
        cur_stars = int(raw[seat_tok_idx, s_stars])
        if cur_stars >= 2:
            candidates.append(
                _Candidate(
                    kind="stars",
                    item_id="STARS",
                    sample=_perturb_raw_sample(base_sample, [(seat_tok_idx, s_stars, 0)]),
                    val=cur_stars,
                    ref_val=0,
                )
            )

    # 1e. Co-op Ally HP / Alive status (in 2-4P multiplayer runs)
    if ally_seats and s_hp >= 0 and s_maxhp >= 0:
        for a_tok, a_sid, a_char in ally_seats[:3]:
            a_hp = int(raw[a_tok, s_hp])
            a_max = int(raw[a_tok, s_maxhp])
            a_alive = int(raw[a_tok, s_alive]) if s_alive >= 0 else (1 if a_hp > 0 else 0)
            if a_max <= 0:
                continue
            ref_ahp = max(1, int(round(a_max * 0.75)))
            if a_alive <= 0 or abs(a_hp - ref_ahp) >= max(5, int(round(a_max * 0.15))):
                edits = [(a_tok, s_hp, ref_ahp)]
                if s_alive >= 0 and a_alive <= 0:
                    edits.append((a_tok, s_alive, 1))
                a_cr = seat_to_cr.get(a_sid, -1)
                if a_cr >= 0:
                    if cr_hp >= 0:
                        edits.append((a_cr, cr_hp, ref_ahp))
                    if cr_alive >= 0 and a_alive <= 0:
                        edits.append((a_cr, cr_alive, 1))
                candidates.append(
                    _Candidate(
                        kind="ally_hp",
                        item_id=a_char or f"ALLY_{a_sid + 1}",
                        sample=_perturb_raw_sample(base_sample, edits),
                        val=0 if a_alive <= 0 else max(0, a_hp),
                        max_val=a_max,
                        ref_val=ref_ahp,
                    )
                )

    # 1f. Enemy Incoming Attack Intent Threat (in combat, total incoming dmg >= 6)
    if in_combat and enemy_cr_indices:
        seat_dmg_slot = in_dmg_slots[acting_seat] if 0 <= acting_seat < len(in_dmg_slots) else in_dmg_slots[0]
        if seat_dmg_slot >= 0:
            intent_edits: list[tuple[int, int, int]] = []
            total_in_dmg = 0
            for r in range(0, n_tok + n_kid):
                if int(types[r]) != int(Ent.INTENT):
                    continue
                if int(rel[r, 0]) not in enemy_cr_indices:
                    continue
                dmg_v = int(raw[r, seat_dmg_slot])
                if dmg_v > 0:
                    hits_v = max(1, int(raw[r, in_hits])) if in_hits >= 0 else 1
                    total_in_dmg += dmg_v * hits_v
                    for sl in in_dmg_slots:
                        if sl >= 0 and int(raw[r, sl]) > 0:
                            intent_edits.append((r, sl, 0))
            if total_in_dmg >= 6 and intent_edits:
                candidates.append(
                    _Candidate(
                        kind="enemy_intent",
                        item_id="ENEMY_INTENT",
                        sample=_perturb_raw_sample(base_sample, intent_edits),
                        val=total_in_dmg,
                        ref_val=0,
                    )
                )

    # 1g. Defect Channeled Orbs (in combat, grouped by orb_id, top 3)
    if in_combat and o_id >= 0:
        orb_groups: OrderedDict[int, list[int]] = OrderedDict()
        for i in range(n_tok):
            if int(types[i]) != int(Ent.ORB):
                continue
            if o_seat >= 0 and int(raw[i, o_seat]) != acting_seat:
                continue
            oid = int(raw[i, o_id])
            if oid > 1:
                orb_groups.setdefault(oid, []).append(i)
        for oid, rows in list(orb_groups.items())[:3]:
            oname = _safe_vocab_name(vocab, "orb", oid)
            if not oname:
                continue
            candidates.append(
                _Candidate(
                    kind="orb",
                    item_id=oname,
                    sample=_drop_rows_from_sample(base_sample, set(rows), seat_tok_idx=seat_tok_idx),
                    count=len(rows),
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
        for _, _, pwname, amt, rows in power_entries[:4]:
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

    # 3b. Active Enemy Combat Powers (in combat only, top 3 by magnitude: e.g. Poison, Vulnerable, Strength, Intangible)
    if in_combat and enemy_cr_indices and pw_id >= 0:
        epw_groups: OrderedDict[int, tuple[int, list[int]]] = OrderedDict()
        for r in range(0, n_tok + n_kid):
            if int(types[r]) != int(Ent.POWER):
                continue
            if int(rel[r, 0]) not in enemy_cr_indices:
                continue
            pid = int(raw[r, pw_id])
            if pid <= 1:
                continue
            amt = int(raw[r, pw_amt]) if pw_amt >= 0 else 0
            if pid in epw_groups:
                prev_amt, prev_rows = epw_groups[pid]
                prev_rows.append(r)
                epw_groups[pid] = (prev_amt + amt, prev_rows)
            else:
                epw_groups[pid] = (amt, [r])
        epw_entries: list[tuple[int, int, str, int, list[int]]] = []
        for pid, (amt, rows) in epw_groups.items():
            pwname = _safe_vocab_name(vocab, "power", pid)
            if pwname:
                epw_entries.append((abs(amt), pid, pwname, amt, rows))
        epw_entries.sort(key=lambda x: (-x[0], x[1]))
        for _, _, pwname, amt, rows in epw_entries[:3]:
            candidates.append(
                _Candidate(
                    kind="enemy_power",
                    item_id=pwname,
                    sample=_drop_rows_from_sample(base_sample, set(rows), seat_tok_idx=seat_tok_idx),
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

    # Budget remaining slots evenly between relics and cards so Act-3 relics never crowd out deck cards.
    rem_budget = max(0, max_candidates - len(candidates))
    if len(relic_items) + len(card_items) > rem_budget:
        half_cap = max(4, min(9, rem_budget // 2))
        relic_cap = min(len(relic_items), max(half_cap, rem_budget - len(card_items)))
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
    # Aggregate directional impact across ALL evaluated candidates by semantic category (0 extra forward cost).
    cat_agg: dict[str, list[float]] = {}  # group -> [sum_dpwin, sum_dlogit, count]

    for idx, cand in enumerate(candidates, start=1):
        cf_logit = _finite_float(float(logits_np[idx]), base_logit)
        cf_pwin = _finite_float(float(pwins_np[idx]), base_pwin)
        # Positive delta means the current state has HIGHER win rate than the counterfactual (good factor!).
        # Negative delta means removing/normalizing this factor RAISES win rate (bad/drag factor!).
        d_logit = base_logit - cf_logit
        d_pwin = base_pwin - cf_pwin
        if abs(d_logit) < MIN_ABS_LOGIT and abs(d_pwin) < MIN_ABS_PWIN:
            continue

        grp = _KIND_TO_GROUP.get(cand.kind, "state")
        bucket = cat_agg.get(grp)
        if bucket is None:
            cat_agg[grp] = [d_pwin, d_logit, 1.0]
        else:
            bucket[0] += d_pwin
            bucket[1] += d_logit
            bucket[2] += 1.0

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
        elif cand.kind in ("hp", "max_hp", "gold", "max_energy", "block", "stars", "power", "enemy_power", "enemy_intent", "ally_hp"):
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

    category_impacts = [
        {
            "group": grp,
            "delta_pwin": round(vals[0], 4),
            "delta_logit": round(vals[1], 3),
            "count": int(vals[2]),
        }
        for grp, vals in cat_agg.items()
        if abs(vals[1]) >= MIN_ABS_LOGIT or abs(vals[0]) >= MIN_ABS_PWIN
    ]
    category_impacts.sort(key=lambda x: (-abs(float(x["delta_logit"])), -abs(float(x["delta_pwin"]))))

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
        "context": _extract_run_context(frame, model.vocab, model.catalog),
        "category_impacts": category_impacts[:5],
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
