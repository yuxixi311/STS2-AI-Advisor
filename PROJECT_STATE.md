# PROJECT_STATE.md — STS2-AI-Advisor

- **Project:** STS2-AI-Advisor (*Slay the Spire 2* `v0.115.0+` Unified AI Advisor & Auto-Play Mod)
- **Repository:** `yuxixi311/STS2-AI-Advisor`
- **Unified Base (v2.0.0+):** MIT `YuuLuo/spirenet` (`SpireNet v2.2` + `SpireAdvisor`) — supersedes legacy pure-Rust `tfriedel/spire-mentor` (`DEC-13`)
- **Current Release:** **`v2.0.0-unified`** / **v2.0.17 build `2026.12.22.7`** (`model_version: v2-std6+dread3-fp16`, `game_version: v0.115.0`)
- **Active Branch:** `dread-mode` (`version_v2.json` live auto-update manifest)

## Verified Dual-Mode `fp16` Active Weights (9 models = `~345 MiB` Full zip, lossless `2D fp16 + 1D fp32`)
- **Standard Mode A0–A10 (`SpireNet v2.2`, v0.114 avg `91.83%`, `<UNK>` forward-compat on `v0.115.0+`):**
  - [x] `DEFECT-std-v22-s48d12-fp16-ema.pt` (`56.0 MB`)
  - [x] `IRONCLAD-std-v22-s49r4-fp16-ema.pt` (`41.1 MB`)
  - [x] `REGENT-std-v22-s58r4-fp16-ema.pt` (`40.9 MB`)
  - [x] `SILENT-std-v22-s59r4-fp16-ema.pt` (`41.0 MB`)
  - [x] `FOOL-std-v22-s44fr4-fp16-ema.pt` (`41.0 MB`)
  - [x] `NECROBINDER-std-v22-s50r4-fp16-ema.pt` (`41.0 MB`)
- **Dread Mode A10 (`v0.115.0`, Normal Runs Only, 100% `ACT_DOMINION` Verified, Full 6-Role Wave Complete):**
  - [x] **DEFECT:** `92/200 = 46.0%` (`fl=39.7`, `dec=713.4`) — v2.2 auto-fallback (r1 it0042 `84/200`, not promoted)
  - [x] **IRONCLAD:** `90/200 = 45.0%` (`fl=39.2`, `dec=596.9`) — v2.2 auto-fallback (r1 it0042 `85/200`, not promoted)
  - [x] **SILENT (promoted `SILENT-dread-v2-r2it0042-fp16-ema.pt`, `41.0 MB`):** **`120/300 = 40.0%`** (`fl=37.6`, `dec=747.1`, **`+3.33pp` / `+10` wins** vs `110/300` base: `+5` on `0..199` and `+5` on blind `200..299`!)
  - [x] **REGENT:** `118/300 = 39.3%` (`fl=37.1`, `dec=670.0`) — v2.2 auto-fallback (r1 it0042 `118/300` exact tie across `0..299`, not promoted)
  - [x] **FOOL (promoted `FOOL-dread-v1-r2it0035-fp16-ema.pt`, `41.0 MB`):** **`89/300 = 29.7%`** (`fl=36.8`, `dec=543.6`, **`+4.33pp`** vs `76/300` base)
  - [x] **NECROBINDER (promoted `NECROBINDER-dread-v1-r3it0042-fp16-ema.pt`, `41.0 MB`):** **`86/300 = 28.7%`** (`fl=33.5`, `dec=626.7`, **`+3.00pp`** vs `77/300` base, replicated on both `0..199` and blind `200..299`!)
  - **6-role fixed cyclic rightward rotation** (`IRONCLAD → SILENT → REGENT → NECROBINDER → DEFECT → FOOL`): streak prob **`0.2770%` (`1 / 361.0`)** (`+42.7%` vs matched v2.2 zero-shot `1 / 515.1`); fewest runs = start **NECROBINDER** (`535.2`), fastest time = start **FOOL** (`315.4k` dec).

## Verified Milestones
- [x] Unified `SpireAdvisor v2.0.0–v2.0.17` C# mod built against real `v0.115.0` `sts2.publicized.dll` (`0 Warning, 0 Error`), including Co-op 2–4P multi-seat `RunContext` (`v2.0.9`), GameSpeed (`0.5x–8x` + `NHitStop` + Auto-1x reset), `VfxCap`, Combat-Only Autobattle (`Shift+F10`), Crystal Sphere `3×3` Gold / `1×1` Cyan frames, tilted hand-fan OBB bright-gold frames (`v2.0.5`), startup/runtime speedups (`v2.0.4` + `v2.0.11` + `v2.0.14`–`v2.0.16`: coarse canonical CUDA `GraphRunner` + `.fits()` reuse + 24-slot graph cache + idle 4-graph background pre-warm cutting 18-step multi-room captures from `17/18 -> 1/18` and steady latency to `20.9 ms`, 1× packed WDDM D2H readback, non-blocking `op='map_route'`, GPU simultaneous joint / CPU strategy-first + 0 ms explain pipeline, 20 ms transition fast-scan), Steam Deck main-menu focus hygiene (`v2.0.4`), Steam Input `L3` chords + zero-mouse `L3+LT` quick update (`v2.0.6` / `v2.0.10`), live co-op vote progress & EndTurn ally-wait/early-wakeup (`v2.0.11`), enriched 12-dimension neural counterfactual Win-Rate Breakdown popup (hover-auto-hide / click-to-pin / re-click or `L3+B` close, Enemy Intent/Powers, Block, Max Energy, Defect Orbs, Regent Stars, Co-op Ally HP, localized enchantments, top run-snapshot strip, color-coded category tags, bottom category impact rollup, 30 GPU / 20 CPU candidates, `v2.0.12–v2.0.17`), parallel cache-busted atomic `SelfUpdater` (`v2.0.7`), and 3-role Dread specialist weights (`v2.0.8`)
- [x] Full automated verification passed: C# `AdvisorUnitTests` (`108/108`), Python `server/tests` (`74/74`, 8 skipped), live `SpireHost` CPU dual-mode (`Standard` + `Dread`) & `2P Co-op` E2E (`100%`), POSIX-slash zip hygiene audit
- [x] Completed full 6-role Dread A10 GPU training + 200/300-seed paired & blind verification wave; promoted all 3 verified winners (`FOOL`, `NECROBINDER`, `SILENT`) into `v2-std6+dread3-fp16`
- [x] Published GitHub Release **`v2.0.0-unified`** (`Latest`, `v2.0.17 build 2026.12.22.7`) with `version_v2.json`, `SHA256SUMS-v2.0.0.txt`, `install_windows.ps1`, and `install_steamos.sh`
