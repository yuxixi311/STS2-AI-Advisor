use std::fs::File;
use std::io::{BufWriter, Write};
use std::path::PathBuf;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Instant;

use clap::Parser;
use sts2_core::GameVersion;
use sts2_e2e::build::Scope;
use sts2_e2e::env::{hp_now, new_run_for, parse_character_for, CharacterId, E2eEnv, Step};
use sts2_e2e::net::{argmax, f32_to_f16, E2eNet, PolicyRow};
use sts2_e2e::tokens::{encode_for, TokCache};

#[derive(Parser, Debug)]
#[command(
    name = "probe-collect",
    about = "Fast pure-Rust collector for Win Probe (h_STATE + ground-truth run/fight/hp_loss labels)"
)]
struct Args {
    #[arg(long)]
    weights: PathBuf,
    #[arg(long)]
    out_dir: PathBuf,
    /// Comma-separated characters (e.g. Ironclad,Silent,Necrobinder,Defect,Regent or Fool)
    #[arg(long)]
    characters: String,
    /// Comma-separated ascension levels (e.g. 0,10)
    #[arg(long, default_value = "0,10")]
    ascensions: String,
    #[arg(long, default_value = "v0.114.0")]
    version: String,
    #[arg(long, default_value_t = 200_000_000)]
    seed_start: i64,
    /// Runs per (character, ascension) pair
    #[arg(long, default_value_t = 300)]
    runs_per_cell: i64,
    #[arg(long, default_value_t = 16)]
    threads: usize,
}

#[derive(Clone, Copy)]
struct Task {
    seed: i64,
    character: CharacterId,
    char_idx: u8,
    ascension: u8,
}

struct RowRec {
    h_f16: Vec<u16>,
    hp: i64,
    max_hp: i64,
    is_combat: bool,
    act: u8,
    floor: u8,
    fight: i32,
    room: u8,
}

struct RunData {
    seed: i64,
    char_idx: u8,
    ascension: u8,
    won: bool,
    rows: Vec<RowRec>,
    fight_won: Vec<bool>,
    hp_loss: Vec<f32>,
}

fn room_code(room: Option<&str>) -> u8 {
    match room {
        Some("monster") => 0,
        Some("elite") => 1,
        Some("boss") => 2,
        _ => 255,
    }
}

fn collect_run(
    net: &E2eNet,
    net_build: GameVersion,
    game_version: GameVersion,
    task: Task,
) -> RunData {
    let rm = {
        let _g = Scope::enter(game_version);
        new_run_for(task.seed, task.character, task.ascension)
    };
    let _net_scope = Scope::enter(net_build);
    let mut env = E2eEnv::over_run(rm, task.seed);
    let mut cache = TokCache::new();
    let mut step = env.reset();
    let mut rows: Vec<RowRec> = Vec::with_capacity(600);

    let won = loop {
        match step {
            Step::Terminal(term) => break term.won,
            Step::Decision(d) => {
                let row: PolicyRow = encode_for(net, &d, env.rm(), &mut cache)
                    .unwrap_or_else(|e| panic!("seed {}: tokenize: {e}", task.seed))
                    .into();
                let (logits, h) = net
                    .forward_row(&row)
                    .unwrap_or_else(|e| panic!("seed {}: forward: {e}", task.seed));
                let chosen = argmax(&logits);
                let h_f16: Vec<u16> = h.iter().map(|&x| f32_to_f16(x)).collect();
                let cur_hp = hp_now(env.rm());
                let max_hp = i64::from(env.rm().run_state.max_hp);
                let (is_combat, fight, room) = match &d.combat {
                    Some(c) => (true, c.fight as i32, room_code(Some(c.room))),
                    None => (false, -1, 255),
                };
                rows.push(RowRec {
                    h_f16,
                    hp: cur_hp,
                    max_hp,
                    is_combat,
                    act: d.act,
                    floor: d.floor.clamp(0, 255) as u8,
                    fight,
                    room,
                });
                step = env.step(chosen);
            }
        }
    };

    let n = rows.len();
    let mut fight_won = vec![false; n];
    let mut hp_loss = vec![0.0_f32; n];
    let end_hp = if won { hp_now(env.rm()) } else { 0 };

    // Group contiguous combat rows by fight id (matches ppo.e2e.probe.play_run).
    let mut i = 0;
    while i < n {
        let f = rows[i].fight;
        if f < 0 {
            i += 1;
            continue;
        }
        let start = i;
        let mut last = i;
        for (j, r) in rows.iter().enumerate().skip(start) {
            if r.fight == f {
                last = j;
            }
        }
        let (ok, after_hp) = if last + 1 < n {
            (true, rows[last + 1].hp)
        } else {
            (won, end_hp)
        };
        for j in start..=last {
            if rows[j].fight == f {
                fight_won[j] = ok;
                let loss = rows[j].hp - if ok { after_hp } else { 0 };
                hp_loss[j] = loss as f32;
            }
        }
        i = last + 1;
    }

    RunData {
        seed: task.seed,
        char_idx: task.char_idx,
        ascension: task.ascension,
        won,
        rows,
        fight_won,
        hp_loss,
    }
}

fn main() {
    let args = Args::parse();
    std::fs::create_dir_all(&args.out_dir).expect("create out_dir");

    let bytes = std::fs::read(&args.weights).expect("read weights");
    let net = Arc::new(E2eNet::from_bytes(&bytes).expect("parse weights"));
    let net_build = net.build().expect("net build");
    let dim = net.header().net.dim;
    let game_version = sts2_e2e::build::resolve(Some(&args.version)).expect("game version");

    let char_names: Vec<String> = args
        .characters
        .split(',')
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .collect();
    let ascensions: Vec<u8> = args
        .ascensions
        .split(',')
        .map(|s| s.trim().parse::<u8>().expect("ascension"))
        .collect();

    let mut tasks = Vec::new();
    for (ci, cname) in char_names.iter().enumerate() {
        let ch = parse_character_for(cname, game_version).expect("character");
        for &asc in &ascensions {
            for k in 0..args.runs_per_cell {
                let seed = args.seed_start + k;
                tasks.push(Task {
                    seed,
                    character: ch,
                    char_idx: ci as u8,
                    ascension: asc,
                });
            }
        }
    }
    let total_tasks = tasks.len();
    let tasks = Arc::new(tasks);
    let cursor = Arc::new(AtomicUsize::new(0));
    let done_runs = Arc::new(AtomicUsize::new(0));
    let total_wins = Arc::new(AtomicUsize::new(0));
    let total_rows = Arc::new(AtomicUsize::new(0));

    let h_file = BufWriter::with_capacity(
        4 * 1024 * 1024,
        File::create(args.out_dir.join("h_f16.bin")).expect("create h_f16.bin"),
    );
    let meta_file = BufWriter::with_capacity(
        1024 * 1024,
        File::create(args.out_dir.join("meta.bin")).expect("create meta.bin"),
    );
    let writers = Arc::new(Mutex::new((h_file, meta_file)));

    let t0 = Instant::now();
    let handles: Vec<_> = (0..args.threads.max(1))
        .map(|_| {
            let (net, tasks, cursor, done_runs, total_wins, total_rows, writers) = (
                Arc::clone(&net),
                Arc::clone(&tasks),
                Arc::clone(&cursor),
                Arc::clone(&done_runs),
                Arc::clone(&total_wins),
                Arc::clone(&total_rows),
                Arc::clone(&writers),
            );
            std::thread::spawn(move || {
                let mut h_buf: Vec<u8> = Vec::with_capacity(600 * dim * 2);
                let mut m_buf: Vec<u8> = Vec::with_capacity(600 * 24);
                loop {
                    let idx = cursor.fetch_add(1, Ordering::Relaxed);
                    if idx >= total_tasks {
                        break;
                    }
                    let task = tasks[idx];
                    let run = collect_run(&net, net_build, game_version, task);
                    h_buf.clear();
                    m_buf.clear();
                    let won_u8 = u8::from(run.won);
                    for (r, (&fw, &hl)) in run
                        .rows
                        .iter()
                        .zip(run.fight_won.iter().zip(run.hp_loss.iter()))
                    {
                        for &u in &r.h_f16 {
                            h_buf.extend_from_slice(&u.to_le_bytes());
                        }
                        m_buf.extend_from_slice(&run.seed.to_le_bytes());
                        m_buf.extend_from_slice(&hl.to_le_bytes());
                        m_buf.push(won_u8);
                        m_buf.push(u8::from(fw));
                        m_buf.push(u8::from(r.is_combat));
                        m_buf.push(r.act);
                        m_buf.push(r.floor);
                        m_buf.push(r.room);
                        m_buf.push(run.ascension);
                        m_buf.push(run.char_idx);
                        m_buf.extend_from_slice(&(r.hp.clamp(0, i64::from(i16::MAX)) as i16).to_le_bytes());
                        m_buf.extend_from_slice(&(r.max_hp.clamp(0, i64::from(i16::MAX)) as i16).to_le_bytes());
                    }
                    {
                        let mut w = writers.lock().expect("writers lock");
                        w.0.write_all(&h_buf).expect("write h_f16");
                        w.1.write_all(&m_buf).expect("write meta");
                    }
                    let d = done_runs.fetch_add(1, Ordering::Relaxed) + 1;
                    if run.won {
                        total_wins.fetch_add(1, Ordering::Relaxed);
                    }
                    let nr = total_rows.fetch_add(run.rows.len(), Ordering::Relaxed) + run.rows.len();
                    if d % 100 == 0 || d == total_tasks {
                        let w = total_wins.load(Ordering::Relaxed);
                        let el = t0.elapsed().as_secs_f64();
                        eprintln!(
                            "probe-collect: {d}/{total_tasks} runs, wins {w} ({:.1}%), rows {nr}, {:.1}s",
                            100.0 * w as f64 / d as f64,
                            el
                        );
                    }
                }
            })
        })
        .collect();

    for h in handles {
        h.join().expect("worker panicked");
    }
    {
        let mut w = writers.lock().expect("writers lock");
        w.0.flush().expect("flush h");
        w.1.flush().expect("flush meta");
    }

    let info = serde_json::json!({
        "weights": args.weights.file_name().map(|s| s.to_string_lossy().into_owned()),
        "net_build": net_build.as_str(),
        "game_version": game_version.as_str(),
        "dim": dim,
        "characters": char_names,
        "ascensions": ascensions,
        "seed_start": args.seed_start,
        "runs_per_cell": args.runs_per_cell,
        "runs": total_tasks,
        "wins": total_wins.load(Ordering::Relaxed),
        "rows": total_rows.load(Ordering::Relaxed),
        "wall_s": (t0.elapsed().as_secs_f64() * 10.0).round() / 10.0,
    });
    std::fs::write(
        args.out_dir.join("info.json"),
        serde_json::to_string_pretty(&info).unwrap(),
    )
    .expect("write info.json");
    println!("{info}");
}
