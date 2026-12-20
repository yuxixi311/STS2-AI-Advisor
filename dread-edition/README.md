# STS2-AI-Advisor — Dread Mode Standalone Edition (`dread-mode` branch / `dread-v1`)

> **与 `main` 分支隔离说明**：本分支（`dread-mode`）为《杀戮尖塔 2》（`v0.115.0`）**恐怖模式（Dread Mode A10）独立高胜率版**，采用 `SpireNet v2.2` + `SpireAdvisor v1.9.0` 架构（MIT 协议）并叠加恐怖模式专项 PPO 微调权重。现行轻量纯 Rust 正式版（`SpireMentor + SimAdvisor`，`build 2026.12.19.2`）保留在 `main` 分支与 `v0.114.0-release`，互不影响。

## 目录结构

```text
dread-edition/
├── README.md                  # 本说明
├── DREAD_ROTATION_GUIDE.md    # 全 6 角色恐怖模式 200-300 种子评测表 & 固定右向轮转起手攻略
├── DREAD_BEST_LINEUP.json     # 6 角色当前最佳权重清单、置信区间与轮转期望数据
├── spire-advisor/             # MIT 开源 SpireAdvisor v1.9.0 Mod 与本地 Python 推理服务源码（零游戏 DLL / 零权重）
├── training/                  # 恐怖模式专项微调与验证流水线
│   ├── train_dread_ppo.py     # 单卡 PPO 训练器（macro_micro 半马尔可夫 GAE + 非对称参考 KL 锚点 + Act 2/3 PLR + S54 KL 刹车）
│   ├── eval_dread_batch.py    # 48 进程并行真实 SpireHost --dread 批量评测器
│   ├── compare_paired.py      # 配对 McNemar / 层数配对 t 检验 / 分幕败局诊断
│   ├── summarize_lineup.py    # 全 6 角色 Wilson 95% CI 与固定右向轮转期望计算器
│   └── export_fp16_pack.py    # 2D 权重 fp16 无损压缩导出与真机对拍验证脚本
└── scripts/
    └── package_dread_v1.ps1   # 独立打包脚本（生成 Full fp16 包、ModOnly 轻装包与 SHA256SUMS）
```

## 快速安装（推荐下载 Release 一键包）

从本仓库 GitHub Releases 的 **`dread-v1`** 页面下载 **`STS2-Dread-Advisor-v1-fp16-Full.zip`**（约 `255 MB`，已内含全部 6 角色 `fp16` 瘦身权重与 `v0.115.0` 编好的 Mod）：

1. 解压压缩包，将 `mod\SpireAdvisor` 整个文件夹复制到：
   `<你的 Steam 库>\steamapps\common\Slay the Spire 2\mods\SpireAdvisor\`
2. 将压缩包内 `models\` 目录下的 6 个 `.pt` 文件复制到：
   `%LOCALAPPDATA%\SpireAdvisor\models\`（或直接放入 `<游戏目录>\mods\SpireAdvisor\models\`；进游戏后也可点 HUD 上「📂 打开模型目录」一键打开）。
3. 启动游戏，在 **设置 → Mods** 中启用 **SpireAdvisor**（首次启用按游戏提示重启一次）。
4. **零 Python 自动引导**：首次运行会自动拉起绿色便携 Python 3.11 并安装 `torch` + `numpy`（含国内多镜像测速与回退，约 1–3 分钟）；此后每次开游戏几秒即连，关游戏自动退出零残留。
5. 游戏内按 **`F11`** 可调全部自动爬塔延迟与恐惧模式自动重开设置，按 **`F10`** 开启/关闭自动爬塔。

详细 6 角色胜率数据与固定轮转最优起手策略见 [DREAD_ROTATION_GUIDE.md](DREAD_ROTATION_GUIDE.md)。

## 开源致谢与协议

- 推理框架、观测编码器与 Mod 基础源自 [YuuLuo/spirenet](https://github.com/YuuLuo/spirenet) 与 [YuuLuo/spire-advisor](https://github.com/YuuLuo/spire-advisor)（MIT License）。
- 本仓库不提交任何 Mega Crit 游戏二进制或 `.pt` 权重文件；编译时需通过 `-RefsDir` 指向玩家本地合法安装的《杀戮尖塔 2》`v0.115.0` 托管程序集。
