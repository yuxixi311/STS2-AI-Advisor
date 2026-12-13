//! Native `GameVersion::V0_115_0` parity tests: Necrobinder reworks, Fool
//! reworks (ShowOff persistence + shot-kill latch, SteadyCadence LoseAll +
//! Lullaby multi-completion, HarmonicShield multi-gain, Tune Aim, ViolentChord
//! single random enemy, LockedIn, Optimism, numeric changes), SuckPower pet
//! filter, and Fabricator dead-owner guard.

use sts2_content::cards::dispatch::ensure_installed;
use sts2_content::cards::v0111::card_pod_for;
use sts2_core::cards::{CardId, CardType, TargetType, VarKey};
use sts2_core::combat_loop::{end_turn_dispatch, enemy_turn_exec, play_card};
use sts2_core::{
    CombatPhase, CombatState, CreatureUid, GameVersion, MonsterKind, PowerKind, Side,
};

const V114: GameVersion = GameVersion::V0_114_0;
const V115: GameVersion = GameVersion::V0_115_0;

fn state_v(version: GameVersion, enemies: usize) -> (CombatState, Vec<CreatureUid>) {
    ensure_installed();
    sts2_content::relics::dispatch::ensure_installed();
    let mut s = CombatState {
        run_rng: sts2_core::run_rng_set::RunRngSet::new(4242_i32),
        game_version: version,
        ..CombatState::default()
    };
    s.player.character = Some(sts2_core::potions::CharacterId::Fool);
    s.player.current_hp = 80;
    s.player.max_hp = 80;
    s.player.energy = 10;
    s.player.max_energy = 10;
    s.round = 1;
    let _ = s.init_player_creature();
    s.phase = CombatPhase::PlayerPlayPhase;
    let mut euids = Vec::new();
    for _ in 0..enemies {
        let e = s.spawn_enemy(MonsterKind::Nibbit);
        if let Some(c) = s.creatures.iter_mut().find(|c| c.id == e.0) {
            c.current_hp = 100;
            c.max_hp = 100;
        }
        euids.push(e);
    }
    (s, euids)
}

fn add_to_hand(s: &mut CombatState, id: CardId, upgraded: bool) -> sts2_core::CardUid {
    let mut card = card_pod_for(id, upgraded, s.game_version).expect("card pod");
    let raw = u32::try_from(s.cards.len() + 1).expect("fits");
    let uid = sts2_core::CardUid::new(raw).expect("nz");
    card.uid = uid;
    s.cards.push(card);
    s.player.hand.push(uid);
    uid
}

fn add_to_draw(s: &mut CombatState, id: CardId, upgraded: bool) -> sts2_core::CardUid {
    let mut card = card_pod_for(id, upgraded, s.game_version).expect("card pod");
    let raw = u32::try_from(s.cards.len() + 1).expect("fits");
    let uid = sts2_core::CardUid::new(raw).expect("nz");
    card.uid = uid;
    s.cards.push(card);
    s.player.draw.push(uid);
    uid
}

fn enemy_hp(s: &CombatState, e: CreatureUid) -> i32 {
    s.creatures
        .iter()
        .find(|c| c.id == e.0)
        .expect("enemy")
        .current_hp
}

fn enemy_power(s: &CombatState, e: CreatureUid, kind: PowerKind) -> i32 {
    s.creatures
        .iter()
        .find(|c| c.id == e.0)
        .map_or(0, |c| {
            c.powers
                .iter()
                .filter_map(|u| s.powers.get_by_id(u.0))
                .filter(|p| p.kind == kind)
                .map(|p| p.amount)
                .sum()
        })
}

fn play_hand(s: &mut CombatState, idx: usize, target: Option<CreatureUid>) {
    let tidx = target
        .and_then(|t| s.enemy_uids.iter().position(|u| *u == t))
        .map(|i| u8::try_from(i).expect("u8"));
    let _ = play_card(s, u8::try_from(idx).expect("u8"), tidx);
}

#[test]
fn v0115_necrobinder_cards_match_decomp() {
    ensure_installed();

    // Fear: Skill, 0 dmg, Ethereal, applies 2 / 3 Vulnerable.
    let fear = card_pod_for(CardId::Fear, false, V115).unwrap();
    assert_eq!(fear.card_type, CardType::Skill);
    assert_eq!(fear.base_damage, 0);
    assert_eq!(fear.cost.base(), 1);
    let (mut s, enemies) = state_v(V115, 1);
    add_to_hand(&mut s, CardId::Fear, false);
    add_to_hand(&mut s, CardId::Fear, true);
    play_hand(&mut s, 0, Some(enemies[0]));
    assert_eq!(enemy_hp(&s, enemies[0]), 100, "Fear deals no damage in v0.115");
    assert_eq!(enemy_power(&s, enemies[0], PowerKind::Vulnerable), 2);
    play_hand(&mut s, 0, Some(enemies[0]));
    assert_eq!(enemy_hp(&s, enemies[0]), 100);
    assert_eq!(enemy_power(&s, enemies[0], PowerKind::Vulnerable), 5);

    // DeathMarch: cost 0, 4+4*N base, 6+6*N upgraded.
    let dm = card_pod_for(CardId::DeathMarch, false, V115).unwrap();
    let dm_up = card_pod_for(CardId::DeathMarch, true, V115).unwrap();
    assert_eq!((dm.cost.base(), dm.base_damage), (0, 4));
    assert_eq!((dm_up.cost.base(), dm_up.base_damage), (0, 6));
    let (mut s, enemies) = state_v(V115, 1);
    s.combat_log.cards_drawn_by_effect_this_turn = 2;
    add_to_hand(&mut s, CardId::DeathMarch, false);
    add_to_hand(&mut s, CardId::DeathMarch, true);
    play_hand(&mut s, 0, Some(enemies[0]));
    assert_eq!(100 - enemy_hp(&s, enemies[0]), 12, "4 + 4*2 = 12");
    let hp_mid = enemy_hp(&s, enemies[0]);
    play_hand(&mut s, 0, Some(enemies[0]));
    assert_eq!(hp_mid - enemy_hp(&s, enemies[0]), 18, "6 + 6*2 = 18");

    // BlightStrike: 9 / 11 damage.
    let bs = card_pod_for(CardId::BlightStrike, false, V115).unwrap();
    let bs_up = card_pod_for(CardId::BlightStrike, true, V115).unwrap();
    assert_eq!((bs.base_damage, bs_up.base_damage), (9, 11));

    // Sow: cost 2, 12 / 16 damage.
    let sow = card_pod_for(CardId::Sow, false, V115).unwrap();
    let sow_up = card_pod_for(CardId::Sow, true, V115).unwrap();
    assert_eq!((sow.cost.base(), sow.base_damage, sow_up.base_damage), (2, 12, 16));

    // SculptingStrike+: chooses 2 non-Ethereal cards in hand.
    let (mut s, enemies) = state_v(V115, 1);
    add_to_hand(&mut s, CardId::SculptingStrike, true);
    let c1 = add_to_hand(&mut s, CardId::StrikeNecrobinder, false);
    let c2 = add_to_hand(&mut s, CardId::DefendNecrobinder, false);
    let c3 = add_to_hand(&mut s, CardId::StrikeNecrobinder, false);
    play_hand(&mut s, 0, Some(enemies[0]));
    let pc = s.pending_choice.as_ref().expect("choice for 3 candidates");
    assert_eq!((pc.min_select, pc.max_select), (2, 2));
    let _ = sts2_core::resolve_choice_atomic_apply(&mut s, &[0, 2]);
    assert!(sts2_core::card_effects::card_ethereal_inst(&s.cards[c1.0.get() as usize - 1]));
    assert!(!sts2_core::card_effects::card_ethereal_inst(&s.cards[c2.0.get() as usize - 1]));
    assert!(sts2_core::card_effects::card_ethereal_inst(&s.cards[c3.0.get() as usize - 1]));
}

#[test]
fn v0115_fool_specs_and_optimism() {
    ensure_installed();
    for (id, up, cost, dmg, blk, exhausts) in [
        (CardId::ArrowStab, false, 2, 14, 0, false),
        (CardId::ArrowStab, true, 2, 17, 0, false),
        (CardId::BlossomShot, false, 2, 14, 0, false),
        (CardId::BlossomShot, true, 2, 18, 0, false),
        (CardId::ChoChorus, false, 3, 0, 10, false),
        (CardId::ChoChorus, true, 3, 0, 14, false),
        (CardId::Coda, false, 6, 45, 0, false),
        (CardId::Coda, true, 6, 60, 0, false),
        (CardId::EpicRetrieval, false, 2, 16, 0, false),
        (CardId::EpicRetrieval, true, 2, 21, 0, false),
        (CardId::Growth, false, 1, 0, 9, false),
        (CardId::Growth, true, 1, 0, 12, false),
        (CardId::HarmonicShield, false, 1, 0, 5, false),
        (CardId::HarmonicShield, true, 1, 0, 7, false),
        (CardId::HobblingShot, false, 1, 12, 0, false),
        (CardId::HobblingShot, true, 1, 14, 0, false),
        (CardId::LockedIn, false, 0, 0, 0, true),
        (CardId::LockedIn, true, 0, 0, 0, false),
        (CardId::Nail, false, 2, 25, 0, false),
        (CardId::Nail, true, 2, 30, 0, false),
        (CardId::Optimism, false, 1, 0, 0, false),
        (CardId::Optimism, true, 1, 0, 0, false),
        (CardId::SteadyCadence, false, 0, 0, 0, true),
        (CardId::SteadyCadence, true, 0, 0, 0, false),
        (CardId::TrickShot, false, 1, 13, 0, false),
        (CardId::TrickShot, true, 1, 15, 0, false),
        (CardId::TuneCard, false, 2, 0, 0, false),
        (CardId::TwinShot, false, 1, 8, 0, false),
        (CardId::TwinShot, true, 1, 11, 0, false),
        (CardId::ViolentChordCard, false, 0, 0, 0, false),
    ] {
        let c = card_pod_for(id, up, V115).unwrap();
        assert_eq!(c.cost.base(), cost, "{id:?} up={up} cost");
        assert_eq!(c.base_damage, dmg, "{id:?} up={up} dmg");
        assert_eq!(c.base_block, blk, "{id:?} up={up} blk");
        assert_eq!(
            sts2_core::card_effects::card_exhausts_inst(&c),
            exhausts,
            "{id:?} up={up} exhaust"
        );
    }

    // SteadyCadence is Skill targeting Self in v0.115.
    let sc = card_pod_for(CardId::SteadyCadence, false, V115).unwrap();
    assert_eq!(sc.card_type, CardType::Skill);
    assert_eq!(sc.target_type, TargetType::Self_);

    // Optimism+ draws 2 per Sadness exhausted and does NOT exhaust itself.
    let (mut s, _) = state_v(V115, 1);
    for _ in 0..6 {
        add_to_draw(&mut s, CardId::StrikeFool, false);
    }
    let opt = add_to_hand(&mut s, CardId::Optimism, true);
    add_to_hand(&mut s, CardId::Sadness, false);
    add_to_hand(&mut s, CardId::Sadness, false);
    play_hand(&mut s, 0, None);
    assert_eq!(s.player.hand.len(), 4, "2 Sadness * 2 draws each = 4");
    assert!(s.player.discard.contains(&opt), "Optimism no longer exhausts");
}

#[test]
fn v0115_steady_cadence_resets_melodies_and_retriggers_powers() {
    let (mut s, enemies) = state_v(V115, 2);
    for _ in 0..8 {
        add_to_draw(&mut s, CardId::DefendFool, false);
    }
    add_to_hand(&mut s, CardId::LullabyCard, false);
    add_to_hand(&mut s, CardId::TuneCard, false);
    add_to_hand(&mut s, CardId::ViolentChordCard, false);
    play_hand(&mut s, 0, None);
    play_hand(&mut s, 0, None);
    play_hand(&mut s, 0, None);
    assert_eq!(s.player_power_amount(PowerKind::Lullaby), 16);
    assert_eq!(s.player_power_amount(PowerKind::Tune), 8);
    assert_eq!(s.player_power_amount(PowerKind::ViolentChord), 7);

    // First cycle: Wah + Cho + Ki.
    add_to_hand(&mut s, CardId::WahTouch, false); // Wah (6 dmg)
    add_to_hand(&mut s, CardId::ChoFirm, false); // Cho
    add_to_hand(&mut s, CardId::KiWhip, false); // Ki
    play_hand(&mut s, 0, Some(enemies[0]));
    let total_dmg_after_wah = (100 - enemy_hp(&s, enemies[0])) + (100 - enemy_hp(&s, enemies[1]));
    assert_eq!(total_dmg_after_wah, 6 + 7, "ViolentChord hits 1 enemy, not both");

    play_hand(&mut s, 0, None); // Cho
    let blk_before_ki = s.player.block;
    play_hand(&mut s, 0, Some(enemies[0])); // Ki -> Tune (+8 Aim) & Lullaby (+16 Block)
    assert_eq!(s.player_power_amount(PowerKind::Aim), 8, "Tune grants 8 Aim on first Ki");
    assert_eq!(s.player.block - blk_before_ki, 16, "Lullaby grants 16 Block on first completion");
    assert_eq!(sts2_core::fool::melodies_this_turn(&s), 3);

    // HarmonicShield with 3 melodies: 5 block * (1 + 3) = 20 block.
    let blk_before_hs = s.player.block;
    add_to_hand(&mut s, CardId::HarmonicShield, false);
    let hs_idx = s.player.hand.len() - 1;
    play_hand(&mut s, hs_idx, None);
    assert_eq!(s.player.block - blk_before_hs, 20, "5 * (1 + 3) = 20");

    // SteadyCadence: draws 3 cards, then LoseAll resets melodies to 0!
    let hand_before_sc = s.player.hand.len();
    add_to_hand(&mut s, CardId::SteadyCadence, false);
    let sc_idx = s.player.hand.len() - 1;
    play_hand(&mut s, sc_idx, None);
    assert_eq!(s.player.hand.len(), hand_before_sc + 3);
    assert_eq!(sts2_core::fool::melodies_this_turn(&s), 0, "LoseAll cleared melodies");

    // Second cycle in the SAME turn: Wah + Cho + Ki retriggers Tune (+8 Aim) AND Lullaby (+16 Block)!
    s.player.hand.clear();
    add_to_hand(&mut s, CardId::WahTouch, false);
    add_to_hand(&mut s, CardId::ChoFirm, false);
    add_to_hand(&mut s, CardId::KiWhip, false);
    play_hand(&mut s, 0, Some(enemies[0]));
    play_hand(&mut s, 0, None);
    let blk_before_second_ki = s.player.block;
    play_hand(&mut s, 0, Some(enemies[0]));
    assert_eq!(s.player_power_amount(PowerKind::Aim), 16, "Tune retriggered after LoseAll");
    assert_eq!(
        s.player.block - blk_before_second_ki,
        16,
        "Lullaby paid out a second time after LoseAll"
    );
}

#[test]
fn v0115_show_off_persists_across_turn_and_triggers_on_shot_kill_only() {
    let (mut s, enemies) = state_v(V115, 2);
    s.creatures
        .iter_mut()
        .find(|c| c.id == enemies[0].0)
        .unwrap()
        .current_hp = 10;

    // Play ShowOff (0-cost, grants 5 Aim + 3 ShowOffPower).
    let show_off_uid = add_to_hand(&mut s, CardId::ShowOffCard, false);
    play_hand(&mut s, 0, None);
    assert_eq!(s.player_power_amount(PowerKind::Aim), 5);
    assert_eq!(s.player_power_amount(PowerKind::ShowOff), 3);

    // End player turn: in v0.115.0 ShowOffPower MUST persist!
    let _ = end_turn_dispatch(&mut s);
    assert_eq!(
        s.player_power_amount(PowerKind::ShowOff),
        3,
        "ShowOffPower persists past turn end in v0.115"
    );

    // Give enemy 0 Minion power to verify Minion kill counts for ShowOff in v0.115!
    s.phase = CombatPhase::PlayerPlayPhase;
    s.side = Side::Player;
    s.player.hand.clear();
    s.player.energy = 10;
    sts2_core::card_effects::apply_power_to_creature(&mut s, enemies[0], PowerKind::Minion, 1);

    // Kill enemy 0 with QuickShot (arrow Shot): bumps ShowOff's IncreasedAim by +3 and removes ShowOffPower.
    add_to_hand(&mut s, CardId::QuickShot, false);
    play_hand(&mut s, 0, Some(enemies[0]));
    assert_eq!(enemy_hp(&s, enemies[0]), 0);
    assert_eq!(s.player_power_amount(PowerKind::ShowOff), 0);
    let increased = s.cards[show_off_uid.0.get() as usize - 1].combat_var(VarKey::Generic);
    assert_eq!(increased, 3, "ShowOff Aim permanently increased by +3 on Shot kill (incl. Minion)");

    // Second test: Shot that does NOT kill removes ShowOffPower with 0 Aim increase.
    let show_off_2 = add_to_hand(&mut s, CardId::ShowOffCard, true);
    play_hand(&mut s, 0, None);
    assert_eq!(s.player_power_amount(PowerKind::ShowOff), 4);
    add_to_hand(&mut s, CardId::QuickShot, false);
    play_hand(&mut s, 0, Some(enemies[1]));
    assert_eq!(s.player_power_amount(PowerKind::ShowOff), 0, "spent after non-lethal shot");
    assert_eq!(
        s.cards[show_off_2.0.get() as usize - 1].combat_var(VarKey::Generic),
        0,
        "no Aim increase on non-lethal shot"
    );
}

#[test]
fn v0115_suck_power_ignores_pet_hits() {
    for (ver, want_str) in [(V114, 2), (V115, 0)] {
        ensure_installed();
        sts2_content::relics::dispatch::ensure_installed();
        let mut s = CombatState {
            run_rng: sts2_core::run_rng_set::RunRngSet::new(100_i32),
            game_version: ver,
            ..CombatState::default()
        };
        s.player.character = Some(sts2_core::potions::CharacterId::Necrobinder);
        s.player.current_hp = 60;
        s.player.max_hp = 60;
        s.player.energy = 3;
        let _ = s.init_player_creature();
        // Summon a 30-HP Osty pet so it absorbs the enemy's 10-damage attack completely.
        let _ = s.summon_osty(30);
        s.phase = CombatPhase::EnemyTurnExec;
        s.side = Side::Enemy;
        let e = s.spawn_enemy(MonsterKind::Nibbit);
        if let Some(c) = s.creatures.iter_mut().find(|c| c.id == e.0) {
            c.max_hp = 40;
            c.current_hp = 40;
            c.intent = Some(sts2_core::monsters::Intent::Attack { damage: 10 });
            c.ai = None;
        }
        sts2_core::card_effects::apply_power_to_creature(&mut s, e, PowerKind::Suck, 2);
        let _ = enemy_turn_exec(&mut s);
        assert_eq!(
            enemy_power(&s, e, PowerKind::Strength),
            want_str,
            "SuckPower strength on {ver:?} when Osty absorbs full hit"
        );
    }
}
