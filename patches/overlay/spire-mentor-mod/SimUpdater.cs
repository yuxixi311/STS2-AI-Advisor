// SimUpdater.cs -- in-game update notification + one-click self-updater.
//
// Silently checks GitHub's version.json on startup (background thread, 6 s
// timeout, zero API rate limit, never blocks gameplay or throws when offline).
// When a newer build or model pack is available:
//   * Shows an "⬆ 有新版本" / "⬆ Update" pill beside the Spire Mentor badge.
//   * Clicking it (or More › Panels › Check for updates) opens a clean modal
//     card showing version delta, Chinese/English changelog, and package size.
//   * One-click update downloads with live % progress, verifies SHA-256,
//     validates zip-slip safety, preserves SpireMentor.conf, and applies:
//       - Windows: stops SimAdvisor, spawns a detached PowerShell script that
//         waits for SlayTheSpire2.exe to exit, copies staged files, writes
//         version.json, and relaunches STS2 via Steam, then calls NGame.Quit().
//       - Linux / SteamOS (works right inside Gaming Mode!): stops SimAdvisor,
//         atomically replaces files in-place (POSIX unlinks open inodes
//         cleanly), marks SimAdvisor-linux-x64 executable, writes version.json,
//         and offers a one-click "Quit game to restart" button.
//
// Input-safety contract (SimUiKit.cs): panel & buttons are MouseFilter.Stop
// with FocusMode.None; closes on Esc or "Later".

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace SpireMentor;

internal sealed class SimUpdater
{
    public static readonly SimUpdater Instance = new();

    private const int LayerIndex = 102;
    private const float PanelWidth = 540f;
    private static readonly Color AccentCyan = new(0.32f, 0.84f, 0.96f);
    private static readonly Color AccentGreen = new(0.45f, 0.90f, 0.55f);
    private static readonly Color AccentWarn = new(1.00f, 0.80f, 0.35f);
    private static readonly Color AccentError = new(1.00f, 0.45f, 0.40f);

    private static readonly System.Net.Http.HttpClient Http = CreateClient();

    private readonly object _stateLock = new();
    private UpdatePlan? _plan;
    private bool _checking;
    private bool _downloading;
    private bool _appliedWaitingRestart;
    private bool _dismissedForSession;
    private string _statusMessage = "";
    private Color _statusColor = new(0.82f, 0.86f, 0.94f);
    private double _downloadRatio = -1.0;

    // UI nodes (main thread only)
    private CanvasLayer? _layer;
    private PanelContainer? _panel;
    private Label? _titleLabel;
    private Label? _versionLabel;
    private Label? _summaryLabel;
    private Label? _inRunWarning;
    private ProgressBar? _progressBar;
    private Label? _statusLabel;
    private Button? _updateBtn;
    private Button? _copyBtn;
    private Button? _openBtn;
    private Button? _laterBtn;
    private Godot.Timer? _escWatch;
    private bool _escWasDown;

    private SimUpdater()
    {
    }

    private static System.Net.Http.HttpClient CreateClient()
    {
        var client = new System.Net.Http.HttpClient
        {
            Timeout = TimeSpan.FromSeconds(120),
        };
        try
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"STS2-AI-Advisor/{UpdateRules.CompiledBuild}");
        }
        catch (Exception)
        {
            // Ignore UA formatting issues.
        }
        return client;
    }

    /// <summary>True when a newer build or model is ready and the user has not dismissed the top-right pill.</summary>
    public bool HasPendingBanner
    {
        get
        {
            lock (_stateLock)
            {
                return (_plan != null || _appliedWaitingRestart) && !_dismissedForSession;
            }
        }
    }

    /// <summary>Short pill text shown beside the Spire Mentor badge.</summary>
    public string PillText
    {
        get
        {
            lock (_stateLock)
            {
                if (_appliedWaitingRestart)
                {
                    return L10n.T("✓ Restart to finish");
                }
                if (_downloading)
                {
                    return _downloadRatio >= 0
                        ? L10n.F("⬇ Updating {0}%", (int)Math.Round(_downloadRatio * 100.0))
                        : L10n.T("⬇ Updating…");
                }
                return L10n.T("⬆ Update available");
            }
        }
    }

    /// <summary>
    /// Start the silent startup check once per session (skipped in unattended
    /// autopilot / harness sessions so automated sweeps never touch the network).
    /// </summary>
    public void StartBackgroundCheck()
    {
        if (SimRuntime.Mode == SimMode.Autopilot || SimConfig.Instance.AdvisorAutoplay)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                await CheckCoreAsync(manual: false).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Log($"[SimUpdater] Startup check failed (non-fatal): {ex.Message}");
            }
        });
    }

    /// <summary>Open the update card, starting a fresh check if none has run yet or if already up to date.</summary>
    public void OpenPanelAndCheck(bool forceCheck = false)
    {
        RunOnMainThread(() =>
        {
            if (!EnsureBuilt())
            {
                return;
            }
            _panel!.Visible = true;
            Reposition();
            StartEscWatch();
            RefreshUi();
        });

        bool shouldCheck;
        lock (_stateLock)
        {
            shouldCheck = !_checking && !_downloading && !_appliedWaitingRestart && (forceCheck || _plan == null);
        }
        if (shouldCheck)
        {
            _ = Task.Run(() => CheckCoreAsync(manual: true));
        }
    }

    /// <summary>Open the update panel directly (e.g. clicking the top-right pill).</summary>
    public void OpenPanel() => OpenPanelAndCheck(forceCheck: false);

    public void HidePanel()
    {
        RunOnMainThread(() =>
        {
            if (_panel != null && GodotObject.IsInstanceValid(_panel))
            {
                _panel.Visible = false;
            }
            _escWatch?.Stop();
        });
    }

    // ------------------------------------------------------------------
    // Version check & download/apply pipeline (background threads)
    // ------------------------------------------------------------------

    private async Task CheckCoreAsync(bool manual)
    {
        lock (_stateLock)
        {
            if (_checking || _downloading)
            {
                return;
            }
            _checking = true;
            if (manual)
            {
                _statusMessage = L10n.T("Checking for updates…");
                _statusColor = AccentCyan;
            }
        }
        RunOnMainThread(RefreshUi);

        try
        {
            UpdateManifest? local = ReadLocalManifest();
            UpdateManifest? remote = await FetchRemoteManifestAsync().ConfigureAwait(false);
            if (remote == null)
            {
                lock (_stateLock)
                {
                    if (manual)
                    {
                        _statusMessage = L10n.T("Could not reach GitHub right now. Check your network or click Open GitHub.");
                        _statusColor = AccentWarn;
                    }
                }
                return;
            }

            UpdatePlan? plan = UpdateRules.Evaluate(
                local,
                UpdateRules.CompiledBuild,
                UpdateRules.CompiledModelVersion,
                remote,
                isWindows: OperatingSystem.IsWindows(),
                isLinux: OperatingSystem.IsLinux());

            lock (_stateLock)
            {
                _plan = plan;
                if (plan != null)
                {
                    _dismissedForSession = false;
                    _statusMessage = "";
                    Logger.Log(
                        $"[SimUpdater] Update available: {plan.CurrentBuild} -> {plan.Remote.Build} " +
                        $"(modelsChanged={plan.ModelsChanged}, full={plan.IsFullPackage})");
                }
                else if (manual)
                {
                    string cur = local?.Build ?? UpdateRules.CompiledBuild;
                    _statusMessage = L10n.F("Already up to date ({0}).", cur);
                    _statusColor = AccentGreen;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[SimUpdater] Version check error: {ex.Message}");
            lock (_stateLock)
            {
                if (manual)
                {
                    _statusMessage = L10n.F("Update check failed: {0}", ex.Message);
                    _statusColor = AccentError;
                }
            }
        }
        finally
        {
            lock (_stateLock)
            {
                _checking = false;
            }
            RunOnMainThread(() =>
            {
                RefreshUi();
                SimToolbar.Instance.SetNote(null); // trigger toolbar refresh so pill appears promptly
            });
        }
    }

    private static async Task<UpdateManifest?> FetchRemoteManifestAsync()
    {
        long minuteBucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        foreach (string baseUrl in UpdateRules.ManifestUrls)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                string url = $"{baseUrl}?t={minuteBucket}";
                using HttpResponseMessage resp = await Http.GetAsync(url, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }
                string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                UpdateManifest? parsed = UpdateRules.ParseManifest(body);
                if (parsed != null)
                {
                    return parsed;
                }
            }
            catch (Exception)
            {
                // Try next mirror URL quietly.
            }
        }
        return null;
    }

    private static string? ModDir()
    {
        try
        {
            string loc = Assembly.GetExecutingAssembly().Location;
            return string.IsNullOrWhiteSpace(loc) ? null : Path.GetDirectoryName(loc);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static UpdateManifest? ReadLocalManifest()
    {
        try
        {
            string? dir = ModDir();
            if (dir == null)
            {
                return null;
            }
            string path = Path.Combine(dir, "version.json");
            if (!File.Exists(path))
            {
                return null;
            }
            return UpdateRules.ParseManifest(File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void StartDownloadAndApply()
    {
        UpdatePlan? plan;
        lock (_stateLock)
        {
            if (_appliedWaitingRestart)
            {
                RunOnMainThread(QuitGameSafely);
                return;
            }
            if (_downloading || _plan == null)
            {
                return;
            }
            plan = _plan;
            _downloading = true;
            _downloadRatio = 0.0;
            _statusMessage = L10n.T("Preparing download…");
            _statusColor = AccentCyan;
        }
        RunOnMainThread(RefreshUi);

        _ = Task.Run(() => DownloadAndApplyAsync(plan));
    }

    private async Task DownloadAndApplyAsync(UpdatePlan plan)
    {
        string? modDir = ModDir();
        if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
        {
            FailDownload(L10n.T("Could not locate mods/SpireMentor directory. Please use Copy update command."));
            return;
        }
        if (plan.Asset == null)
        {
            FailDownload(L10n.T("No automatic package for this platform. Please click Open GitHub or Copy update command."));
            return;
        }
        if (!CanWriteDirectory(modDir))
        {
            FailDownload(L10n.T("No write permission to the game folder. Please click Copy update command and run it as administrator."));
            return;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "SpireMentorUpdate_" + Guid.NewGuid().ToString("N")[..8]);
        string zipPath = Path.Combine(tempRoot, "update.zip");
        string extractDir = Path.Combine(tempRoot, "extract");
        string manifestPath = Path.Combine(tempRoot, "version.json");
        Directory.CreateDirectory(tempRoot);

        try
        {
            // 1. Download archive with streaming progress
            SetProgress(0.0, L10n.T("Connecting to GitHub release…"), AccentCyan);
            using (HttpResponseMessage resp = await Http.GetAsync(plan.Asset.Url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long totalBytes = resp.Content.Headers.ContentLength ?? (plan.Asset.SizeMb > 0 ? plan.Asset.SizeMb * 1024L * 1024L : -1L);
                await using Stream netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using FileStream fileStream = File.Create(zipPath);
                byte[] buffer = new byte[64 * 1024];
                long downloaded = 0;
                long lastUiTick = System.Environment.TickCount64;
                while (true)
                {
                    int read = await netStream.ReadAsync(buffer).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }
                    await fileStream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                    downloaded += read;
                    long now = System.Environment.TickCount64;
                    if (now - lastUiTick >= 180)
                    {
                        lastUiTick = now;
                        double ratio = totalBytes > 0 ? Math.Clamp((double)downloaded / totalBytes, 0.0, 0.99) : -1.0;
                        string msg = totalBytes > 0
                            ? L10n.F("Downloading update: {0}% ({1} / {2} MB)…",
                                (int)Math.Round(ratio * 100.0),
                                (downloaded / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture),
                                (totalBytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture))
                            : L10n.F("Downloading update: {0} MB…",
                                (downloaded / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture));
                        SetProgress(ratio, msg, AccentCyan);
                    }
                }
            }

            // 2. Verify SHA-256 integrity
            SetProgress(1.0, L10n.T("Verifying package integrity (SHA-256)…"), AccentCyan);
            string actualSha = ComputeSha256Hex(zipPath);
            if (!UpdateRules.VerifySha256(actualSha, plan.Asset.Sha256))
            {
                FailDownload(L10n.T("Download integrity check (SHA-256) failed. Please retry or use Copy update command."));
                TryDeleteDir(tempRoot);
                return;
            }

            // 3. Extract safely (zip-slip guarded)
            SetProgress(1.0, L10n.T("Extracting update files…"), AccentCyan);
            ExtractZipSafely(zipPath, extractDir);
            string stagedModDir = Path.Combine(extractDir, "mods", "SpireMentor");
            if (!File.Exists(Path.Combine(stagedModDir, "SpireMentor.dll")))
            {
                FailDownload(L10n.T("Update archive is missing SpireMentor.dll. Aborted safely."));
                TryDeleteDir(tempRoot);
                return;
            }
            File.WriteAllText(manifestPath, plan.Remote.RawJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            // 4. Stop bundled advisor process so SimAdvisor binary is unlocked
            SimAdvisorProcess.Stop();

            if (OperatingSystem.IsWindows())
            {
                SetProgress(1.0, L10n.T("Applying update — closing game and restarting…"), AccentGreen);
                string psScriptPath = Path.Combine(tempRoot, "apply_update.ps1");
                string scriptText = UpdateRules.BuildWindowsApplyScript(
                    gamePid: System.Environment.ProcessId,
                    stagedModDir: stagedModDir,
                    targetModDir: modDir,
                    manifestFile: manifestPath,
                    tempRoot: tempRoot,
                    relaunchSteam: true);
                // UTF-8 with BOM so Windows PowerShell 5.1 reads Chinese messages cleanly.
                File.WriteAllText(psScriptPath, scriptText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{psScriptPath}\"",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Normal,
                };
                Process.Start(psi);

                // Give PowerShell a moment to start watching our PID, then exit gracefully.
                await Task.Delay(500).ConfigureAwait(false);
                RunOnMainThread(QuitGameSafely);
                return;
            }

            // Linux / SteamOS: POSIX allows atomic overwrite of loaded DLLs and
            // executables in-place (works directly inside Steam Deck Gaming Mode).
            SetProgress(1.0, L10n.T("Installing files in place…"), AccentCyan);
            ApplyInPlaceUnix(stagedModDir, modDir, manifestPath);
            TryDeleteDir(tempRoot);

            lock (_stateLock)
            {
                _downloading = false;
                _appliedWaitingRestart = true;
                _plan = null;
                _downloadRatio = 1.0;
                _statusMessage = L10n.T("Update installed! Restart Slay the Spire 2 to load the new version.");
                _statusColor = AccentGreen;
            }
            RunOnMainThread(RefreshUi);
        }
        catch (Exception ex)
        {
            Logger.Log($"[SimUpdater] Download/apply failed: {ex}");
            FailDownload(L10n.F("Update failed: {0}", ex.Message));
            TryDeleteDir(tempRoot);
        }
    }

    private static void ApplyInPlaceUnix(string stagedModDir, string targetModDir, string manifestPath)
    {
        string srcRoot = Path.GetFullPath(stagedModDir);
        foreach (string srcFile in Directory.GetFiles(srcRoot, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcRoot, srcFile);
            if (rel.Equals("SpireMentor.conf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string dstFile = Path.Combine(targetModDir, rel);
            string? dstDir = Path.GetDirectoryName(dstFile);
            if (!string.IsNullOrEmpty(dstDir))
            {
                Directory.CreateDirectory(dstDir);
            }
            string tmpDst = dstFile + ".updating";
            File.Copy(srcFile, tmpDst, overwrite: true);
            File.Move(tmpDst, dstFile, overwrite: true);
        }
        File.Copy(manifestPath, Path.Combine(targetModDir, "version.json"), overwrite: true);
        string linuxBin = Path.Combine(targetModDir, "SimAdvisor", "SimAdvisor-linux-x64");
        if (File.Exists(linuxBin) && !OperatingSystem.IsWindows())
        {
            try
            {
#pragma warning disable CA1416
                File.SetUnixFileMode(linuxBin,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
#pragma warning restore CA1416
            }
            catch (Exception ex)
            {
                Logger.Log($"[SimUpdater] chmod +x failed: {ex.Message}");
            }
        }
    }

    private static void ExtractZipSafely(string zipPath, string extractDir)
    {
        Directory.CreateDirectory(extractDir);
        string fullRoot = Path.GetFullPath(extractDir);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullRoot += Path.DirectorySeparatorChar;
        }
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue; // directory entry
            }
            if (!UpdateRules.IsSafeZipEntry(entry.FullName))
            {
                throw new InvalidDataException($"Unsafe zip entry rejected: {entry.FullName}");
            }
            string dstPath = Path.GetFullPath(Path.Combine(extractDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            if (!dstPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Zip entry escapes extract root: {entry.FullName}");
            }
            string? parent = Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
            entry.ExtractToFile(dstPath, overwrite: true);
        }
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using FileStream fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool CanWriteDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".spire_mentor_write_test_{System.Environment.ProcessId}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception)
        {
            // Best-effort cleanup.
        }
    }

    private void SetProgress(double ratio, string message, Color color)
    {
        lock (_stateLock)
        {
            _downloadRatio = ratio;
            _statusMessage = message;
            _statusColor = color;
        }
        RunOnMainThread(RefreshUi);
    }

    private void FailDownload(string message)
    {
        lock (_stateLock)
        {
            _downloading = false;
            _downloadRatio = -1.0;
            _statusMessage = message;
            _statusColor = AccentError;
        }
        RunOnMainThread(RefreshUi);
    }

    private static void QuitGameSafely()
    {
        try
        {
            if (NGame.Instance != null && GodotObject.IsInstanceValid(NGame.Instance))
            {
                NGame.Instance.Quit();
                return;
            }
            if (Engine.GetMainLoop() is SceneTree tree)
            {
                tree.Quit(0);
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[SimUpdater] Quit failed: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // In-game modal card UI (main thread only)
    // ------------------------------------------------------------------

    private bool EnsureBuilt()
    {
        if (_layer != null && GodotObject.IsInstanceValid(_layer))
        {
            return true;
        }
        try
        {
            if (Engine.GetMainLoop() is not SceneTree tree)
            {
                return false;
            }
            var layer = new CanvasLayer
            {
                Name = "SpireMentorUpdaterLayer",
                Layer = LayerIndex,
            };

            var panel = new PanelContainer
            {
                Name = "SpireMentorUpdaterPanel",
                MouseFilter = Control.MouseFilterEnum.Stop,
                CustomMinimumSize = new Vector2(PanelWidth, 0f),
                Visible = false,
            };
            StyleBoxFlat style = SimUiKit.PanelStyle();
            style.BgColor = new Color(0.06f, 0.07f, 0.10f, 0.96f);
            style.BorderColor = AccentCyan;
            style.SetBorderWidthAll(2);
            style.ContentMarginLeft = 18f;
            style.ContentMarginRight = 18f;
            style.ContentMarginTop = 14f;
            style.ContentMarginBottom = 14f;
            panel.AddThemeStyleboxOverride("panel", style);

            var box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            box.AddThemeConstantOverride("separation", 10);

            _titleLabel = SimUiKit.SmallLabel(L10n.T("Spire Mentor Update"), Colors.White, 18);
            box.AddChild(_titleLabel);

            _versionLabel = WrapLabel(AccentCyan, 14);
            box.AddChild(_versionLabel);

            _summaryLabel = WrapLabel(new Color(0.90f, 0.92f, 0.96f), 14);
            box.AddChild(_summaryLabel);

            _inRunWarning = WrapLabel(AccentWarn, 13);
            _inRunWarning.Visible = false;
            box.AddChild(_inRunWarning);

            _progressBar = new ProgressBar
            {
                MinValue = 0,
                MaxValue = 100,
                Value = 0,
                ShowPercentage = false,
                CustomMinimumSize = new Vector2(PanelWidth - 36f, 10f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Visible = false,
            };
            box.AddChild(_progressBar);

            _statusLabel = WrapLabel(new Color(0.80f, 0.84f, 0.92f), 13);
            _statusLabel.Visible = false;
            box.AddChild(_statusLabel);

            var buttons = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            buttons.AddThemeConstantOverride("separation", 8);

            _updateBtn = SimUiKit.MakeButton(L10n.T("Update now"), "", OnPrimaryButtonClicked);
            SimUiKit.SetLit(_updateBtn, AccentCyan);
            buttons.AddChild(_updateBtn);

            _copyBtn = SimUiKit.MakeButton(L10n.T("Copy command"), "", CopyManualCommand);
            buttons.AddChild(_copyBtn);

            _openBtn = SimUiKit.MakeButton(L10n.T("Open GitHub"), "", OpenReleasePage);
            buttons.AddChild(_openBtn);

            _laterBtn = SimUiKit.MakeButton(L10n.T("Later"), "", DismissForSession);
            buttons.AddChild(_laterBtn);

            box.AddChild(buttons);
            panel.AddChild(box);
            layer.AddChild(panel);

            var escWatch = new Godot.Timer
            {
                Name = "SpireMentorUpdaterEscWatch",
                WaitTime = 0.05,
                Autostart = false,
                OneShot = false,
            };
            escWatch.Connect(Godot.Timer.SignalName.Timeout, Callable.From(OnEscWatch));
            layer.AddChild(escWatch);

            tree.Root.AddChildSafely(layer);
            _layer = layer;
            _panel = panel;
            _escWatch = escWatch;
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"[SimUpdater] Build UI failed: {ex.Message}");
            return false;
        }
    }

    private static Label WrapLabel(Color color, int fontSize)
    {
        Label lbl = SimUiKit.SmallLabel("", color, fontSize);
        lbl.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        lbl.CustomMinimumSize = new Vector2(PanelWidth - 36f, 0f);
        return lbl;
    }

    private void RefreshUi()
    {
        if (_panel == null || !GodotObject.IsInstanceValid(_panel))
        {
            return;
        }
        UpdatePlan? plan;
        bool checking;
        bool downloading;
        bool applied;
        string statusMsg;
        Color statusColor;
        double ratio;
        lock (_stateLock)
        {
            plan = _plan;
            checking = _checking;
            downloading = _downloading;
            applied = _appliedWaitingRestart;
            statusMsg = _statusMessage;
            statusColor = _statusColor;
            ratio = _downloadRatio;
        }

        bool zh = L10n.Lang == "zh";
        if (applied)
        {
            _titleLabel!.Text = L10n.T("Update Complete");
            _versionLabel!.Text = L10n.T("New version installed (your SpireMentor.conf was kept).");
            _summaryLabel!.Text = L10n.T("Click Quit Game below, then launch Slay the Spire 2 again to use the new version.");
            _inRunWarning!.Visible = false;
            _updateBtn!.Text = L10n.T("Quit game");
            _updateBtn.Disabled = false;
            SimUiKit.SetLit(_updateBtn, AccentGreen);
        }
        else if (plan != null)
        {
            _titleLabel!.Text = L10n.T("Spire Mentor Update Available");
            string kindTag = plan.ModelsChanged
                ? L10n.T("includes new AI model")
                : plan.IsFullPackage ? L10n.T("full bundle") : L10n.T("fast hotfix");
            string sizeTag = plan.Asset is { SizeMb: > 0 } a ? $" · ~{a.SizeMb} MB" : "";
            _versionLabel!.Text = L10n.F("Current: {0}  →  Latest: {1}  ({2}{3})",
                plan.CurrentBuild, plan.Remote.Build, kindTag, sizeTag);
            string summary = UpdateRules.SummaryFor(plan.Remote, zh);
            _summaryLabel!.Text = string.IsNullOrWhiteSpace(summary)
                ? L10n.T("A newer version of STS2-AI-Advisor is available.")
                : summary;

            bool inRun = SafeInRun();
            _inRunWarning!.Visible = inRun && OperatingSystem.IsWindows() && !downloading;
            _inRunWarning.Text = L10n.T("Note: you are currently in a run. One-click update will close and restart the game (safe to update from main menu or between rooms).");

            _updateBtn!.Text = downloading
                ? L10n.T("Updating…")
                : OperatingSystem.IsWindows()
                    ? L10n.T("Download & Restart")
                    : L10n.T("Download & Install");
            _updateBtn.Disabled = downloading || plan.Asset == null;
            SimUiKit.SetLit(_updateBtn, AccentCyan);
        }
        else
        {
            UpdateManifest? local = ReadLocalManifest();
            string cur = local?.Build ?? UpdateRules.CompiledBuild;
            _titleLabel!.Text = L10n.T("Spire Mentor Update");
            _versionLabel!.Text = L10n.F("Current build: {0}", cur);
            _summaryLabel!.Text = checking
                ? L10n.T("Checking GitHub for the latest build and AI models…")
                : L10n.T("You can re-check anytime from More › Panels › Check for updates.");
            _inRunWarning!.Visible = false;
            _updateBtn!.Text = L10n.T("Check again");
            _updateBtn.Disabled = checking;
            SimUiKit.SetLit(_updateBtn, null);
        }

        _copyBtn!.Disabled = downloading;
        _laterBtn!.Disabled = downloading;
        _laterBtn.Text = plan != null && !applied ? L10n.T("Later") : L10n.T("Close");

        _progressBar!.Visible = downloading && ratio >= 0;
        if (ratio >= 0)
        {
            _progressBar.Value = Math.Clamp(ratio * 100.0, 0.0, 100.0);
        }
        _statusLabel!.Visible = !string.IsNullOrWhiteSpace(statusMsg);
        _statusLabel.Text = statusMsg;
        _statusLabel.AddThemeColorOverride("font_color", statusColor);

        if (plan == null && !applied && !checking)
        {
            // Re-purpose primary button as "Check again" when up to date.
            // Click handler dispatches cleanly via OnPrimaryClicked.
        }

        Reposition();
    }

    private void OnPrimaryButtonClicked()
    {
        bool needCheck;
        lock (_stateLock)
        {
            needCheck = _plan == null && !_appliedWaitingRestart && !_downloading && !_checking;
        }
        if (needCheck)
        {
            _ = Task.Run(() => CheckCoreAsync(manual: true));
            return;
        }
        StartDownloadAndApply();
    }

    private void CopyManualCommand()
    {
        try
        {
            UpdatePlan? plan;
            lock (_stateLock) { plan = _plan; }
            string cmd = plan?.ManualCommand ?? UpdateRules.ManualCommand(OperatingSystem.IsWindows(), needsFull: true);
            DisplayServer.ClipboardSet(cmd);
            lock (_stateLock)
            {
                _statusMessage = L10n.T("Update command copied to clipboard!");
                _statusColor = AccentGreen;
            }
            RefreshUi();
        }
        catch (Exception ex)
        {
            Logger.Log($"[SimUpdater] Clipboard copy failed: {ex.Message}");
        }
    }

    private void OpenReleasePage()
    {
        try
        {
            UpdatePlan? plan;
            lock (_stateLock) { plan = _plan; }
            string url = plan?.Remote.ReleaseUrl ?? UpdateRules.DefaultReleaseUrl;
            OS.ShellOpen(url);
        }
        catch (Exception ex)
        {
            Logger.Log($"[SimUpdater] Open GitHub failed: {ex.Message}");
        }
    }

    private void DismissForSession()
    {
        lock (_stateLock)
        {
            if (_downloading)
            {
                return;
            }
            _dismissedForSession = true;
        }
        HidePanel();
    }

    private static bool SafeInRun()
    {
        try
        {
            return RunManager.Instance?.DebugOnlyGetState() != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void StartEscWatch()
    {
        if (_escWatch != null && GodotObject.IsInstanceValid(_escWatch))
        {
            _escWasDown = Input.IsKeyPressed(Key.Escape);
            _escWatch.Start();
        }
    }

    private void OnEscWatch()
    {
        try
        {
            if (_panel == null || !GodotObject.IsInstanceValid(_panel) || !_panel.Visible)
            {
                _escWatch?.Stop();
                return;
            }
            bool esc = Input.IsKeyPressed(Key.Escape);
            if (esc && !_escWasDown)
            {
                bool busy;
                lock (_stateLock) { busy = _downloading; }
                if (!busy)
                {
                    HidePanel();
                }
            }
            _escWasDown = esc;
        }
        catch (Exception)
        {
            // Ignore watch error.
        }
    }

    private void Reposition()
    {
        if (_panel == null || !GodotObject.IsInstanceValid(_panel))
        {
            return;
        }
        Vector2 view = _panel.GetViewportRect().Size;
        Vector2 size = _panel.GetCombinedMinimumSize();
        float x = Math.Max(16f, (view.X - size.X) * 0.5f);
        float y = Math.Max(48f, (view.Y - size.Y) * 0.42f);
        _panel.Position = new Vector2(x, y);
        _panel.Size = size;
    }

    private static void RunOnMainThread(Action action)
    {
        try
        {
            if (NGame.IsMainThread())
            {
                action();
            }
            else
            {
                Callable.From(() =>
                {
                    try { action(); }
                    catch (Exception ex) { Logger.Log($"[SimUpdater] UI dispatch failed: {ex.Message}"); }
                }).CallDeferred();
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[SimUpdater] Dispatch failed: {ex.Message}");
        }
    }
}
