<#
Package STS2-AI-Advisor v2.0.0 (Unified Standard A0-A10 + Dread A10 + 2-4P Co-op + Full Convenience Suite):
  1. Builds SpireAdvisor.dll (v2.0.0) against v0.115.0 sts2.publicized.dll (0 warnings, 0 errors)
  2. Packages STS2-AI-Advisor-v2.0.0-ModOnly.zip    (~2.5 MiB: Windows + SteamOS Mod + server + vocab + installers)
  3. Packages STS2-AI-Advisor-v2.0.0-fp16-Full.zip  (~345 MiB: Mod + server + vocab + all 9 dual-mode fp16 weights)
  4. Generates SHA256SUMS-v2.0.0.txt and version_v2.json (embedded in zips AND written to repo root)
#>
param(
    [string]$OutRoot = "D:\SpireNetEval\release_v2_unified",
    [string]$ModelsDir = "D:\SpireNetEval\release_v2_unified\models_fp16",
    [string]$RefsDir = "D:\SpireNetEval\build_refs",
    [string]$BuildId = "2026.12.22.1",
    [string]$ModelVersion = "v2-std6+dread3-fp16",
    [string]$ReleaseTag = "v2.0.0-unified",
    [string]$RepoSlug = "yuxixi311/STS2-AI-Advisor"
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$dreadDir = Join-Path $repoRoot 'dread-edition'
$saSrc = Join-Path $dreadDir 'spire-advisor'
$modProj = Join-Path $saSrc 'mod\SpireAdvisor.csproj'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$asciiEnc = [System.Text.Encoding]::ASCII
$crlf = "`r`n"

$env:PATH = "$env:USERPROFILE\.dotnet;$env:PATH"
$dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe"

Write-Host "=== [1/4] Building SpireAdvisor v2.0.0 (Release) ==="
& $dotnet build $modProj -c Release -p:Sts2RefsDir="$RefsDir" --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with code $LASTEXITCODE" }

$builtDll = Join-Path $saSrc 'mod\bin\Release\net9.0\SpireAdvisor.dll'
if (-not (Test-Path -LiteralPath $builtDll)) { throw "Missing $builtDll" }

$expectedModels = @(
    'DEFECT-std-v22-s48d12-fp16-ema.pt',
    'IRONCLAD-std-v22-s49r4-fp16-ema.pt',
    'REGENT-std-v22-s58r4-fp16-ema.pt',
    'SILENT-std-v22-s59r4-fp16-ema.pt',
    'FOOL-std-v22-s44fr4-fp16-ema.pt',
    'NECROBINDER-std-v22-s50r4-fp16-ema.pt',
    'FOOL-dread-v1-r2it0035-fp16-ema.pt',
    'NECROBINDER-dread-v1-r3it0042-fp16-ema.pt',
    'SILENT-dread-v2-r2it0042-fp16-ema.pt'
)
foreach ($mf in $expectedModels) {
    $mp = Join-Path $ModelsDir $mf
    if (-not (Test-Path -LiteralPath $mp)) { throw "Missing unified fp16 model: $mp" }
}

New-Item -ItemType Directory -Force -Path $OutRoot | Out-Null
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Write-ManifestJson {
    param([string]$Path, [string]$ModSha, [int]$ModMb, [string]$FullSha, [int]$FullMb)
    $obj = [ordered]@{
        build         = $BuildId
        version       = "2.0.11"
        model_version = $ModelVersion
        game_version  = "v0.115.0"
        summary_zh    = "统一新底模 v2.0.11：启动加载速度与多人联机体验全面升级——① 本地服务冷启动不再被端口探测卡 1~2 秒，恢复独立目录 Python 字节码缓存（pycache）并扩大常驻模型 LRU 缓存（CPU 4 槽 / 6GB+ GPU 2 槽），重连首跳缩至 200ms、卡牌高亮刷新缩至 150ms、空闲自适应降频省电约 65%（玩家一操作即 0 帧响应）；② 多人联机 2~4P 实时显示地图/事件/宝箱队友投票进度与已选目标、回合结束实时显示未结束队友剩余能量、SEAT 视图下每 200ms 刷新队友手牌与易伤/虚弱/濒死告警（修复队友承伤易伤/无实体计算）、结束回合联机配合等待与队友出牌后 AutoPlay 提前秒醒、全界面防闪烁。"
        summary_en    = "Unified v2.0.11: faster startup/loading & polished 2-4P Co-op UX — (1) eliminated 1-2s loopback probe stall on cold boot, enabled isolated PYTHONPYCACHEPREFIX bytecode cache, expanded LRU model cache (4 slots CPU / 2 slots 6GB+ CUDA), faster 200ms reconnect & 150ms highlight refresh, and adaptive idle scan throttling (~65% less idle CPU with instant 0-frame wake on input); (2) live co-op Map/Event/Treasure teammate vote progress & picks, EndTurn waiting energy breakdown, 200ms live SEAT-view teammate hand/lethal refresh with accurate Vulnerable/Intangible damage, EndTurn ally-wait grace with immediate AutoPlay early wake-up, and full-screen co-op anti-flicker."
        release_url   = "https://github.com/$RepoSlug/releases/tag/$ReleaseTag"
        assets        = [ordered]@{
            mod_only  = [ordered]@{
                url     = "https://github.com/$RepoSlug/releases/download/$ReleaseTag/STS2-AI-Advisor-v2.0.0-ModOnly.zip"
                sha256  = $ModSha
                size_mb = $ModMb
            }
            full_fp16 = [ordered]@{
                url     = "https://github.com/$RepoSlug/releases/download/$ReleaseTag/STS2-AI-Advisor-v2.0.0-fp16-Full.zip"
                sha256  = $FullSha
                size_mb = $FullMb
            }
        }
    }
    $json = $obj | ConvertTo-Json -Depth 6
    [IO.File]::WriteAllText($Path, $json + "`n", $utf8NoBom)
}

function Copy-CleanTree {
    param([string]$Src, [string]$Dst)
    New-Item -ItemType Directory -Force -Path $Dst | Out-Null
    Copy-Item -LiteralPath (Join-Path $saSrc 'mod\bin\Release\net9.0\SpireAdvisor.dll') -Destination (Join-Path $Dst 'SpireAdvisor.dll') -Force
    Copy-Item -LiteralPath (Join-Path $saSrc 'mod\SpireAdvisor.json') -Destination (Join-Path $Dst 'SpireAdvisor.json') -Force

    New-Item -ItemType Directory -Force -Path (Join-Path $Dst 'server\spire'), (Join-Path $Dst 'vocab\v01131') | Out-Null
    foreach ($sf in @('advisor_server.py','infer.py','map_route.py','mirror_probe.py','protocol.py','ux_guard.py','requirements.txt','start_server.ps1','start_server.sh')) {
        Copy-Item -LiteralPath (Join-Path $saSrc "server\$sf") -Destination (Join-Path $Dst "server\$sf") -Force
    }
    Get-ChildItem -LiteralPath (Join-Path $saSrc 'server\spire') -Filter '*.py' -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $Dst "server\spire\$($_.Name)") -Force
    }
    foreach ($vf in @('vocab.json','catalog.json','removal-ratings.json','fair-localization-eng.json')) {
        Copy-Item -LiteralPath (Join-Path $saSrc "vocab\$vf") -Destination (Join-Path $Dst "vocab\$vf") -Force
    }
    foreach ($vf in @('vocab.json','catalog.json','removal-ratings.json')) {
        Copy-Item -LiteralPath (Join-Path $saSrc "vocab\v01131\$vf") -Destination (Join-Path $Dst "vocab\v01131\$vf") -Force
    }
}

function Build-OneZip {
    param([string]$ZipName, [bool]$IncludeModels, [string]$InitialManifestPath)
    $pkgFolderName = [IO.Path]::GetFileNameWithoutExtension($ZipName)
    $stageRoot = Join-Path $OutRoot "_stage_$pkgFolderName"
    $pkgDir = Join-Path $stageRoot $pkgFolderName
    $zipPath = Join-Path $OutRoot $ZipName

    if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

    $modDst = Join-Path $pkgDir 'mod\SpireAdvisor'
    New-Item -ItemType Directory -Force -Path $modDst, (Join-Path $pkgDir 'models') | Out-Null
    Copy-CleanTree -Src $saSrc -Dst $modDst
    if (Test-Path -LiteralPath $InitialManifestPath) {
        Copy-Item -LiteralPath $InitialManifestPath -Destination (Join-Path $modDst 'version_v2.json') -Force
    }

    if ($IncludeModels) {
        foreach ($mf in $expectedModels) {
            Copy-Item -LiteralPath (Join-Path $ModelsDir $mf) -Destination (Join-Path $pkgDir "models\$mf") -Force
        }
    } else {
        $hint = "请使用完整包 STS2-AI-Advisor-v2.0.0-fp16-Full.zip 中的 models/*.pt，或在游戏内打开 F11 设置自动检查/下载权重。" + $crlf
        [IO.File]::WriteAllText((Join-Path $pkgDir 'models\README_MODELS.txt'), $hint, $utf8NoBom)
    }

    # Installers & Guides (Windows + Steam Deck / SteamOS)
    Copy-Item -LiteralPath (Join-Path $dreadDir 'scripts\install_windows.ps1') -Destination (Join-Path $pkgDir 'install_windows.ps1') -Force
    Copy-Item -LiteralPath (Join-Path $dreadDir 'scripts\install_steamos.sh') -Destination (Join-Path $pkgDir 'install_steamos.sh') -Force
    Copy-Item -LiteralPath (Join-Path $dreadDir 'README_UNIFIED_V2.md') -Destination (Join-Path $pkgDir 'README_UNIFIED_V2.md') -Force
    Copy-Item -LiteralPath (Join-Path $dreadDir 'DREAD_ROTATION_GUIDE.md') -Destination (Join-Path $pkgDir '恐怖模式轮转策略与评测报告.md') -Force
    Copy-Item -LiteralPath (Join-Path $dreadDir 'DREAD_BEST_LINEUP.json') -Destination (Join-Path $pkgDir 'DREAD_BEST_LINEUP.json') -Force
    Copy-Item -LiteralPath (Join-Path $saSrc 'LICENSE') -Destination (Join-Path $pkgDir 'LICENSE') -Force

    # Double-click Windows installer wrapper (pure ASCII)
    $winBat = @(
        '@echo off',
        'setlocal',
        'pushd "%~dp0"',
        'set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"',
        'if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"',
        '"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0install_windows.ps1" %*',
        'pause',
        'popd & endlocal'
    )
    [IO.File]::WriteAllText((Join-Path $pkgDir '一键安装_Windows.bat'), ($winBat -join $crlf) + $crlf, $asciiEnc)

    # Purge any stray bytecode/logs
    Get-ChildItem -LiteralPath $pkgDir -Recurse -Directory -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ieq '__pycache__' } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
    Get-ChildItem -LiteralPath $pkgDir -Recurse -File -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in @('.pyc','.pyo','.log') } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }

    $comp = if ($IncludeModels) { [System.IO.Compression.CompressionLevel]::Fastest } else { [System.IO.Compression.CompressionLevel]::Optimal }
    # Write POSIX forward-slash ('/') zip entry names so Linux / SteamOS unzip AND Windows Explorer both extract cleanly.
    $za = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $baseLen = $stageRoot.TrimEnd('\','/').Length + 1
        Get-ChildItem -LiteralPath $stageRoot -Recurse -File | ForEach-Object {
            $entryName = $_.FullName.Substring($baseLen).Replace('\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($za, $_.FullName, $entryName, $comp) | Out-Null
        }
    } finally {
        $za.Dispose()
    }
    Remove-Item -LiteralPath $stageRoot -Recurse -Force

    $fi = Get-Item -LiteralPath $zipPath
    $sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLower()
    Write-Host ("PACKAGED {0}  size={1:N0} B ({2:N1} MiB)  sha256={3}" -f $ZipName, $fi.Length, ($fi.Length / 1MB), $sha)
    return @{ Path = $zipPath; Name = $ZipName; Bytes = $fi.Length; Mb = [int][Math]::Ceiling($fi.Length / 1MB); Sha = $sha }
}

Write-Host "=== [2/4] Staging initial version_v2.json ==="
$localManifest = Join-Path $OutRoot 'version_v2_local.json'
Write-ManifestJson -Path $localManifest -ModSha "" -ModMb 3 -FullSha "" -FullMb 345

Write-Host "=== [3/4] Packaging ModOnly & Full fp16 Archives ==="
$modInfo  = Build-OneZip -ZipName "STS2-AI-Advisor-v2.0.0-ModOnly.zip" -IncludeModels $false -InitialManifestPath $localManifest
$fullInfo = Build-OneZip -ZipName "STS2-AI-Advisor-v2.0.0-fp16-Full.zip" -IncludeModels $true -InitialManifestPath $localManifest

Write-Host "=== [4/4] Writing Final version_v2.json & SHA256SUMS-v2.0.0.txt ==="
$outManifest = Join-Path $OutRoot 'version_v2.json'
Write-ManifestJson -Path $outManifest -ModSha $modInfo.Sha -ModMb $modInfo.Mb -FullSha $fullInfo.Sha -FullMb $fullInfo.Mb
Copy-Item -LiteralPath $outManifest -Destination (Join-Path $repoRoot 'version_v2.json') -Force
Remove-Item -LiteralPath $localManifest -Force -ErrorAction SilentlyContinue

$sums = @(
    "$($modInfo.Sha)  $($modInfo.Name)",
    "$($fullInfo.Sha)  $($fullInfo.Name)"
)
foreach ($mf in $expectedModels) {
    $sha = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $ModelsDir $mf)).Hash.ToLower()
    $sums += "$sha  models/$mf"
}
$sumPath = Join-Path $OutRoot "SHA256SUMS-v2.0.0.txt"
[IO.File]::WriteAllText($sumPath, ($sums -join "`n") + "`n", $utf8NoBom)
Copy-Item -LiteralPath $sumPath -Destination (Join-Path $dreadDir 'SHA256SUMS-v2.0.0.txt') -Force

Write-Host "DONE! Wrote $outManifest and $sumPath"
