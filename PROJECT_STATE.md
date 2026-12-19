# PROJECT_STATE.md — STS2-AI-Advisor

- **Project:** STS2-AI-Advisor (*Slay the Spire 2* `v0.115.0+` AI Coach & Autopilot Mod)
- **Repository:** `yuxixi311/STS2-AI-Advisor`
- **Upstream Base:** `tfriedel/spire-mentor` @ `7d6d9e97d5a21e307c4afcd0b2d3eca1c4fecbbb`
- **Current Release:** `v0.114.0-release` / **build `2026.12.15.2`** (`model_version: v0115-d11k+ic114+fl115`, `game_version: v0.115.0+`, commit `deb9050`)
- **Current Phase:** Build `2026.12.15.2` CI-verified & locally deployed; pending live in-game validation of Co-op Strategy 2A, Wuppy overblock guard, and SteamOS / no-GPU laptop rollout.

## Verified Active Models (`v0.115.0`, all with calibrated `A0/A5/A10` `+probe`)
- [x] **Ironclad (`ironclad_v0114.e2ew`):** A0 `98.5%`, A5 `97.0%`, A8 `98.0%`, **A10 `77.3%`** (309/400)
- [x] **Defect (`allchar_e2e_d11000_ema0999.e2ew`):** A0 `100.0%`, A5 `98.9%`, **A10 `74.8%`** (217/290)
- [x] **Regent (`allchar_e2e_d11000_ema0999.e2ew`):** A0 `98.9%`, A5 `98.9%`, **A10 `67.6%`** (196/290; paired 200-seed `72.0%`)
- [x] **Silent (`allchar_e2e_d11000_ema0999.e2ew`):** A0 `100.0%`, A5 `97.8%`, **A10 `66.2%`** (192/290; paired 200-seed `66.5%`)
- [x] **Necrobinder (`allchar_e2e_d11000_ema0999.e2ew`):** A0 `100.0%`, A5 `97.8%`, **A10 `56.7%`** (278/490; paired 400-seed `57.8%`)
- [x] **The Fool (`fool_v0115.e2ew` from upstream `v0115_d330`):** A0 `99.0%`, A5 `99.0%`, **A10 `56.0%`** (224/400)

## Verified Milestones
- [x] Native `v0.115.0` mechanics port + advisor fixes (`Action 104/105`, dry `FORGOTTEN_RITUAL`, Act 2 Thieving Hopper, Wax melt order, Clone win-route rules, Osty guard) (`598e3a3`, `66002aa`)
- [x] Forward-compatible game version unlock (`v0.115.0+` fallback in Rust/C#/Python) (`ad2980f`)
- [x] Upstream MIT `allchar_d11000` + `fool_v0115_d330` adoption + local GPU `+probe` calibration (`851e7b9`, Win64 `125 MB` / SteamOS `141 MB`)
- [x] Co-op Strategy 2A overhaul (MCTS time caps + live cancel + 3-tier fallback + C# anti-flicker + `v0.115` Fool synergies + `AnyAlly` targeter) & Wuppy overblock guard (`d67e549`)
- [x] Dual-OS CI Run `49353624419` (`build 2026.12.15.2`, `deb9050`) green & deployed to `D:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\SpireMentor\`
- [ ] Live in-game verification: Co-op (2–4p), Wuppy combat turns, Steam Deck 1280×800 & no-GPU laptop auto-update
