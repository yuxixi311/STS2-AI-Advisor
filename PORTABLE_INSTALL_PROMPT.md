# STS2-AI-Advisor — 跨设备一键安装 / 更新通用 Prompt

将下方代码块中的 Prompt 复制发送给**任意一台 Windows 电脑或 Steam Deck / SteamOS 设备上的 AI 助手（Antigravity / Codex / Claude 等）**，即可全自动完成环境检测、仓库拉取、Release 预编译包下载安装、`BaseLib` 冲突排雷与 `--smoke` 冒烟验证。

---

## 1. 全新设备一键安装 Prompt

````text
请帮我在这台设备上自动安装《杀戮尖塔 2》（Slay the Spire 2）AI 参谋与自动代打 Mod **STS2-AI-Advisor**（公开 GitHub 仓库：`https://github.com/yuxixi311/STS2-AI-Advisor`，Release 标签：`v0.114.0-release`）。

### 一、环境探测
1. 检测当前操作系统（Windows x64 或 SteamOS / Linux x64）与游戏进程（若《杀戮尖塔 2》正在运行，先提示我关闭游戏）。
2. 自动定位本机《杀戮尖塔 2》安装目录（扫描 Steam 注册表 / `~/.local/share/Steam` / `libraryfolders.vdf` / Steam Deck TF 卡 `/run/media/*`）并核查 `BaseLib`（>= 3.4.7）安装情况。

### 二、拉取仓库并按系统执行一键安装
1. 克隆仓库 `https://github.com/yuxixi311/STS2-AI-Advisor.git` 到本地（如 `~/STS2-AI-Advisor`）；若已存在则执行 `git pull origin main`。
2. 根据系统执行对应安装脚本（公开仓库，直接 HTTPS 下载，无需登录 GitHub）：
   - **Windows PC**：执行 `powershell -ExecutionPolicy Bypass -File scripts\install_pc.ps1`
   - **SteamOS / Steam Deck / Linux**：执行 `bash scripts/install_steamos.sh`
3. 确认以下硬性门禁全部通过：
   - `<游戏目录>/mods/SpireMentor/` 内无 `SimAdvisor.cmd`，且除 `SpireMentor.json` 外无多余 `.json` 文件；
   - 若检测到 Steam 创意工坊已有新版 `BaseLib`，确认本地 `mods/BaseLib/` 无旧版遮蔽；
   - 原地 `--smoke` 验证返回 `SMOKE OK`，且 5 个 `+probe` 权重（`allchar_e2e_d4500_ema0999.e2ew`、`fool_e2e_d850_ema0996.e2ew`、`fool_v0114.e2ew`、`necro_v0114.e2ew`、`silent_v0114.e2ew`）全部加载正常。

### 三、完成汇报
用简洁中文汇报：安装路径、`--smoke` 冒烟结果、`BaseLib` 状态，以及游戏内快捷键（`F8` 开关 AI / `F6` 代打一步 / `F7` 自动代打 / `F1` 帮助；手柄按住 `L3` + 按键）。
````

---

## 2. 已安装设备快速更新 Prompt

````text
请帮我把这台设备上已安装的《杀戮尖塔 2》AI 参谋 Mod（STS2-AI-Advisor）更新到最新版本：
1. 先确认 `SlayTheSpire2` 与 `SimAdvisor` 均未在运行；
2. 进入本地 `STS2-AI-Advisor` 仓库目录，执行 `git pull origin main`；
3. 按当前系统执行更新（会自动保留原有的 `SpireMentor.conf`）：
   - **Windows PC**：执行 `powershell -ExecutionPolicy Bypass -File scripts\update_pc.ps1`（自动同步最新版 `SpireMentor.dll`、`SimAdvisor.exe` 与新版 `39.0% fool_v0114.e2ew`）
   - **SteamOS / Steam Deck / Linux**：执行 `bash scripts/install_steamos.sh`
4. 确认最终 `--smoke` 冒烟测试输出 `SMOKE OK` 后向我汇报更新结果。
````
