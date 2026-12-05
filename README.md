# STS2-AI-Advisor (`v0.114.0`)

> **Zero-Python, Zero-GPU Real-Time AI Coach & Autopilot Mod for *Slay the Spire 2* (`v0.114.0` public-beta) — Windows PC & SteamOS / Steam Deck, Solo & Co-op Multiplayer.**

面向 **《杀戮尖塔 2》（Slay the Spire 2 `public-beta` `v0.114.0`）** 的本地零依赖 AI 实时策略参谋（Advisor）与自动代打（Autopilot）Mod。基于 MIT 开源项目 [`tfriedel/spire-mentor`](https://github.com/tfriedel/spire-mentor)（pinned commit `7d6d9e9`）深度训练与二次开发，开箱即用：

- **无需 Python、无需显卡（GPU）**：纯原生 Rust 推理引擎（Windows `SimAdvisor.exe` / SteamOS `SimAdvisor-linux-x64`），普通轻薄本与 Steam Deck 均可在本地流畅运行。
- **单人 / 多人联机全自动切换**：无需手动切模式，进入单人局自动走高胜率端到端神经网络 + 濒危深搜；进入多人联机自动切联机协同 MCTS，并实时监控队友状态、手牌配合与致命伤害。
- **中 / 英文双语界面 & 全手柄支持**：完整中文化提示面板、牌面金框指引与 Steam Deck `L3` 组合键。

---

## 核心特性

1. **高胜率 `v0.114.0` 专精模型 + 全难度校准胜率探针（`+probe`）**
   - 全部 5 套 `.e2ew` 权重内置校准胜率探针（`e2e-probe/1`），HUD 实时零延迟给出 **整局胜率 `P(Win)`**、**本战存活率 `P(Fight)`** 与 **预期掉血**。
   - **愚者（The Fool）深度专精模型**：A10 严格配对胜率提升至 **43.3%**（130/300，相对 v0.113 基线 **+20.0pp**），并修复实时箭矢/重箭（Impaled）状态同步，杜绝无箭空射推荐。
2. **游戏内自动更新提醒与一键自更新**
   - 启动游戏自动后台静默检查更新（离线/弱网 6 秒超时零阻塞），有新版本或新 AI 模型时右上角徽章旁自动亮起 **`⬆ 有新版本`** 按钮（也可在 `更多 › 面板 ▾ › 检查更新` 随时触发）。
   - 点开即可查看中/英文更新说明并**一键下载更新**：自动显示下载进度、校验 SHA-256、保留 `SpireMentor.conf` 配置；Windows 自动关闭并经 Steam 重启完成替换，Steam Deck 甚至可在**游戏模式内原地安装**，无需切桌面模式或再去 GitHub 找链接。
3. **多人联机模式（Co-op）无缝支持**
   - 自动识别房间人数并在单人/联机引擎间无缝切换，所有快捷键保持不变。
   - HUD 提供精炼联机短标签：`联机 · 队友行动中`、`等铁甲战士「痛击」(先易伤再打)`、`铁甲战士 致死 -18 (15/80)`。
   - 支持联机共享宝箱遗物推荐与选牌协同。
4. **全场景精细化指引（不再漏推荐）**
   - **战后奖励满栏药水替换**：无需拿完卡牌或金币即可立即看到药水替换建议并在顶部药水栏高亮目标槽位，手动跳过选牌后依然稳定显示。
   - **水晶球事件（Crystal Sphere）**：明确给出工具选择（`大格(3×3)` 或 `小格(1×1)`）与目标坐标，并在 11×11 格子上直接用金框高亮目标格。
   - **开局换牌 & 抽/弃牌堆拿牌全覆盖**：支持赌博筹码多张换牌完整高亮；内置无镜像即时重建兜底，彻底修复开局选牌与 `Wah Ki+` / 全息影像 / 头槌 / 搜寻等抽弃牌堆检索偶发无推荐的问题。
   - **濒危触发战斗存活深搜**：高核 PC（>= 12 逻辑核）仅在 `P(Fight) < 0.85` 时自动启动并行 rollout 校验斩杀与保命线，常规回合 0 ms 零延迟。
5. **Steam Deck / SteamOS 掌机专属优化**
   - 原生 Linux `x86_64` 二进制（`ubuntu-22.04` / `glibc 2.35` 自动构建与冒烟验证）+ 1280×800 防遮挡 HUD + `L3` 手柄组合键。
   - 掌机联机自动降级进程优先级（`BelowNormal`）、队友连打 0.75s 防抖合并、结束回合跳过重算、自适应 2 线程低负载模拟——流畅不掉帧，且**完全不影响桌面 PC 的满血棋力**。

---

## 模型实测胜率（`v0.114.0` 独立测试集）

| 角色 | 部署模型（均含 `+probe` 胜率探针） | A0 | A5 | **A10（双 Boss，300 种子严格配对）** | 相对上游基线提升 |
| :--- | :--- | ---: | ---: | ---: | ---: |
| **铁甲战士 (Ironclad)** | `allchar_e2e_d4500_ema0999.e2ew` | 98.0% | 97.0% | **76.3%** (229/300) | 基线最优 |
| **静默猎手 (Silent)** | `silent_v0114.e2ew` | 94.4% | 96.7% | **63.3%** (190/300；340 种子 **64.7%**) | **+1.3pp** (vs 62.0%) |
| **亡灵契约师 (Necrobinder)** | `necro_v0114.e2ew` | 99.0% | 96.0% | **61.0%** (183/300) | **+6.7pp** (vs 54.3%) |
| **愚者 (The Fool)** | `fool_v0114.e2ew` | 96.8% | 94.8% | **43.3%** (130/300) | **+20.0pp** (vs v0.113 23.3%) |
| **故障机器人 / 摄政王** | `allchar_e2e_d4500_ema0999.e2ew` | — | — | 全流程直觉网络 + 战斗 MCTS 支持 | 完整支持 |

---

## 快速安装

> **前置依赖（必装）：**
> 1. 在 Steam 创意工坊订阅 **`BaseLib` (>= 3.4.7)**。
> 2. 推荐在 Steam 属性 → 测试版 中切换到 **`public-beta`（`v0.114.0`）**（同时兼容 `v0.113.0` / `v0.111.1`）。
> 3. 安装或更新前请先**关闭游戏**。

### Windows PC 安装

**方式 A：手动下载解压（最简单，无需命令行）**
1. 前往 [**GitHub Releases (`v0.114.0-release`)**](https://github.com/yuxixi311/STS2-AI-Advisor/releases/tag/v0.114.0-release) 下载 `STS2-AI-Advisor-v0.114.0-win64.zip`。
2. 解压后，将压缩包内的 `mods\` 文件夹直接合并放入《杀戮尖塔 2》安装目录（如 `D:\SteamLibrary\steamapps\common\Slay the Spire 2\`），最终结构为：
   `<游戏目录>\mods\SpireMentor\SpireMentor.dll` 与 `SimAdvisor\SimAdvisor.exe`。
3. 启动游戏即可使用。

**方式 B：PowerShell 一键安装 & 后续快速更新（推荐）**
```powershell
# 首次全新安装（自动识别 Steam 游戏路径、排查 BaseLib 冲突并做 --smoke 自检）
git clone https://github.com/yuxixi311/STS2-AI-Advisor.git
cd STS2-AI-Advisor
powershell -ExecutionPolicy Bypass -File scripts\install_pc.ps1

# 后续版本更新：已安装用户直接在游戏右上角点「⬆ 有新版本」即可一键更新！
# 也可随时用 PowerShell 单行命令更新（自动保留 SpireMentor.conf）：
irm https://raw.githubusercontent.com/yuxixi311/STS2-AI-Advisor/main/scripts/update_pc.ps1 | iex
```

### Steam Deck / SteamOS / Linux 安装

在 Steam Deck **桌面模式**打开终端（Konsole）运行：
```bash
git clone https://github.com/yuxixi311/STS2-AI-Advisor.git ~/STS2-AI-Advisor
cd ~/STS2-AI-Advisor
bash scripts/install_steamos.sh
```
脚本会自动识别内置盘或 TF 卡上的《杀戮尖塔 2》路径、下载 `STS2-AI-Advisor-v0.114.0-steamos.zip`、设置可执行权限、排查旧版 `BaseLib` 遮蔽并运行 `./SimAdvisor-linux-x64 --smoke` 验证。

### 使用 AI 编程助手（Antigravity / Codex / Claude）全自动安装

直接将 [`PORTABLE_INSTALL_PROMPT.md`](PORTABLE_INSTALL_PROMPT.md) 中的 Prompt 复制发给新设备上的 AI 助手，即可全自动完成环境检测、下载安装、冲突排雷与冒烟验证。

---

## 游戏内按键与手柄操作

| 功能 | 键盘快捷键 | 手柄 / Steam Deck（按住左摇杆 `L3` + 按键） |
| :--- | :--- | :--- |
| **开关 AI 参谋** | `F8` | `L3 + Y` |
| **AI 代打一步** | `F6` | `L3 + A` |
| **AI 全自动代打整局** | `F7` | `L3 + X` |
| **AI 自动打完本场战斗** | `F9` | `L3 + B` |
| **开关 HUD 面板** | `F2` | `L3 + 十字键上` |
| **全部隐藏 / 恢复** | `Shift + F2` | `L3 + 十字键下` |
| **临时透视原画面** | `F5` | `L3 + 十字键右` |
| **调慢 / 调快代打速度** | `F3` / `F4` | `L3 + LB` / `L3 + RB` |
| **悔步（撤销上一步）** | `Backspace` | `L3 + 十字键左` |
| **显示帮助面板** | `F1` | `L3 + Menu` |

---

## 常见问题（FAQ）

- **Q：进游戏闪退或 Mod 列表报错怎么办？**
  请检查 `<游戏目录>/mods/` 下是否存在之前手动装过的旧版 `BaseLib` 文件夹。Steam 创意工坊新版 `BaseLib` 会被本地旧目录遮蔽，将本地旧 `mods/BaseLib` 移出 `mods/` 即可（一键安装脚本会自动帮你检测处理）。
- **Q：怎么确认 AI 引擎和 5 个模型都正常加载了？**
  在终端运行 `<游戏目录>\mods\SpireMentor\SimAdvisor\SimAdvisor.exe --smoke`（Linux 运行 `./SimAdvisor-linux-x64 --smoke`），看到 5 个 `+probe` 网络与 `SMOKE OK` 即为完全正常。
- **Q：多人联机需要手动切换模式吗？**
  不需要。Mod 会自动读取当前局是单人还是多人房间并实时切换策略引擎。

---

## 源码构建 & 仓库结构

本仓库采用“上游固定提交 + 精简补丁集”的轻量结构，可一键复现完整源码：

```bash
python scripts/apply_patches.py --target upstream/spire-mentor --clone
```

- `patches/` — 基于 [`tfriedel/spire-mentor@7d6d9e9`](https://github.com/tfriedel/spire-mentor) 的完整补丁 `spire-mentor-v0114.patch` 与新增模块（`SimGamepad.cs`、`deep_search.rs`）。
- `scripts/` — `install_pc.ps1`、`update_pc.ps1`、`install_steamos.sh`、`build_release_zip.ps1`、`apply_patches.py`。
- `.github/workflows/build-steamos.yml` — GitHub Actions 双端（Win64 + `ubuntu-22.04` / `glibc 2.35` Linux）自动编译、冒烟测试与 Release 发布流水线。
- `tools/` — 本地 GPU 端到端训练、Win Probe 拟合与 Rust 批量评测工具。
- `docs/` — 系统架构与各阶段评测数据记录。

---

## 致谢与版权声明

- 核心模拟器、端到端网络架构与 Mod 基础框架源自开源项目 [**`tfriedel/spire-mentor`**](https://github.com/tfriedel/spire-mentor)（MIT License），在此致以诚挚感谢。
- 本项目遵循 [MIT License](LICENSE)。本仓库与 Release 产物仅包含 MIT 开源代码与自研模拟器训练的模型权重，**不包含任何 Mega Crit 版权文件**（如 `sts2.dll`、`.pck`、美术/音频资源等）。*Slay the Spire 2* 版权归 Mega Crit 所有。
