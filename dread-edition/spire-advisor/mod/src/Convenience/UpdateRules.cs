using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace SpireAdvisor.Convenience;

public sealed record UpdateAsset(string Url, string? Sha256, int SizeMb);

public sealed record UpdateManifest(
    string Build,
    string ModelVersion,
    string GameVersion,
    string SummaryZh,
    string SummaryEn,
    string ReleaseUrl,
    UpdateAsset? ModOnly,
    UpdateAsset? FullFp16,
    string RawJson);

public sealed record UpdatePlan(
    string CurrentBuild,
    string CurrentModelVersion,
    UpdateManifest Remote,
    UpdateAsset? Asset,
    bool IsFullPackage,
    bool ModelsChanged,
    string ManualCommand);

/// <summary>
/// Pure, game-free manifest parsing, build/model comparison, zip-slip validation, and detached apply-script
/// generation for the unified STS2-AI-Advisor v2 (Windows + Steam Deck / SteamOS native Linux).
/// Zero Godot or sts2.dll references so unit tests verify every rule.
/// </summary>
public static class UpdateRules
{
    public const string RepoSlug = "yuxixi311/STS2-AI-Advisor";
    public const string ReleaseTag = "v2.0.0-unified";
    public const string SteamAppId = "2868840";

    public const string CompiledBuild = "2026.12.22.4";
    public const string CompiledModelVersion = "v2-std6+dread3-fp16";

    public static readonly string[] ManifestUrls =
    {
        $"https://github.com/{RepoSlug}/releases/download/{ReleaseTag}/version_v2.json",
        $"https://raw.githubusercontent.com/{RepoSlug}/dread-mode/version_v2.json",
        $"https://raw.githubusercontent.com/{RepoSlug}/main/version_v2.json",
    };

    /// <summary>Appends a cache-busting timestamp query parameter so CDN/proxy caches never serve stale manifests.</summary>
    public static string WithCacheBuster(string url, long unixSeconds)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }
        char sep = url.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return $"{url}{sep}t={unixSeconds}";
    }

    /// <summary>
    /// Always trusts the actual running assembly's compiled build for code-update detection, so a stale or
    /// prematurely written version_v2.json on disk can never blind the updater to a newer DLL release.
    /// </summary>
    public static string ResolveEffectiveLocalBuild(string compiledBuild, string? manifestBuild)
    {
        if (!string.IsNullOrWhiteSpace(compiledBuild))
        {
            return compiledBuild.Trim();
        }
        return (manifestBuild ?? "").Trim();
    }

    /// <summary>Selects the newest valid manifest across multiple mirrored/CDN endpoints.</summary>
    public static UpdateManifest? PickNewestManifest(IEnumerable<UpdateManifest?> manifests)
    {
        UpdateManifest? best = null;
        foreach (UpdateManifest? m in manifests)
        {
            if (m == null)
            {
                continue;
            }
            if (best == null)
            {
                best = m;
                continue;
            }
            int cmp = CompareBuild(m.Build, best.Build);
            if (cmp > 0)
            {
                best = m;
            }
            else if (cmp == 0 && best.ModOnly == null && m.ModOnly != null)
            {
                best = m;
            }
        }
        return best;
    }

    public static string DefaultReleaseUrl =>
        $"https://github.com/{RepoSlug}/releases/tag/{ReleaseTag}";

    public static UpdateManifest? ParseManifest(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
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

            UpdateAsset? modOnly = null;
            UpdateAsset? fullFp16 = null;
            if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Object)
            {
                modOnly = ParseAsset(assets, "mod_only");
                fullFp16 = ParseAsset(assets, "full_fp16");
            }

            return new UpdateManifest(
                Build: build.Trim(),
                ModelVersion: modelVersion.Trim(),
                GameVersion: gameVersion.Trim(),
                SummaryZh: summaryZh.Trim(),
                SummaryEn: summaryEn.Trim(),
                ReleaseUrl: releaseUrl.Trim(),
                ModOnly: modOnly,
                FullFp16: fullFp16,
                RawJson: json);
        }
        catch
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

    public static UpdatePlan? Evaluate(
        string currentBuild,
        string currentModelVersion,
        UpdateManifest? remote,
        bool isLinux)
    {
        if (remote == null)
        {
            return null;
        }
        bool buildNewer = CompareBuild(remote.Build, currentBuild) > 0;
        bool modelsChanged = !string.IsNullOrWhiteSpace(remote.ModelVersion)
            && !string.Equals(remote.ModelVersion, currentModelVersion, StringComparison.OrdinalIgnoreCase);
        if (!buildNewer && !modelsChanged)
        {
            return null;
        }
        bool needFull = modelsChanged || remote.ModOnly == null;
        UpdateAsset? asset = needFull ? (remote.FullFp16 ?? remote.ModOnly) : remote.ModOnly;
        bool isFull = asset != null && ReferenceEquals(asset, remote.FullFp16);
        string cmd = asset != null
            ? (isLinux ? $"curl -fL \"{asset.Url}\" -o /tmp/sts2_v2_update.zip" : $"start \"\" \"{asset.Url}\"")
            : remote.ReleaseUrl;
        return new UpdatePlan(currentBuild, currentModelVersion, remote, asset, isFull, modelsChanged, cmd);
    }

    public static bool IsSafeZipEntryPath(string entryFullName, string destinationRoot)
    {
        if (string.IsNullOrWhiteSpace(entryFullName) || Path.IsPathRooted(entryFullName))
        {
            return false;
        }
        string normalizedRoot = Path.GetFullPath(destinationRoot);
        if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            normalizedRoot += Path.DirectorySeparatorChar;
        }
        string full = Path.GetFullPath(Path.Combine(normalizedRoot, entryFullName.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldPreserveFile(string relativePath)
    {
        string name = Path.GetFileName(relativePath);
        return string.Equals(name, "SpireAdvisor.config.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Zero-mouse state machine action for the gamepad L3+LT quick-update chord.</summary>
    public enum QuickUpdateAction
    {
        StartCheckAndAutoApply,
        AttachAutoApplyAndShowModal,
        StartDownloadNow,
        ToggleModalWhileBusy,
        CloseModalUpToDate,
        QuitToApplyRestart,
    }

    /// <summary>
    /// Decides what the gamepad L3+LT quick-update chord should do from the updater's current state:
    ///   - Already applied &amp; waiting for restart -> quit cleanly so the updated DLL activates on relaunch.
    ///   - Downloading -> toggle progress modal visibility without interrupting download.
    ///   - Checking -> arm auto-apply on discovery and show progress modal.
    ///   - Update already discovered -> open modal and begin downloading/installing immediately.
    ///   - Up-to-date with modal open -> close modal cleanly (no mouse needed).
    ///   - Idle &amp; up-to-date -> open modal, run a fresh check, and auto-download/install if a newer build exists.
    /// </summary>
    public static QuickUpdateAction DecideQuickUpdateAction(
        bool checking,
        bool downloading,
        bool appliedWaitingRestart,
        bool hasAvailablePlan,
        bool modalVisible)
    {
        if (appliedWaitingRestart)
        {
            return QuickUpdateAction.QuitToApplyRestart;
        }
        if (downloading)
        {
            return QuickUpdateAction.ToggleModalWhileBusy;
        }
        if (checking)
        {
            return QuickUpdateAction.AttachAutoApplyAndShowModal;
        }
        if (hasAvailablePlan)
        {
            return QuickUpdateAction.StartDownloadNow;
        }
        if (modalVisible)
        {
            return QuickUpdateAction.CloseModalUpToDate;
        }
        return QuickUpdateAction.StartCheckAndAutoApply;
    }

    private static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>
    /// Generate a detached PowerShell apply script that waits for SlayTheSpire2.exe to exit, copies staged
    /// mod/server/vocab (and models when Full), preserves SpireAdvisor.config.json, writes version_v2.json,
    /// and relaunches STS2 via Steam.
    /// </summary>
    public static string BuildWindowsApplyScript(
        int gamePid,
        string stagedModDir,
        string targetModDir,
        string? stagedModelsDir,
        string? targetModelsDir,
        string stagedManifestPath,
        string cleanupDir)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$gamePid = {gamePid}");
        sb.AppendLine($"$srcMod = {PsQuote(stagedModDir)}");
        sb.AppendLine($"$dstMod = {PsQuote(targetModDir)}");
        sb.AppendLine($"$srcModels = {PsQuote(stagedModelsDir ?? "")}");
        sb.AppendLine($"$dstModels = {PsQuote(targetModelsDir ?? "")}");
        sb.AppendLine($"$manifest = {PsQuote(stagedManifestPath)}");
        sb.AppendLine($"$cleanup = {PsQuote(cleanupDir)}");
        sb.AppendLine("for ($i = 0; $i -lt 60; $i++) {");
        sb.AppendLine("  if (-not (Get-Process -Id $gamePid -ErrorAction SilentlyContinue)) { break }");
        sb.AppendLine("  Start-Sleep -Milliseconds 500");
        sb.AppendLine("}");
        sb.AppendLine("Start-Sleep -Milliseconds 600");
        sb.AppendLine("Get-ChildItem -LiteralPath $srcMod -Recurse -File | ForEach-Object {");
        sb.AppendLine("  $rel = $_.FullName.Substring($srcMod.Length).TrimStart('\\','/')");
        sb.AppendLine("  if ([IO.Path]::GetFileName($rel) -ieq 'SpireAdvisor.config.json') { return }");
        sb.AppendLine("  $out = Join-Path $dstMod $rel");
        sb.AppendLine("  $dir = Split-Path -Parent $out");
        sb.AppendLine("  if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }");
        sb.AppendLine("  Copy-Item -LiteralPath $_.FullName -Destination $out -Force");
        sb.AppendLine("}");
        sb.AppendLine("if ($srcModels -and $dstModels -and (Test-Path -LiteralPath $srcModels)) {");
        sb.AppendLine("  New-Item -ItemType Directory -Force -Path $dstModels | Out-Null");
        sb.AppendLine("  Get-ChildItem -LiteralPath $srcModels -Filter '*.pt' -File | ForEach-Object {");
        sb.AppendLine("    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $dstModels $_.Name) -Force");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("if (Test-Path -LiteralPath $manifest) { Copy-Item -LiteralPath $manifest -Destination (Join-Path $dstMod 'version_v2.json') -Force }");
        sb.AppendLine("try { Remove-Item -LiteralPath $cleanup -Recurse -Force -ErrorAction SilentlyContinue } catch {}");
        sb.AppendLine($"try {{ Start-Process 'steam://rungameid/{SteamAppId}' }} catch {{}}");
        return sb.ToString();
    }
}
