# Handoff: STS2-AI-Advisor (v0.114.0 Released — PC + SteamOS Ready)

**Project root:** `E:\WorkSpace\STS2-AI-Advisor\STS2-AI-Advisor`  
**GitHub Repo:** `https://github.com/yuxixi311/STS2-AI-Advisor` (Release tag: `v0.114.0-release`)  
**Checkpointed:** `2026-12-03`  
**Target Game:** *Slay the Spire 2* `public-beta` `v0.115.0` (`commit 5b7e59a8`, 2026-12-11; plays on the `v0.114.0` engine via `PLAYS_AS`), previously `v0.114.0` (`commit a7b9a9c0`, Workshop `BaseLib >= 3.4.7`).

## v0.115.0 Adaptation (build `2026.12.11.1`)

- `PLAYS_AS` maps the `0.115` line to `V0_114_0` in all three twins (Rust `sts2-core/src/game_version.rs`, mod `GameVersionFormat.cs`, Python `sts2_client.py`). The old advisor refused `v0.115.0` outright (`unsupported_game_version`, no advice); the new one serves the unchanged v0.114 nets.
- Mod: added `SimGameVersion.Engine` (engine build) and switched the two `UnmovablePower` `== "v0.114.0"` gates in `SimCombatLog.cs` to it (still `DistinctBy` in v0.115 decomp). `AdvisorBrainRules.Eligible` now accepts v0.115 for v0.114 Instinct targets.
- Verified: `SpireMentor.dll` RefCheck binds 363 types / 694 members / 48 name targets against v0.115 `sts2.dll`; live game load shows `game v0.115.0 plays as v0.114.0`; advisor connects; live TCP card-reward/combat requests with `game_version: v0.115.0` return Instinct advice identical to v0.114.
- **Not yet ported (sim still uses v0.114 effects):** Necrobinder Fear (Attack→Skill, Ethereal, 2(3) Vuln), Death March (0 cost, 4(6)), Sculpting Strike+ (2 cards), Blight Strike 9(11), Sow (2 cost, 12(16)); Fool Show Off (Rare 0-cost Aim rework), Locked In (0 cost + Exhaust), Steady Cadence (rework), Harmonic Shield 5(7) per-Melody; Fossil Stalker only gains Strength from player damage. A proper port needs a `V0_115_0` engine build. v0.115 decomp lives at `E:\WorkSpace\STS2-AI-Advisor\decomp\v0.115.0` (not committed).

---

## Completed Milestones (Phases 1–4)

1. **v0.114.0 Specialist Models (>60% A10 Achieved Across All 3 Focus Characters) + Multi-Ascension Win Probes (`docs/phase3_results.md`):**
   - **Ironclad:** `allchar_e2e_d4500_ema0999.e2ew` (`+probe`) — **76.3% A10** (229/300; 78.0% on 250 seeds), **98.0% A0**, **97.0% A5**, **96.0% A8**, **83.0% A9**.
   - **Silent:** `silent_v0114.e2ew` (`+probe`) — **63.3% A10 paired** (190/300 vs 62.0%, `+1.3pp`; **64.7%** on 340 seeds), **94.4% A0/A3**, **96.7% A5/A7/A8**, **75.6% A9**.
   - **Necrobinder:** `necro_v0114.e2ew` (`r3 59.2M`, `+probe`) — **61.0% A10 paired** (183/300 vs 54.3%, **`+6.7pp`**; 58.6% across 350 seeds), **99.0% A0**, **98.0% A3/A7**, **96.0% A5**, **88.0% A8**, **67.0% A9**, `hp_mae_q50 = 3.38 HP`.
   - **The Fool:** `fool_v0114.e2ew` (`+probe`) — **27.3% A10 paired** (82/300 vs 23.3%, `+4.0pp`), **93.3% A0**, **73.3% A8** (further training dropped per user Option 1).
2. **Danger-Triggered PC Survival Search (`deep_search.rs`) & Chinese Comparative HUD (`zh.rs`):**
   - Auto-enabled on `>= 12` logical cores (`--deep-rollouts 16`, `--deep-danger-pfight 0.85`, `--deep-z 2.0`), zero regression (`198/300` vs `198/300`), plus OOC top-1 vs top-2 `P(Win)` comparison.
3. **Steam Deck / SteamOS Adaptation (`SimGamepad.cs`, `SimHelp.cs`, `ZhText.Hud.cs`):**
   - Built into single cross-platform `SpireMentor.dll` (.NET 9): `L3` hold-chord gamepad shortcuts + 1280×800 Help panel clamp.
   - Native Linux x64 binary (`SimAdvisor-linux-x64`) cross-built & smoke-tested on `ubuntu-22.04` (`glibc <= 2.35`) via `.github/workflows/build-steamos.yml`.
4. **Portable Installers & Universal Antigravity Prompt:**
   - `scripts/install_pc.ps1`, `scripts/install_steamos.sh`, `scripts/build_release_zip.ps1`, `scripts/apply_patches.py`, `patches/spire-mentor-v0114.patch`, `PORTABLE_INSTALL_PROMPT.md`.
   - Deployed & `--smoke` verified locally in `D:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\SpireMentor\`.

---

## Next Steps (On Any Target PC or Steam Deck)

1. **Zero-GPU Laptop / Other Windows PC:** Paste `PORTABLE_INSTALL_PROMPT.md` into Antigravity (or run `scripts/install_pc.ps1`) to pull Release `v0.114.0-release`, clear any stale shadowing `mods/BaseLib`, install, and verify `SimAdvisor.exe --smoke`.
2. **Steam Deck / SteamOS Live In-Game Polish:** Paste `PORTABLE_INSTALL_PROMPT.md` into Antigravity on Steam Deck (or run `bash scripts/install_steamos.sh`), launch STS2 at 1280×800, verify `L3` chords, HUD readability, and zero orphan processes on exit, and iterate on `patches/overlay/spire-mentor-mod/SimGamepad.cs` / `SimHelp.cs` if needed.

---

## Critical Constraints

- NEVER run bare `uv run` / `uv sync` inside `upstream/spire-mentor/sts2-pycli/` on GPU training PCs (overwrites CUDA PyTorch); call `.venv\Scripts\python.exe` directly.
- Always run Rust tests via `cargo nextest run` + `cargo test --doc`, never bare `cargo test`.
- Keep `mods/SpireMentor/` free of `SimAdvisor.cmd` and stray `.json` files (only `SpireMentor.json`).
- Never subclass `Godot.Node` inside `spire-mentor-mod` (no Godot source generators).
- Never commit Mega Crit copyrighted assets or >50 MiB files into Git history.
