<#
.SYNOPSIS
    Zero-dependency Windows installer for STS2-AI-Advisor (SpireMentor v0.114.0).
.DESCRIPTION
    Auto-detects your Slay the Spire 2 Steam installation across all Steam library folders,
    downloads the prebuilt release bundle from GitHub (or uses a local -ZipPath), installs
    mods/SpireMentor cleanly (zero SimAdvisor.cmd, zero stray .json), checks BaseLib Workshop
    shadowing, and runs SimAdvisor.exe --smoke to verify all 5 +probe neural nets.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install_pc.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install_pc.ps1 -GameDir "D:\SteamLibrary\steamapps\common\Slay the Spire 2"
#>
param(
    [string]$GameDir = $env:STS2_GAME_DIR,
    [string]$Repo = "yuxixi311/STS2-AI-Advisor",
    [string]$ReleaseTag = "v0.114.0-release",
    [string]$AssetName = "STS2-AI-Advisor-v0.114.0-win64.zip",
    [string]$ZipPath = "",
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
        $candidate = Join-Path $lib "steamapps\common\Slay the Spire 2"
        if (Test-Path (Join-Path $candidate "SlayTheSpire2.exe")) {
            return (Resolve-Path $candidate).Path
        }
        $direct = Join-Path $lib "common\Slay the Spire 2"
        if (Test-Path (Join-Path $direct "SlayTheSpire2.exe")) {
            return (Resolve-Path $direct).Path
        }
    }
    return $null
}

Write-Host "=== STS2-AI-Advisor (v0.114.0) Windows Installer ===" -ForegroundColor Cyan
$resolvedGameDir = Find-Sts2GameDir -Hint $GameDir
if (-not $resolvedGameDir) {
    throw "Could not auto-detect Slay the Spire 2 installation. Re-run with: -GameDir 'C:\Path\To\Slay the Spire 2'"
}
Write-Host "[1/5] Game directory: $resolvedGameDir" -ForegroundColor Green

# Resolve or download release zip
$tempDir = Join-Path $env:TEMP ("sts2-ai-advisor-install-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

try {
    $resolvedZip = $ZipPath
    if (-not $resolvedZip) {
        $localRelease = Join-Path (Split-Path -Parent $PSScriptRoot) "releases\$AssetName"
        if (Test-Path $localRelease) {
            Write-Host "[2/5] Using local package: $localRelease" -ForegroundColor Green
            $resolvedZip = $localRelease
        } else {
            $resolvedZip = Join-Path $tempDir $AssetName
            $url = "https://github.com/$Repo/releases/download/$ReleaseTag/$AssetName"
            $downloaded = $false
            try {
                Write-Host "[2/5] Downloading $url ..." -ForegroundColor Yellow
                Invoke-WebRequest -Uri $url -OutFile $resolvedZip -UseBasicParsing
                $downloaded = (Test-Path $resolvedZip) -and ((Get-Item $resolvedZip).Length -gt 0)
            } catch {
                Write-Host "    Direct HTTPS download failed ($($_.Exception.Message)); trying gh CLI fallback..." -ForegroundColor DarkYellow
            }
            if (-not $downloaded) {
                $gh = Get-Command gh -ErrorAction SilentlyContinue
                if ($gh) {
                    Write-Host "[2/5] Downloading $AssetName from GitHub Release $Repo@$ReleaseTag via gh CLI..." -ForegroundColor Yellow
                    & gh release download $ReleaseTag --repo $Repo --pattern $AssetName --dir $tempDir --clobber
                    if ($LASTEXITCODE -ne 0) {
                        throw "Download failed via both HTTPS and gh CLI. Check your network connection (or run 'gh auth login' for a private fork)."
                    }
                } else {
                    throw "Direct HTTPS download failed from $url. Check your network/proxy or pass -ZipPath to install from a local zip."
                }
            }
        }
    }
    if (-not (Test-Path $resolvedZip)) {
        throw "Release zip not found: $resolvedZip"
    }

    # Extract to temp and deploy mods/SpireMentor atomically
    Write-Host "[3/5] Extracting and deploying mods\SpireMentor..." -ForegroundColor Yellow
    $extractDir = Join-Path $tempDir "extracted"
    Expand-Archive -Path $resolvedZip -DestinationPath $extractDir -Force
    $srcMod = Join-Path $extractDir "mods\SpireMentor"
    if (-not (Test-Path (Join-Path $srcMod "SpireMentor.dll"))) {
        throw "Invalid archive structure: missing mods\SpireMentor\SpireMentor.dll"
    }

    $modsRoot = Join-Path $resolvedGameDir "mods"
    New-Item -ItemType Directory -Force -Path $modsRoot | Out-Null
    $dstMod = Join-Path $modsRoot "SpireMentor"

    # Preserve user's SpireMentor.conf if it exists
    $savedConf = $null
    $existingConf = Join-Path $dstMod "SpireMentor.conf"
    if (Test-Path $existingConf) {
        $savedConf = Join-Path $tempDir "SpireMentor.conf.bak"
        Copy-Item $existingConf $savedConf -Force
    }

    if (Test-Path $dstMod) {
        Remove-Item -Recurse -Force $dstMod
    }
    Copy-Item -Recurse -Force $srcMod $dstMod

    if ($savedConf) {
        Copy-Item $savedConf (Join-Path $dstMod "SpireMentor.conf") -Force
        Write-Host "    Preserved existing SpireMentor.conf" -ForegroundColor DarkGray
    }

    # Hygiene checks: remove any SimAdvisor.cmd and check stray .json
    $legacyCmd = Join-Path $dstMod "SimAdvisor.cmd"
    if (Test-Path $legacyCmd) { Remove-Item -Force $legacyCmd }

    $allowedJson = @(
        (Join-Path $dstMod "SpireMentor.json"),
        (Join-Path $dstMod "version.json")
    )
    $strayJson = @(Get-ChildItem $dstMod -Recurse -File -Filter "*.json" |
        Where-Object { $allowedJson -notcontains $_.FullName })
    if ($strayJson.Count -gt 0) {
        throw ("Stray .json files found under mods\SpireMentor (STS2 treats every .json as a mod manifest): " +
            (($strayJson | ForEach-Object FullName) -join ", "))
    }

    # Check BaseLib (Workshop vs local shadowing)
    Write-Host "[4/5] Checking BaseLib dependency (>= 3.4.7)..." -ForegroundColor Yellow
    $steamAppsDir = Split-Path -Parent (Split-Path -Parent $resolvedGameDir)
    $workshopDir = Join-Path $steamAppsDir "workshop\content\2868840"
    $workshopBaseLib = $null
    if (Test-Path $workshopDir) {
        $workshopBaseLib = Get-ChildItem $workshopDir -Recurse -File -Filter "BaseLib.json" -ErrorAction SilentlyContinue |
            Select-Object -First 1
    }
    $localBaseLibDir = Join-Path $modsRoot "BaseLib"
    $backupRoot = Join-Path $resolvedGameDir "mods_backup"
    $looseBaseLib = @("BaseLib.dll", "BaseLib.json", "BaseLib.pck") |
        ForEach-Object { Join-Path $modsRoot $_ } |
        Where-Object { Test-Path $_ }
    if ($workshopBaseLib) {
        $wsVer = (Get-Content $workshopBaseLib.FullName -Raw | ConvertFrom-Json).version
        Write-Host "    Found Steam Workshop BaseLib $wsVer ($($workshopBaseLib.DirectoryName))" -ForegroundColor Green
        if ($looseBaseLib.Count -gt 0) {
            $looseJson = Join-Path $modsRoot "BaseLib.json"
            $looseVer = if (Test-Path $looseJson) { (Get-Content $looseJson -Raw | ConvertFrom-Json).version } else { "unknown" }
            $backupDir = Join-Path $backupRoot ("BaseLib-loose-" + $looseVer + "-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
            New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
            foreach ($f in $looseBaseLib) { Move-Item $f $backupDir -Force }
            Write-Warning "Moved loose local mods\BaseLib.* ($looseVer) outside mods\ to $backupDir so Workshop BaseLib $wsVer is not shadowed!"
        }
        if (Test-Path $localBaseLibDir) {
            $localJson = Join-Path $localBaseLibDir "BaseLib.json"
            $localVer = if (Test-Path $localJson) { (Get-Content $localJson -Raw | ConvertFrom-Json).version } else { "unknown" }
            if ($localVer -ne $wsVer) {
                New-Item -ItemType Directory -Force -Path $backupRoot | Out-Null
                $backupDir = Join-Path $backupRoot ("BaseLib-" + $localVer + "-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
                Move-Item $localBaseLibDir $backupDir
                Write-Warning "Moved older local mods\BaseLib ($localVer) outside mods\ to $backupDir so Workshop BaseLib $wsVer is not shadowed!"
            }
        }
    } elseif (Test-Path (Join-Path $localBaseLibDir "BaseLib.dll")) {
        $localJson = Join-Path $localBaseLibDir "BaseLib.json"
        $localVer = if (Test-Path $localJson) { (Get-Content $localJson -Raw | ConvertFrom-Json).version } else { "unknown" }
        Write-Host "    Found local mods\BaseLib $localVer" -ForegroundColor Green
    } else {
        Write-Warning "BaseLib (>= 3.4.7) was NOT detected in Steam Workshop or mods\BaseLib! Please subscribe to 'BaseLib' on the Slay the Spire 2 Steam Workshop before launching the game."
    }

    # Run native --smoke check
    $advisorExe = Join-Path $dstMod "SimAdvisor\SimAdvisor.exe"
    if (-not (Test-Path $advisorExe)) {
        throw "Missing $advisorExe after extraction."
    }
    if (-not $SkipSmoke) {
        Write-Host "[5/5] Running native SimAdvisor.exe --smoke verification..." -ForegroundColor Yellow
        & $advisorExe --smoke
        if ($LASTEXITCODE -ne 0) {
            throw "SimAdvisor.exe --smoke failed with exit code $LASTEXITCODE"
        }
    } else {
        Write-Host "[5/5] Skipped --smoke verification (-SkipSmoke)." -ForegroundColor DarkGray
    }

    Write-Host ""
    Write-Host "=== INSTALLATION COMPLETE ===" -ForegroundColor Cyan
    Write-Host "Installed: $dstMod"
    Write-Host "Hotkeys:   F1 = Help | F8 = Toggle AI | F6 = AI 1 Step | F7 = Autoplay | Shift+F7 = Auto-Battle | F9/F10 = Speed"
    Write-Host "Gamepad:   Hold L3 + D-Pad Left(AI) / Up(1 Step) / Right(Autoplay) / Down(Auto-Battle) | L3 + R3(HUD) / L1-R1(Speed) / Y(Peek) / X(Hide) / B(Undo) / View(Help)"
} finally {
    if (Test-Path $tempDir) { Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue }
}
