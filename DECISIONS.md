# Architectural Decisions (DECISIONS.md)

Durable decisions for **STS2-AI-Advisor**. Update existing entries when superseded rather than appending duplicate history.

---

## DEC-01: Route A with MIT Open-Source Base (`tfriedel/spire-mentor`) — Confirmed (2026-12-01)

**Decision:** Build on top of `tfriedel/spire-mentor` (MIT License) rather than writing an external memory reader, an MCP-driven training loop, or a from-scratch simulator.

**Rationale:**
- *Slay the Spire 2* runs on Godot 4.5+ / C# (.NET 9, `sts2.dll`) with native `mods/` loading. In-process C# Harmony hooks read exact game objects with zero pointer-offset fragility and work identically on Windows and Linux.
- Training win-rate-maximizing RL policies requires billions of decisions; driving the live Godot client via MCP is 4–5 orders of magnitude too slow. `spire-mentor`'s Rust engine (`sts2-rs`) runs ~1,500×–2,400× faster than headless game logic with 99.4%–100% verified parity.
- `spire-mentor` already ships MIT-licensed Instinct neural networks (A10 win rates: Ironclad 79.9%–81.4%, Silent 60.8%, Necrobinder 52.8%, The Fool 59.4%), chance-node MCTS fallback, a pure-Rust zero-Python runtime binary (`SimAdvisor`), Simplified Chinese localization (`ZhText.*.cs`, `localization_zhs`), and Advisor + Autopilot + Rewind mod foundations.

**Consequences:**
- Engineering effort focuses on high-leverage customization: GPU-accelerated evaluation/fine-tuning for target characters, enhanced pre-decision Chinese win-rate reasoning, seamless Advisor/Autopilot UX, and native SteamOS Linux + gamepad adaptation for Steam Deck.
- Must respect upstream MIT license and keep upstream changes cleanly tracked or patch-separated.

**Alternatives considered:**
- *External process memory scanning + MCP live training:* Rejected due to patch fragility, inability to reconstruct hidden/nested game objects reliably, and unviable training throughput.
- *LLM-only advisor (`STS2MCP` + API/local LLM):* Rejected as primary engine because LLMs make arithmetic/lethal errors, cannot guarantee win-probability optimality, and fail offline/low-latency Steam Deck constraints. (May still be considered optionally for post-run offline review.)
- *From-scratch Rust simulator + RL from zero:* Rejected because re-implementing 580+ cards, 297+ relics, 121+ monsters, and 69+ events duplicates ~360k lines of audited MIT Rust code without advancing the user's goal.

---

## DEC-02: Target Branch (`public-beta`) & 4 Priority Characters — Confirmed (2026-12-01)

**Decision:** Align development and evaluation to Steam's **`public-beta` branch (`v0.113.0` / `v0.114.0+`)** covering **4 characters**: **Ironclad (铁甲战士)**, **Silent (静默猎手)**, **Necrobinder (亡灵契约师)**, and **The Fool (愚者)**. Keep `v0.111.1` stable compatibility where upstream `SimGameApi` already provides it.

**Rationale:**
- The user explicitly chose Option B to include **The Fool (愚者)**, which was introduced in `v0.113.0` beta and rebalanced in `v0.114.0` beta (absent in `v0.111.1` stable).
- Upstream `SpireMentor.dll` already supports `v0.111.1`, `v0.113.0`, and `v0.114.0` in a single assembly, and `sts2-advisor` already models `v0.114.0` rules (noting that `fool_e2e_d850_ema0996.e2ew` was trained on `v0.113.0` and treats brand-new `v0.114.0` Fool cards as unknown until fine-tuned).

**Consequences:**
- Real-game verification of The Fool requires Steam on the test PC to be switched to the `public-beta` branch.
- Fine-tuning `fool_e2e_d850_ema0996.pt` (and potentially `Necrobinder` / `Silent`) on `v0.114.0` rules on the GPU PC is a high-value optimization opportunity.

**Alternatives considered:**
- *Option A (stay on `v0.111.1` stable, 3 characters without The Fool):* Rejected by user in favor of Option B.

---

## DEC-03: Dual-Mode Parallel Support & Win-Rate Maximization Stack — Confirmed (2026-12-01)

**Decision:** Support both **Advisor Mode (参谋模式)** and **Autopilot Mode (自动代打模式)** in parallel, anchored on maximizing full-run win probability `P(Win)`:
1. Leverage Instinct `.e2ew` networks (including evaluating/wiring the stronger 81.4% A10 specialist `ironclad_e2e_d9000_ema0999.e2ew` alongside `allchar_e2e_d4500_ema0999.e2ew` and `fool_e2e_d850_ema0996.e2ew`).
2. Keep MCTS search (chance-node combat lookahead) + PPO/Instinct value estimates available for high-stakes verification, combat blunder detection, and comparative reasoning.
3. Enhance in-game pre-decision Chinese reasoning so players see *why* the top recommendation maximizes `P(Win)` (e.g., `Δ胜率`, expected HP delta, lethal/survival comparison, route value) rather than opaque rankings alone.

**Rationale:**
- User explicitly requires both Advisor and Autopilot modes, with every recommendation justified by win-probability maximization.
- Instinct alone already beats the legacy search+PPO agent dramatically on A10 (81.4% vs 21.2% on Ironclad), while MCTS/rollout probes remain essential for explaining concrete HP/lethal trade-offs and covering any unsupported/edge states.

**Consequences:**
- Custom enhancements must not slow down single-decision latency past ~500 ms on Steam Deck CPU or break Autopilot's zero-stall guarantees.

---

## DEC-04: Three-Stage Multi-Machine Rollout & Native SteamOS Linux Target — Confirmed (2026-12-01)

**Decision:** Execute development and verification in three strict stages:
1. **Stage 1 (GPU Windows PC — primary dev & PC acceptance):** Full toolchain build (`SpireMentor.dll` + `SimAdvisor.exe`), baseline benchmark across all 4 characters, custom features (Ironclad specialist net / Chinese win-rate reasoning / UX polish / optional GPU fine-tuning on `v0.114.0` Fool & Necrobinder), and live PC acceptance (Advisor + Autopilot).
2. **Stage 2 (No-GPU Laptop Windows PC — portable PC validation):** Deploy the packaged self-contained release zip onto the Ryzen 7 5800H / no-dGPU laptop to prove zero-Python, zero-GPU, low-latency PC execution and clean BaseLib handling.
3. **Stage 3 (Steam Deck — native SteamOS Linux delivery):** Build `SimAdvisor-linux-x64` (mindful of glibc compatibility — prefer glibc <= SteamOS 3.x or static/compatible Linux build environment), bundle alongside `SimAdvisor.exe` in `mods/SpireMentor/SimAdvisor/`, and add Steam Deck gamepad / 1280×800 Gaming Mode UX controls (no physical `F1–F10` keyboard required).

**Rationale:**
- Current laptop has no dedicated GPU and only 11.2 GB free on C: drive, making heavy compilation and GPU fine-tuning slow/constrained.
- User has a second Windows PC with a dedicated GPU and *Slay the Spire 2* installed, wants PC acceptance first, then laptop verification, then native SteamOS Linux on Steam Deck.
- Upstream `AdvisorChild.cs` and `SimAdvisorProcess.cs` already support auto-launching `SimAdvisor-linux-x64` with `--exit-with-parent` on native Linux.

**Consequences:**
- The final mod package can be **one unified folder/zip** containing `SpireMentor.dll` + `SimAdvisor/SimAdvisor.exe` + `SimAdvisor/SimAdvisor-linux-x64` + shared `.e2ew`/`.onnx`/`localization_zhs` data, working identically on Windows and native SteamOS Linux.
- Beware WSL2 Ubuntu 26.04's `glibc 2.43` when building `SimAdvisor-linux-x64` for Steam Deck (SteamOS glibc may be older, e.g., 2.38–2.40); compile the Linux binary inside a container/toolchain with older glibc (e.g., Ubuntu 22.04 / Debian 12 / `zigbuild` targeting `glibc 2.31` or `musl`).

---

## DEC-05: GPU PC Enhanced Upgrades (Win Probe + Dual-Tier Search + `v0.114.0` GPU Fine-Tuning) — Confirmed (2026-12-02)

**Decision:** Leverage the primary Windows PC's **RTX 4070 Ti (12 GB VRAM) + Intel Core i5-13600KF (14C/20T) + 32 GB RAM** to promote three high-leverage upgrades into the formal roadmap (after Phase 1/2 baseline & live PC acceptance):
1. **Upgrade A — Embedded Win Probe (`probe` inside `.e2ew`):** Download the matching `.pt` checkpoints, run `ppo.e2e.probe collect` + `fit` on 20 threads + RTX 4070 Ti, and re-export `.e2ew` weights with `--probe` so `SimAdvisor` natively outputs zero-latency `P(Win)`, `P(Fight)`, and `hp_loss` quantiles (`q10`–`q90`) — feeding quantitative `Δ胜率` / `Δ预期掉血` directly into Chinese pre-decision reasoning across all three target devices (GPU PC, no-GPU laptop, Steam Deck).
2. **Upgrade B — Dual-Tier Decision Engine (Fast vs. PC Deep Lookahead):** Keep the <20 ms pure Instinct (+ Win Probe) fast tier as the universal/handheld default, and add an optional **PC Deep Advisor tier** that automatically dispatches 12–16 CPU threads of Instinct-guided Monte Carlo rollouts / high-budget MCTS verification on high-stakes or close-margin decisions (close Top-1 vs Top-2, elites/bosses, critical card picks / route forks).
3. **Upgrade C — RTX 4070 Ti GPU Fine-Tuning (`v0.114.0` Fool + Weak-Character Boost):** Formally run GPU fine-tuning from `.pt` checkpoints on `v0.114.0` rules — prioritizing **The Fool** (upgrading `fool_e2e_d850` from `v0.113.0` to full `v0.114.0` card/balance coverage) and **Necrobinder** (52.8% A10 baseline), exporting updated `.e2ew` weights only when strictly beating baseline on held-out seeds.

**Rationale:**
- Inspection of all 3 bundled `.e2ew` headers confirmed `probe: None`, even though upstream `sts2-e2e`, `sts2-advisor`, and `InstinctEstimateText.cs` already implement full probe inference and HUD rendering.
- Upgrades A and C compile into ~21 MB `.e2ew` weights, delivering zero-runtime-overhead gains to the no-GPU laptop and Steam Deck too.
- Upgrade B exploits 13600KF's 20 threads specifically when playing on the primary PC without compromising handheld battery/latency.

**Consequences:**
- Phase 1 & Phase 2 remain unchanged (build native stack, verify `SimAdvisor.exe --smoke`, measure 4-character `v0.114.0` baselines, complete PC live acceptance first).
- Local LLM inference remains explicitly excluded from real-time move decisions (may only be considered later as an optional offline post-run narrator).

---

## DEC-06: Phase 3 Empirical Decisions — Specialist Routing, Zero-Bias Survival Search & Multi-Ascension Probes — Verified (2026-12-02)

**Decision:**
1. **Promote three RTX 4070 Ti `v0.114.0` specialists into `InstinctAdvisor` (`instinct_advisor.rs`):** `silent_v0114.e2ew` (`63.3%` 300-seed paired / `64.7%` 340-seed A10 vs `62.0%` baseline), `necro_v0114.e2ew` (`56.0%` 300-seed paired / `58.0%` 250-seed A10 vs `54.3%` baseline), and `fool_v0114.e2ew` (`27.3%` 300-seed paired A10 vs `23.3%` baseline, `44.2%` A9, `73.3%` A8, `93.3%` A0).
2. **Keep `allchar_e2e_d4500_ema0999.e2ew` for Ironclad instead of wiring `ironclad_e2e_d9000_ema0999.e2ew`:** On 250 identical `v0.114.0` A10 seeds, `allchar_e2e_d4500` scored `78.0%` (195/250; `76.3%` on 300 seeds) while `ironclad_d9000` scored `74.4%` (186/250) because `ironclad_d9000` lacks the `ooc-potion` fill flag.
3. **Replace 1-turn Win-Probe-leaf lookahead with Danger-Triggered Survival Search (`deep_search.rs`):** 1-turn Win-Probe override caused `-6.0pp` Goodhart regression on Ironclad (`82% → 76%`); switching to pure ground-truth fight survival triggered only when `p_fight < 0.85` (`N = 16`, `z = 2.0`, auto-enabled on `>= 12` cores) achieved `198/300` vs `198/300` (`±0.0pp` zero regression) while preserving fast <20 ms turns on ~98% of combat decisions.
4. **Embed multi-ascension Win Probes (`A0–A10`) in all 5 shipped `.e2ew` weights:** All 5 models (`allchar`, `fool_v0113`, `fool_v0114`, `necro_v0114`, `silent_v0114`) ship with calibrated GPU-fitted `e2e-probe/1` probes (`fight_auc = 0.93–0.99`, `hp_mae = 3.38–6.08 HP`). See `docs/phase3_results.md` for full evidence.

---

### DEC-07: Necrobinder Run 3 Promotion (`61.0%` A10), Fool Training Stop, & Portable GitHub + SteamOS CI Delivery (`2026-12-03`)

**Decision:**
1. **Promote Necrobinder Run 3 (`necro_r3_59.2M_ema0996.e2ew` + 7-asc Win Probe) as `necro_v0114.e2ew`:** Trained 900 iterations (59.23M Run 3 decisions / ~76M total Necro steps) on `95% A10 / 5% A9` with `85%` full runs + `15%` Act 2/Act 3 Double Boss practice and `--forced p=0.03`. Achieved **`61.0%` (183/300)** on the exact 300-seed paired A10 benchmark vs `54.3%` (163/300) baseline (**+6.7pp**, winning all 3 seed blocks: `66.0%`/`58.0%`/`60.0%`; `58.6%` across 350 seeds including the extra 50-seed probe tail) while boosting A0–A9 (`A0 99%`, `A3 98%`, `A5 96%`, `A7 98%`, `A8 88%`, `A9 67%`) and calibrating `hp_mae_q50 = 3.38 HP` / `run_ece = 0.0274`.
2. **Stop further Fool A10 training (user Option 1):** Keep promoted `fool_v0114.e2ew` (`27.3%` A10 / `73.3%` A8 / `93.3%` A0, `+4.0pp` over baseline). All three focus characters (**Ironclad `76.3%`**, **Silent `63.3%`**, **Necrobinder `61.0%`**) exceed the 60% A10 target.
3. **Clean Patch-Based Git Repo + GitHub Release Binary Distribution + `ubuntu-22.04` SteamOS CI:** Keep Git history strictly source/patches/scripts/docs (`patches/spire-mentor-v0114.patch` + `patches/overlay/` pinned to upstream `7d6d9e9`, zero >50 MiB blobs, zero Mega Crit assets). Ship prebuilt self-contained bundles (`STS2-AI-Advisor-v0.114.0-win64.zip`, `SimAdvisor-linux-x64`, and dual-mode `STS2-AI-Advisor-v0.114.0-steamos.zip`) via GitHub Release `v0.114.0-release`, with SteamOS native x64 built and smoke-tested on `ubuntu-22.04` (`glibc 2.35` gate) via `.github/workflows/build-steamos.yml`.
4. **Steam Deck Gamepad Support (`SimGamepad.cs`):** Implement `L3` hold-chord gamepad shortcuts using built-in `Godot.Timer` composition (no `Godot.Node` subclassing) inside single cross-platform `SpireMentor.dll`, plus 1280×800 Help panel vertical clamping.

---

## DEC-08: Forward-Compatible Game Version Unlock (`v0.115.0+`) — Verified (`2026-12-14`, `ad2980f`)

**Decision:** Remove strict minor-version lockouts across Rust (`GameVersion::LATEST = V0_115_0`, `GameVersion::parse_compat()`), C# (`GameVersionFormat.EngineBuild` / `IsForwardCompat`), and Python (`sts2_client.py` `hotfix_base`). Newer unrecognized builds (e.g., `v0.116.0`, `v0.117.1-beta`, `v1.0.0`) run in forward-compat mode on the latest supported engine (`v0.115.0`) and all 6 models; builds `< v0.107.1` remain rejected.  
**Rationale:** User reported that minor game updates broke the entire advisor globally even when most characters were untouched. `serve.rs::engine_missing_content` already degrades unknown card/relic/potion IDs per screen without crashing.  
**Consequences:** Routine patches keep working immediately; only breaking `sts2.dll` C# ABI/method-signature changes require a `SpireMentor.dll` update (caught by `RefCheck`).  
**Alternatives considered:** *Keep strict allowlist per version:* Rejected because every beta patch caused total advisor outage until a manual release.

---

## DEC-09: Adopt Upstream MIT `allchar_d11000` + `fool_v0115_d330` & Normal-Run Reporting Rule — Verified (`2026-12-14`, `851e7b9`)

**Decision:** Replace weaker local specialists (`defect_v0115`, `regent_v0115`, `necro_v0115`, `silent_v0114`, old `fool_v0115`) with upstream MIT `tfriedel/spire-mentor` weights (`allchar_e2e_d11000_ema0999.e2ew` + `fool_e2e_v0115_d330_ema0999.e2ew`), each fitted locally on RTX 4070 Ti with calibrated `A0/A5/A10` `e2e-probe/1` Win Probes; retain self-trained `ironclad_v0114.e2ew` for Ironclad. Unwire superseded specialist slots in `sim-advisor/src/lib.rs` and auto-prune obsolete `.e2ew` files in `UpdateRules.cs`. Report **normal-run metrics only** (never break out or separately report Clone runs).  
**Rationale:** Paired `v0.115.0` A10 benchmarks showed large free gains without GPU retraining: Fool `+13.5pp` (180M 200-seed; `56.0%` over 400), Regent `+7.0pp` (`67.6%` / 290), Silent `+5.5pp` (`66.2%` / 290), Defect `+2.5pp` (`74.8%` / 290), Necrobinder `+4.3pp` over 400 paired seeds (`56.7%` / 490). Ironclad `ironclad_v0114` beat both `allchar_d11000` (`74.0%`) and `ironclad_d9000` (`73.0%`) at `78.0%` (180M) / `77.3%` (400). Full Win64 bundle shrunk from `198 MB` to `125 MB` (`steamos` `214 MB` → `140–141 MB`).  
**Consequences:** Future updates that change `.e2ew` files must bump `model_version` so the updater downloads the full pack and prunes old weights. `YuuLuo/spirenet` `v2.2` (`91.83%` A10 on `v0.114.0`, MIT, 496 MB, Python+PyTorch) remains incompatible with `.e2ew` / pure-Rust `SimAdvisor` and is deferred unless peak win rate outweighs portability/footprint.  
**Alternatives considered:** *Self-retrain all 6 characters from `d4500`:* Rejected due to tens of GPU hours needed to match 11.0B upstream decisions. *Swap to `SpireNet` immediately:* Deferred to preserve zero-Python pure-Rust dual-OS delivery and custom rules.

---

## DEC-10: Co-op Strategy 2A Overhaul, MCTS Cap/Cancel, & Rust Wuppy Overblock Guard — Verified (`2026-12-15`, `d67e549`)

**Decision:**
1. **Co-op responsiveness & zero-refusal:** Add `time_limit_ms` (co-op `600–1400 ms`, solo `2000–3000 ms`) and global atomic `cancel_epoch` (bumped on TCP receive in `bridge.rs`) to `sts2-mcts`. Route co-op turns via Strategy 2A (`coop.rs::needs_teammate_mcts`): instant ~12 ms solo-projected Instinct on active non-boss/non-lethal turns without `AnyAlly`/`AllAllies` cards; bounded teammate MCTS otherwise. Route co-op in-combat `card_select` / fight-offer `card_reward` via solo Instinct. Add Tier-1 minimal-ally MCTS + Tier-2 solo Instinct fallback in `serve.rs`, drop unknown teammate orbs in `combat_import.rs`, update `v0.115` Fool synergies + `pick_best_ally_index`, and add `0.18s` debounce / `6s` watchdog / `ComputeCoopCombatFingerprints` + `preserveStanding` anti-flicker in `SimAdvisor.cs`.
2. **Wuppy (`瓦皮`) overblock guard:** Enforce `combat_advice.rs::demote_wuppy_overblock` in Rust for both Instinct and MCTS across all 6 characters, computing exact `overflow = max(0, incoming - wuppy_hp)` and exempting block-retention/payoff powers, relics, enemy `GRAPPLE`, `BODY_SLAM`/`DEMONIC_SHIELD`/`PROLONG`, hybrid cards, and 0-cost free-skill payoffs.

**Rationale:** `allchar_d11000` is trained on `v0.111.0` and cannot observe `v0.113+` Wuppy pets, causing wasted pure-block plays whenever Wuppy absorbs attacks before player block. Co-op previously disabled Instinct globally, lacked MCTS time caps/cancellation, cleared standing advice on every teammate play, and aborted whole turns on teammate import anomalies.  
**Consequences:** Live TCP E2E verified Wuppy (`10.6 ms`), 3p co-op fast 2A + unknown orb (`11.5 ms`), 3p Boss 18-card hand (`15.9 ms`), and mid-search cancel (`32.6 ms`). Live in-game co-op/Wuppy validation remains pending in Conversation #2.  
**Alternatives considered:** *Strategy 2B (progressive refresh: Instinct first, background MCTS overwrite):* Rejected in favor of Strategy 2A's simpler deterministic routing and zero double-compute churn. *Duplicate Wuppy guard in C# `AdviceGuards.cs`:* Omitted because both Instinct and MCTS combat paths flow through Rust `combat_advice.rs`.

---

## DEC-11: Consolidated `2026.12.19.2` Hotfix Release Workflow (Sync `SpireMentor.dll` Before CI) — Verified (`2026-12-19`)

**Decision:** Bump `CompiledBuild` in `UpdateRules.cs` (both `upstream/` and `patches/overlay/`) and `version.json` to **`2026.12.19.2`** (`model_version` unchanged at `v0115-d11k+ic114+fl115`), upload the locally built `STS2-AI-Advisor-v0.114.0-win64.zip` + `win64-bin.zip` + `SHA256SUMS-win64.txt` to GitHub Release `v0.114.0-release` **before** pushing `main`, so `build-steamos.yml` repacks all 3 bundles (`win64_full`, `win64_bin`, `steamos_full`) with the latest `SpireMentor.dll` AND `SimAdvisor`.  
**Rationale:** `build-steamos.yml` downloads the existing `win64.zip` from GitHub Releases and swaps only `SimAdvisor.exe`, so `3a712df` (`2026.12.19.1`) left the old `2026.12.15.2` `SpireMentor.dll` inside the published zips (`131,042,891 B` vs local `131,045,526 B`).  
**Consequences:** Consolidates Claws multi-select, Crystal Sphere autopilot & 3×3/1×1 frames, turn-end Flex/Speed potion guard, `sts2-py/src/lib.rs` `RecommendParams` fix, `e2e-bench --dread`, and `sts2-pycli` Dread/Wuppy plumbing cleanly in one verified release.

---

## DEC-12: Dread Mode Fixed Cyclic Rotation & Route 1 (`SpireNet v2.2`) Adoption — Confirmed (`2026-12-19`)

**Decision:**
1. **Six-character Dread Mode rotating streak order is strictly fixed (cyclic rightward rotation only):** `IRONCLAD → SILENT → REGENT → NECROBINDER → DEFECT → FOOL → IRONCLAD`. Optimization only chooses the **starting character** — never free-order permutations. Based on verified `v0.115.0` Dread A10 benchmarks, start with **FOOL (愚者)** (`E[runs] = 981.2`, `E[dec] = 474.0k`, vs `DEFECT` worst `910.9k`).
2. **Adopt Route 1 (`SpireNet v2.2`, MIT) as the Dread Mode base** instead of further small-model pure-Rust Dread retraining (keeping the 125 MB pure-Rust `SimAdvisor` for lightweight / Steam Deck scenarios).

**Rationale:** On 300 real `v0.115.0` Dread Mode games (`50×6`, `dom_ok=300/300`, `0` errors, `0` truncations), zero-shot `SpireNet v2.2` standard-mode weights beat pure-Rust `sts2-rs` baselines on every character by `2.5×–5.3×` (`FOOL 14% vs 5%`, `NECROBINDER 32% vs 6%`, `SILENT 32% vs 11%`, `REGENT 38% vs 11.5%`, `IRONCLAD 38% vs 15.5%`, `DEFECT 60% vs 15%`), boosting 6-role streak probability **`1,407.7×`** (`0.1242%` ≈ `1/805` vs `0.000088%` ≈ `1/1,133,353`). The gap stems from model capacity (`8L/12L 384d` dedicated per-role vs `4L 256d` shared), exact real-`sts2.dll` training (`SpireHost`) vs Rust reimplementation, and `Calc5/6` deterministic counterfactual solvers (`POT_CALC`, `TURN_CALC6`, `FOE_CALC6`).  
**Consequences:** Heavy `SpireNet` weights, venvs, and Dread fine-tuning runs stay on **`D:\`** (`128+ GB` free; never `E:\`). Tactical decisions (Claws count, potion timing, Wuppy block economy) remain policy/search responsibilities rather than hardcoded heuristics.

---

## DEC-13: Unified v2.0.0 Base Replacement (`SpireNet v2.2` + `SpireAdvisor`, Retiring Legacy Pure-Rust `SpireMentor`) — Verified (`2026-12-20`)

**Decision:** Replace the legacy pure-Rust `SpireMentor` stack completely with a single unified **`STS2-AI-Advisor v2.0.0`** built on MIT `SpireAdvisor` + `SpireNet v2.2` covering **both Standard A0–A10 (`91.83%` avg) and Dread A10** in one dual-mode lossless `fp16` package (`304.0 MiB` Full / `1.4 MiB` ModOnly), with 100% of legacy convenience features ported over:
- **2–4P Co-op Multiplayer:** `CoopContext.ResolveLocalPlayer`, `SEAT` view encoding with `LocalContext.NetId` preservation, per-seat character auto-switching, ally target labels, and `350 ms` anti-flicker standing advice grace.
- **Game Speed (`0.5x–8x`) & Auto-1x Reset:** `GameSpeed.cs` (`NHitStop` preservation), HUD quick toolbar + F11 controls, automatic `1x` speed reset when Auto-Play / Combat-Only Autobattle engages, and `VfxCap` (`64`/`256` vanilla combat VFX cap).
- **Full AI Assist Suite:** Default-ON single-step assist (`F9`), full Auto-Play (`F10`), Combat-Only Autobattle (`Shift+F10`), and Crystal Sphere distinct **3×3 Gold** vs **1×1 Cyan** bounding frames + auto-divination.
- **Steam Deck / SteamOS & One-Click Auto-Updater:** Native Linux `start_server.sh` (auto-installs portable Python 3.11 + CPU-only PyTorch ~180 MB), `GamepadChords` (`L3` hold-chords), POSIX-slash release zips with `install_windows.ps1` + `install_steamos.sh`, and `SelfUpdater.cs` + `version_v2.json` supporting `~1.4 MiB` hotfixes and full `fp16` model pack updates on both Windows and SteamOS Gaming Mode.

**Rationale:** User explicitly decided against maintaining two separate stacks ("直接发一个新底模的新版本，老的那个直接就相当于作废了；所有原来老版本的便利化措施全部覆盖到新版本里，包括一键更新、多人模式"). Dual-mode `fp16` storage cuts footprint in half with `0/360` Top-1 flips and zero CPU latency overhead, while `discover_character_ckpts_by_mode` automatically picks Standard v2.2 weights in Standard runs and fine-tuned Dread weights in Dread runs.

**Consequences:** `v2.0.0-unified` becomes the official Latest Release; legacy `v0.114.0-release` remains archived in Git history. Remaining `dread-v2` fine-tuned weights (`FOOL r3`, `SILENT`, `REGENT`, `IRONCLAD`, `DEFECT`) will ship seamlessly via `version_v2.json` in-game auto-updates as GPU training completes and passes paired verification.
