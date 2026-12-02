# PROJECT_STATE.md — STS2-AI-Advisor

- **Project:** STS2-AI-Advisor (*Slay the Spire 2* `v0.114.0` AI Coach & Autopilot Mod)
- **Repository:** `yuxixi311/STS2-AI-Advisor`
- **Upstream Base:** `tfriedel/spire-mentor` @ `7d6d9e97d5a21e307c4afcd0b2d3eca1c4fecbbb`
- **Current Release:** `v0.114.0-release`
- **Current Phase:** Phase 4 Complete (Training Targets Met -> PC Release Published -> SteamOS Native Build & Gamepad Adaptation Ready for Live Deck Testing)

## Verified Milestones
- [x] **Ironclad (`v0.114.0` A10):** `76.3%` (229/300; `78.0%` / 250), `A0 98%`, `A5 97%`, `A8 96%`, `A9 83%`, `+probe`
- [x] **Silent (`v0.114.0` A10):** `63.3%` paired (190/300 vs 62.0%; `64.7%` / 340), `A0 94.4%`, `A5–A8 96.7%`, `A9 75.6%`, `+probe`
- [x] **Necrobinder (`v0.114.0` A10):** `61.0%` paired (183/300 vs 54.3%, `+6.7pp`; `58.6%` / 350), `A0 99%`, `A3/A7 98%`, `A5 96%`, `A8 88%`, `A9 67%`, `+probe` (`hp_mae_q50=3.38`)
- [x] **The Fool (`v0.114.0` A10):** `27.3%` paired (82/300 vs 23.3%, `+4.0pp`), `A0 93.3%`, `A8 73.3%`, `+probe` (further training closed per user)
- [x] **Danger-Triggered PC Survival Search (`deep_search.rs`):** Clippy 0 warnings, 305/305 nextest pass, 0 regression (198/300 vs 198/300)
- [x] **Steam Deck Gamepad (`SimGamepad.cs`) & 1280×800 Clamp (`SimHelp.cs`):** Built cleanly into `SpireMentor.dll` (0 errors)
- [x] **Portable Windows Package (`STS2-AI-Advisor-v0.114.0-win64.zip`):** Built (143.1 MB), local deploy & `--smoke` verified
- [x] **SteamOS CI Workflow (`.github/workflows/build-steamos.yml`):** `ubuntu-22.04` (`glibc 2.35`), builds + smoke-tests `SimAdvisor-linux-x64` and dual-mode `STS2-AI-Advisor-v0.114.0-steamos.zip`
- [x] **Universal Install Prompt (`PORTABLE_INSTALL_PROMPT.md`):** Ready for any Windows PC or Steam Deck Antigravity session
