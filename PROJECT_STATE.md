# PROJECT_STATE.md — STS2-AI-Advisor

- **Project:** STS2-AI-Advisor (*Slay the Spire 2* `v0.115.0+` Unified AI Advisor & Auto-Play Mod)
- **Repository:** `yuxixi311/STS2-AI-Advisor`
- **Unified Base (v2.0.0+):** MIT `YuuLuo/spirenet` (`SpireNet v2.2` + `SpireAdvisor`) — supersedes legacy pure-Rust `tfriedel/spire-mentor` (`DEC-13`)
- **Current Release:** **`v2.0.0-unified`** / **v2.0.1 build `2026.12.20.2`** (`model_version: v2-std6+dread1-fp16`, `game_version: v0.115.0`)
- **Active Branch:** `dread-mode` (`version_v2.json` live auto-update manifest)

## Verified Dual-Mode `fp16` Active Weights (8 models = `304.0 MiB` Full zip, `0/360` Top-1 flips)
- **Standard Mode A0–A10 (`SpireNet v2.2`, v0.114 avg `91.83%`, `<UNK>` forward-compat on `v0.115.0+`):**
  - [x] `DEFECT-std-v22-s48d12-fp16-ema.pt` (`56.0 MB`)
  - [x] `IRONCLAD-std-v22-s49r4-fp16-ema.pt` (`41.1 MB`)
  - [x] `REGENT-std-v22-s58r4-fp16-ema.pt` (`40.9 MB`)
  - [x] `SILENT-std-v22-s59r4-fp16-ema.pt` (`41.0 MB`)
  - [x] `FOOL-std-v22-s44fr4-fp16-ema.pt` (`41.0 MB`)
  - [x] `NECROBINDER-std-v22-s50r4-fp16-ema.pt` (`41.0 MB`)
- **Dread Mode A10 (`v0.115.0`, Normal Runs Only, 100% `ACT_DOMINION` Verified):**
  - [x] **DEFECT:** `92/200 = 46.0%` (`fl=39.7`, `dec=713.4`) — v2.2 auto-fallback (pending `dread-v2` fine-tune)
  - [x] **IRONCLAD:** `90/200 = 45.0%` (`fl=39.2`, `dec=596.9`) — v2.2 auto-fallback (pending `dread-v2` fine-tune)
  - [x] **REGENT:** `79/200 = 39.5%` (`fl=37.1`, `dec=673.3`) — v2.2 auto-fallback (pending `dread-v2` fine-tune)
  - [x] **SILENT:** `78/200 = 39.0%` (`fl=37.6`, `dec=742.0`) — v2.2 auto-fallback (pending `dread-v2` fine-tune)
  - [x] **FOOL (promoted `FOOL-dread-v1-r2it0035-fp16-ema.pt`):** **`89/300 = 29.7%`** (`fl=36.8`, `+4.33pp` vs `76/300` base; `FOOL r3` `macro_micro GAE` training active on RTX 4070 Ti)
  - [x] **NECROBINDER (promoted `NECROBINDER-dread-v1-r3it0042-fp16-ema.pt`):** **`86/300 = 28.7%`** (`fl=33.5`, **`+3.00pp`** vs `77/300` base, replicated on both `0..199` and blind `200..299`!)
  - **6-role fixed cyclic rightward rotation** (`IRONCLAD → SILENT → REGENT → NECROBINDER → DEFECT → FOOL`): streak prob **`0.2712%` (`1 / 368.7`)**; fewest runs = start **NECROBINDER** (`546.5`), fastest time = start **FOOL** (`321.5k` dec).

## Verified Milestones
- [x] Unified `SpireAdvisor v2.0.0` C# mod built against real `v0.115.0` `sts2.publicized.dll` (`0 Warning, 0 Error`), porting Co-op 2–4P, GameSpeed (`0.5x–8x` + `NHitStop` + Auto-1x reset), `VfxCap`, Combat-Only Autobattle (`Shift+F10`), Crystal Sphere `3×3` Gold / `1×1` Cyan frames, Steam Deck `L3` chords, and Win/SteamOS `SelfUpdater`
- [x] Full automated verification passed: C# `AdvisorUnitTests` (`29/29`), Python `server/tests` (`50/50`), live `SpireHost` CPU dual-mode (`Standard` + `Dread`) & `2P Co-op` E2E (`100%`), POSIX-slash zip hygiene audit (`ModOnly 1.4 MiB`, `fp16-Full 304.0 MiB`)
- [x] Published GitHub Release **`v2.0.0-unified`** (`Latest`) with `version_v2.json`, `SHA256SUMS-v2.0.0.txt`, `install_windows.ps1`, and `install_steamos.sh`
- [ ] Complete background `dread-v2` GPU training wave (`FOOL r3` running -> `SILENT`, `REGENT`, `IRONCLAD`, `DEFECT` via `macro_micro GAE + shaping=0.05 + Act 2/3 PLR`) and push verified gains via `version_v2.json` one-click update
- [ ] Live in-game smoke acceptance of unified `v2.0.0` on PC & Steam Deck (Co-op, Crystal 3×3/1×1, Auto-1x reset, Gaming Mode updater)
