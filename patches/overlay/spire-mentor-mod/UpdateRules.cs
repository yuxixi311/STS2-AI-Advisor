// UpdateRules.cs -- pure, game-free update manifest parsing, version/model
// comparison, zip-slip validation, and detached apply-script generation.
//
// Zero Godot or sts2.dll references so tests/unit pins every rule.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace SpireMentor;

internal sealed record UpdateAsset(string Url, string? Sha256, int SizeMb);

internal sealed record UpdateManifest(
    string Build,
    string ModelVersion,
    string GameVersion,
    string SummaryZh,
    string SummaryEn,
    string ReleaseUrl,
    UpdateAsset? Win64Bin,
    UpdateAsset? Win64Full,
    UpdateAsset? SteamOsFull,
    string RawJson);

internal sealed record UpdatePlan(
    string CurrentBuild,
    string CurrentModelVersion,
    UpdateManifest Remote,
    UpdateAsset? Asset,
    bool IsFullPackage,
    bool ModelsChanged,
    string ManualCommand);

internal static class UpdateRules
{
    public const string RepoSlug = "yuxixi311/STS2-AI-Advisor";
    public const string ReleaseTag = "v0.114.0-release";
    public const string SteamAppId = "2868840";

    /// <summary>
    /// Compiled fallback build id when a local installation has no
    /// <c>version.json</c> beside <c>SpireMentor.dll</c>. Keep aligned with
    /// repo root <c>version.json</c> when cutting releases.
    /// </summary>
    public const string CompiledBuild = "2026.12.19.2";

    /// <summary>
    /// Compiled fallback model pack id when <c>version.json</c> is absent.
    /// </summary>
    public const string CompiledModelVersion = "v0115-d11k+ic114+fl115";

    public static readonly string[] ManifestUrls =
    {
        $"https://raw.githubusercontent.com/{RepoSlug}/main/version.json",
        $"https://github.com/{RepoSlug}/releases/download/{ReleaseTag}/version.json",
    };

    public static string DefaultReleaseUrl =>
        $"https://github.com/{RepoSlug}/releases/tag/{ReleaseTag}";

    /// <summary>Parse a remote or local <c>version.json</c> payload.</summary>
    public static UpdateManifest? ParseManifest(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            string build = ReadString(root, "build");
            if (string.IsNullOrWhiteSpace(build))
            {
                return null;
            }
            string modelVersion = ReadString(root, "model_version");
            string gameVersion = ReadString(root, "game_version");
            string summaryZh = ReadString(root, "summary_zh");
            string summaryEn = ReadString(root, "summary_en");
            string releaseUrl = ReadString(root, "release_url");
            if (string.IsNullOrWhiteSpace(releaseUrl))
            {
                releaseUrl = DefaultReleaseUrl;
            }

            UpdateAsset? winBin = null;
            UpdateAsset? winFull = null;
            UpdateAsset? steamFull = null;
            if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Object)
            {
                winBin = ParseAsset(assets, "win64_bin");
                winFull = ParseAsset(assets, "win64_full");
                steamFull = ParseAsset(assets, "steamos_full");
            }

            return new UpdateManifest(
                Build: build.Trim(),
                ModelVersion: modelVersion.Trim(),
                GameVersion: gameVersion.Trim(),
                SummaryZh: summaryZh.Trim(),
                SummaryEn: summaryEn.Trim(),
                ReleaseUrl: releaseUrl.Trim(),
                Win64Bin: winBin,
                Win64Full: winFull,
                SteamOsFull: steamFull,
                RawJson: json);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static UpdateAsset? ParseAsset(JsonElement assets, string key)
    {
        if (!assets.TryGetProperty(key, out JsonElement el) || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        string url = ReadString(el, "url");
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }
        string sha = ReadString(el, "sha256");
        int sizeMb = 0;
        if (el.TryGetProperty("size_mb", out JsonElement sz) && sz.ValueKind == JsonValueKind.Number)
        {
            if (sz.TryGetInt32(out int i))
            {
                sizeMb = Math.Max(0, i);
            }
            else if (sz.TryGetDouble(out double d))
            {
                sizeMb = Math.Max(0, (int)Math.Round(d));
            }
        }
        return new UpdateAsset(url.Trim(), string.IsNullOrWhiteSpace(sha) ? null : sha.Trim(), sizeMb);
    }

    private static string ReadString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";

    /// <summary>
    /// Compare dot-separated build numbers such as <c>2026.12.05.2</c> vs
    /// <c>2026.12.05.10</c> numerically per segment (falling back to ordinal
    /// compare for non-numeric tokens).
    /// </summary>
    public static int CompareBuild(string? a, string? b)
    {
        string sa = (a ?? "").Trim();
        string sb = (b ?? "").Trim();
        if (string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        string[] pa = sa.Split('.', StringSplitOptions.RemoveEmptyEntries);
        string[] pb = sb.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int len = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < len; i++)
        {
            string xa = i < pa.Length ? pa[i] : "0";
            string xb = i < pb.Length ? pb[i] : "0";
            bool na = long.TryParse(xa, NumberStyles.Integer, CultureInfo.InvariantCulture, out long ia);
            bool nb = long.TryParse(xb, NumberStyles.Integer, CultureInfo.InvariantCulture, out long ib);
            int cmp = na && nb
                ? ia.CompareTo(ib)
                : string.Compare(xa, xb, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0)
            {
                return cmp;
            }
        }
        return 0;
    }

    /// <summary>
    /// Decide whether an update is available and which package to download.
    /// Returns null when already up to date.
    /// </summary>
    public static UpdatePlan? Evaluate(
        UpdateManifest? local,
        string compiledBuild,
        string compiledModelVersion,
        UpdateManifest remote,
        bool isWindows,
        bool isLinux)
    {
        string currentBuild = !string.IsNullOrWhiteSpace(local?.Build) ? local!.Build : compiledBuild;
        string currentModel = !string.IsNullOrWhiteSpace(local?.ModelVersion) ? local!.ModelVersion : compiledModelVersion;

        bool buildNewer = CompareBuild(remote.Build, currentBuild) > 0;
        bool modelsChanged = !string.IsNullOrWhiteSpace(remote.ModelVersion) &&
                             !string.Equals(currentModel, remote.ModelVersion, StringComparison.OrdinalIgnoreCase);
        if (!buildNewer && !modelsChanged)
        {
            return null;
        }

        UpdateAsset? asset = null;
        bool isFull = modelsChanged;
        if (isWindows)
        {
            if (!modelsChanged && remote.Win64Bin != null)
            {
                asset = remote.Win64Bin;
                isFull = false;
            }
            else if (remote.Win64Full != null)
            {
                asset = remote.Win64Full;
                isFull = true;
            }
            else if (remote.Win64Bin != null)
            {
                asset = remote.Win64Bin;
                isFull = false;
            }
        }
        else if (isLinux)
        {
            asset = remote.SteamOsFull;
            isFull = true;
        }

        return new UpdatePlan(
            CurrentBuild: currentBuild,
            CurrentModelVersion: currentModel,
            Remote: remote,
            Asset: asset,
            IsFullPackage: isFull,
            ModelsChanged: modelsChanged,
            ManualCommand: ManualCommand(isWindows, isFull));
    }

    public static string ManualCommand(bool isWindows, bool needsFull) =>
        isWindows
            ? needsFull
                ? $"irm https://raw.githubusercontent.com/{RepoSlug}/main/scripts/install_pc.ps1 | iex"
                : $"irm https://raw.githubusercontent.com/{RepoSlug}/main/scripts/update_pc.ps1 | iex"
            : $"curl -fsSL https://raw.githubusercontent.com/{RepoSlug}/main/scripts/install_steamos.sh | bash";

    /// <summary>Verify downloaded archive SHA-256 against manifest hash.</summary>
    public static bool VerifySha256(string actualHex, string? expectedHex)
    {
        if (string.IsNullOrWhiteSpace(expectedHex))
        {
            return true;
        }
        string expected = expectedHex.Trim();
        if (expected.Length != 64)
        {
            return false;
        }
        return string.Equals(actualHex.Trim(), expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reject zip-slip entries (absolute paths, drive letters, '..' traversal).</summary>
    public static bool IsSafeZipEntry(string entryFullName)
    {
        if (string.IsNullOrWhiteSpace(entryFullName))
        {
            return false;
        }
        string norm = entryFullName.Replace('\\', '/');
        if (norm.StartsWith("/", StringComparison.Ordinal) || norm.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }
        foreach (string seg in norm.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == "..")
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Localized update summary from manifest, falling back gracefully.</summary>
    public static string SummaryFor(UpdateManifest manifest, bool zh) =>
        zh
            ? (!string.IsNullOrWhiteSpace(manifest.SummaryZh) ? manifest.SummaryZh : manifest.SummaryEn)
            : (!string.IsNullOrWhiteSpace(manifest.SummaryEn) ? manifest.SummaryEn : manifest.SummaryZh);

    /// <summary>Single-quote escape for PowerShell literals.</summary>
    public static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>
    /// Generate the detached Windows PowerShell script that waits for the game
    /// to exit, applies the already-verified staged update while preserving
    /// <c>SpireMentor.conf</c>, writes <c>version.json</c>, and relaunches STS2.
    /// </summary>
    public static string BuildWindowsApplyScript(
        int gamePid,
        string stagedModDir,
        string targetModDir,
        string manifestFile,
        string tempRoot,
        bool relaunchSteam = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$gamePid = {gamePid}");
        sb.AppendLine($"$src = {PsQuote(stagedModDir)}");
        sb.AppendLine($"$dst = {PsQuote(targetModDir)}");
        sb.AppendLine($"$manifest = {PsQuote(manifestFile)}");
        sb.AppendLine($"$tmpRoot = {PsQuote(tempRoot)}");
        sb.AppendLine("Write-Host '=== STS2-AI-Advisor 自动更新器 ===' -ForegroundColor Cyan");
        sb.AppendLine("Write-Host '正在等待杀戮尖塔 2 退出...' -ForegroundColor Yellow");
        sb.AppendLine("for ($i = 0; $i -lt 200; $i++) {");
        sb.AppendLine("    if (-not (Get-Process -Id $gamePid -ErrorAction SilentlyContinue)) { break }");
        sb.AppendLine("    Start-Sleep -Milliseconds 300");
        sb.AppendLine("}");
        sb.AppendLine("Get-Process -Name 'SimAdvisor' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("Start-Sleep -Milliseconds 400");
        sb.AppendLine("try {");
        sb.AppendLine("    $confPath = Join-Path $dst 'SpireMentor.conf'");
        sb.AppendLine("    $confBackup = Join-Path $tmpRoot 'SpireMentor.conf.bak'");
        sb.AppendLine("    if (Test-Path $confPath) { Copy-Item $confPath $confBackup -Force }");
        sb.AppendLine("    New-Item -ItemType Directory -Force -Path $dst | Out-Null");
        sb.AppendLine("    Write-Host '正在覆盖新版本文件（保留你的 SpireMentor.conf）...' -ForegroundColor Yellow");
        sb.AppendLine("    $srcRoot = (Resolve-Path $src).Path");
        sb.AppendLine("    $srcE2e = Join-Path $srcRoot 'SimAdvisor\\data\\e2e'");
        sb.AppendLine("    $dstE2e = Join-Path $dst 'SimAdvisor\\data\\e2e'");
        sb.AppendLine("    if ((Test-Path $srcE2e) -and (Test-Path $dstE2e)) {");
        sb.AppendLine("        $keepE2e = @(Get-ChildItem -Path $srcE2e -Filter '*.e2ew' -File | ForEach-Object Name)");
        sb.AppendLine("        if ($keepE2e.Count -gt 0) {");
        sb.AppendLine("            Get-ChildItem -Path $dstE2e -Filter '*.e2ew' -File | Where-Object { $keepE2e -notcontains $_.Name } | Remove-Item -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    Get-ChildItem -Path $srcRoot -Recurse -File | ForEach-Object {");
        sb.AppendLine("        $rel = $_.FullName.Substring($srcRoot.Length).TrimStart('\\', '/')");
        sb.AppendLine("        if ($rel -ieq 'SpireMentor.conf') { return }");
        sb.AppendLine("        $outFile = Join-Path $dst $rel");
        sb.AppendLine("        $outDir = Split-Path -Parent $outFile");
        sb.AppendLine("        if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }");
        sb.AppendLine("        Copy-Item $_.FullName $outFile -Force");
        sb.AppendLine("    }");
        sb.AppendLine("    if (Test-Path $confBackup) { Copy-Item $confBackup $confPath -Force }");
        sb.AppendLine("    if (Test-Path $manifest) { Copy-Item $manifest (Join-Path $dst 'version.json') -Force }");
        sb.AppendLine("    Write-Host '更新完成！' -ForegroundColor Green");
        if (relaunchSteam)
        {
            sb.AppendLine("    Write-Host '正在通过 Steam 重新启动杀戮尖塔 2...' -ForegroundColor Cyan");
            sb.AppendLine($"    Start-Process 'steam://rungameid/{SteamAppId}'");
        }
        sb.AppendLine("    Start-Sleep -Seconds 2");
        sb.AppendLine("    Remove-Item -Recurse -Force $tmpRoot -ErrorAction SilentlyContinue");
        sb.AppendLine("} catch {");
        sb.AppendLine("    Write-Host ('更新失败: ' + $_.Exception.Message) -ForegroundColor Red");
        sb.AppendLine("    Read-Host '按回车键关闭窗口'");
        sb.AppendLine("    exit 1");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
