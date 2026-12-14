<#
.SYNOPSIS
    Assemble the clean, MIT-only portable Windows release zip for STS2-AI-Advisor (v0.114.0).
.DESCRIPTION
    Stages SimAdvisor.exe + all 5 +probe .e2ew nets + 5 .onnx champions + gzipped EN/ZH localization
    tables via stage_advisor.py --smoke, combines with cross-platform SpireMentor.dll (with SimGamepad.cs),
    enforces zero SimAdvisor.cmd / zero stray .json / zero Mega Crit copyrighted assets, and writes:
      releases/STS2-AI-Advisor-v0.114.0-win64.zip
      releases/SHA256SUMS-win64.txt
    Also optionally deploys straight into the local STS2 installation (-DeployLocal).
#>
param(
    [string]$VersionTag = "v0.114.0",
    [switch]$DeployLocal,
    [string]$LocalGameDir = "D:\SteamLibrary\steamapps\common\Slay the Spire 2"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$up = Join-Path $root "upstream\spire-mentor"
$pycli = Join-Path $up "sts2-pycli"
$py = Join-Path $pycli ".venv\Scripts\python.exe"
$bridge = Join-Path $up "spire-mentor-mod"
$advisorExe = Join-Path $up "sts2-rs\target\release\SimAdvisor.exe"
$modDll = Join-Path $bridge "bin\Release\net9.0\SpireMentor.dll"
$distAdvisor = Join-Path $pycli "dist\SimAdvisor"

if (-not (Test-Path $advisorExe)) { throw "Missing release SimAdvisor.exe at $advisorExe" }
if (-not (Test-Path $modDll)) { throw "Missing release SpireMentor.dll at $modDll" }
if (-not (Test-Path $py)) { throw "Missing Python venv at $py" }

Write-Host "[1/5] Staging SimAdvisor/ with all 5 +probe weights and running --smoke..." -ForegroundColor Yellow
& $py (Join-Path $pycli "scripts\stage_advisor.py") $advisorExe --out $distAdvisor --smoke
if ($LASTEXITCODE -ne 0) { throw "stage_advisor.py --smoke failed" }

Write-Host "[2/5] Assembling clean MIT-only staging directory..." -ForegroundColor Yellow
$staging = Join-Path $root "staging\win64"
if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
$simDir = New-Item -ItemType Directory -Force -Path (Join-Path $staging "mods\SpireMentor")

Copy-Item $modDll $simDir
Copy-Item (Join-Path $bridge "SpireMentor.json") $simDir
Copy-Item (Join-Path $bridge "SpireMentor.conf.template") $simDir
$versionManifest = Join-Path $root "version.json"
if (Test-Path $versionManifest) {
    Copy-Item $versionManifest (Join-Path $simDir "version.json") -Force
}
Copy-Item (Join-Path $up "LICENSE") (Join-Path $simDir "LICENSE-SpireMentor.txt")
Copy-Item (Join-Path $up "NOTICE") (Join-Path $simDir "NOTICE-SpireMentor.txt")
Copy-Item -Recurse $distAdvisor (Join-Path $simDir "SimAdvisor")

# Hygiene checks
if (Test-Path (Join-Path $simDir "SimAdvisor.cmd")) {
    Remove-Item -Force (Join-Path $simDir "SimAdvisor.cmd")
}
$allowedJson = @(
    (Join-Path $simDir "SpireMentor.json"),
    (Join-Path $simDir "version.json")
)
$strayJson = @(Get-ChildItem $simDir -Recurse -File -Filter "*.json" |
    Where-Object { $allowedJson -notcontains $_.FullName })
if ($strayJson.Count -gt 0) {
    throw ("Stray .json files found: " + (($strayJson | ForEach-Object FullName) -join ", "))
}
$forbidden = @(Get-ChildItem $staging -Recurse -File | Where-Object {
    $_.Name -match '^(sts2\.dll|BaseLib\.dll|BaseLib\.pck|SlayTheSpire2\.pck)$'
})
if ($forbidden.Count -gt 0) {
    throw ("Forbidden files found in release staging: " + (($forbidden | ForEach-Object FullName) -join ", "))
}

# Write concise bilingual README-INSTALL.txt in archive root
$readmeText = @"
STS2-AI-Advisor (SpireMentor $VersionTag) — Portable Windows Package
====================================================================

Zero Python, zero GPU required at runtime. Includes native Rust SimAdvisor.exe,
calibrated v0.115.0+ +probe neural nets (11.0B allchar_d11000 for Defect 74.8% /
Regent 67.6% / Silent 66.2% / Necrobinder 56.7% A10, Ironclad v0.114 specialist
77.3% A10, and Fool v0.115 d330 specialist 56.0% A10), forward-compatible game
version support (v0.115.0+), EN/ZH localization, Danger-Triggered Survival Search,
in-game update notifications & one-click updater, and cross-platform SpireMentor.dll
with Steam Deck / Gamepad L3 chord support.

Quick Install (Windows):
1. Subscribe to 'BaseLib' (>= 3.4.7) on the Slay the Spire 2 Steam Workshop.
   (If you previously installed an older BaseLib under <GameDir>\mods\BaseLib\,
    delete or move it so it does not shadow the Steam Workshop version.)
2. Extract this zip's `mods\` folder directly into your Slay the Spire 2 directory
   (e.g., D:\SteamLibrary\steamapps\common\Slay the Spire 2\).
   Result: <GameDir>\mods\SpireMentor\SpireMentor.dll + SimAdvisor\SimAdvisor.exe
3. Optional verification: run `<GameDir>\mods\SpireMentor\SimAdvisor\SimAdvisor.exe --smoke`
   and confirm `SMOKE OK`.
4. Launch Slay the Spire 2 (public-beta v0.114.0 recommended).

Keyboard Controls:
  F1 = Help | F8 = Toggle AI Coach | F6 = AI 1 Step | F7 = Autoplay | F9 = Auto-Battle
  F2 = Toggle HUD | F3/F4 = Speed -/+ | F5 = Peek | Shift+F2 = Hide All | Backspace = Undo

Gamepad / Steam Deck Controls (Hold L3 [Left Stick Press] + button):
  L3 + Y = Toggle AI Coach | L3 + A = AI 1 Step | L3 + X = Autoplay | L3 + B = Auto-Battle
  L3 + LB/RB = Speed -/+ | L3 + D-Up = HUD | L3 + D-Down = Hide All | L3 + D-Left = Undo
  L3 + D-Right = Peek | L3 + Menu = Help
"@
[System.IO.File]::WriteAllText((Join-Path $staging "README-INSTALL.txt"), $readmeText, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "[3/5] Compressing release archive (POSIX '/' zip entries via Python zipfile)..." -ForegroundColor Yellow
$relDir = New-Item -ItemType Directory -Force -Path (Join-Path $root "releases")
$zipName = "STS2-AI-Advisor-$VersionTag-win64.zip"
$zipPath = Join-Path $relDir $zipName
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
& $py -c @"
import pathlib, zipfile
staging = pathlib.Path(r'$staging')
zip_path = pathlib.Path(r'$zipPath')
with zipfile.ZipFile(zip_path, 'w', compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
    for p in sorted(staging.rglob('*')):
        if p.is_file():
            arc = p.relative_to(staging).as_posix()
            zf.write(p, arc)
"@
if ($LASTEXITCODE -ne 0) { throw "Python zipfile compression failed" }

$hash = (Get-FileHash -Algorithm SHA256 $zipPath).Hash.ToLowerInvariant()
$sizeMB = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
Write-Host "[4/5] Built $zipPath ($sizeMB MB, sha256=$hash)" -ForegroundColor Green

# Also build a lightweight binary-only hotfix zip (~11 MB) for fast updates on already-installed PCs
$binZipName = "STS2-AI-Advisor-$VersionTag-win64-bin.zip"
$binZipPath = Join-Path $relDir $binZipName
if (Test-Path $binZipPath) { Remove-Item -Force $binZipPath }
& $py -c @"
import pathlib, zipfile
staging = pathlib.Path(r'$staging')
bin_zip = pathlib.Path(r'$binZipPath')
wanted = [
    'mods/SpireMentor/SpireMentor.dll',
    'mods/SpireMentor/SpireMentor.json',
    'mods/SpireMentor/SimAdvisor/SimAdvisor.exe',
]
optional_models = [
    'mods/SpireMentor/version.json',
]
with zipfile.ZipFile(bin_zip, 'w', compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
    for rel in wanted:
        p = staging / rel
        if not p.is_file():
            raise FileNotFoundError(f'Missing {p}')
        zf.write(p, rel)
    for rel in optional_models:
        p = staging / rel
        if p.is_file():
            zf.write(p, rel)
"@
if ($LASTEXITCODE -ne 0) { throw "Python bin zipfile compression failed" }
$binHash = (Get-FileHash -Algorithm SHA256 $binZipPath).Hash.ToLowerInvariant()
$binSizeMB = [math]::Round((Get-Item $binZipPath).Length / 1MB, 1)
Write-Host "      Built $binZipPath ($binSizeMB MB, sha256=$binHash)" -ForegroundColor Green

$shaFile = Join-Path $relDir "SHA256SUMS-win64.txt"
[System.IO.File]::WriteAllText($shaFile, "$hash  $zipName`n$binHash  $binZipName`n", (New-Object System.Text.UTF8Encoding($false)))

$syncScript = Join-Path $PSScriptRoot "sync_version_json.py"
$repoVersionJson = Join-Path $root "version.json"
if ((Test-Path $syncScript) -and (Test-Path $repoVersionJson)) {
    & $py $syncScript --manifest $repoVersionJson --win64-zip $zipPath --win64-bin-zip $binZipPath
    if ($LASTEXITCODE -ne 0) { throw "sync_version_json.py failed" }
}

if ($DeployLocal) {
    Write-Host "[5/5] Deploying to local STS2 installation ($LocalGameDir) and running in-place --smoke..." -ForegroundColor Yellow
    $dstMod = Join-Path $LocalGameDir "mods\SpireMentor"
    $savedConf = $null
    if (Test-Path (Join-Path $dstMod "SpireMentor.conf")) {
        $savedConf = Get-Content (Join-Path $dstMod "SpireMentor.conf") -Raw
    }
    if (Test-Path $dstMod) { Remove-Item -Recurse -Force $dstMod }
    Copy-Item -Recurse -Force $simDir $dstMod
    if ($null -ne $savedConf) {
        [System.IO.File]::WriteAllText((Join-Path $dstMod "SpireMentor.conf"), $savedConf, (New-Object System.Text.UTF8Encoding($false)))
    }
    & (Join-Path $dstMod "SimAdvisor\SimAdvisor.exe") --smoke
    if ($LASTEXITCODE -ne 0) { throw "In-place SimAdvisor.exe --smoke failed" }
    Write-Host "    Local deploy & in-place SMOKE OK!" -ForegroundColor Green
} else {
    Write-Host "[5/5] Skipping local deploy (pass -DeployLocal to update local STS2)." -ForegroundColor DarkGray
}
