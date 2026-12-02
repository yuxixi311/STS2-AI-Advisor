# Phase 3 & 4 Results — `v0.114.0` Specialists, Multi-Ascension Win Probes, PC Release & SteamOS Port

**Date:** `2026-12-03`  
**Target Game Build:** *Slay the Spire 2* `public-beta` `v0.114.0` (`commit a7b9a9c0`, released `2026-11-25`)  
**Hardware Used:** NVIDIA RTX 4070 Ti (12 GB VRAM, CUDA 13.0 / PyTorch `2.14.1+cu130`) + Intel Core i5-13600KF (14C/20T) + 32 GB RAM

---

## 1. Final Deployed Models & Complete `v0.114.0` A0–A10 Win-Rate Matrix

All models below ship with embedded multi-ascension **Win Probes (`e2e-probe/1`)** and zero Python/GPU runtime dependencies inside pure-Rust `SimAdvisor.exe` (Windows) and `SimAdvisor-linux-x64` (SteamOS / Linux).

### A10 (`DoubleBoss`) Exact Paired Head-to-Head vs. Upstream Baseline

| Character | Deployed Specialist (`+probe`) | Upstream Baseline (`v0.114.0` A10) | Promoted Model (`v0.114.0` A10) | Paired Delta | Additional Disjoint Sample |
| :--- | :--- | ---: | ---: | ---: | :--- |
| **Ironclad (铁甲战士)** | `allchar_e2e_d4500_ema0999.e2ew` | **76.3%** (229/300)* | **76.3%** (229/300) | — (beats `ironclad_d9000` 74.4% by +3.6pp on 250 seeds) | 195/250 (**78.0%**) on `170M+200M` |
| **Silent (静默猎手)** | `silent_v0114.e2ew` (`silent_r1_10.1M_ema0996`) | 62.0% (186/300) | **63.3%** (190/300) | **+1.3pp** (160/250 = **64.0%**, +2.4pp on `170M+200M`) | **220/340 (64.7%)** across all 340 tested seeds |
| **Necrobinder (亡灵契约师)** | `necro_v0114.e2ew` (`necro_r3_59.2M_ema0996`) | 54.3% (163/300) | **61.0%** (183/300) | **+6.7pp** (+20 wins/300; beats baseline on all 3 blocks: `66.0%`/`58.0%`/`60.0%`) | **205/350 (58.6%)** including extra 50-seed probe tail (`210M[50..99]`) |
| **The Fool (愚者)** | `fool_v0114.e2ew` (`fool_r5_13.1M_ema099`) | 23.3% (70/300) | **27.3%** (82/300) | **+4.0pp** (further Fool training stopped per user directive) | **112/420 (26.7%)** across all 420 tested seeds |

*\* Paired A10 seed blocks: Ironclad/Silent/Necrobinder = `170000000..170000099` (100) + `200000000..200000149` (150) + `210000000..210000049` (50); Fool = `170000000..170000099` (100) + `170001000..170001199` (200).*

### Full Multi-Ascension Win-Rate Curve (`A0–A10`, `v0.114.0`, Disjoint `210000000..` Seeds)

| Character | Model | A0 | A3 | A5 | A7 | A8 (`ToughEnemies`) | A9 (`DeadlyEnemies`) | A10 (`DoubleBoss`, paired) |
| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **Ironclad** | `allchar_e2e_d4500_ema0999` | **98.0%** (98/100) | **96.0%** (96/100) | **97.0%** (97/100) | **96.0%** (96/100) | **96.0%** (96/100) | **83.0%** (83/100) | **76.3%** (229/300) |
| **Silent** | `silent_v0114` | **94.4%** (85/90) | **94.4%** (85/90) | **96.7%** (87/90) | **96.7%** (87/90) | **96.7%** (87/90) | **75.6%** (68/90) | **63.3%** (190/300; 64.7% / 340) |
| **Necrobinder** | `necro_v0114` (`r3 59.2M`) | **99.0%** (99/100) | **98.0%** (98/100) | **96.0%** (96/100) | **98.0%** (98/100) | **88.0%** (88/100) | **67.0%** (67/100) | **61.0%** (183/300; 58.6% / 350) |
| **The Fool** | `fool_v0114` | **93.3%** (112/120) | **90.8%** (109/120) | **84.2%** (101/120) | **80.8%** (97/120) | **73.3%** (88/120) | **44.2%** (53/120) | **27.3%** (82/300; 26.7% / 420) |

*Reference: On `v0.113.0` (before Mega Crit's `v0.114.0` 50+ card Fool rework/nerfs), `fool_e2e_d850_ema0996` achieves A0 96.0%, A5 94.0%, A10 54.0% (100 seeds).*

---

## 2. Embedded Multi-Ascension Win Probes (`Upgrade A`)

Trained on RTX 4070 Ti (`tools/fit_probe_gpu.py`) from disjoint `210000000..` multi-ascension self-play rollouts (`tools/probe-collect`), embedded losslessly into all 5 shipped `.e2ew` files (policy weights & logits preserved bit-for-bit):

| Shipped Weight File | Build | Calibration Data | Val `run_ece` | Val `run_auc` | Val `fight_ece` | Val `fight_auc` | Val `hp_mae_q50` | `hp_q90_cov` |
| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| `allchar_e2e_d4500_ema0999.e2ew` | `v0.111.0` | 1,500 runs (5 chars × A0/3/5/7/9/10, 1.03M rows) | `0.0269` | `0.9004` | `0.0015` | `0.9933` | `4.73 HP` | `89.6%` |
| `silent_v0114.e2ew` | `v0.114.0` | 630 runs (A0/3/5/7/8/9/10, 530k rows) | `0.0218` | `0.7369` | `0.0016` | `0.9668` | `3.96 HP` | `89.8%` |
| `necro_v0114.e2ew` (`r3 59.2M`) | `v0.114.0` | 700 runs (A0/3/5/7/8/9/10, 458k rows) | `0.0274` | `0.8199` | `0.0045` | `0.9643` | `3.38 HP` | `92.3%` |
| `fool_v0114.e2ew` | `v0.114.0` | 840 runs (A0/3/5/7/8/9/10, 463k rows) | `0.0268` | `0.8151` | `0.0054` | `0.9603` | `6.08 HP` | `86.9%` |
| `fool_e2e_d850_ema0996.e2ew` | `v0.113.0` | 300 runs (A0/5/10, 172k rows) | `0.0330` | `0.8269` | `0.0110` | `0.9285` | `5.52 HP` | `88.6%` |

---

## 3. Danger-Triggered PC Combat Lookahead (`Upgrade B`)

- **Rejected:** 1-turn Win-Probe-leaf override (`turns=1, z=1.8`) caused `-6.0pp` Goodhart regression on Ironclad (`82% → 76%`, 50 seeds).
- **Shipped (`deep_search.rs`):** Zero-bias **Danger-Triggered Survival Search** (`--deep-danger-pfight 0.85`, `--deep-scope all`, `--deep-rollouts 16` auto-enabled on `>= 12` logical cores else `0`, `--deep-z 2.0`, `max_steps = 60`, pure ground-truth fight survival + lethal detection).
- **300-seed paired A10 verification (`170000000..170000099`, Ironclad + Silent + Necrobinder):** `198/300 (66.0%)` vs `198/300 (66.0%)` — **zero regression**, `0 ms` overhead on ~98% of turns, ~0.7 s parallelized verification on life-or-death turns + Chinese HUD rationale (`Δ胜率`, `Δ存活率`, lethal confirmation, OOC `P(Win)` top-1 vs top-2 comparison).

---

## 4. Key GPU Fine-Tuning Engineering Lessons (`Upgrade C`)

1. **RTX 4070 Ti Windows WDDM Full-Load Sweet Spot:** `16 workers × 64 envs (1,024 envs)`, `--serve-groups 2`, `--iter-decisions 65536`, `--minibatch 8192`, `--update-chunk 1536`, `--fwd-chunk 1536`, `--no-packed-serve --no-packed-update` → sustained **`2,250–2,470 dec/s` (~8.5M steps/hr)**, **75%–85% GPU util**, **8.8–9.5 GB / 12.3 GB VRAM**, **zero WDDM paging** across 900 iterations (59.23M decisions on Necrobinder Run 3).
2. **Targeted Practice & On-Policy Card Discovery:** Switching from default 40% elite-heavy practice to `--practice-mix '{"share": 0.15, "boss": 1.0, "boss_mix": {"BOSS_ACT3_DOUBLE": 0.85, "BOSS_ACT2": 0.15}}'` raised full-run OOC throughput by **+55%** (`76 → 115–123 runs/iter`) while focusing practice 100% on Act 2 / Act 3 Double Boss. Combining with `--forced` (`GH #1541`, `p=0.03`) drove Necrobinder from `54.3% → 61.0%` (+6.7pp) across 300 paired A10 seeds while improving A0–A9 simultaneously (`A0 99%`, `A3 98%`, `A5 96%`, `A7 98%`, `A9 67%`).
3. **Stability Rules for Converged E2E Nets:** Keep unified `lr_trunk = 4.2e-5..5.0e-5`, `kl_m_max = 1.0..1.25`, `floor_coef = 0.0`, avoid elevated `lr_input`, and prefer **`ema0996`** over `raw`.
4. **Why `ironclad_e2e_d9000` was NOT promoted on `v0.114.0`:** Lacks `ooc-potion` fill flag; scored `74.4%` (186/250) vs `allchar_e2e_d4500`'s `78.0%` (195/250) on identical `v0.114.0` A10 seeds.

---

## 5. Portable PC Release & SteamOS / Steam Deck Adaptation (Phase 4)

- **Steam Deck Gamepad & 1280×800 UI (`SimGamepad.cs`, `SimHelp.cs`, `ZhText.Hud.cs`):**
  - Pure C# `GamepadChordTracker` driven by Godot's built-in 20 Hz `Timer` (zero `Godot.Node` subclassing per no-source-generator contract).
  - Left-stick-press (`L3`) chord controls for all core actions (`Y` Toggle AI, `A` 1 Step, `X` Autoplay, `B` Auto-Battle, `LB/RB` Speed, D-Pad HUD/Hide/Undo/Peek, `Menu` Help).
  - Automatic 1280×800 vertical clamp on Help overlay (`topRatio = viewport.Y <= 840f ? 0.05f : 0.12f`) + bilingual EN/ZH gamepad instructions.
- **Zero-Dependency Distribution & Native Linux CI:**
  - `scripts/build_release_zip.ps1`: builds clean MIT-only `STS2-AI-Advisor-v0.114.0-win64.zip` (143.1 MB, zero Mega Crit assets, zero `SimAdvisor.cmd`, zero stray `.json`).
  - `.github/workflows/build-steamos.yml`: cross-builds `SimAdvisor-linux-x64` on `ubuntu-22.04` (`glibc 2.35` gate for SteamOS 3.x), smoke-tests `--smoke` on Linux with the real Release weights, and attaches `SimAdvisor-linux-x64` + unified `STS2-AI-Advisor-v0.114.0-steamos.zip` (Native Linux + Proton dual-binary compatible) to GitHub Release `v0.114.0-release`.
  - `scripts/install_pc.ps1`, `scripts/install_steamos.sh`, and `PORTABLE_INSTALL_PROMPT.md` enable one-step installation on any Windows PC or Steam Deck via Antigravity.
