<#
.SYNOPSIS
    Fast one-command updater for an already-installed STS2-AI-Advisor on Windows.
.DESCRIPTION
    Auto-detects Slay the Spire 2, checks that the game is closed, preserves SpireMentor.conf,
    and updates ONLY the lightweight binary hotfix bundle (~11 MB: SpireMentor.dll + SimAdvisor.exe)
    when the neural net models are already present -- or automatically falls back to the full bundle
    (~143 MB) if -Full is specified or model files are missing. Runs --smoke to verify SMOKE OK.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\update_pc.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\update_pc.ps1 -Full
#>
param(
    [string]$GameDir = $env:STS2_GAME_DIR,
    [string]$Repo = "yuxixi311/STS2-AI-Advisor",
    [string]$ReleaseTag = "v0.114.0-release",
    [string]$VersionTag = "v0.114.0",
    [switch]$Full,
    [switch]$SkipSmoke
)

$ErrorActionPreference = "Stop"

function Find-Sts2GameDir {
    param([string]$Hint)
    if ($Hint -and (Test-Path (Join-Path $Hint "SlayTheSpire2.exe"))) {
        return (Resolve-Path $Hint).Path
    }
    $steamRoots = New-Object System.Collections.Generic.List[string]
    foreach ($regPath in @(
        "HKCU:\Software\Valve\Steam",
        "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam",
        "HKLM:\SOFTWARE\Valve\Steam"
    )) {
        try {
            $props = Get-ItemProperty -Path $regPath -ErrorAction SilentlyContinue
            if ($props.SteamPath) { $steamRoots.Add($props.SteamPath) }
            if ($props.InstallPath) { $steamRoots.Add($props.InstallPath) }
        } catch {}
    }
    foreach ($fallback in @("C:\Program Files (x86)\Steam", "C:\Program Files\Steam", "D:\Steam", "D:\SteamLibrary", "E:\SteamLibrary")) {
        if (Test-Path $fallback) { $steamRoots.Add($fallback) }
    }
    $libraries = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($sr in $steamRoots) {
        if (-not $sr) { continue }
        $clean = $sr.Replace("/", "\").TrimEnd("\")
        [void]$libraries.Add($clean)
        $vdf = Join-Path $clean "steamapps\libraryfolders.vdf"
        if (Test-Path $vdf) {
            $content = Get-Content $vdf -Raw -ErrorAction SilentlyContinue
            foreach ($m in [regex]::Matches($content, '"path"\s+"([^"]+)"')) {
                $libPath = $m.Groups[1].Value.Replace("\\", "\").TrimEnd("\")
                if (Test-Path $libPath) { [void]$libraries.Add($libPath) }
            }
        }
    }
    foreach ($lib in $libraries) {
        foreach ($rel in @("steamapps\common\Slay the Spire 2", "common\Slay the Spire 2")) {
            $cand = Join-Path $lib $rel
            if (Test-Path (Join-Path $cand "SlayTheSpire2.exe")) {
                return (Resolve-Path $cand).Path
            }
        }
    }
    return $null
}

Write-Host "=== STS2-AI-Advisor Fast Windows Updater ($VersionTag) ===" -ForegroundColor Cyan

# 1. Make sure game is closed so DLL/EXE are not locked
$running = Get-Process -Name "SlayTheSpire2","SimAdvisor" -ErrorAction SilentlyContinue
if ($running) {
    throw ("Please close Slay the Spire 2 before updating (running: " + (($running.Name | Select-Object -Unique) -join ", ") + ").")
}

$resolvedGameDir = Find-Sts2GameDir -Hint $GameDir
if (-not $resolvedGameDir) {
    throw "Could not auto-detect Slay the Spire 2. Pass -GameDir 'C:\Path\To\Slay the Spire 2'"
}
Write-Host "[1/4] Game directory: $resolvedGameDir" -ForegroundColor Green

$dstMod = Join-Path $resolvedGameDir "mods\SpireMentor"
$modelsPresent = (Test-Path (Join-Path $dstMod "SimAdvisor\data\e2e\allchar_e2e_d4500_ema0999.e2ew")) -and
                 (Test-Path (Join-Path $dstMod "SimAdvisor\data\e2e\fool_v0114.e2ew")) -and
                 (Test-Path (Join-Path $dstMod "SimAdvisor\data\e2e\necro_v0114.e2ew")) -and
                 (Test-Path (Join-Path $dstMod "SimAdvisor\data\e2e\silent_v0114.e2ew")) -and
                 (Test-Path (Join-Path $dstMod "SimAdvisor\data\e2e\ironclad_v0114.e2ew"))

if ($Full -or -not $modelsPresent) {
    if (-not $Full) {
        Write-Host "[2/4] Existing model pack incomplete or missing -- delegating to full installer..." -ForegroundColor Yellow
    } else {
        Write-Host "[2/4] Full update requested (binaries + models) -- delegating to install_pc.ps1..." -ForegroundColor Yellow
    }
    $localInstall = if ($PSScriptRoot) { Join-Path $PSScriptRoot "install_pc.ps1" } else { $null }
    if ($localInstall -and (Test-Path $localInstall)) {
        $argsList = @("-GameDir", $resolvedGameDir, "-Repo", $Repo, "-ReleaseTag", $ReleaseTag)
        if ($SkipSmoke) { $argsList += "-SkipSmoke" }
        & $localInstall @argsList
        exit $LASTEXITCODE
    }
    $installUrl = "https://raw.githubusercontent.com/$Repo/main/scripts/install_pc.ps1"
    $tmpInstall = Join-Path $env:TEMP ("sts2-install-" + [guid]::NewGuid().ToString("N").Substring(0, 8) + ".ps1")
    try {
        Invoke-WebRequest -Uri $installUrl -OutFile $tmpInstall -UseBasicParsing
        $argsList = @("-GameDir", $resolvedGameDir, "-Repo", $Repo, "-ReleaseTag", $ReleaseTag)
        if ($SkipSmoke) { $argsList += "-SkipSmoke" }
        & $tmpInstall @argsList
        exit $LASTEXITCODE
    } finally {
        if (Test-Path $tmpInstall) { Remove-Item -Force $tmpInstall -ErrorAction SilentlyContinue }
    }
}

$assetName = "STS2-AI-Advisor-$VersionTag-win64-bin.zip"
$tempDir = Join-Path $env:TEMP ("sts2-ai-advisor-update-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

try {
    $zipPath = Join-Path $tempDir $assetName
    $url = "https://github.com/$Repo/releases/download/$ReleaseTag/$assetName"
    $downloaded = $false
    try {
        Write-Host "[2/4] Downloading fast update pack $url ..." -ForegroundColor Yellow
        Invoke-WebRequest -Uri $url -OutFile $zipPath -UseBasicParsing
        $downloaded = (Test-Path $zipPath) -and ((Get-Item $zipPath).Length -gt 0)
    } catch {
        Write-Host "    Direct HTTPS download failed ($($_.Exception.Message)); trying gh CLI fallback..." -ForegroundColor DarkYellow
    }
    if (-not $downloaded) {
        $gh = Get-Command gh -ErrorAction SilentlyContinue
        if ($gh) {
            Write-Host "[2/4] Downloading $assetName from $Repo@$ReleaseTag via gh CLI..." -ForegroundColor Yellow
            & gh release download $ReleaseTag --repo $Repo --pattern $assetName --dir $tempDir --clobber
            if ($LASTEXITCODE -ne 0) {
                throw "Download failed via both HTTPS and gh CLI. Check your network connection (or run 'gh auth login' for a private fork)."
            }
        } else {
            throw "Direct HTTPS download failed from $url. Check your network connection or download manually from GitHub Releases."
        }
    }

    Write-Host "[3/4] Applying binary update (preserving models & SpireMentor.conf)..." -ForegroundColor Yellow
    $extractDir = Join-Path $tempDir "extracted"
    Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

    $srcDll = Join-Path $extractDir "mods\SpireMentor\SpireMentor.dll"
    $srcJson = Join-Path $extractDir "mods\SpireMentor\SpireMentor.json"
    $srcVer = Join-Path $extractDir "mods\SpireMentor\version.json"
    $srcExe = Join-Path $extractDir "mods\SpireMentor\SimAdvisor\SimAdvisor.exe"
    if (-not (Test-Path $srcDll) -or -not (Test-Path $srcExe)) {
        throw "Invalid binary hotfix archive: missing SpireMentor.dll or SimAdvisor.exe"
    }

    Copy-Item $srcDll (Join-Path $dstMod "SpireMentor.dll") -Force
    if (Test-Path $srcJson) {
        Copy-Item $srcJson (Join-Path $dstMod "SpireMentor.json") -Force
    }
    if (Test-Path $srcVer) {
        Copy-Item $srcVer (Join-Path $dstMod "version.json") -Force
    }
    Copy-Item $srcExe (Join-Path $dstMod "SimAdvisor\SimAdvisor.exe") -Force

    $srcE2eDir = Join-Path $extractDir "mods\SpireMentor\SimAdvisor\data\e2e"
    if (Test-Path $srcE2eDir) {
        $dstE2eDir = Join-Path $dstMod "SimAdvisor\data\e2e"
        New-Item -ItemType Directory -Force -Path $dstE2eDir | Out-Null
        Get-ChildItem $srcE2eDir -Filter "*.e2ew" -File | ForEach-Object {
            Write-Host "    Updating model: $($_.Name)" -ForegroundColor Cyan
            Copy-Item $_.FullName (Join-Path $dstE2eDir $_.Name) -Force
        }
    }

    $legacyCmd = Join-Path $dstMod "SimAdvisor.cmd"
    if (Test-Path $legacyCmd) { Remove-Item -Force $legacyCmd }

    if (-not $SkipSmoke) {
        Write-Host "[4/4] Running SimAdvisor.exe --smoke verification..." -ForegroundColor Yellow
        & (Join-Path $dstMod "SimAdvisor\SimAdvisor.exe") --smoke
        if ($LASTEXITCODE -ne 0) { throw "SimAdvisor.exe --smoke failed!" }
    } else {
        Write-Host "[4/4] Skipping --smoke (-SkipSmoke)." -ForegroundColor DarkGray
    }

    Write-Host "`nFast update complete! Launch Slay the Spire 2 to use the updated advisor." -ForegroundColor Green
} finally {
    if (Test-Path $tempDir) { Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue }
}
