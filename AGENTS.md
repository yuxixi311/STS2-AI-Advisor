# AGENTS.md — STS2-AI-Advisor

Project-level operating rules for AI coding agents (Antigravity / Codex / Claude) working on **STS2-AI-Advisor**.

## Project Layout

- `HANDOFF.md` — current session checkpoint and ordered next steps.
- `DECISIONS.md` — durable architectural decisions and rejected approaches.
- `docs/architecture.md` — system architecture, custom enhancement scope, and multi-device delivery roadmap.
- `upstream/spire-mentor/` — MIT-licensed upstream base (`tfriedel/spire-mentor`). **Read `upstream/spire-mentor/AGENTS.md` and `upstream/spire-mentor/BUILDING-WINDOWS.md` before modifying anything inside `upstream/spire-mentor/`.**

## Durable Invariants & Rules

1. **Follow upstream subproject rules inside `upstream/spire-mentor/`:**
   - Rust tests: always run `cargo nextest run --workspace` + `cargo test --workspace --doc`; never bare `cargo test`.
   - Python tooling: use `uv` (`uv sync`, `uv run`) for general checks, **except** on GPU training PCs inside `upstream/spire-mentor/sts2-pycli/` NEVER run bare `uv run` / `uv sync` (it overwrites CUDA PyTorch) — call `.venv\Scripts\python.exe` directly.
   - `sts2-pycli/data/ppo/champions.toml` is the single source of truth for PPO fallback nets; never hand-edit inside `GENERATED` markers.
   - Verify game mechanics against decompiled `sts2.dll` (via `just import-game`), never from memory or wikis.
2. **Copyright & Distribution Boundary:**
   - Never commit or include Mega Crit copyrighted assets (game `.dll`, `.pck`, art, audio, decompiled C# source) in git commits or redistributable archives. All MIT code and MIT pretrained weights (`.e2ew` / `.pt`) are safe to bundle for local personal transfer.
3. **Cross-Platform Contract (Windows PC + Native SteamOS Linux):**
   - `SpireMentor.dll` (.NET 9 MSIL) must remain single-DLL cross-platform across Windows and Linux, and across supported game builds (`v0.107.1`–`v0.115.0+` forward-compat fallback).
   - Runtime advisor must be the pure-Rust native binary (`SimAdvisor.exe` on Windows, `SimAdvisor-linux-x64` on SteamOS Linux) with zero Python or GPU dependency at runtime.
   - Never introduce stray `.json` files inside `mods/SpireMentor/` other than `SpireMentor.json` (STS2 scans every `.json` under `mods/` as a mod manifest); keep data tables `.json.gz`.
4. **Target Scope:**
   - Characters covered: all 6 (**Ironclad**, **Silent**, **Defect**, **Regent**, **Necrobinder**, **The Fool**); report normal-run metrics only (never break out Clone runs separately).
   - Target game branch: **`public-beta` (`v0.115.0+` forward-compat)** (maintaining backward compatibility via upstream `SimGameApi`).
   - Modes: **Advisor (参谋模式)** and **Autopilot (自动代打模式)** must both work reliably and toggle seamlessly.
5. **Verification Discipline:**
   - Keep `SimAdvisor --smoke` passing after every advisor/weight change.
   - Measure win-rate changes quantitatively on held-out seeds in `sts2-rs` before claiming an AI improvement.
   - Validate on the user's primary GPU PC first, then verify zero-GPU execution on the secondary laptop PC, then deploy and verify on native SteamOS Linux (Steam Deck).
