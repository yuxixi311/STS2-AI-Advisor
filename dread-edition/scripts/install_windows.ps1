<#
One-click Windows installer for STS2-AI-Advisor v2.0.0 (Unified Standard + Dread + Co-op).
Auto-detects your Steam Slay the Spire 2 directory, installs mods\SpireAdvisor\ (preserving
SpireAdvisor.config.json), and copies any bundled models\*.pt into %LOCALAPPDATA%\SpireAdvisor\models\.
#>
param(
    [string]$GameDir = ""
)

$ErrorActionPreference = 'Stop'
$pkgRoot = $PSScriptRoot

function Find-Sts2GameDir {
    $candidates = New-Object System.Collections.Generic.List[string]
    foreach ($drive in @('C','D','E','F','G','H')) {
        $candidates.Add("${drive}:\SteamLibrary\steamapps\common\Slay the Spire 2")
        $candidates.Add("${drive}:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2")
        $candidates.Add("${drive}:\Steam\steamapps\common\Slay the Spire 2")
    }
    try {
        $steamPath = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -Name 'SteamPath' -ErrorAction SilentlyContinue).SteamPath
        if ($steamPath) {
            $candidates.Insert(0, (Join-Path $steamPath 'steamapps\common\Slay the Spire 2'))
            $vdf = Join-Path $steamPath 'steamapps\libraryfolders.vdf'
            if (Test-Path -LiteralPath $vdf) {
                $text = Get-Content -LiteralPath $vdf -Raw -ErrorAction SilentlyContinue
                foreach ($m in [regex]::Matches($text, '"path"\s+"([^"]+)"')) {
                    $lib = $m.Groups[1].Value -replace '\\\\', '\'
                    $candidates.Add((Join-Path $lib 'steamapps\common\Slay the Spire 2'))
                }
            }
        }
    } catch {}
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath (Join-Path $c 'SlayTheSpire2.exe'))) {
            return $c
        }
    }
    return ""
}

if (-not $GameDir) {
    $GameDir = Find-Sts2GameDir
}
if (-not $GameDir -or -not (Test-Path -LiteralPath $GameDir)) {
    $GameDir = Read-Host "未自动找到《杀戮尖塔2》目录，请输入游戏根目录路径 (包含 SlayTheSpire2.exe)"
}
if (-not (Test-Path -LiteralPath (Join-Path $GameDir 'SlayTheSpire2.exe'))) {
    throw "未在 $GameDir 中找到 SlayTheSpire2.exe，请检查路径。"
}

$srcMod = Join-Path $pkgRoot 'mod\SpireAdvisor'
if (-not (Test-Path -LiteralPath (Join-Path $srcMod 'SpireAdvisor.dll'))) {
    throw "安装包内缺少 mod\SpireAdvisor\SpireAdvisor.dll。"
}

$dstMod = Join-Path $GameDir 'mods\SpireAdvisor'
New-Item -ItemType Directory -Force -Path $dstMod | Out-Null

Write-Host "[1/2] 正在安装 Mod -> $dstMod (保留用户配置 SpireAdvisor.config.json)..."
Get-ChildItem -LiteralPath $srcMod -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($srcMod.Length).TrimStart('\', '/')
    if ([IO.Path]::GetFileName($rel) -ieq 'SpireAdvisor.config.json' -and (Test-Path -LiteralPath (Join-Path $dstMod $rel))) {
        return
    }
    $out = Join-Path $dstMod $rel
    $dir = Split-Path -Parent $out
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    Copy-Item -LiteralPath $_.FullName -Destination $out -Force
}

$srcModels = Join-Path $pkgRoot 'models'
$dstModels = Join-Path $env:LOCALAPPDATA 'SpireAdvisor\models'
$ptFiles = if (Test-Path -LiteralPath $srcModels) { Get-ChildItem -LiteralPath $srcModels -Filter '*.pt' -File } else { @() }
if ($ptFiles.Count -gt 0) {
    Write-Host "[2/2] 正在复制 $($ptFiles.Count) 个 fp16 双模权重 -> $dstModels ..."
    New-Item -ItemType Directory -Force -Path $dstModels | Out-Null
    foreach ($f in $ptFiles) {
        Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $dstModels $f.Name) -Force
    }
} else {
    Write-Host "[2/2] 本包为 ModOnly 热更包，未改动现有权重目录 ($dstModels)。"
}

Write-Host ""
Write-Host "安装完成！请启动《杀戮尖塔2》，在 设置 -> Mods 勾选启用 SpireAdvisor（首次需按提示重启一次）。" -ForegroundColor Green
Write-Host "提示：后续版本可直接在游戏内 HUD / F11 设置点击「一键更新」，无需再手动复制。" -ForegroundColor Cyan
