<#
Package STS2-Dread-Advisor-v1 standalone release archives into D:\SpireNetEval\release_dread_v1\:
  1. STS2-Dread-Advisor-v1-fp16-Full.zip    (~255 MB: built SpireAdvisor v1.9.0 mod + server + vocab + all 6 fp16 Dread v1 weights + rotation guide)
  2. STS2-Dread-Advisor-v1-ModOnly.zip      (~3 MB: weight-free mod + server + vocab + rotation guide)
  3. SHA256SUMS-dread-v1.txt                (SHA-256 of both zips and all 6 fp16 checkpoints)
#>
param(
    [string]$OutRoot = "D:\SpireNetEval\release_dread_v1",
    [string]$ModelsDir = "D:\SpireNetEval\release_dread_v1\models_fp16",
    [string]$BuiltModDir = "E:\WorkSpace\STS2-AI-Advisor\experiments\spirenet_dread_eval\spire-advisor\dist\SpireAdvisor",
    [string]$VersionTag = "dread-v1"
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$dreadDir = Join-Path $repoRoot 'dread-edition'
$saSrc = Join-Path $dreadDir 'spire-advisor'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$asciiEnc = [System.Text.Encoding]::ASCII
$crlf = "`r`n"

if (-not (Test-Path (Join-Path $BuiltModDir 'SpireAdvisor.dll'))) {
    throw "Missing built SpireAdvisor.dll in $BuiltModDir; run build_mod.ps1 first."
}

$expectedModels = @(
    'DEFECT-dread-v1-s48d12-fp16-ema.pt',
    'IRONCLAD-dread-v1-s49r4-fp16-ema.pt',
    'REGENT-dread-v1-s58r4-fp16-ema.pt',
    'SILENT-dread-v1-s59r4-fp16-ema.pt',
    'FOOL-dread-v1-r2it0035-fp16-ema.pt',
    'NECROBINDER-dread-v1-r3it0042-fp16-ema.pt'
)
foreach ($mf in $expectedModels) {
    $mp = Join-Path $ModelsDir $mf
    if (-not (Test-Path -LiteralPath $mp)) { throw "Missing exported fp16 model: $mp" }
}

New-Item -ItemType Directory -Force -Path $OutRoot | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Build-OneZip {
    param([string]$ZipName, [bool]$IncludeModels)
    $pkgFolderName = [IO.Path]::GetFileNameWithoutExtension($ZipName)
    $stageRoot = Join-Path $OutRoot "_stage_$pkgFolderName"
    $pkgDir = Join-Path $stageRoot $pkgFolderName
    $zipPath = Join-Path $OutRoot $ZipName

    if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

    New-Item -ItemType Directory -Force -Path `
        (Join-Path $pkgDir 'mod\SpireAdvisor'), `
        (Join-Path $pkgDir 'server\spire'), `
        (Join-Path $pkgDir 'vocab\v01131'), `
        (Join-Path $pkgDir 'models') | Out-Null

    # 1. Built Mod payload (includes bundled server/ & vocab/ for zero-Python auto-start)
    Copy-Item -Path (Join-Path $BuiltModDir '*') -Destination (Join-Path $pkgDir 'mod\SpireAdvisor') -Recurse -Force

    # 2. Top-level server/ & vocab/ for optional manual launcher
    foreach ($sf in @('advisor_server.py','infer.py','mirror_probe.py','protocol.py','ux_guard.py','requirements.txt','start_server.ps1','start_server.sh')) {
        Copy-Item -LiteralPath (Join-Path $BuiltModDir "server\$sf") -Destination (Join-Path $pkgDir "server\$sf")
    }
    Get-ChildItem -LiteralPath (Join-Path $BuiltModDir 'server\spire') -Filter '*.py' -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $pkgDir "server\spire\$($_.Name)")
    }
    foreach ($vf in @('vocab.json','catalog.json','removal-ratings.json','fair-localization-eng.json')) {
        Copy-Item -LiteralPath (Join-Path $BuiltModDir "vocab\$vf") -Destination (Join-Path $pkgDir "vocab\$vf")
    }
    foreach ($vf in @('vocab.json','catalog.json','removal-ratings.json')) {
        Copy-Item -LiteralPath (Join-Path $BuiltModDir "vocab\v01131\$vf") -Destination (Join-Path $pkgDir "vocab\v01131\$vf")
    }

    # 3. Models
    if ($IncludeModels) {
        foreach ($mf in $expectedModels) {
            Copy-Item -LiteralPath (Join-Path $ModelsDir $mf) -Destination (Join-Path $pkgDir "models\$mf")
        }
    } else {
        $hint = "请从 GitHub Release ($VersionTag) 下载 STS2-Dread-Advisor-v1-fp16-Full.zip 中的 models\*.pt 权重并放入本目录或 %LOCALAPPDATA%\SpireAdvisor\models\。" + $crlf
        [IO.File]::WriteAllText((Join-Path $pkgDir 'models\请把权重放这里.txt'), $hint, $utf8NoBom)
    }

    # 4. Docs, Rotation Guide, Lineup Manifest, License, Pure-ASCII Launcher
    Copy-Item -LiteralPath (Join-Path $dreadDir 'DREAD_ROTATION_GUIDE.md') -Destination (Join-Path $pkgDir '恐怖模式轮转策略与评测报告.md')
    Copy-Item -LiteralPath (Join-Path $dreadDir 'DREAD_BEST_LINEUP.json') -Destination (Join-Path $pkgDir 'DREAD_BEST_LINEUP.json')
    Copy-Item -LiteralPath (Join-Path $saSrc 'LICENSE') -Destination (Join-Path $pkgDir 'LICENSE')
    if (Test-Path (Join-Path $OutRoot 'fp16_parity_report.json')) {
        Copy-Item -LiteralPath (Join-Path $OutRoot 'fp16_parity_report.json') -Destination (Join-Path $pkgDir 'fp16_parity_report.json')
    }

    $batLines = @(
        '@echo off',
        'setlocal',
        'pushd "%~dp0"',
        'set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"',
        'if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"',
        '"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0server\start_server.ps1" %*',
        'set "EXIT_CODE=%ERRORLEVEL%"',
        'popd',
        'if not "%EXIT_CODE%"=="0" (',
        '    echo.',
        '    echo [SpireAdvisor] Server exited with code %EXIT_CODE%.',
        '    pause',
        ')',
        'endlocal & exit /b %EXIT_CODE%'
    )
    [IO.File]::WriteAllText((Join-Path $pkgDir '启动推理服务.bat'), ($batLines -join $crlf) + $crlf, $asciiEnc)

    $quickTxt = @(
        "====================================================================",
        "  STS2-Dread-Advisor ($VersionTag) — 《杀戮尖塔2》v0.115.0 恐怖模式专版",
        "====================================================================",
        "",
        "【一键安装（推荐，零 Python 自动引导）】",
        "  1. 将本包内的整个文件夹 mod\SpireAdvisor 复制到：",
        "       <你的Steam库>\steamapps\common\Slay the Spire 2\mods\SpireAdvisor\",
        "  2. 将 models\ 目录下的 6 个 .pt 权重复制到：",
        "       %LOCALAPPDATA%\SpireAdvisor\models\",
        "     （或直接复制到 <游戏目录>\mods\SpireAdvisor\models\）",
        "  3. 启动游戏 -> 设置 -> Mods 勾选启用 SpireAdvisor（首次按提示重启一次）。",
        "  4. 首次运行自动配置绿色 Python 3.11 + PyTorch（约 1~3 分钟），之后几秒即连。",
        "",
        "【快捷键】",
        "  F6 高亮开关 | F7 详情 | F8 HUD 显隐 | F9 单步点击 | F10 自动爬塔 | F11 设置菜单",
        "",
        "【六角色固定右向轮转推荐起手】",
        "  固定顺序：铁甲战士 -> 静默猎手 -> 储君 -> 亡灵契约师 -> 故障机器人 -> 愚者",
        "  - 最少总开局数：从【亡灵契约师】起手（E[runs] = 546.5 局）",
        "  - 最短总耗时：  从【愚者】起手（E[dec] = 321.5k 步，比最差起手省 24%）",
        "  详见同目录【恐怖模式轮转策略与评测报告.md】。",
        ""
    ) -join $crlf
    [IO.File]::WriteAllText((Join-Path $pkgDir '使用说明.txt'), $quickTxt, $utf8NoBom)

    # Purge any __pycache__ / .pyc
    Get-ChildItem -LiteralPath $pkgDir -Recurse -Directory -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ieq '__pycache__' } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
    Get-ChildItem -LiteralPath $pkgDir -Recurse -File -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in @('.pyc','.pyo','.log') } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }

    # Use Optimal for ModOnly, Fastest for Full (pt files are already zip-stored / high-entropy floats, Optimal wastes minutes for <1% gain)
    $comp = if ($IncludeModels) { [System.IO.Compression.CompressionLevel]::Fastest } else { [System.IO.Compression.CompressionLevel]::Optimal }
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stageRoot, $zipPath, $comp, $false)
    Remove-Item -LiteralPath $stageRoot -Recurse -Force

    $fi = Get-Item -LiteralPath $zipPath
    $sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLower()
    Write-Host ("PACKAGED {0}  size={1:N0} B ({2:N1} MB)  sha256={3}" -f $ZipName, $fi.Length, ($fi.Length / 1MB), $sha)
    return "$sha  $ZipName"
}

$sums = @()
$sums += Build-OneZip -ZipName "STS2-Dread-Advisor-v1-ModOnly.zip" -IncludeModels $false
$sums += Build-OneZip -ZipName "STS2-Dread-Advisor-v1-fp16-Full.zip" -IncludeModels $true
foreach ($mf in $expectedModels) {
    $sha = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $ModelsDir $mf)).Hash.ToLower()
    $sums += "$sha  models/$mf"
}
$sumPath = Join-Path $OutRoot "SHA256SUMS-$VersionTag.txt"
[IO.File]::WriteAllText($sumPath, ($sums -join "`n") + "`n", $utf8NoBom)
Write-Output "Wrote $sumPath"
