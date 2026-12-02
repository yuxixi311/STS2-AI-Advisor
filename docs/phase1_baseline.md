# Phase 1 Baseline Benchmark Report (`v0.114.0`)

**Date:** 2026-12-02  
**Machine:** Windows PC — Intel Core i5-13600KF (14C/20T), 31.8 GB RAM, NVIDIA RTX 4070 Ti (12 GB)  
**Upstream commit:** `tfriedel/spire-mentor @ 7d6d9e9`  
**Tool:** `tools/e2e-bench` (pure-Rust native multi-threaded evaluator, 16 threads, seeds `170000000..170000100` for A10 and `170000000..170000050` for A0)

---

## 1. Phase 1 Build & Verification Gates

| Gate | Result | Details |
| :--- | :--- | :--- |
| Native `SimAdvisor.exe` build & stage | **PASS** | `dist/SimAdvisor/` = 123 MB (5 `.onnx` champions + `allchar_e2e_d4500` + `fool_e2e_d850` + 46 eng & 46 zhs `.json.gz`) |
| `SimAdvisor.exe --smoke` (in-place in STS2 `mods/`) | **PASS** | `SMOKE OK` (1,713 names, all 5 PPO champions, Instinct 20 decisions, ephemeral socket bind) |
| `SpireMentor.dll` (.NET 9 Release) | **PASS** | Built against local STS2 `v0.114.0` + Steam Workshop `BaseLib v3.4.9`, 0 errors; deployed with `SimAdvisor.cmd` removed and zero stray `.json` |
| `cargo nextest run --workspace` | **PASS** | **10,825 passed, 0 failed**, 21 skipped (375.6 s) |
| `cargo test --workspace --doc` | **PASS** | **6 passed, 0 failed**, 3 ignored |

---

## 2. Quantitative Win-Rate Baselines (`v0.114.0`)

### A10 (100 paired seeds: `170000000..170000099`)

| Character | Weights | Net Build | Game Rules | Wins / Runs | Win Rate | Avg Floor | Avg Decisions | ms/decision (16T) | Outcomes |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :--- |
| **Ironclad** | `allchar_e2e_d4500_ema0999.e2ew` | `v0.111.0` | **`v0.114.0`** | **78 / 100** | **78.0%** | 42.7 | 592.8 | 16.78 ms | 78 won, 22 lost |
| Ironclad (A/B) | `ironclad_e2e_d9000_ema0999.e2ew` | `v0.111.0` | **`v0.114.0`** | 72 / 100 | 72.0% | 41.7 | 586.7 | 16.10 ms | 72 won, 28 lost |
| **Silent** | `allchar_e2e_d4500_ema0999.e2ew` | `v0.111.0` | **`v0.114.0`** | **66 / 100** | **66.0%** | 40.8 | 851.2 | 17.75 ms | 66 won, 34 lost |
| **Necrobinder** | `allchar_e2e_d4500_ema0999.e2ew` | `v0.111.0` | **`v0.114.0`** | **54 / 100** | **54.0%** | 38.3 | 629.7 | 17.73 ms | 54 won, 46 lost |
| **The Fool** | `fool_e2e_d850_ema0996.e2ew` | `v0.113.0` | **`v0.114.0`** | **19 / 100** | **19.0%** | 36.2 | 482.9 | 16.37 ms | 19 won, 81 lost |
| The Fool (ref) | `fool_e2e_d850_ema0996.e2ew` | `v0.113.0` | `v0.113.0` | 48 / 100 | 48.0% | 38.9 | 517.2 | 16.40 ms | 48 won, 52 lost |

### A0 (50 paired seeds: `170000000..170000049`)

| Character | Weights | Net Build | Game Rules | Wins / Runs | Win Rate | Avg Floor | Avg Decisions | Outcomes |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: | :---: | :--- |
| **Ironclad** | `allchar_e2e_d4500_ema0999.e2ew` | `v0.111.0` | **`v0.114.0`** | **50 / 50** | **100.0%** | 45.1 | 570.9 | 50 won |
| Ironclad (A/B) | `ironclad_e2e_d9000_ema0999.e2ew` | `v0.111.0` | **`v0.114.0`** | 50 / 50 | 100.0% | 45.1 | 608.0 | 50 won |
| **Silent** | `allchar_e2e_d4500_ema0999.e2ew` | `v0.111.0` | **`v0.114.0`** | **50 / 50** | **100.0%** | 45.1 | 854.5 | 50 won |
| **Necrobinder** | `allchar_e2e_d4500_ema0999.e2ew` | `v0.111.0` | **`v0.114.0`** | **49 / 50** | **98.0%** | 44.5 | 675.2 | 49 won, 1 lost |
| **The Fool** | `fool_e2e_d850_ema0996.e2ew` | `v0.113.0` | **`v0.114.0`** | **43 / 50** | **86.0%** | 43.0 | 556.8 | 43 won, 6 lost, 1 capped |

---

## 3. Data-Driven Engineering Takeaways

1. **Reject wiring `ironclad_e2e_d9000_ema0999.e2ew` on `v0.114.0`:** On paired `v0.114.0` A10 seeds, `allchar_e2e_d4500` beat `ironclad_e2e_d9000` by **+6.0% (78% vs 72%)**, likely because `allchar` includes `ooc-potion` training and generalizes better to `v0.114.0` adjustments. Keep `allchar` as the Ironclad default.
2. **Phase 3 GPU Fine-Tuning Priority #1 — The Fool (`v0.114.0`):** `fool_e2e_d850` dropped **-29.0 percentage points** moving from `v0.113.0` (48.0% A10) to `v0.114.0` (19.0% A10), and even hit a decision cap at A0 (86.0%). Upgrading `fool_e2e` to native `v0.114.0` vocabulary + rules on RTX 4070 Ti has by far the highest ROI.
3. **Phase 3 GPU Fine-Tuning Priority #2 — Necrobinder (`v0.114.0`):** At 54.0% A10 (vs Ironclad 78.0% and Silent 66.0%), Necrobinder is the clear second target for targeted GPU fine-tuning once Fool and Win Probe (Upgrade A) are done.
