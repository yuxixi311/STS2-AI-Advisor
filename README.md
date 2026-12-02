# STS2-AI-Advisor (`v0.114.0`)

面向 **《杀戮尖塔 2》（Slay the Spire 2 `public-beta` `v0.114.0`）** 的本地零依赖 AI 实时参谋（Advisor）与全自动代打（Autopilot）Mod，基于 MIT 开源项目 [`tfriedel/spire-mentor`](https://github.com/tfriedel/spire-mentor) (`7d6d9e9`) 深度微调与扩展，支持 **Windows PC（零 GPU / 零 Python）** 与 **SteamOS / Steam Deck（原生 Linux x64 + 手柄 `L3` 组合键）**。

---

## 核心战绩（`v0.114.0` 独立测试集实测）

| 角色 | 部署模型（全部内置 `+probe` 胜率探针） | A0 | A3 | A5 | A7 | A8 | A9 | **A10（双 Boss，300 种子严格配对）** | 相对上游基线提升 |
| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **铁甲战士 (Ironclad)** | `allchar_e2e_d4500_ema0999.e2ew` | 98.0% | 96.0% | 97.0% | 96.0% | 96.0% | 83.0% | **76.3%** (229/300；250 种子 78.0%) | 基线最优（胜过 `d9000` +3.6pp） |
| **静默猎手 (Silent)** | `silent_v0114.e2ew` | 94.4% | 94.4% | 96.7% | 96.7% | 96.7% | 75.6% | **63.3%** (190/300；全量 340 种子 **64.7%**) | **+1.3pp** (vs 62.0%) |
| **亡灵契约师 (Necrobinder)** | `necro_v0114.e2ew` (`r3 59.2M`) | 99.0% | 98.0% | 96.0% | 98.0% | 88.0% | 67.0% | **61.0%** (183/300；含额外 50 尾种子 58.6%) | **+6.7pp** (vs 54.3%) |
| **愚者 (The Fool)** | `fool_v0114.e2ew` | 93.3% | 90.8% | 84.2% | 80.8% | 73.3% | 44.2% | **27.3%** (82/300；全量 420 种子 26.7%) | **+4.0pp** (vs 23.3%) |

---

## 核心增强功能

1. **全难度校准胜率探针（Multi-Ascension Win Probes `e2e-probe/1`）：** 全部 5 个 `.e2ew` 权重内置 GPU 校准探针，中文 HUD 实时零延迟给出 `整局胜率 P(Win)`、`本战存活率 P(Fight)` 与 `预期掉血`（`hp_mae = 3.38–6.08 HP`）。
2. **濒危触发战斗存活深搜（`deep_search.rs`）：** 多核 PC（>= 12 逻辑核）自动启用，仅当 `P(Fight) < 0.85` 时并行 rollout 校验致命斩杀与保命路线（98% 常规回合 0 ms 零开销，300 种子验证零回归），并提供中文对比理由（`Δ胜率` / `Δ存活率`）。
3. **Steam Deck / 手柄适配（`SimGamepad.cs` & 1280×800 HUD）：** 单一跨平台 `SpireMentor.dll` 内置 `L3` 组合键与 1280×800 面板防遮挡；原生 `SimAdvisor-linux-x64` 由 GitHub Actions `ubuntu-22.04`（`glibc 2.35` 门禁）自动编译并冒烟测试。

---

## 一键安装

### 方式 A：通过 Antigravity 自动安装 & 适配（推荐）
直接复制 [`PORTABLE_INSTALL_PROMPT.md`](PORTABLE_INSTALL_PROMPT.md) 中的 Prompt 到任意一台已安装 STS2 的 Windows 电脑或 Steam Deck 上的 Antigravity，即可全自动完成拉取、安装、`BaseLib` 遮蔽排雷、`--smoke` 冒烟验证及后续 SteamOS 适配。

### 方式 B：命令行一键安装
- **前置依赖：** 在 Steam 创意工坊订阅 **`BaseLib` (>= 3.4.7)**。
- **Windows PC：**
  ```powershell
  powershell -ExecutionPolicy Bypass -File scripts\install_pc.ps1
  ```
- **SteamOS / Steam Deck / Linux：**
  ```bash
  bash scripts/install_steamos.sh
  ```

---

## 游戏内操作

- **键盘快捷键：** `F1` 帮助 | `F8` 开关 AI 参谋 | `F6` AI 代打一步 | `F7` 自动代打整局 | `F9` 自动打完本场战斗 | `F2` 开关 HUD | `F3/F4` 调速 | `F5` 临时隐藏面板 | `Backspace` 悔步
- **手柄 / Steam Deck（按住左摇杆 `L3` + 按键）：**
  `L3 + Y` 开关 AI 参谋 | `L3 + A` 代打一步 | `L3 + X` 自动代打 | `L3 + B` 自动战斗 | `L3 + LB/RB` 调速 | `L3 + 十字键上/下/左/右` HUD/全部隐藏/悔步/临时隐藏 | `L3 + Menu` 帮助

---

## 仓库结构

- `patches/` — 基于 `tfriedel/spire-mentor@7d6d9e9` 的精简补丁（`spire-mentor-v0114.patch`）与新增源文件（`SimGamepad.cs`、`deep_search.rs`）。
- `scripts/` — `apply_patches.py`（复现上游代码）、`build_release_zip.ps1`（打 Windows 便携包）、`install_pc.ps1`、`install_steamos.sh`。
- `.github/workflows/build-steamos.yml` — `ubuntu-22.04` (`glibc 2.35`) 原生 Linux `SimAdvisor-linux-x64` 构建、冒烟与 Release 上传流水线。
- `tools/` — 本地 GPU 训练启动器（`launch_e2e_train.py`）、GPU 探针拟合（`fit_probe_gpu.py`）、Rust 评测/采样工具（`e2e-bench`、`probe-collect`）。
- `docs/` — 架构文档与各阶段完整实测数据。

> **免责与版权说明：** 本仓库与 Release 仅包含 MIT 协议源码与自研模拟器训练的模型权重，不含任何 Mega Crit 版权文件。*Slay the Spire 2* 版权归 Mega Crit 所有。
