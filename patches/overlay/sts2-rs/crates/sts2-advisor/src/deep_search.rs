//! PC multi-threaded combat lookahead search (Upgrade B) and Win-Probe
//! comparative reasoning helpers (Upgrade A).
//!
//! On close combat decisions (`p_top < skip_prob`), spawns paired common-random-
//! numbers rollouts across `rayon` threads (`blindfold_root` ensures zero
//! hidden-info peeking), rolling out each candidate greedily under the Instinct
//! student to the end of the current combat.
//!
//! End-of-combat outcomes are scored by:
//! - `1.0` on a full-run victory (Act 3 final boss defeated),
//! - `0.0` on player death,
//! - embedded Win Probe `p_run` (calibrated full-run `P(Win)`) when present,
//! - fallback survival + HP-preservation + potion-preservation composite otherwise.
//!
//! A challenger replaces Instinct's greedy pick only when its paired score gain
//! clears `z_threshold` standard errors. Even when it agrees with Instinct, the
//! search supplies quantitative `hp_mean`, `fight_wr`, and comparative rationale
//! for the in-game Chinese HUD.

use std::time::Instant;

use rayon::prelude::*;
use serde_json::Value;
use sts2_core::run_manager::RunManager;
use sts2_core::GameVersion;
use sts2_e2e::env::{hp_now, ApplyKind, Driver, Next};
use sts2_e2e::net::{argmax, E2eNet};
use sts2_e2e::tokens::{encode_for, TokCache};

use crate::i18n::{is_zh, trf};

/// Which fights trigger PC deep lookahead search.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum DeepScope {
    /// Only Boss fights.
    Boss,
    /// Elite and Boss fights (default for PC deep mode).
    #[default]
    EliteBoss,
    /// Every combat (hallway, elite, and boss).
    All,
}

impl DeepScope {
    #[must_use]
    pub fn parse(s: &str) -> Self {
        match s.trim().to_lowercase().as_str() {
            "boss" => Self::Boss,
            "all" => Self::All,
            _ => Self::EliteBoss,
        }
    }

    #[must_use]
    pub fn matches_room(self, room: &str) -> bool {
        match self {
            Self::All => true,
            Self::EliteBoss => room == "elite" || room == "boss",
            Self::Boss => room == "boss",
        }
    }
}

/// Configuration for PC multi-threaded combat lookahead search.
///
/// `Default::default()` has `rollouts == 0` (disabled), keeping all unit tests,
/// replay goldens, and handheld fast-tier invocations byte-identical.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct DeepSearchConfig {
    /// Paired hidden-info deals per candidate (`0` = disabled).
    pub rollouts: usize,
    /// Fights eligible for deep search.
    pub scope: DeepScope,
    /// Maximum candidate classes evaluated (including Instinct's top pick).
    pub max_candidates: usize,
    /// Skip deep search when Instinct's top-1 probability >= `skip_prob`.
    pub skip_prob: f64,
    /// Minimum probability for a challenger candidate to enter search.
    pub min_prob: f64,
    /// Minimum paired z-score required to override Instinct's greedy pick.
    pub z_threshold: f64,
    /// Maximum rollout decisions per combat playout.
    pub max_steps: usize,
    /// Hard wall-clock budget in milliseconds (prevents live UI stalls).
    pub max_wall_ms: u64,
    /// If > 0 and Win Probe is embedded, only trigger when `p_fight < danger_pfight`
    /// and score pure ground-truth fight survival (zero proxy bias).
    pub danger_pfight: f64,
}

impl Default for DeepSearchConfig {
    fn default() -> Self {
        Self {
            rollouts: 0,
            scope: DeepScope::All,
            max_candidates: 3,
            skip_prob: 0.90,
            min_prob: 0.05,
            z_threshold: 2.0,
            max_steps: 60,
            max_wall_ms: 1500,
            danger_pfight: 0.85,
        }
    }
}

impl DeepSearchConfig {
    /// PC high-throughput deep advisor defaults (16 paired rollouts, danger-triggered).
    #[must_use]
    pub fn pc_default(
        rollouts: usize,
        scope: DeepScope,
        z_threshold: f64,
        danger_pfight: f64,
    ) -> Self {
        Self {
            rollouts,
            scope,
            z_threshold,
            danger_pfight,
            ..Self::default()
        }
    }
}

/// Aggregated paired rollout statistics for one candidate class.
#[derive(Debug, Clone)]
pub struct CandidateStats {
    pub class: usize,
    pub mean_score: f64,
    pub fight_wr: f64,
    pub mean_hp_after: f64,
    pub lethal_rate: f64,
    pub n: usize,
}

/// Outcome of a deep combat lookahead pass.
#[derive(Debug, Clone)]
pub struct DeepSearchResult {
    pub best_class: usize,
    pub top_class: usize,
    pub overridden: bool,
    pub stats: Vec<CandidateStats>,
    pub z_score: f64,
    pub wall_ms: f64,
    pub rollouts_run: usize,
    pub uses_probe: bool,
}

#[derive(Debug, Clone, Copy)]
struct PlayoutOutcome {
    score: f64,
    fight_won: bool,
    hp_after: f64,
    same_turn_lethal: bool,
}

fn splitmix(mut x: u64) -> u64 {
    x = x.wrapping_add(0x9E37_79B9_7F4A_7C15);
    x = (x ^ (x >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    x = (x ^ (x >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
    x ^ (x >> 31)
}

fn paired_z(a: &[f64], b: &[f64]) -> (f64, f64) {
    let n = a.len().min(b.len());
    if n < 2 {
        return (0.0, 0.0);
    }
    let nf = n as f64;
    let diffs: Vec<f64> = a.iter().zip(b).map(|(x, y)| x - y).collect();
    let mean = diffs.iter().sum::<f64>() / nf;
    let var = diffs.iter().map(|x| (x - mean).powi(2)).sum::<f64>() / (nf - 1.0);
    let se = (var / nf).sqrt();
    let z = if se > 1e-12 {
        mean / se
    } else if mean > 1e-12 {
        99.0
    } else {
        0.0
    };
    (mean, z)
}

#[allow(clippy::too_many_arguments)]
fn run_one_playout(
    net: &E2eNet,
    net_build: GameVersion,
    base_rm: &RunManager,
    base_driver: &Driver,
    base_cache: &TokCache,
    first_action: &Value,
    first_kind: ApplyKind,
    deal_seed: u64,
    potions_before: usize,
    start_turn: i64,
    max_steps: usize,
    pure_survival: bool,
) -> PlayoutOutcome {
    let _scope = sts2_e2e::build::Scope::enter(net_build);
    let mut rm = base_rm.clone();
    let mut drv = base_driver.clone();
    let mut cache = base_cache.clone();

    if let Some(cs) = rm.combat.as_mut() {
        sts2_core::blindfold::blindfold_root(cs, deal_seed);
    }
    if drv.apply(&mut rm, first_action, first_kind).is_err() {
        return PlayoutOutcome {
            score: 0.0,
            fight_won: false,
            hp_after: 0.0,
            same_turn_lethal: false,
        };
    }

    let mut last_turn = start_turn;
    for _ in 0..max_steps {
        match drv.peek(&mut rm) {
            Next::Terminal(term) => {
                let hp = if term.won {
                    hp_now(&rm).max(0) as f64
                } else {
                    0.0
                };
                return PlayoutOutcome {
                    score: if term.won { 1.0 } else { 0.0 },
                    fight_won: term.won,
                    hp_after: hp,
                    same_turn_lethal: term.won && last_turn == start_turn,
                };
            }
            Next::Forced(f) => {
                if f.kind != ApplyKind::Combat && rm.combat.is_none() {
                    return score_post_combat(
                        net,
                        &mut rm,
                        &mut drv,
                        &mut cache,
                        potions_before,
                        last_turn == start_turn,
                        pure_survival,
                    );
                }
                if drv.apply(&mut rm, &f.action, f.kind).is_err() {
                    break;
                }
            }
            Next::Decision(d) => {
                if let Some(c) = d.combat.as_ref() {
                    last_turn = c.turn;
                } else {
                    // Exited combat cleanly into an out-of-combat decision!
                    return score_post_combat_decision(
                        net,
                        &d,
                        &rm,
                        &mut cache,
                        potions_before,
                        last_turn == start_turn,
                        pure_survival,
                    );
                }
                let Ok(row) = encode_for(net, &d, &rm, &mut cache) else {
                    break;
                };
                let Ok(logits) = net.try_logits(&row.into()) else {
                    break;
                };
                let c = argmax(&logits);
                let Ok((act, kind)) = d.class_action(c) else {
                    break;
                };
                if drv.apply(&mut rm, &act, kind).is_err() {
                    break;
                }
            }
        }
    }

    if rm.combat.is_none() {
        return score_post_combat(
            net,
            &mut rm,
            &mut drv,
            &mut cache,
            potions_before,
            last_turn == start_turn,
            pure_survival,
        );
    }
    let hp = hp_now(&rm).max(0) as f64;
    let max_hp = f64::from(rm.run_state.max_hp.max(1));
    PlayoutOutcome {
        score: (0.45 * (hp / max_hp)).clamp(0.0, 0.45),
        fight_won: false,
        hp_after: hp,
        same_turn_lethal: false,
    }
}

fn heuristic_post_combat_score(rm: &RunManager, potions_before: usize) -> f64 {
    let hp = hp_now(rm).max(0) as f64;
    let max_hp = f64::from(rm.run_state.max_hp.max(1));
    let hp_frac = (hp / max_hp).clamp(0.0, 1.0);
    let potions_spent = potions_before.saturating_sub(rm.run_state.potions.len()) as f64;
    (0.55 + 0.40 * hp_frac - 0.07 * potions_spent).clamp(0.05, 0.99)
}

fn survival_post_combat_score(rm: &RunManager) -> f64 {
    let hp = hp_now(rm).max(0) as f64;
    let max_hp = f64::from(rm.run_state.max_hp.max(1));
    0.95 + 0.05 * (hp / max_hp).clamp(0.0, 1.0)
}

fn score_post_combat_decision(
    net: &E2eNet,
    d: &sts2_e2e::env::Decision,
    rm: &RunManager,
    cache: &mut TokCache,
    potions_before: usize,
    same_turn_lethal: bool,
    pure_survival: bool,
) -> PlayoutOutcome {
    let hp = hp_now(rm).max(0) as f64;
    let score = if pure_survival {
        survival_post_combat_score(rm)
    } else if net.has_probe() {
        encode_for(net, d, rm, cache)
            .and_then(|row| net.evaluate(&row.into()))
            .ok()
            .and_then(|ev| ev.estimate.map(|e| f64::from(e.p_run.clamp(0.0, 1.0))))
            .unwrap_or_else(|| heuristic_post_combat_score(rm, potions_before))
    } else {
        heuristic_post_combat_score(rm, potions_before)
    };
    PlayoutOutcome {
        score,
        fight_won: true,
        hp_after: hp,
        same_turn_lethal,
    }
}

fn score_post_combat(
    net: &E2eNet,
    rm: &mut RunManager,
    drv: &mut Driver,
    cache: &mut TokCache,
    potions_before: usize,
    same_turn_lethal: bool,
    pure_survival: bool,
) -> PlayoutOutcome {
    if pure_survival {
        return PlayoutOutcome {
            score: survival_post_combat_score(rm),
            fight_won: true,
            hp_after: hp_now(rm).max(0) as f64,
            same_turn_lethal,
        };
    }
    // Advance up to 8 forced steps to reach the post-combat OOC screen for Win Probe.
    if net.has_probe() {
        for _ in 0..8 {
            match drv.peek(rm) {
                Next::Terminal(t) => {
                    return PlayoutOutcome {
                        score: if t.won { 1.0 } else { 0.0 },
                        fight_won: t.won,
                        hp_after: if t.won { hp_now(rm).max(0) as f64 } else { 0.0 },
                        same_turn_lethal: t.won && same_turn_lethal,
                    };
                }
                Next::Forced(f) => {
                    if drv.apply(rm, &f.action, f.kind).is_err() {
                        break;
                    }
                }
                Next::Decision(d) => {
                    return score_post_combat_decision(
                        net,
                        &d,
                        rm,
                        cache,
                        potions_before,
                        same_turn_lethal,
                        false,
                    );
                }
            }
        }
    }
    PlayoutOutcome {
        score: heuristic_post_combat_score(rm, potions_before),
        fight_won: true,
        hp_after: hp_now(rm).max(0) as f64,
        same_turn_lethal,
    }
}

/// Run parallel paired combat rollouts on a close `COMBAT_TURN` decision.
///
/// Returns `None` when disabled, outside scope, safe (`p_fight >= danger_pfight`),
/// confident (`p_top >= skip_prob`), or fewer than 2 eligible candidates exist.
#[allow(clippy::too_many_arguments)]
pub fn refine_combat(
    net: &E2eNet,
    driver: &Driver,
    cache: &TokCache,
    rm: &RunManager,
    probs: &[f64],
    top: usize,
    p_fight_now: Option<f64>,
    cfg: &DeepSearchConfig,
) -> Option<DeepSearchResult> {
    if cfg.rollouts == 0 || probs.len() < 2 || top >= probs.len() || probs[top] >= cfg.skip_prob {
        return None;
    }
    if cfg.danger_pfight > 0.0 && net.has_probe() {
        let pf = p_fight_now.unwrap_or(1.0);
        if pf >= cfg.danger_pfight {
            return None;
        }
    }
    let pure_survival = cfg.danger_pfight > 0.0;
    let net_build = net.build().ok()?;
    let mut probe_rm = rm.clone();
    let mut probe_drv = driver.clone();
    let Next::Decision(dec) = probe_drv.peek(&mut probe_rm) else {
        return None;
    };
    let combat = dec.combat.as_ref()?;
    if !cfg.scope.matches_room(combat.room) {
        return None;
    }
    if crate::py::get(&dec.to_value(), "decision_type").as_str() != Some("COMBAT_TURN") {
        return None;
    }

    let mut order: Vec<usize> = (0..probs.len()).filter(|&c| c != top).collect();
    order.sort_by(|&a, &b| probs[b].total_cmp(&probs[a]));
    let mut cands = vec![top];
    cands.extend(
        order
            .into_iter()
            .take(cfg.max_candidates.saturating_sub(1))
            .filter(|&c| probs[c] >= cfg.min_prob),
    );
    if cands.len() < 2 {
        return None;
    }

    // Resolve each candidate's representative engine action once before spawning threads.
    let mut cand_actions: Vec<(usize, Value, ApplyKind)> = Vec::with_capacity(cands.len());
    for cls in cands {
        if let Ok((act, kind)) = dec.class_action(cls) {
            cand_actions.push((cls, act, kind));
        }
    }
    if cand_actions.len() < 2 || cand_actions[0].0 != top {
        return None;
    }

    let t0 = Instant::now();
    let potions_before = probe_rm.run_state.potions.len();
    let start_turn = combat.turn;
    let base_seed = splitmix(
        u64::from(probe_rm.seed.cast_unsigned())
            ^ ((dec.row as u64).wrapping_shl(32))
            ^ (combat.turn.cast_unsigned().wrapping_shl(8)),
    );

    let n_cands = cand_actions.len();
    let mut scores: Vec<Vec<f64>> = vec![Vec::with_capacity(cfg.rollouts); n_cands];
    let mut fight_wins: Vec<usize> = vec![0; n_cands];
    let mut hp_sums: Vec<f64> = vec![0.0; n_cands];
    let mut lethals: Vec<usize> = vec![0; n_cands];

    let batch = 8.min(cfg.rollouts).max(1);
    let mut done = 0usize;

    while done < cfg.rollouts {
        if done > 0 && t0.elapsed().as_millis() as u64 >= cfg.max_wall_ms {
            break;
        }
        let end = (done + batch).min(cfg.rollouts);
        let jobs: Vec<(usize, usize, u64)> = (done..end)
            .flat_map(|deal_idx| {
                let deal = splitmix(base_seed ^ (deal_idx as u64));
                (0..n_cands).map(move |cand_idx| (deal_idx, cand_idx, deal))
            })
            .collect();

        let batch_out: Vec<(usize, PlayoutOutcome)> = jobs
            .into_par_iter()
            .map(|(_deal_idx, cand_idx, deal)| {
                let (_, ref act, kind) = cand_actions[cand_idx];
                let out = run_one_playout(
                    net,
                    net_build,
                    &probe_rm,
                    &probe_drv,
                    cache,
                    act,
                    kind,
                    deal,
                    potions_before,
                    start_turn,
                    cfg.max_steps,
                    pure_survival,
                );
                (cand_idx, out)
            })
            .collect();

        for (cand_idx, out) in batch_out {
            scores[cand_idx].push(out.score);
            fight_wins[cand_idx] += usize::from(out.fight_won);
            hp_sums[cand_idx] += out.hp_after;
            lethals[cand_idx] += usize::from(out.same_turn_lethal);
        }
        done = end;

        // Early stop if all challengers are tied identically with top on batch 1,
        // or strictly behind after >= 2 batches.
        let flat = scores[1..].iter().all(|s| *s == scores[0]);
        if flat && done >= batch {
            break;
        }
        let all_behind = scores[1..].iter().all(|s| paired_z(s, &scores[0]).0 <= 0.0);
        if all_behind && done >= 2 * batch {
            break;
        }
    }

    let n_done = done.max(1) as f64;
    let stats: Vec<CandidateStats> = cand_actions
        .iter()
        .enumerate()
        .map(|(cand_idx, (cls, _, _))| CandidateStats {
            class: *cls,
            mean_score: scores[cand_idx].iter().sum::<f64>() / n_done,
            fight_wr: fight_wins[cand_idx] as f64 / n_done,
            mean_hp_after: hp_sums[cand_idx] / n_done,
            lethal_rate: lethals[cand_idx] as f64 / n_done,
            n: done,
        })
        .collect();

    let (mut best_j, mut best_m, mut best_z) = (0usize, 0.0, 0.0);
    for cand_idx in 1..n_cands {
        let (mean_diff, z_score) = paired_z(&scores[cand_idx], &scores[0]);
        if mean_diff > best_m {
            (best_j, best_m, best_z) = (cand_idx, mean_diff, z_score);
        }
    }
    let overridden = best_j != 0 && best_z >= cfg.z_threshold;
    let best_class = if overridden {
        cand_actions[best_j].0
    } else {
        top
    };

    Some(DeepSearchResult {
        best_class,
        top_class: top,
        overridden,
        stats,
        z_score: if best_z.is_finite() { best_z } else { 99.0 },
        wall_ms: t0.elapsed().as_secs_f64() * 1000.0,
        rollouts_run: done,
        uses_probe: net.has_probe() && !pure_survival,
    })
}

/// Format a concise player-facing reasoning suffix for a deep combat search.
#[must_use]
pub fn format_combat_rationale(res: &DeepSearchResult, best_label: &str) -> String {
    let best_st = res
        .stats
        .iter()
        .find(|s| s.class == res.best_class)
        .unwrap_or(&res.stats[0]);
    let runner = res
        .stats
        .iter()
        .filter(|s| s.class != res.best_class)
        .max_by(|a, b| a.mean_score.total_cmp(&b.mean_score));

    let ms = format!("{:.0}", res.wall_ms);
    let n = res.rollouts_run;

    let Some(alt) = runner else {
        return trf(
            " · deep check ({n}x, {ms} ms)",
            &[("n", &n), ("ms", &ms)],
        );
    };

    let hp_diff = (best_st.mean_hp_after - alt.mean_hp_after).round() as i64;
    let wr_diff = ((best_st.fight_wr - alt.fight_wr) * 100.0).round() as i64;
    let score_diff = (best_st.mean_score - alt.mean_score) * 100.0;

    let metric = if best_st.lethal_rate >= 0.99 && alt.lethal_rate < 0.5 {
        if is_zh() {
            "本回合稳斩".to_string()
        } else {
            "guaranteed lethal".to_string()
        }
    } else if res.uses_probe && score_diff.abs() >= 0.5 {
        let sign = if score_diff >= 0.0 { "+" } else { "" };
        if is_zh() {
            format!(
                "较次优通关率 {sign}{score_diff:.1}%，预期留血 {:.0} vs {:.0} HP",
                best_st.mean_hp_after, alt.mean_hp_after
            )
        } else {
            format!(
                "vs #2: {sign}{score_diff:.1}% run win, {:.0} vs {:.0} HP",
                best_st.mean_hp_after, alt.mean_hp_after
            )
        }
    } else if wr_diff.abs() >= 5 {
        let sign = if wr_diff >= 0 { "+" } else { "" };
        if is_zh() {
            format!(
                "较次优本战胜率 {sign}{wr_diff}%，预期留血 {:.0} vs {:.0} HP",
                best_st.mean_hp_after, alt.mean_hp_after
            )
        } else {
            format!(
                "vs #2: {sign}{wr_diff}% fight win, {:.0} vs {:.0} HP",
                best_st.mean_hp_after, alt.mean_hp_after
            )
        }
    } else if hp_diff != 0 {
        let sign = if hp_diff > 0 { "+" } else { "" };
        if is_zh() {
            format!(
                "预期留血 {:.0} vs {:.0} HP（{sign}{hp_diff}）",
                best_st.mean_hp_after, alt.mean_hp_after
            )
        } else {
            format!(
                "expected {:.0} vs {:.0} HP ({sign}{hp_diff})",
                best_st.mean_hp_after, alt.mean_hp_after
            )
        }
    } else if is_zh() {
        format!("预期留血 {:.0} HP", best_st.mean_hp_after)
    } else {
        format!("expected {:.0} HP", best_st.mean_hp_after)
    };

    if res.overridden {
        trf(
            " · deep override ({n}x, {ms} ms): {label} ({metric})",
            &[
                ("n", &n),
                ("ms", &ms),
                ("label", &best_label),
                ("metric", &metric),
            ],
        )
    } else {
        trf(
            " · deep check ({n}x, {ms} ms): {metric}",
            &[("n", &n), ("ms", &ms), ("metric", &metric)],
        )
    }
}

/// 1-step post-decision Win Probe evaluation comparing Top-1 vs Top-2 on an OOC screen.
///
/// Runs in ~3-5 ms total; returns `Some((p_run_top1, p_run_top2))` or `None` when
/// the net has no Win Probe or the top choice is already overwhelming (`p_top >= 0.92`).
#[must_use]
pub fn ooc_probe_pair(
    net: &E2eNet,
    driver: &Driver,
    cache: &TokCache,
    rm: &RunManager,
    probs: &[f64],
    top1: usize,
) -> Option<(f64, f64)> {
    if !net.has_probe() || probs.len() < 2 || top1 >= probs.len() || probs[top1] >= 0.92 {
        return None;
    }
    let top2 = (0..probs.len())
        .filter(|&c| c != top1)
        .max_by(|&a, &b| probs[a].total_cmp(&probs[b]))?;
    let net_build = net.build().ok()?;
    let _scope = sts2_e2e::build::Scope::enter(net_build);
    let mut probe_rm = rm.clone();
    let mut probe_drv = driver.clone();
    let Next::Decision(d) = probe_drv.peek(&mut probe_rm) else {
        return None;
    };

    let eval_after = |cls: usize| -> Option<f64> {
        let (act, kind) = d.class_action(cls).ok()?;
        let mut sim_rm = probe_rm.clone();
        let mut sim_drv = probe_drv.clone();
        let mut sim_cache = cache.clone();
        sim_drv.apply(&mut sim_rm, &act, kind).ok()?;
        for _ in 0..8 {
            match sim_drv.peek(&mut sim_rm) {
                Next::Terminal(t) => return Some(if t.won { 1.0 } else { 0.0 }),
                Next::Forced(f) => {
                    sim_drv.apply(&mut sim_rm, &f.action, f.kind).ok()?;
                }
                Next::Decision(next_d) => {
                    let row = encode_for(net, &next_d, &sim_rm, &mut sim_cache).ok()?;
                    let ev = net.evaluate(&row.into()).ok()?;
                    return ev.estimate.map(|e| f64::from(e.p_run.clamp(0.0, 1.0)));
                }
            }
        }
        None
    };

    Some((eval_after(top1)?, eval_after(top2)?))
}

/// Format an OOC Top-1 vs Top-2 Win Probe delta into a concise note suffix.
#[must_use]
pub fn format_ooc_rationale(p1: f64, p2: f64, top2_label: &str) -> String {
    let delta = (p1 - p2) * 100.0;
    if delta.abs() < 0.2 {
        return trf(
            " · vs {alt}: tie ({p1}%)",
            &[("alt", &top2_label), ("p1", &format!("{:.1}", p1 * 100.0))],
        );
    }
    let sign = if delta >= 0.0 { "+" } else { "" };
    trf(
        " · vs {alt}: {sign}{delta}% run win",
        &[
            ("alt", &top2_label),
            ("sign", &sign),
            ("delta", &format!("{delta:.1}")),
        ],
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scope_parsing_and_room_matching() {
        assert_eq!(DeepScope::parse("boss"), DeepScope::Boss);
        assert_eq!(DeepScope::parse("all"), DeepScope::All);
        assert_eq!(DeepScope::parse("elite-boss"), DeepScope::EliteBoss);
        assert!(DeepScope::Boss.matches_room("boss"));
        assert!(!DeepScope::Boss.matches_room("elite"));
        assert!(DeepScope::EliteBoss.matches_room("elite"));
        assert!(!DeepScope::EliteBoss.matches_room("monster"));
        assert!(DeepScope::All.matches_room("monster"));
    }

    #[test]
    fn paired_z_detects_consistent_advantage() {
        let a = vec![0.8, 0.7, 0.9, 0.85, 0.75, 0.82];
        let b = vec![0.6, 0.55, 0.7, 0.65, 0.6, 0.62];
        let (mean, z) = paired_z(&a, &b);
        assert!(mean > 0.15);
        assert!(z > 5.0);
        let (m0, z0) = paired_z(&a, &a);
        assert_eq!(m0, 0.0);
        assert_eq!(z0, 0.0);
    }

    #[test]
    fn rationale_formats_combat_and_ooc() {
        let res = DeepSearchResult {
            best_class: 1,
            top_class: 0,
            overridden: true,
            stats: vec![
                CandidateStats {
                    class: 0,
                    mean_score: 0.62,
                    fight_wr: 0.9,
                    mean_hp_after: 38.0,
                    lethal_rate: 0.0,
                    n: 16,
                },
                CandidateStats {
                    class: 1,
                    mean_score: 0.71,
                    fight_wr: 1.0,
                    mean_hp_after: 50.0,
                    lethal_rate: 0.0,
                    n: 16,
                },
            ],
            z_score: 2.6,
            wall_ms: 145.0,
            rollouts_run: 16,
            uses_probe: true,
        };
        let s = format_combat_rationale(&res, "Defend");
        assert!(s.contains("Defend") && s.contains("16x") && s.contains("+9.0%"));
        let ooc = format_ooc_rationale(0.74, 0.68, "Skip");
        assert!(ooc.contains("Skip") && ooc.contains("+6.0%"));
    }
}
