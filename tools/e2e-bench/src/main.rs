use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Instant;

use clap::Parser;
use sts2_core::GameVersion;
use sts2_e2e::build::Scope;
use sts2_e2e::env::{
    new_run_for, parse_character_for, CharacterId, Decision, DecisionKind, E2eEnv, Step,
};
use sts2_e2e::net::{argmax, softmax, E2eNet, PolicyRow};
use sts2_e2e::tokens::{encode_for, TokCache};

#[derive(Parser, Debug)]
#[command(name = "e2e-bench", about = "Multi-threaded Instinct .e2ew full-run benchmark")]
struct Args {
    #[arg(long)]
    weights: PathBuf,
    #[arg(long)]
    character: String,
    #[arg(long, default_value = "v0.114.0")]
    version: String,
    #[arg(long, default_value_t = 10)]
    ascension: u8,
    /// Run in official Dread mode (A10 + Act Dominions + Ascender's Bane per act).
    #[arg(long, default_value_t = false)]
    dread: bool,
    #[arg(long, default_value_t = 170_000_000)]
    seed_start: i64,
    #[arg(long, default_value_t = 100)]
    runs: i64,
    #[arg(long, default_value_t = 16)]
    threads: usize,

    /// Enable combat-horizon paired rollout search on close combat decisions.
    #[arg(long, default_value_t = false)]
    deep_search: bool,
    /// Scope of deep search: all | elite-boss | boss
    #[arg(long, default_value = "elite-boss")]
    deep_scope: String,
    /// Number of paired hidden-info deals per candidate.
    #[arg(long, default_value_t = 12)]
    deep_n: usize,
    /// Max candidate moves to evaluate in deep search.
    #[arg(long, default_value_t = 3)]
    deep_k: usize,
    /// Skip deep search when top-1 probability >= deep_skip.
    #[arg(long, default_value_t = 0.85)]
    deep_skip: f64,
    /// Minimum probability for a challenger candidate.
    #[arg(long, default_value_t = 0.05)]
    deep_minp: f64,
    /// Minimum paired z-score required to override Instinct's top pick.
    #[arg(long, default_value_t = 1.8)]
    deep_z: f64,
    /// Max rollout decisions per combat playout before truncating.
    #[arg(long, default_value_t = 80)]
    deep_max_steps: usize,
    /// Stop combat playout after N enemy turns and score with Win Probe (`0` = full fight).
    #[arg(long, default_value_t = 0)]
    deep_turns: i64,
    /// If > 0, only trigger deep search when Win Probe p_fight < threshold, and score pure fight survival!
    #[arg(long, default_value_t = 0.0)]
    deep_danger_pfight: f64,
}

#[derive(Clone, Copy)]
struct DeepCfg {
    enabled: bool,
    scope: DeepScope,
    n: usize,
    k: usize,
    skip: f64,
    minp: f64,
    z: f64,
    max_steps: usize,
    turns: i64,
    danger_pfight: f64,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum DeepScope {
    All,
    EliteBoss,
    Boss,
}

struct RunOut {
    seed: i64,
    won: bool,
    outcome: &'static str,
    decisions: usize,
    floor: i32,
    searched: usize,
    overrides: usize,
    search_s: f64,
    env_s: f64,
    tok_s: f64,
    net_s: f64,
}

fn splitmix(mut x: u64) -> u64 {
    x = x.wrapping_add(0x9E37_79B9_7F4A_7C15);
    x = (x ^ (x >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    x = (x ^ (x >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
    x ^ (x >> 31)
}

fn paired_z(a: &[f64], b: &[f64]) -> (f64, f64) {
    let n = a.len() as f64;
    if n < 2.0 {
        return (0.0, 0.0);
    }
    let diffs: Vec<f64> = a.iter().zip(b).map(|(x, y)| x - y).collect();
    let mean = diffs.iter().sum::<f64>() / n;
    let var = diffs.iter().map(|x| (x - mean).powi(2)).sum::<f64>() / (n - 1.0);
    let se = (var / n).sqrt();
    let z = if se > 1e-12 {
        mean / se
    } else if mean > 1e-12 {
        99.0
    } else {
        0.0
    };
    (mean, z)
}

/// Roll out one candidate move until the current combat ends, `turn_horizon`
/// enemy turns elapse (if > 0), or `max_steps`, returning a scalar score in [0, 1]
/// targeting full-run P(Win).
#[allow(clippy::too_many_arguments)]
fn combat_rollout_score(
    net: &E2eNet,
    mut env: E2eEnv,
    mut cache: TokCache,
    choice: usize,
    fight_id: usize,
    start_turn: i64,
    turn_horizon: i64,
    pure_survival: bool,
    potions_before: usize,
    max_steps: usize,
) -> f64 {
    let mut step = env.step(choice);
    for step_idx in 0..max_steps {
        match step {
            Step::Terminal(term) => {
                return if term.won { 1.0 } else { 0.0 };
            }
            Step::Decision(d) => {
                let still_same_fight = d
                    .combat
                    .as_ref()
                    .is_some_and(|c| c.fight == fight_id);
                let hit_turn_horizon = !pure_survival
                    && turn_horizon > 0
                    && d.combat
                        .as_ref()
                        .is_some_and(|c| c.turn >= start_turn + turn_horizon);
                let hit_last_step = step_idx + 1 == max_steps;
                if !still_same_fight || hit_turn_horizon || hit_last_step {
                    if pure_survival {
                        if !still_same_fight {
                            // Pure ground-truth fight survival (1.0) with tiny HP tiebreak only.
                            let hp = env.rm().run_state.current_hp.max(0) as f64;
                            let max_hp = env.rm().run_state.max_hp.max(1) as f64;
                            return 0.95 + 0.05 * (hp / max_hp).clamp(0.0, 1.0);
                        }
                        // Truncated mid-fight -> score conservatively by remaining HP.
                        let hp = sts2_e2e::env::hp_now(env.rm()).max(0) as f64;
                        let max_hp = env.rm().run_state.max_hp.max(1) as f64;
                        return (0.40 * (hp / max_hp)).clamp(0.0, 0.40);
                    }
                    // Score leaf using calibrated Win Probe p_run when embedded!
                    if net.has_probe() {
                        if let Ok(row) = encode_for(net, &d, env.rm(), &mut cache) {
                            if let Ok(ev) = net.evaluate(&row.into()) {
                                if let Some(est) = ev.estimate {
                                    return f64::from(est.p_run.clamp(0.0, 1.0));
                                }
                            }
                        }
                    }
                    if !still_same_fight {
                        let hp = env.rm().run_state.current_hp.max(0) as f64;
                        let max_hp = env.rm().run_state.max_hp.max(1) as f64;
                        let hp_frac = (hp / max_hp).clamp(0.0, 1.0);
                        let potions_after = env.rm().run_state.potions.len();
                        let potions_spent = potions_before.saturating_sub(potions_after) as f64;
                        return (0.55 + 0.40 * hp_frac - 0.07 * potions_spent).clamp(0.05, 0.99);
                    }
                    let hp = sts2_e2e::env::hp_now(env.rm()).max(0) as f64;
                    let max_hp = env.rm().run_state.max_hp.max(1) as f64;
                    return (0.45 * (hp / max_hp)).clamp(0.0, 0.45);
                }
                let row: PolicyRow = match encode_for(net, &d, env.rm(), &mut cache) {
                    Ok(r) => r.into(),
                    Err(_) => return 0.0,
                };
                let c = net.act_greedy(&row);
                step = env.step(c);
            }
        }
    }
    let hp = sts2_e2e::env::hp_now(env.rm()).max(0) as f64;
    let max_hp = env.rm().run_state.max_hp.max(1) as f64;
    (0.40 * (hp / max_hp)).clamp(0.0, 0.40)
}

fn should_deep_search(cfg: DeepCfg, d: &Decision, probs: &[f64], top: usize) -> Option<Vec<usize>> {
    if !cfg.enabled || d.kind != DecisionKind::Combat {
        return None;
    }
    let combat = d.combat.as_ref()?;
    let in_scope = match cfg.scope {
        DeepScope::All => true,
        DeepScope::EliteBoss => combat.room == "elite" || combat.room == "boss",
        DeepScope::Boss => combat.room == "boss",
    };
    if !in_scope || probs[top] >= cfg.skip {
        return None;
    }
    let mut order: Vec<usize> = (0..probs.len()).filter(|&c| c != top).collect();
    order.sort_by(|&a, &b| probs[b].total_cmp(&probs[a]));
    let mut cands = vec![top];
    cands.extend(
        order
            .into_iter()
            .take(cfg.k.saturating_sub(1))
            .filter(|&c| probs[c] >= cfg.minp),
    );
    (cands.len() >= 2).then_some(cands)
}

fn play(
    net: &E2eNet,
    net_build: GameVersion,
    game_version: GameVersion,
    character: CharacterId,
    ascension: u8,
    dread: bool,
    seed: i64,
    deep: DeepCfg,
) -> RunOut {
    let t_init = Instant::now();
    let rm = {
        let _g = Scope::enter(game_version);
        if dread {
            let master_seed = u64::try_from(seed).unwrap_or(0);
            let effective_seed = i32::try_from(seed).unwrap_or(0);
            let mut rm =
                sts2_content::run_callbacks::new_run_manager_for_character_with_ascension(
                    effective_seed,
                    character,
                    ascension,
                )
                .with_game_version(game_version)
                .with_game_mode(sts2_core::GameMode::Dread)
                .with_run_seed(master_seed)
                .with_neow_start();
            rm.run_state.interactive_card_removal = false;
            rm.run_state.interactive_card_upgrade = false;
            rm.run_state.interactive_card_transform = false;
            rm.run_state.interactive_potion_swap = true;
            rm.run_state.direct_event_relic_grant = false;
            rm.run_state.set_agent_decisions();
            let mut rm = rm.with_rolled_act1();
            sts2_content::run_callbacks::initialize_run_setup(&mut rm);
            rm
        } else {
            new_run_for(seed, character, ascension)
        }
    };
    if dread && seed == 170_000_000 {
        eprintln!(
            "  [dread-check] seed={} mode={:?} asc={} dominion={:?}",
            seed,
            rm.run_state.game_mode,
            rm.ascension_level,
            rm.run_state.act_dominion()
        );
    }
    let _net_scope = Scope::enter(net_build);
    let mut env = E2eEnv::over_run(rm, seed);
    let mut cache = TokCache::new();
    let mut env_s = t_init.elapsed().as_secs_f64();
    let (mut tok_s, mut net_s, mut search_s) = (0.0, 0.0, 0.0);
    let (mut decisions, mut searched, mut overrides) = (0usize, 0usize, 0usize);

    let t = Instant::now();
    let mut step = env.reset();
    env_s += t.elapsed().as_secs_f64();

    loop {
        match step {
            Step::Terminal(term) => {
                let floor = env.rm().run_state.total_floor;
                return RunOut {
                    seed,
                    won: term.won,
                    outcome: term.outcome,
                    decisions,
                    floor,
                    searched,
                    overrides,
                    search_s,
                    env_s,
                    tok_s,
                    net_s,
                };
            }
            Step::Decision(d) => {
                let t0 = Instant::now();
                let row: PolicyRow = encode_for(net, &d, env.rm(), &mut cache)
                    .unwrap_or_else(|e| panic!("seed {seed}: tokenize: {e}"))
                    .into();
                let t1 = Instant::now();
                let (logits, p_fight_now) = if deep.enabled && deep.danger_pfight > 0.0 && net.has_probe() && d.kind == DecisionKind::Combat {
                    let ev = net.evaluate(&row).expect("evaluate");
                    let pf = ev.estimate.and_then(|e| e.p_fight).map(f64::from).unwrap_or(1.0);
                    (ev.logits, pf)
                } else {
                    (net.logits(&row), 0.0)
                };
                let top = argmax(&logits);
                let t2 = Instant::now();

                let mut chosen = top;
                let danger_ok = deep.danger_pfight <= 0.0 || p_fight_now < deep.danger_pfight;
                if deep.enabled && danger_ok {
                    let probs = softmax(&logits);
                    if let Some(cands) = should_deep_search(deep, &d, &probs, top) {
                        let ts = Instant::now();
                        searched += 1;
                        if searched == 100 || searched == 250 {
                            eprintln!(
                                "  [slow] seed={} floor={} turn={} dec={} searched={} ovr={} search_s={:.1}",
                                seed,
                                env.rm().run_state.total_floor,
                                d.combat.as_ref().map_or(0, |c| c.turn),
                                decisions,
                                searched,
                                overrides,
                                search_s
                            );
                        }
                        let fight_id = d.combat.as_ref().map_or(0, |c| c.fight);
                        let start_turn = d.combat.as_ref().map_or(0, |c| c.turn);
                        let potions_before = env.rm().run_state.potions.len();
                        let base = splitmix(seed.cast_unsigned() ^ ((d.row as u64) << 32));
                        let mut scores: Vec<Vec<f64>> = vec![Vec::with_capacity(deep.n); cands.len()];
                        let batch = 8.min(deep.n).max(1);
                        let mut done = 0usize;
                        let pure_survival = deep.danger_pfight > 0.0;
                        while done < deep.n {
                            let end = (done + batch).min(deep.n);
                            for i in done..end {
                                let deal = splitmix(base ^ i as u64);
                                for (j, &cand) in cands.iter().enumerate() {
                                    let mut cloned = env.clone();
                                    cloned.redeal_hidden(deal);
                                    let sc = combat_rollout_score(
                                        net,
                                        cloned,
                                        cache.clone(),
                                        cand,
                                        fight_id,
                                        start_turn,
                                        deep.turns,
                                        pure_survival,
                                        potions_before,
                                        deep.max_steps,
                                    );
                                    scores[j].push(sc);
                                }
                            }
                            done = end;
                            let flat = scores[1..].iter().all(|s| *s == scores[0]);
                            if flat && done >= batch {
                                break;
                            }
                            let all_behind = scores[1..].iter().all(|s| paired_z(s, &scores[0]).0 <= 0.0);
                            if all_behind && done >= 2 * batch {
                                break;
                            }
                        }
                        let (mut best_j, mut best_m, mut best_z) = (0usize, 0.0, 0.0);
                        for j in 1..cands.len() {
                            let (m, z) = paired_z(&scores[j], &scores[0]);
                            if m > best_m {
                                (best_j, best_m, best_z) = (j, m, z);
                            }
                        }
                        if best_j != 0 && best_z >= deep.z {
                            chosen = cands[best_j];
                            overrides += 1;
                        }
                        search_s += ts.elapsed().as_secs_f64();
                    }
                }

                decisions += 1;
                let t_step = Instant::now();
                step = env.step(chosen);
                let t3 = Instant::now();
                tok_s += (t1 - t0).as_secs_f64();
                net_s += (t2 - t1).as_secs_f64();
                env_s += (t3 - t_step).as_secs_f64();
            }
        }
    }
}

fn main() {
    let args = Args::parse();
    let bytes = std::fs::read(&args.weights).expect("read weights");
    let net = Arc::new(E2eNet::from_bytes(&bytes).expect("parse weights"));
    let net_build = net.build().expect("net build");
    let game_version = sts2_e2e::build::resolve(Some(&args.version)).expect("game version");
    let character = parse_character_for(&args.character, game_version).expect("character");
    if args.dread {
        // Ensure engine callbacks are installed once before spawning worker threads.
        let _g = Scope::enter(game_version);
        let _ = new_run_for(0, character, args.ascension);
    }

    let deep = DeepCfg {
        enabled: args.deep_search,
        scope: match args.deep_scope.as_str() {
            "all" => DeepScope::All,
            "boss" => DeepScope::Boss,
            _ => DeepScope::EliteBoss,
        },
        n: args.deep_n,
        k: args.deep_k,
        skip: args.deep_skip,
        minp: args.deep_minp,
        z: args.deep_z,
        max_steps: args.deep_max_steps,
        turns: args.deep_turns,
        danger_pfight: args.deep_danger_pfight,
    };

    let next = Arc::new(AtomicI64::new(args.seed_start));
    let end = args.seed_start + args.runs;
    let results = Arc::new(Mutex::new(Vec::<RunOut>::with_capacity(args.runs as usize)));
    let wall = Instant::now();

    let handles: Vec<_> = (0..args.threads.max(1))
        .map(|_| {
            let (net, next, results) = (Arc::clone(&net), Arc::clone(&next), Arc::clone(&results));
            std::thread::spawn(move || loop {
                let seed = next.fetch_add(1, Ordering::Relaxed);
                if seed >= end {
                    break;
                }
                let r = play(
                    &net,
                    net_build,
                    game_version,
                    character,
                    args.ascension,
                    args.dread,
                    seed,
                    deep,
                );
                if r.searched >= 80 || r.outcome == "capped" {
                    eprintln!(
                        "  [heavy] seed={} outcome={} floor={} dec={} searched={} ovr={} search_s={:.1}",
                        r.seed, r.outcome, r.floor, r.decisions, r.searched, r.overrides, r.search_s
                    );
                }
                results.lock().expect("lock").push(r);
            })
        })
        .collect();

    for h in handles {
        h.join().expect("worker panicked");
    }

    let mut rs = Arc::try_unwrap(results)
        .ok()
        .expect("sole owner")
        .into_inner()
        .expect("lock");
    rs.sort_by_key(|r| r.seed);

    let (mut wins, mut decisions, mut searched, mut overrides) = (0usize, 0usize, 0usize, 0usize);
    let mut floor_sum = 0u64;
    let mut outcomes: BTreeMap<&str, usize> = BTreeMap::new();
    let (mut env_s, mut tok_s, mut net_s, mut search_s) = (0.0, 0.0, 0.0, 0.0);

    for r in &rs {
        wins += usize::from(r.won);
        decisions += r.decisions;
        searched += r.searched;
        overrides += r.overrides;
        floor_sum += u64::try_from(r.floor.max(0)).unwrap_or(0);
        *outcomes.entry(r.outcome).or_insert(0) += 1;
        env_s += r.env_s;
        tok_s += r.tok_s;
        net_s += r.net_s;
        search_s += r.search_s;
    }

    let n = rs.len().max(1) as f64;
    let nd = decisions.max(1) as f64;
    let ns = searched.max(1) as f64;
    let summary = serde_json::json!({
        "weights": args.weights.file_name().map(|s| s.to_string_lossy().into_owned()),
        "has_probe": net.has_probe(),
        "net_build": net_build.as_str(),
        "game_version": game_version.as_str(),
        "character": args.character,
        "ascension": args.ascension,
        "dread": args.dread,
        "deep_search": deep.enabled,
        "deep_scope": args.deep_scope,
        "runs": rs.len(),
        "wins": wins,
        "win_rate_pct": (100.0 * wins as f64 / n * 10.0).round() / 10.0,
        "avg_floor": (floor_sum as f64 / n * 10.0).round() / 10.0,
        "avg_decisions": (decisions as f64 / n * 10.0).round() / 10.0,
        "searched_per_run": (searched as f64 / n * 10.0).round() / 10.0,
        "overrides_per_run": (overrides as f64 / n * 10.0).round() / 10.0,
        "ms_per_search_cpu": if searched > 0 { (1e3 * search_s / ns * 10.0).round() / 10.0 } else { 0.0 },
        "ms_per_decision": {
            "env": (1e3 * env_s / nd * 100.0).round() / 100.0,
            "tokenize": (1e3 * tok_s / nd * 100.0).round() / 100.0,
            "net": (1e3 * net_s / nd * 100.0).round() / 100.0,
        },
        "outcomes": outcomes,
        "wall_s": (wall.elapsed().as_secs_f64() * 10.0).round() / 10.0,
        "threads": args.threads,
    });
    println!("{summary}");
}
