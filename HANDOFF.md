# Handoff: STS2-AI-Advisor — Conversation #2 Continuation

**Project root:** `E:\WorkSpace\STS2-AI-Advisor\STS2-AI-Advisor`  
**GitHub Repo:** `https://github.com/yuxixi311/STS2-AI-Advisor` (Release tag: `v0.114.0-release`)  
**Checkpointed:** `2026-12-19 20:26 +08:00`  
**Git state:** `main` at `deb9050` (clean before this handoff doc update; only root docs modified and left uncommitted for this checkpoint). `upstream/spire-mentor` is pinned at `7d6d9e9` with local modifications matching `patches/spire-mentor-v0114.patch` (554,383 B) and `patches/overlay/` (12 overlay files).  
**Target game:** *Slay the Spire 2* `public-beta` `v0.115.0` (`commit 5b7e59a8`, installed at `D:\SteamLibrary\steamapps\common\Slay the Spire 2`), with **forward-compatible fallback** (`v0.115.0+`) for future patches.

## Objective and acceptance criteria

- Maintain and iterate **STS2-AI-Advisor** (Windows PC + zero-GPU laptop + native SteamOS Steam Deck, single cross-platform `SpireMentor.dll` + pure-Rust `SimAdvisor.exe` / `SimAdvisor-linux-x64`).
- Current release **`build 2026.12.15.2`** (`model_version: v0115-d11k+ic114+fl115`, `game_version: v0.115.0+`) is deployed and CI-verified. Next work in Conversation #2 splits cleanly into:
  1. **Real-game field validation** of the just-shipped `2026.12.15.2` changes (2–4p Co-op responsiveness/anti-flicker/zero-refusal, Wuppy event combat guard, and forward-compat logging).
  2. **Post-validation polish / bug fixes** from live logs (e.g., co-op edge cases, any remaining `v0.115` card/event gaps, Steam Deck 1280×800 live check).
  3. **Optional next strength push** only when requested by the user: compare (a) `deep_search` / fine-tuning on `allchar_d11000` (MIT `.pt` available upstream) vs (b) evaluating/integrating `YuuLuo/spirenet` (`v2.2`, MIT, `91.83%` A10 on `v0.114.0`, heavy Python+PyTorch architecture, 496 MB).
- **Explicit user preference:** Always report normal-run metrics only; treat Clone/Copy lines purely as one tactic inside normal gameplay and **never** break out or separately report Clone-run stats.

## Current state

**Implemented and published (`deb9050`, CI Run `49353624419` green, deployed locally)**

- **Active model roster (`data/e2e/`, all with calibrated `A0/A5/A10` `+probe`, `125 MB` win64 / `141 MB` steamos):**
  - `allchar_e2e_d11000_ema0999.e2ew` (upstream MIT 11.0B decisions + local 950,601-row GPU Win Probe, `run_ece=0.0123`, `run_auc=0.9077`) — serves **Defect** (`A0 100.0%`, `A5 98.9%`, `A10 74.8%` / 217/290), **Regent** (`A0 98.9%`, `A5 98.9%`, `A10 67.6%` / 196/290; paired 200-seed `72.0%` vs `65.0%`), **Silent** (`A0 100.0%`, `A5 97.8%`, `A10 66.2%` / 192/290; paired 200-seed `66.5%` vs `61.0%`), **Necrobinder** (`A0 100.0%`, `A5 97.8%`, `A10 56.7%` / 278/490; paired 400-seed `57.8%` vs `53.5%`).
  - `ironclad_v0114.e2ew` (self-trained specialist + probe, kept over upstream `d11000` `74.0%` and `d9000` `73.0%`) — serves **Ironclad** (`A0 98.5%`, `A5 97.0%`, `A8 98.0%`, `A10 77.3%` / 309/400).
  - `fool_v0115.e2ew` (upstream MIT `fool_e2e_v0115_d330_ema0999` + local 335,106-row GPU Win Probe, `run_auc=0.9134`, `run_ece=0.0325`) — serves **The Fool** (`A0 99.0%`, `A5 99.0%`, `A10 56.0%` / 224/400; paired 200-seed `58.0%` vs `44.5%`).
  - `fool_e2e_d850_ema0996.e2ew` remains bundled for legacy `v0.113.0` Fool fallback (`stage_advisor.py` requires it alongside `WEIGHTS_RELPATH`).
  - Superseded weaker overrides (`silent_v0114`, `necro/regent/defect_v0115`) are archived in `experiments/v0115_superseded_20261214/` and **unwired** in `sim-advisor/src/lib.rs` so stale files cannot shadow `allchar_d11000`. `UpdateRules.cs` auto-prunes obsolete `.e2ew` files during in-game updates.
- **Native `v0.115.0` mechanics & earlier advisor fixes (`598e3a3`, `66002aa`):** Necrobinder 5-card rework, Fool 17-card + 4-power rework, `SuckPower` pet filter, `Fabricator` dead-owner guard, Silent `Action 104/105` fix, dry `FORGOTTEN_RITUAL` guard (Rust + C#), Act 2 Thieving Hopper stolen-card reclaim/leave guidance, Wax relic melt order (`WaxRelicOrder.cs`), Clone win-route rules (`AdviceGuards.cs`), cross-class Osty-only card guard.
- **Forward-compatible version unlock (`ad2980f`, build `2026.12.14.4`):** `GameVersion::LATEST = V0_115_0` and `GameVersion::parse_compat()` in Rust (`game_version.rs`, `headless.rs`, `serve.rs`, `combat_import.rs`), C# `GameVersionFormat.EngineBuild` / `IsForwardCompat` / `SimGameVersion.cs`, and Python `sts2_client.py` `hotfix_base`. Future patches (`v0.116.0`, `v0.117.1-beta`, `v1.0.0`) run on `v0.115.0` engine & all 6 models; unknown IDs degrade per screen via `engine_missing_content`. Builds `< v0.107.1` remain rejected. `sts2_rs.pyd` was rebuilt on `2026-12-14` to match `sts2-srchash`.
- **Co-op Strategy 2A overhaul (`d67e549`, build `2026.12.15.2`):**
  - MCTS hard wall-clock caps (`time_limit_ms`: co-op normal `800 ms` / handheld `600 ms`, co-op boss `1400 ms` / handheld `1000 ms`, `hand_len >= 15` `600 ms`, solo `2000/3000 ms`) and global atomic cancellation (`cancel_epoch` bumped by `sim-advisor/src/bridge.rs` on incoming `advice_request`), checked every 16 sims in `try_search_n` and `run_sequential_halving` (with `trailing_zeros()`).
  - Strategy 2A routing (`coop.rs::needs_teammate_mcts`): Boss, lethal ally threat, affordable `AnyAlly`/`AllAllies` card, or all living allies ended turn → bounded MCTS; active teammate non-boss/non-lethal turn without ally support cards → ~12 ms solo-projected Instinct (`strip_coop_for_solo_instinct`).
  - In-combat `card_select` & fight-offer `card_reward` in co-op route through solo-projected Instinct; `serve.rs` adds Tier-1 minimal-ally MCTS retry and Tier-2 solo Instinct fallback.
  - `combat_import.rs`: `translate_ally` drops unknown teammate orbs with warnings instead of failing the whole request.
  - `coop.rs`: updated `ENEMY_VULNERABLE` (26) / `ENEMY_WEAK` (23) for `v0.115` Fool cards (`HOBBLING_SHOT`, `NAIL`, `UPROOT`, `THE_EMPRESS`, `WAH_TOUCH`, `VITRIOL`), added `ALLY_SUPPORT_CARDS` (16), fixed Chinese labels (`储君`, `亡灵契约师`), added `pick_best_ally_index` / `apply_ally_target_hint`.
  - `SimAdvisor.cs`: co-op own-play debounce `0.18s`, watchdog `6s`, `ComputeCoopCombatFingerprints` skips no-op teammate events and uses `0.35s` (2p) / `0.45s` (3p+) `preserveStanding` anti-flicker refresh when hand/enemy topology is unchanged.
- **Wuppy (`瓦皮`) overblock guard (`d67e549`, build `2026.12.15.2`):**
  - Implemented in Rust `combat_advice.rs::demote_wuppy_overblock` for **both Instinct and MCTS** across all 6 characters. Computes `overflow = max(0, incoming - wuppy_hp)` and only demotes pure-block Skill cards when `player_block >= overflow`.
  - Exempts `BARRICADE`, `BLUR`, `JUGGERNAUT`, `UNMOVABLE`, `STURDY_CLAMP`, `CALIPERS`, `PAELS_LEGION`, `VAMBRACE`, enemy `GRAPPLE`, hand `BODY_SLAM` / `DEMONIC_SHIELD` / `PROLONG`, hybrid utility block cards (`SHRUG_IT_OFF`, etc.), and 0-cost skills with `LETTER_OPENER` / `INK_BOTTLE` / `AFTERIMAGE` / exhaust payoffs.

**In progress / unfinished**

- **Live in-game verification not yet run** for `build 2026.12.15.2` (only offline unit tests, `RefCheck`, `--smoke`, and scripted TCP E2E tests have passed so far).
- **Steam Deck / SteamOS hardware live test not yet run** for `2026.12.15.2` (`SimAdvisor-linux-x64` passed `ubuntu-22.04` `glibc <= 2.35` gate and `--smoke` in CI).
- **No-GPU Windows laptop validation** for the `2026.12.15.2` auto-update path (old `v0115-6spec-*` → `v0115-d11k+ic114+fl115` full-pack prune & download) has not been confirmed live by the user.

**Known issues and uncertainties**

- **Unverified — `Wuppy` guard is Rust-only:** `AdviceGuards.cs` does **not** duplicate the Wuppy overblock guard in C#. Both Instinct and MCTS combat replies pass through Rust `combat_advice.rs`, so live advisor coverage is complete, but verify whether `SimAdvisor.cs` post-guard steps interact oddly if a player manually uses `card_select` or encounters a non-standard pet payload.
- **Unverified — `allchar_d11000` sample sizes:** Defect (`290`), Regent (`290`), Silent (`290`) A10 totals combine the `180M` 200-seed paired run and the `260M` 90-seed probe run; exact per-cell stats on a single fresh 400+ seed panel have not been re-run after embedding the probe.
- **Unverified — C# ABI boundary on future STS2 patches:** Forward-compat unlocks version checks across Rust/C#/Python, but a future STS2 update that renames or changes reflected `sts2.dll` method signatures still requires a small `SpireMentor.dll` fix (run `RefCheck` against the new `sts2.dll`).
- **Minor drift (benign):** `UpdateRules.cs` carries `CompiledBuild = "2026.12.15.1"` while `version.json` carries `"2026.12.15.2"` (CI increments the patch suffix when syncing SteamOS hashes); local installs always read `version.json` first.
- **Note on external open-source options (not adopted yet):** `YuuLuo/spirenet` (`v2.2`, MIT, `91.83%` A10 across 6 roles on `v0.114.0`, 496 MB) and `YuuLuo/spire-advisor` (`v1.9.0`, `v0.115.0` compat layer, Python+PyTorch sidecar, incompatible with `.e2ew` / pure-Rust `SimAdvisor`). Keep as a future strategic evaluation option only if user explicitly asks.
- **Note on local game update status:** Local `D:\SteamLibrary\steamapps\common\Slay the Spire 2\release_info.json` is still `v0.115.0` (`commit 5b7e59a8`). If Steam updated STS2 on another PC between `2026-12-15` and `2026-12-19`, verify forward-compat logs and `RefCheck` first.

## Key files

| Path | Role | Current relevance |
| --- | --- | --- |
| `version.json` | Release manifest & updater source of truth | `build 2026.12.15.2`, `model_version v0115-d11k+ic114+fl115`, `game_version v0.115.0+` |
| `patches/spire-mentor-v0114.patch` | Full diff applied to pinned upstream `7d6d9e9` | 554,383 B; keep regenerated with `git diff --binary` + `--reverse --check` |
| `patches/overlay/` | 12 new files overlaid onto upstream `7d6d9e9` | Includes `AdviceGuards.cs`, `SimGamepad.cs`, `SimUpdater.cs`, `UpdateRules.cs`, `VfxCapRules.cs`, `WaxRelicOrder.cs`, `deep_search.rs`, `v0115` tables/tests |
| `upstream/spire-mentor/sts2-rs/crates/sts2-advisor/src/coop.rs` | Co-op Strategy 2A router, synergies, fallbacks, ally targeter | Core co-op logic (`needs_teammate_mcts`, `strip_allies_to_minimal`, `strip_coop_for_solo_instinct`, `pick_best_ally_index`) |
| `upstream/spire-mentor/sts2-rs/crates/sts2-advisor/src/combat_advice.rs` | Combat option shaping & post-inference guards | Houses `demote_dry_forgotten_ritual` and `demote_wuppy_overblock` |
| `upstream/spire-mentor/sts2-rs/crates/sts2-advisor/src/serve.rs` | Live advisor loop, time caps, Tier-1/Tier-2 fallbacks | Sets `time_limit_ms`, `cancel_epoch`, discards superseded replies |
| `upstream/spire-mentor/sts2-rs/crates/sts2-mcts/src/lib.rs` | MCTS engine | `time_limit_ms` + `cancel_epoch` (`bump_search_epoch` / `current_search_epoch`) |
| `upstream/spire-mentor/sts2-rs/crates/sim-advisor/src/bridge.rs` | TCP reader thread | Bumps `search_epoch` immediately when a newer `advice_request` arrives |
| `upstream/spire-mentor/sts2-rs/crates/sts2-workbench/src/combat_import.rs` | Wire state import | Resilient `translate_ally` (drops unknown orbs with warnings) + `parse_compat` |
| `upstream/spire-mentor/sts2-rs/crates/sts2-core/src/game_version.rs` | Version table | `GameVersion::LATEST = V0_115_0`, `parse_compat()` |
| `upstream/spire-mentor/spire-mentor-mod/SimAdvisor.cs` | C# live mod coordinator | Co-op `0.18s` debounce, `6s` watchdog, `ComputeCoopCombatFingerprints`, `preserveStanding` |
| `scripts/build_release_zip.ps1` | Win64 full/bin packer & local deployer | Runs `stage_advisor.py --smoke`, packs zips, updates `version.json`, deploys locally |
| `.github/workflows/build-steamos.yml` | Dual-OS CI (`win64` + `ubuntu-22.04` glibc 2.35) | Automatically rebuilds & publishes both OS bundles and syncs `version.json` on push to `main` |
| `tools/e2e-bench/`, `tools/probe-collect/`, `tools/fit_probe_gpu.py` | Local benchmark & Win Probe pipeline | Pure-Rust multi-thread run/data collection + RTX 4070 Ti GPU probe fitting |
| `C:\Users\13531\.gemini\antigravity\brain\533a97c8-d296-419d-9eb6-5e8adb123240\scratch\verify_coop_wuppy_live.py` | Scripted TCP E2E harness (outside repo) | Re-usable test for Wuppy, 3p co-op fast 2A, 3p Boss heavy hand, and mid-search cancel |

## Constraints and important implementation details

- **Python venv on GPU PC:** NEVER run bare `uv run` / `uv sync` inside `upstream/spire-mentor/sts2-pycli/` (overwrites CUDA PyTorch). Always call `upstream\spire-mentor\sts2-pycli\.venv\Scripts\python.exe` directly.
- **Rust tests:** Always use `cargo nextest run` (+ `cargo test --doc`), never bare `cargo test`.
- **C# builds:** Always use `$env:USERPROFILE\.dotnet\dotnet.exe` with `-p:SpireMentorSkipDeploy=true`, run `ModUnitTests` with `chcp 65001`, and run `RefCheck` against `sts2.dll` (`--optional tests\compile\RefCheck\optional-names.txt`).
- **No `Godot.Node` subclassing** in `spire-mentor-mod`; no stray `.json` files in `mods/SpireMentor/` (only `SpireMentor.json` and `version.json`); never commit Mega Crit assets (`sts2.dll`, `.pck`, `decomp/`) or large `.e2ew`/`.pt` weights to Git.
- **Before any future PPO training:** `sts2_rs.pyd` was rebuilt on `2026-12-14` after `game_version.rs` edits, so verify `sts2_rs` hash matches if `sts2-core` or `sts2-mcts` changes again (note `sts2-mcts/src/lib.rs` changed in `d67e549` — rebuild `sts2_rs.pyd` before running any Python/PPO training or `sts2-py` eval!).
- **PowerShell 5.1 shell:** No `&&`/`||` chaining; use `;` and check `$LASTEXITCODE`.
- **User reporting preference:** Do NOT single out or separately report Clone-run stats; report normal run stats only.
- **Co-op release workflow:** Keep `model_version` unchanged for code-only fixes so existing users get the ~15 MB `win64_bin` hotfix; bump `model_version` whenever `.e2ew` files change so the updater downloads the full pack and auto-prunes old `.e2ew` files.

## Decisions and rejected approaches

- **Forward-compat version unlock (`DEC-08`):** Fallback newer versions (`>= v0.115.0`) to `V0_115_0` instead of locking out advice; relies on existing per-screen `engine_missing_content` degradation.
- **Adopt upstream MIT `allchar_d11000` + `fool_v0115_d330` over retraining from scratch (`DEC-09`):** Immediately gained `+2.2` to `+10.7pp` A10 on 5 characters and shrunk full bundle by ~73 MB; rejected upstream `ironclad_d9000` (`73.0%`) and `allchar_d11000` (`74.0%`) for Ironclad because self-trained `ironclad_v0114.e2ew` scored `78.0%` on the paired 200-seed panel (`77.3%` on 400).
- **Co-op Strategy 2A instead of 2B progressive refresh (`DEC-10`):** User chose option 1 (all-in Strategy 2A + MCTS caps/cancel + 3-tier fallback + C# anti-flicker + `v0.115` synergies + Wuppy guard). Also rejected duplicating Wuppy guard in C# because both Instinct and MCTS flow through Rust `combat_advice.rs`.
- **Prior durable decisions preserved in `DECISIONS.md`:** `DEC-01` through `DEC-07` (Route A `spire-mentor`, `public-beta`, dual Advisor/Autopilot, Win Probe, danger-triggered `deep_search` instead of 1-turn Win-Probe override which regressed Ironclad `-6pp`).

## Evidence: commands and results

| Command / check | Result | Scope or caveat |
| --- | --- | --- |
| `dotnet build SpireMentor.csproj -c Release -p:SpireMentorSkipDeploy=true` | Passed (0 errors, 18 pre-existing warnings) | Verified on `d67e549` changes |
| `ModUnitTests` (`chcp 65001`) | Passed (`OK (816 checks)`) | Pure C# unit tests incl. `UpdateRules` & `GameVersionFormat` |
| `RefCheck` vs `v0.115.0` `sts2.dll` | Passed (`364 types, 696 members, 48 name targets`) | Binding check only; not a runtime playthrough |
| `cargo clippy -p sts2-mcts -p sts2-wire -p sts2-workbench -p sts2-advisor -p sim-advisor --all-targets -- -D warnings` | Passed (0 warnings) | Verified after `trailing_zeros` and `translate_ally` fixes |
| `cargo nextest` (`sts2-advisor` 28/28, `sim-advisor` 11/11, `sts2-workbench` 2/2) | Passed (41/41) | Targeted suites covering co-op, Wuppy, Forgotten Ritual, time_limit/cancel_epoch, serve, graft |
| `verify_coop_wuppy_live.py` vs Release `SimAdvisor.exe` | Passed (4/4) | T1 Wuppy `10.6 ms` skipped Defend -> Strike; T2 3p co-op fast 2A + unknown orb `11.5 ms`; T3 3p Boss 18-card hand + unknown orb `15.9 ms`; T4 mid-search Boss cancel -> newer reply `32.6 ms` |
| `scripts/build_release_zip.ps1 -DeployLocal` | Passed (`SMOKE OK` staged + in-place) | Win64 full `125 MB`, bin `15.4 MB`; deployed to `D:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\SpireMentor\` |
| GitHub Actions `build-steamos.yml` Run `49353624419` | Passed (`success`) | Win64 + `ubuntu-22.04` SteamOS `glibc <= 2.35`, synced `version.json` in `deb9050` |
| Live Steam client playthrough (co-op / Wuppy / Steam Deck / laptop) | Not run | Next validation step in Conversation #2 |
| `cargo nextest run --workspace` / `cargo test --workspace --doc` | Not run (scoped subsets only) | Run full workspace suite if modifying shared `sts2-core` / `sts2-mcts` internals |

## Recommended next steps

1. **Reconcile & check environment:** Run `git status`, read `version.json` and latest logs under `%LOCALAPPDATA%\SpireMentor\logs\realgame_advisor\` (and check `D:\SteamLibrary\steamapps\common\Slay the Spire 2\release_info.json` in case Steam auto-updated past `v0.115.0`).
2. **Collect live gameplay feedback & triage (`2026.12.15.2`):** Ask the user (or inspect newly recorded logs) for real-game results on:
   - 2–4p Co-op combat latency, flicker, `AnyAlly` target choices, and any remaining `hand_back` / timeout;
   - Wuppy event combat turns (normal absorption, overflow, `Barricade`/`Grapple`/`Body Slam` exemptions);
   - In-game auto-update on Windows laptop (`v0115-6spec-*` → `v0115-d11k+ic114+fl115` + auto-prune) and Steam Deck 1280×800 (`SimGamepad.cs`, `SimAdvisor-linux-x64`).
3. **Prioritize the next iteration requested by the user** (pick ONE workstream cleanly):
   - **Workstream A (Live bugfix / Co-op polish):** Fix any concrete log issues discovered in step 2; ship a ~15 MB `win64_bin` hotfix (keep `model_version` unchanged).
   - **Workstream B (Optional strength push on `d11000`):** Before training, rebuild `sts2_rs.pyd` (`cargo build --release -p sts2-py --lib --features pyo3/extension-module` and copy `.dll` → `.venv\Lib\site-packages\sts2_rs\sts2_rs.pyd`). Either test `deep_search` on `allchar_d11000` or fine-tune from upstream MIT `.pt` (`allchar_e2e_d11000_ema0999.pt` / `fool_e2e_v0115_d330_ema0999.pt`) with gentle LR for the pretrained trunk.
   - **Workstream C (Strategic evaluation of `SpireNet v2.2`):** Only if the user prioritizes peak A10 win rate (`84%–95%`) over zero-Python pure-Rust simplicity and 125 MB footprint.
4. **Update/commit docs when ready:** Keep `HANDOFF.md`, `PROJECT_STATE.md`, and `DECISIONS.md` aligned; never push source/patch changes without `git diff --binary` + `git apply --reverse --check` + `build_release_zip.ps1` + CI green.

## Completion check

- Conversation #2 can pick up directly from `deb9050` without needing the prior transcript, verify live `2026.12.15.2` behavior (co-op + Wuppy + game version check), and advance the user's chosen next workstream cleanly.
- Verify any follow-up release passes: C# build (0 errors), `ModUnitTests`, `RefCheck`, `cargo clippy -D warnings`, relevant `cargo nextest`, `SimAdvisor --smoke`, and GitHub Actions `build-steamos.yml` green.
