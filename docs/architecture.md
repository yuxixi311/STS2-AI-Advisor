# STS2-AI-Advisor — Architecture v1

**Status:** Pre-Development Gate PASSED (migrating execution to GPU Windows PC for Phase 1–3 build & acceptance)  
**Last updated:** 2026-12-01

---

## 1. Purpose, Scope, and Non-Goals

### Core Goal
Build a real-time, offline-capable AI assistant for *Slay the Spire 2* (`杀戮尖塔2`) that maximizes full-run win probability `P(Win)` across every in-game decision (combat card plays, targets, potions, card rewards, map routing, shops, rest sites, events, relics, deck selections), supporting **Advisor Mode (参谋模式)** and **Autopilot Mode (自动代打模式)** in parallel, running seamlessly on **Windows PC** and **Steam Deck (native SteamOS Linux)**.

### Scope (Confirmed)
- **Target game branch:** Steam `public-beta` (`v0.113.0` / `v0.114.0+`), retaining single-DLL compatibility with `v0.111.1` stable.
- **Target characters (4):** Ironclad (铁甲战士), Silent (静默猎手), Necrobinder (亡灵契约师), The Fool (愚者).
- **Acceptance order:** GPU Windows PC (dev + primary PC acceptance) → Laptop Windows PC (no-GPU runtime verification) → Steam Deck (native SteamOS Linux + gamepad UI verification).

### Non-Goals
- No external process memory scanning / Cheat Engine offset hacks.
- No live-client RL training over MCP/HTTP.
- No mandatory cloud LLM API dependency during gameplay (must run 100% offline with sub-second latency on Steam Deck CPU).
- No redistribution of Mega Crit copyrighted art, sound, or game assemblies.

---

## 2. System Architecture

```mermaid
flowchart TB
    subgraph Game["《杀戮尖塔2》进程 (Windows / SteamOS Linux 原生)"]
        STS2["Godot 4.5 + .NET 9 (sts2.dll)"]
        MOD["SpireMentor.dll (单 DLL 跨平台 C# Mod)\n• SimStateExtractor: 完整对象态提取\n• SimAutoSlayer / SimAdvisorAutoplay: 自动代打执行\n• SimHud / SimToolbar: 游戏内中文 HUD + 手柄友好控制"]
        STS2 <--> MOD
    end

    subgraph Runtime["本地纯原生 Rust 推理后端 (SimAdvisor/ 零 Python · 零 GPU)"]
        BIN["SimAdvisor.exe (Win) / SimAdvisor-linux-x64 (SteamOS)\n通过 127.0.0.1:9002 NDJSON TCP 通信"]
        INST["Instinct 端到端策略/价值网络 (.e2ew)\n• ironclad_e2e_d9000 (81.4% A10 专精)\n• allchar_e2e_d4500 (战士/猎手/亡灵等)\n• fool_e2e_d850 (愚者，可在 GPU PC 上针对 v0.114 微调)"]
        SEARCH["MCTS 机会节点战斗搜索 + ONNX PPO 兜底\n• 辅助验证高风险斩杀/保血\n• 提供可量化 HP 期望与胜率对比"]
        REASON["结构化中文归因增强层 (自研增值)\n输出 Top-1 vs Top-2: Δ通关率 / 预期掉血差 / 斩杀与关键收益摘要"]
        BIN --> INST
        BIN --> SEARCH
        INST --> REASON
        SEARCH --> REASON
    end

    subgraph Offline["离线评测与强化管线 (仅在独显 GPU PC 上按需运行)"]
        RS["sts2-rs 无头引擎 (~60k 场战斗/秒/核)"]
        TRAIN["PPO 微调/评测管线 (sts2-pycli + .pt 权重)"]
        RS <--> TRAIN
        TRAIN -->|"导出 ~21 MB .e2ew"| INST
    end

    MOD <-->|"TCP 127.0.0.1:9002\n(PROTOCOL.md v5.4)"| BIN
```

### Component Boundaries & Responsibilities

| Component | Owner / Origin | Owns | Explicitly Must Not Own |
| :--- | :--- | :--- | :--- |
| `sts2-rs` (`sts2-core`, `sts2-content`, `sts2-mcts`, `sts2-e2e`, `sts2-advisor`, `sim-advisor`) | Upstream MIT (`spire-mentor`) + our targeted patches | Headless rules engine, Instinct inference, MCTS search, structured advice generation, native binary packaging | Any Godot UI rendering, Python runtime dependency at inference time |
| `spire-mentor-mod` (`SpireMentor.dll`) | Upstream MIT (`spire-mentor`) + our UX/gamepad/reasoning patches | Reading live STS2 objects, TCP server, in-game Godot CanvasLayer HUD, Advisor/Autopilot control, Steam Deck gamepad/1280×800 UI | Heavy ML/MCTS computation on the Godot main thread |
| `sts2-pycli` (dev & GPU training only) | Upstream MIT (`spire-mentor`) | Parity oracle tests, PPO fine-tuning against `sts2-rs`, weight export (`.pt` → `.e2ew`), staging/packaging scripts | End-user runtime on Steam Deck or target PC |

---

## 3. Verified Upstream Capabilities vs. Custom Engineering Delta

### Already Provided by Upstream `spire-mentor` (MIT, commit `7d6d9e9`)
- Single-DLL `.NET 9` mod covering `v0.111.1`, `v0.113.0`, and `v0.114.0`.
- Pure-Rust native `SimAdvisor` binary (`SimAdvisor.exe` + `SimAdvisor-linux-x64` auto-launch via `AdvisorChild.cs` & `SimAdvisorProcess.cs`).
- Simplified Chinese UI & card/relic/enemy localization (`ZhText.*.cs`, `localization_zhs/*.json.gz`).
- Advisor mode (`Hints` / `Coach`), Autopilot (`F6` single-step, `F7` full autoplay, `Shift+F7` autobattle), Turn/Room Rewind (`Ctrl+Z`).
- Pretrained MIT `.e2ew` weights (`weights-2026-11-23`): `allchar_e2e_d4500_ema0999.e2ew`, `fool_e2e_d850_ema0996.e2ew`, `ironclad_e2e_d9000_ema0999.e2ew`.

### Our Custom Value-Add Roadmap (What We Build/Optimize on GPU PC — `DEC-05` Confirmed)
1. **Upgrade A — Embedded Win Probe & Quantitative Chinese Reasoning:**
   - Verified that all 3 upstream `.e2ew` releases ship with `probe: None`. Fit `ppo.e2e.probe` (`P(Win)`, `P(Fight)`, `hp_loss` quantiles `q10–q90`) using 13600KF (20T) + RTX 4070 Ti from the `.pt` checkpoints and embed via `export_wb weights --probe` into `.e2ew` (zero runtime overhead on laptop & Steam Deck).
   - Enhance pre-decision Chinese advice rows in `sts2-advisor` + `SimHud.cs` to surface comparative `Δ胜率`, `Δ预期掉血`, and lethal/survival rationale comparing Top-1 vs Top-2 across combat, card rewards, map routes, shops, and events.
2. **Upgrade B — Dual-Tier Engine (Fast Handheld Tier vs. PC Deep Lookahead Tier):**
   - Keep pure Instinct (+ Win Probe) as the <20 ms default tier (laptop/Steam Deck friendly).
   - Add a toggleable **PC Deep Advisor** tier leveraging 12–16 CPU threads on close-margin or high-stakes decisions (Top-1/Top-2 close, elites/bosses, critical card/route forks) via Instinct-guided multi-rollout / high-budget MCTS verification to push live PC win rate beyond single-step greedy Instinct.
3. **Upgrade C — Win-Rate Maximization & RTX 4070 Ti Fine-Tuning (`v0.114.0`):**
   - Evaluate and wire `ironclad_e2e_d9000_ema0999.e2ew` (81.4% A10 specialist; verified identical `schema/vocab/prior` hashes to `allchar`, checking `ooc-potion` parity first).
   - Run quantitative headless A0 & A10 baselines across all 4 target characters (`Ironclad`, `Silent`, `Necrobinder`, `The Fool`) on `v0.114.0` rules.
   - Fine-tune `.pt` checkpoints on RTX 4070 Ti (12 GB) — prioritizing native **`v0.114.0` The Fool** (closing `v0.113.0` unseen-card gaps) and **Necrobinder** (52.8% A10 baseline) — exporting new `.e2ew` only when strictly outperforming baseline on held-out seeds.
4. **PC Acceptance Packaging & Conflict-Free Install:**
   - Produce a self-contained portable release folder/zip (`mods/SpireMentor/` + `SimAdvisor.exe` + probed/fine-tuned `.e2ew` weights + `localization_zhs`) requiring zero Python/Rust/SDK on the play machine.
   - Include a preflight script that detects duplicate legacy local `BaseLib` files shadowing Steam Workshop's `BaseLib >= 3.4.7`.
5. **Native SteamOS Linux & Steam Deck Gamepad UX (Phase 4):**
   - Build `SimAdvisor-linux-x64` targeting a conservative glibc (<= 2.35, e.g., Ubuntu 22.04 container or `cargo-zigbuild`) or musl so it runs cleanly on SteamOS 3.x without `GLIBC_2.43 not found` errors.
   - Add gamepad/controller bindings (`InputEventJoypadButton` chord or touch/focus-navigable compact badge menu) in `SimHotkeys.cs` / `SimToolbar.cs` so Advisor/Hints/Coach/Autoplay/Autobattle/Single-Step toggle without `F1–F10`, and tune HUD layout for 1280×800 handheld readability.

---

## 4. Phased Implementation Plan

| Phase | Machine | Objective & Deliverables | Exit Criteria |
| :--- | :--- | :--- | :--- |
| **Phase 1: GPU PC Build & Baseline** | GPU Windows PC (RTX 4070 Ti / i5-13600KF) | Install/verify Rust 1.99.1 + VS Build Tools + .NET 9 SDK + `uv`; build `SimAdvisor.exe` & `SpireMentor.dll`; run `SimAdvisor.exe --smoke`; run `cargo nextest`; benchmark all 4 characters in `sts2-rs` on `v0.114.0`. | `SimAdvisor.exe --smoke` exits 0; `SpireMentor.dll` + native `SimAdvisor.exe` deployed to local STS2 `v0.114.0`; baseline A0/A10 win-rate table recorded for all 4 characters. |
| **Phase 2: Live PC Acceptance (Advisor + Autopilot)** | GPU Windows PC | Live-test Advisor (Hints/Coach) + Autopilot (`F6`/`F7`/`Shift+F7`) across Ironclad, Silent, Necrobinder, The Fool on `v0.114.0`; wire `ironclad_e2e_d9000` specialist if verified superior & safe. | Complete at least 1 real-game run toggling Advisor ↔ Autopilot without crashes, stalls, or illegal move loops; user signs off PC core workflow. |
| **Phase 3: Confirmed Upgrades (A + B + C)** | GPU Windows PC | **A:** Fit & embed Win Probe (`P(Win)`, `P(Fight)`, `hp_loss` quantiles) into `.e2ew` + pre-decision Chinese comparative reasoning (`Δ胜率`, `Δ预期掉血`). **B:** Dual-tier Fast / PC Deep Lookahead (12–16T) advisor mode. **C:** RTX 4070 Ti fine-tuning of `v0.114.0` Fool + Necrobinder with held-out seed validation. Package self-contained PC zip. | Probed `.e2ew` passes `--smoke`; Chinese reasoning <500 ms (fast) / bounded (deep); fine-tuned `.e2ew` strictly beats baseline on sealed seed panel; packaged PC zip built. |
| **Phase 4: Laptop Verification & SteamOS Linux Port** | Laptop PC → Steam Deck | Verify packaged Windows zip on no-GPU Ryzen 7 5800H laptop (clean old `mods/BaseLib v3.1.8` shadow first); compile glibc-safe `SimAdvisor-linux-x64`; add gamepad/1280×800 HUD controls; package unified Win+Linux zip and verify on native SteamOS Linux. | Both Windows PCs and native SteamOS Linux Steam Deck auto-launch `SimAdvisor`, render readable Chinese HUD, and operate Advisor + Autopilot with mouse/keyboard or gamepad. |
