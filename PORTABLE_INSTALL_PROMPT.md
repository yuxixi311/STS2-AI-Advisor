# STS2-AI-Advisor — 跨电脑一键安装 & SteamOS 适配通用 Prompt（Antigravity 专用）

将下方代码块里的整段 Prompt 原样复制到**任意一台已安装《杀戮尖塔 2》（Slay the Spire 2）的 Windows 电脑或 Steam Deck / SteamOS 设备上的 Antigravity 对话框**中，Antigravity 会自动检测当前系统与游戏目录，从 GitHub 仓库 [`yuxixi311/STS2-AI-Advisor`](https://github.com/yuxixi311/STS2-AI-Advisor) 拉取代码与 Release 预编译包，完成安装、依赖排雷、`--smoke` 冒烟验证，并在 SteamOS/Linux 上自动衔接后续手柄与 1280×800 HUD 适配开发。

---

## 直接复制以下 Prompt 到新电脑 / Steam Deck 的 Antigravity：

````text
请帮我在这台设备上自动拉取、安装并适配我的《杀戮尖塔 2》（Slay the Spire 2）AI 参谋与自动代打 Mod 项目 **STS2-AI-Advisor**（GitHub 仓库：`yuxixi311/STS2-AI-Advisor`，Release 标签：`v0.114.0-release`）。

### 一、先执行环境探测（不要猜测，直接核查本机）
1. 检测当前操作系统（Windows x64 或 SteamOS / Linux x64）与硬件信息（CPU 逻辑核心数、屏幕分辨率、是否安装 `git` / `gh` / `dotnet` / `cargo`）。
2. 检查 `gh auth status`（本仓库默认可能是私有仓库；如果未登录 GitHub，请停下来提示我执行 `gh auth login`，登录完成后再继续）。
3. 自动定位本机的《杀戮尖塔 2》（Slay the Spire 2）安装目录（扫描 Steam 注册表 / `~/.local/share/Steam` / `libraryfolders.vdf` / Steam Deck SD 卡 `/run/media/*`）并检查游戏版本与 `BaseLib`（>= 3.4.7）安装位置。

### 二、拉取仓库与 Release 预编译包
1. 将仓库 `https://github.com/yuxixi311/STS2-AI-Advisor.git` 克隆到合适的工作目录（Windows 如 `~/STS2-AI-Advisor` 或当前工作区，SteamOS 如 `~/STS2-AI-Advisor`）；若已存在则 `git pull --ff-only`。
2. 阅读仓库内的 `AGENTS.md`、`HANDOFF.md`、`DECISIONS.md` 与 `docs/phase3_results.md`，严格遵守以下硬性约束：
   - **运行时零 Python、零 GPU 依赖**：只部署纯原生 Rust 二进制（Windows 为 `SimAdvisor.exe`，SteamOS/Linux 为 `SimAdvisor-linux-x64`）与 5 个带 `+probe` 胜率探针的 `.e2ew` 权重。
   - **严禁残留文件**：`<游戏目录>/mods/SpireMentor/` 内绝不能存在 `SimAdvisor.cmd`，且除 `SpireMentor.json` 外绝不能有任何未压缩的 `.json` 文件（STS2 会把每个 `.json` 当成 Mod manifest 解析）。
   - **BaseLib 遮蔽排雷**：如果检测到 Steam 创意工坊已安装较新版本的 `BaseLib`（>= 3.4.7），而 `<游戏目录>/mods/BaseLib/` 里存在旧版本本地目录，必须先将旧目录备份移走，防止旧版遮蔽创意工坊新版导致启动崩溃。
   - **版权红线**：绝不向 Git 仓库提交或打包任何 Mega Crit 版权文件（`sts2.dll`、`.pck`、解包美术/音频/反编译源码）或 >50 MiB 大文件。

### 三、按当前系统自动执行安装与验证
- **如果本机是 Windows PC：**
  1. 执行 `powershell -ExecutionPolicy Bypass -File scripts/install_pc.ps1`（自动从 GitHub Release `v0.114.0-release` 下载 `STS2-AI-Advisor-v0.114.0-win64.zip`、安装到 `<游戏目录>/mods/SpireMentor/`、保留已有 `SpireMentor.conf`、排查 `BaseLib` 遮蔽，并运行 `SimAdvisor.exe --smoke`）。
  2. 确认输出 `SMOKE OK`，且 5 个 `+probe` 网络（`allchar_e2e_d4500_ema0999.e2ew`、`fool_e2e_d850_ema0996.e2ew`、`fool_v0114.e2ew`、`necro_v0114.e2ew`、`silent_v0114.e2ew`）全部成功加载；如果 CPU 逻辑核心 < 12，确认未误开启高负载深搜（自动保持 0 ms 零卡顿）。
  3. 告诉我已安装完成的路径、快捷键（`F1` 帮助 / `F8` 开关 AI / `F6` 代打一步 / `F7` 自动代打 / `F9` 自动战斗）以及手柄组合键（按住 `L3` + `Y/A/X/B/LB/RB/十字键/Menu`）。

- **如果本机是 SteamOS / Steam Deck / Linux：**
  1. 执行 `bash scripts/install_steamos.sh`（自动从 GitHub Release `v0.114.0-release` 下载已通过 `ubuntu-22.04` / `glibc 2.35` CI 构建并冒烟验证的 `STS2-AI-Advisor-v0.114.0-steamos.zip` 或 `SimAdvisor-linux-x64`、赋予可执行权限、安装到 `<游戏目录>/mods/SpireMentor/`、排查 `BaseLib` 遮蔽并运行 `./SimAdvisor-linux-x64 --smoke`）。
  2. 确认 `ldd` 无缺失共享库、`./SimAdvisor-linux-x64 --smoke` 返回 `SMOKE OK`，且 `SpireMentor.dll` 已包含 `SimGamepad.cs` 手柄映射与 1280×800 面板适配。
  3. **自动进入 SteamOS 实机系统适配与深化开发阶段：**
     - 检查游戏在 SteamOS 下是通过原生 Linux（`data_sts2_linuxbsd_x86_64`）还是 Proton 运行：
       - 若为原生 Linux，验证 `AdvisorChild.cs` 正确拉起 `SimAdvisor/SimAdvisor-linux-x64 --exit-with-parent`，确认退出游戏后无孤儿进程残留。
       - 若用户在 Steam 属性中强制使用了 Proton，则额外确保 `SimAdvisor.exe` 也并存于 `SimAdvisor/` 中，或提示切换至原生 Linux 运行以获得最佳性能。
     - 结合我在 Steam Deck 上实际进游戏后的反馈（1280×800 分辨率下顶部条/帮助面板/牌面评分叠加层是否遮挡、Steam Input 默认布局下 `L3` 组合键是否顺手、字体缩放与触控点击响应、耗电/散热与帧率表现），基于仓库中的 `scripts/apply_patches.py` + `patches/spire-mentor-v0114.patch` + `patches/overlay/spire-mentor-mod/SimGamepad.cs` 持续迭代修复：
       - 修改 C# Mod（遵守 `SimHelp.cs` 规则：**禁止继承 `Godot.Node`**，全部采用组合 Godot 内置节点如 `Timer` / `CanvasLayer`）。
       - 如改动了上游补丁，重新导出 `patches/spire-mentor-v0114.patch` 与 `patches/overlay/`，验证 `apply_patches.py` 幂等应用，并推送回 `yuxixi311/STS2-AI-Advisor` 触发 `.github/workflows/build-steamos.yml` 自动重编与发布新包。

### 四、执行要求
- 所有命令结果、冒烟测试日志、游戏目录与版本信息均以实测为准，不要省略验证步骤。
- 完成后用简洁中文向我汇报：安装状态、`--smoke` 结果、`BaseLib` 检查结果、以及下一步我启动游戏后需要验收的要点。
````
