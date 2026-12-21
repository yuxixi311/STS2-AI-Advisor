using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using SpireAdvisor.Decisions;
using SpireAdvisor.Ui;

namespace SpireAdvisor.Convenience;

/// <summary>
/// In-game update checker and one-click self-updater for Windows and Steam Deck (SteamOS native Linux).
/// Checks version_v2.json silently on startup (8 s timeout, never blocks gameplay), displays a compact update
/// badge in HUD / Settings when a newer build or fp16 model pack is published, downloads with live progress,
/// verifies SHA-256 and zip-slip safety, preserves SpireAdvisor.config.json and ~/.spireadvisor venv, and applies.
/// </summary>
public sealed class SelfUpdater
{
    public static readonly SelfUpdater Instance = new SelfUpdater();

    private static readonly System.Net.Http.HttpClient Http = CreateClient();

    private readonly object _lock = new object();
    private UpdatePlan? _plan;
    private bool _checking;
    private bool _downloading;
    private bool _appliedWaitingRestart;
    private string _status = "";
    private double _ratio = -1.0;
    private bool _manualTriggered;
    private bool _autoApplyOnFound;

    // Modal UI (main thread only)
    private CanvasLayer? _layer;
    private PanelContainer? _panel;
    private Label? _titleLabel;
    private Label? _verLabel;
    private Label? _summaryLabel;
    private ProgressBar? _bar;
    private Label? _statusLabel;
    private Button? _actionBtn;
    private Button? _closeBtn;

    public event Action? StateChanged;

    private SelfUpdater() { }

    private static System.Net.Http.HttpClient CreateClient()
    {
        System.Net.Http.HttpClient c = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        try
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd($"STS2-AI-Advisor/{UpdateRules.CompiledBuild}");
        }
        catch { }
        return c;
    }

    public bool HasUpdateAvailable
    {
        get { lock (_lock) { return _plan != null || _appliedWaitingRestart; } }
    }

    public bool IsBusy
    {
        get { lock (_lock) { return _checking || _downloading; } }
    }

    public string ShortStatus
    {
        get
        {
            lock (_lock)
            {
                bool zh = Labels.Chinese;
                if (_appliedWaitingRestart)
                {
                    return zh ? "已安装更新 · 按 L3+LT 退出生效" : "Update applied · L3+LT to quit";
                }
                if (_downloading)
                {
                    int pct = _ratio >= 0 ? (int)Math.Round(_ratio * 100) : 0;
                    return zh ? $"下载更新中 {pct}%..." : $"Downloading {pct}%...";
                }
                if (_checking)
                {
                    return zh ? "正在检查更新..." : "Checking updates...";
                }
                if (_plan != null)
                {
                    string tag = _plan.IsFullPackage
                        ? (zh ? $"含新权重 ~{_plan.Asset?.SizeMb ?? 0}MB" : $"w/ models ~{_plan.Asset?.SizeMb ?? 0}MB")
                        : (zh ? $"热更 ~{_plan.Asset?.SizeMb ?? 3}MB" : $"hotfix ~{_plan.Asset?.SizeMb ?? 3}MB");
                    return zh ? $"⬆ 新版本 {_plan.Remote.Build} ({tag} · L3+LT)" : $"⬆ Update {_plan.Remote.Build} ({tag} · L3+LT)";
                }
                return string.IsNullOrEmpty(_status)
                    ? (zh ? $"当前 v{Entry.Version} ({ReadLocalBuild()})" : $"Current v{Entry.Version} ({ReadLocalBuild()})")
                    : _status;
            }
        }
    }

    public string ReadLocalBuild()
    {
        UpdateManifest? local = ReadLocalManifest();
        return UpdateRules.ResolveEffectiveLocalBuild(UpdateRules.CompiledBuild, local?.Build);
    }

    public string ReadLocalModelVersion()
    {
        UpdateManifest? local = ReadLocalManifest();
        return local != null && !string.IsNullOrWhiteSpace(local.ModelVersion) ? local.ModelVersion : UpdateRules.CompiledModelVersion;
    }

    private UpdateManifest? ReadLocalManifest()
    {
        try
        {
            string p = Path.Combine(Entry.ModDir, "version_v2.json");
            if (File.Exists(p))
            {
                return UpdateRules.ParseManifest(File.ReadAllText(p, Encoding.UTF8));
            }
        }
        catch { }
        return null;
    }

    public void CheckInBackground(bool manual = false, bool autoApplyOnFound = false)
    {
        lock (_lock)
        {
            if (_checking || _downloading)
            {
                if (autoApplyOnFound && _checking)
                {
                    _autoApplyOnFound = true;
                }
                if (manual)
                {
                    Callable.From(ShowModal).CallDeferred();
                }
                return;
            }
            _checking = true;
            _manualTriggered = manual;
            _autoApplyOnFound = autoApplyOnFound;
            _status = autoApplyOnFound
                ? (Labels.Chinese ? "正在检查更新（发现新版将自动下载安装）..." : "Checking for updates (auto-install if found)...")
                : (Labels.Chinese ? "正在连接 GitHub 检查更新..." : "Checking GitHub for updates...");
        }
        NotifyChanged();
        if (manual)
        {
            Callable.From(ShowModal).CallDeferred();
        }
        _ = Task.Run(CheckWorkerAsync);
    }

    /// <summary>
    /// Zero-mouse gamepad quick-update entry point (L3 + LT):
    ///   - If an update is already found -> immediately opens modal and downloads/installs it.
    ///   - If idle -> opens modal, checks all mirrors, and auto-downloads/installs if a newer build is found.
    ///   - If already installed on SteamOS/Linux -> quits cleanly so relaunching activates the new version.
    ///   - If downloading -> toggles progress modal visibility.
    ///   - If already up-to-date with modal open -> closes modal cleanly.
    /// </summary>
    public void TriggerQuickUpdate()
    {
        UpdateRules.QuickUpdateAction action;
        lock (_lock)
        {
            bool modalVisible = _layer != null && GodotObject.IsInstanceValid(_layer) && _layer.Visible;
            action = UpdateRules.DecideQuickUpdateAction(
                checking: _checking,
                downloading: _downloading,
                appliedWaitingRestart: _appliedWaitingRestart,
                hasAvailablePlan: _plan != null && _plan.Asset != null,
                modalVisible: modalVisible);
            if (action == UpdateRules.QuickUpdateAction.AttachAutoApplyAndShowModal)
            {
                _autoApplyOnFound = true;
                _manualTriggered = true;
                _status = Labels.Chinese
                    ? "正在检查更新（发现新版将自动下载安装）..."
                    : "Checking for updates (auto-install if found)...";
            }
        }
        Log.Info($"SelfUpdater quick-update chord -> {action}");
        switch (action)
        {
            case UpdateRules.QuickUpdateAction.QuitToApplyRestart:
                try { NGame.Instance?.Quit(); } catch { }
                break;
            case UpdateRules.QuickUpdateAction.ToggleModalWhileBusy:
                Callable.From(() =>
                {
                    if (_layer != null && GodotObject.IsInstanceValid(_layer) && _layer.Visible)
                    {
                        _layer.Visible = false;
                    }
                    else
                    {
                        ShowModal();
                    }
                }).CallDeferred();
                break;
            case UpdateRules.QuickUpdateAction.AttachAutoApplyAndShowModal:
                NotifyChanged();
                OpenModal();
                break;
            case UpdateRules.QuickUpdateAction.StartDownloadNow:
                OpenModal();
                StartDownload();
                break;
            case UpdateRules.QuickUpdateAction.CloseModalUpToDate:
                Callable.From(() =>
                {
                    if (_layer != null && GodotObject.IsInstanceValid(_layer))
                    {
                        _layer.Visible = false;
                    }
                }).CallDeferred();
                break;
            case UpdateRules.QuickUpdateAction.StartCheckAndAutoApply:
                CheckInBackground(manual: true, autoApplyOnFound: true);
                break;
        }
    }

    private async Task CheckWorkerAsync()
    {
        try
        {
            long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Task<UpdateManifest?>[] tasks = new Task<UpdateManifest?>[UpdateRules.ManifestUrls.Length];
            for (int i = 0; i < UpdateRules.ManifestUrls.Length; i++)
            {
                string baseUrl = UpdateRules.ManifestUrls[i];
                tasks[i] = FetchManifestAsync(baseUrl, ts);
            }
            UpdateManifest?[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
            UpdateManifest? remote = UpdateRules.PickNewestManifest(results);
            string curBuild = ReadLocalBuild();
            string curModel = ReadLocalModelVersion();
            bool isLinux = OperatingSystem.IsLinux();
            UpdatePlan? plan = UpdateRules.Evaluate(curBuild, curModel, remote, isLinux);

            bool shouldAutoApply = false;
            lock (_lock)
            {
                _checking = false;
                _plan = plan;
                shouldAutoApply = _autoApplyOnFound && plan != null && plan.Asset != null;
                _autoApplyOnFound = false;
                if (remote == null)
                {
                    _status = Labels.Chinese ? "暂无法连接更新源（不影响游玩 · 按 L3+LT 关闭）" : "Update check offline (press L3+LT to close)";
                }
                else if (plan == null)
                {
                    _status = Labels.Chinese ? $"已是最新版本 ({curBuild}) · 再按 L3+LT 关闭" : $"Up to date ({curBuild}) · press L3+LT to close";
                }
                else
                {
                    _status = Labels.Chinese ? $"发现新版本 {plan.Remote.Build}" : $"Update {plan.Remote.Build} available";
                }
            }
            if (plan != null)
            {
                Log.Info($"update available: {curBuild} ({curModel}) -> {plan.Remote.Build} ({plan.Remote.ModelVersion})");
            }
            else if (remote != null)
            {
                Log.Info($"update check: up to date (local={curBuild}/{curModel}, remote={remote.Build}/{remote.ModelVersion})");
            }
            if (shouldAutoApply)
            {
                Log.Info($"SelfUpdater quick-update auto-starting download for {plan!.Remote.Build}");
                StartDownload();
                return;
            }
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _checking = false;
                _autoApplyOnFound = false;
                _status = Labels.Chinese ? "检查更新失败 · 再按 L3+LT 关闭" : "Update check failed · press L3+LT to close";
            }
            Log.Warn("SelfUpdater check failed: " + ex.Message);
        }
        NotifyChanged();
    }

    private static async Task<UpdateManifest?> FetchManifestAsync(string baseUrl, long unixSeconds)
    {
        try
        {
            using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, UpdateRules.WithCacheBuster(baseUrl, unixSeconds));
            req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            using HttpResponseMessage resp = await Http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn($"SelfUpdater manifest HTTP {(int)resp.StatusCode} from {baseUrl}");
                return null;
            }
            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            UpdateManifest? parsed = UpdateRules.ParseManifest(json);
            if (parsed != null)
            {
                Log.Info($"SelfUpdater manifest {parsed.Build} ({parsed.ModelVersion}) from {baseUrl}");
            }
            return parsed;
        }
        catch (Exception ex)
        {
            Log.Warn($"SelfUpdater manifest fetch failed ({baseUrl}): {ex.Message}");
            return null;
        }
    }

    public void OpenModal()
    {
        if (NGame.IsMainThread())
        {
            ShowModal();
        }
        else
        {
            Callable.From(ShowModal).CallDeferred();
        }
    }

    private void StartDownload()
    {
        UpdatePlan? plan;
        lock (_lock)
        {
            if (_downloading || _appliedWaitingRestart)
            {
                return;
            }
            plan = _plan;
            if (plan == null || plan.Asset == null)
            {
                return;
            }
            _downloading = true;
            _ratio = 0.0;
            _status = Labels.Chinese ? "正在下载更新包..." : "Downloading update...";
        }
        NotifyChanged();
        _ = Task.Run(() => DownloadAndApplyAsync(plan));
    }

    private async Task DownloadAndApplyAsync(UpdatePlan plan)
    {
        string workDir = Path.Combine(Entry.DataDir, "_update_stage_" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
        try
        {
            Directory.CreateDirectory(workDir);
            string zipPath = Path.Combine(workDir, "update.zip");
            UpdateAsset asset = plan.Asset!;

            using (HttpRequestMessage dlReq = new HttpRequestMessage(HttpMethod.Get, UpdateRules.WithCacheBuster(asset.Url, DateTimeOffset.UtcNow.ToUnixTimeSeconds())))
            {
                dlReq.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                using HttpResponseMessage resp = await Http.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                long? total = resp.Content.Headers.ContentLength;
                await using Stream src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using FileStream dst = File.Create(zipPath);
                byte[] buf = new byte[65536];
                long got = 0;
                int read;
                long lastNotify = 0;
                while ((read = await src.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf, 0, read).ConfigureAwait(false);
                    got += read;
                    if (total.HasValue && total.Value > 0 && got - lastNotify > 262144)
                    {
                        lastNotify = got;
                        lock (_lock)
                        {
                            _ratio = Math.Clamp((double)got / total.Value, 0.0, 1.0);
                            _status = Labels.Chinese
                                ? $"下载中 {(int)(_ratio * 100)}% ({got / 1048576.0:0.1} / {total.Value / 1048576.0:0.1} MB)"
                                : $"Downloading {(int)(_ratio * 100)}% ({got / 1048576.0:0.1} / {total.Value / 1048576.0:0.1} MB)";
                        }
                        NotifyChanged();
                    }
                }
            }

            // SHA-256 verification
            if (!string.IsNullOrWhiteSpace(asset.Sha256))
            {
                lock (_lock)
                {
                    _ratio = 1.0;
                    _status = Labels.Chinese ? "正在校验 SHA-256..." : "Verifying SHA-256...";
                }
                NotifyChanged();
                string gotSha;
                await using (FileStream fs = File.OpenRead(zipPath))
                {
                    byte[] hash = await SHA256.HashDataAsync(fs).ConfigureAwait(false);
                    gotSha = Convert.ToHexString(hash).ToLowerInvariant();
                }
                if (!string.Equals(gotSha, asset.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"SHA-256 mismatch: expected {asset.Sha256}, got {gotSha}");
                }
            }

            // Safe extract (zip-slip checked)
            lock (_lock)
            {
                _status = Labels.Chinese ? "正在解压校验更新..." : "Extracting update...";
            }
            NotifyChanged();
            string extractDir = Path.Combine(workDir, "extracted");
            Directory.CreateDirectory(extractDir);
            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        continue;
                    }
                    if (!UpdateRules.IsSafeZipEntryPath(entry.FullName, extractDir))
                    {
                        throw new InvalidDataException("Unsafe zip entry path: " + entry.FullName);
                    }
                    string target = Path.GetFullPath(Path.Combine(extractDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    string? parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }
                    entry.ExtractToFile(target, overwrite: true);
                }
            }

            // Locate staged mod/SpireAdvisor directory and optional models/ directory
            string? stagedModDir = FindStagedModDir(extractDir);
            if (stagedModDir == null)
            {
                throw new DirectoryNotFoundException("Update zip does not contain SpireAdvisor.dll");
            }
            string? stagedModelsDir = FindStagedModelsDir(extractDir);
            string stagedManifestPath = Path.Combine(workDir, "version_v2.json");
            File.WriteAllText(stagedManifestPath, plan.Remote.RawJson, new UTF8Encoding(false));

            string targetModDir = Entry.ModDir;
            string targetModelsDir = Entry.Server?.ModelsDir ?? Path.Combine(Entry.DataDir, "models");

            // Stop local Python server cleanly before swapping files
            try { Entry.Server?.Stop(); } catch { }

            if (OperatingSystem.IsWindows())
            {
                string psScriptPath = Path.Combine(workDir, "apply_update.ps1");
                string psText = UpdateRules.BuildWindowsApplyScript(
                    System.Environment.ProcessId,
                    stagedModDir,
                    targetModDir,
                    stagedModelsDir,
                    targetModelsDir,
                    stagedManifestPath,
                    workDir);
                File.WriteAllText(psScriptPath, psText, new UTF8Encoding(false));

                string psExe = Path.Combine(System.Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(psExe)) psExe = "powershell.exe";
                Process.Start(new ProcessStartInfo
                {
                    FileName = psExe,
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{psScriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });

                lock (_lock)
                {
                    _downloading = false;
                    _appliedWaitingRestart = true;
                    _status = Labels.Chinese ? "更新已就绪，正在退出并自动重启游戏..." : "Update staged; restarting game...";
                }
                NotifyChanged();
                await Task.Delay(800).ConfigureAwait(false);
                Callable.From(() =>
                {
                    try { NGame.Instance?.Quit(); } catch { }
                }).CallDeferred();
            }
            else
            {
                // Linux / SteamOS (works inside Steam Deck Gaming Mode): atomic rename(2) swap so we never
                // truncate an active mmap'd SpireAdvisor.dll inode in place.
                CopyDirectoryPreservingConfig(stagedModDir, targetModDir);
                string stagedDll = Path.Combine(stagedModDir, "SpireAdvisor.dll");
                string targetDll = Path.Combine(targetModDir, "SpireAdvisor.dll");
                if (File.Exists(stagedDll) && File.Exists(targetDll))
                {
                    long wantLen = new FileInfo(stagedDll).Length;
                    long gotLen = new FileInfo(targetDll).Length;
                    if (wantLen != gotLen)
                    {
                        throw new IOException($"SpireAdvisor.dll swap size mismatch ({gotLen} != {wantLen}) in {targetModDir}");
                    }
                }
                if (stagedModelsDir != null && Directory.Exists(stagedModelsDir))
                {
                    Directory.CreateDirectory(targetModelsDir);
                    foreach (string pt in Directory.GetFiles(stagedModelsDir, "*.pt"))
                    {
                        AtomicCopyFile(pt, Path.Combine(targetModelsDir, Path.GetFileName(pt)));
                    }
                }
                AtomicCopyFile(stagedManifestPath, Path.Combine(targetModDir, "version_v2.json"));
                string sh = Path.Combine(targetModDir, "server", "start_server.sh");
                if (File.Exists(sh))
                {
                    try
                    {
                        Process.Start("chmod", $"+x \"{sh}\"")?.WaitForExit(3000);
                    }
                    catch { }
                }
                try { Directory.Delete(workDir, recursive: true); } catch { }
                Log.Info($"SelfUpdater Linux atomic swap complete in {targetModDir} -> {plan.Remote.Build}");

                lock (_lock)
                {
                    _downloading = false;
                    _appliedWaitingRestart = true;
                    _status = Labels.Chinese
                        ? "更新已就地安装完成！再按一次 L3+LT（或点击下方按钮）退出游戏，重开即生效。"
                        : "Update applied! Press L3+LT again (or click below) to quit and relaunch.";
                }
                NotifyChanged();
            }
        }
        catch (Exception ex)
        {
            Log.Error("SelfUpdater failed: " + ex);
            lock (_lock)
            {
                _downloading = false;
                _ratio = -1.0;
                _status = (Labels.Chinese ? "更新失败：" : "Update failed: ") + ex.Message;
            }
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
            NotifyChanged();
        }
    }

    private static string? FindStagedModDir(string root)
    {
        foreach (string dll in Directory.GetFiles(root, "SpireAdvisor.dll", SearchOption.AllDirectories))
        {
            return Path.GetDirectoryName(dll);
        }
        return null;
    }

    private static string? FindStagedModelsDir(string root)
    {
        foreach (string pt in Directory.GetFiles(root, "*.pt", SearchOption.AllDirectories))
        {
            return Path.GetDirectoryName(pt);
        }
        return null;
    }

    private static void AtomicCopyFile(string src, string dst)
    {
        string? dir = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tmp = dst + ".sa_tmp";
        File.Copy(src, tmp, overwrite: true);
        File.Move(tmp, dst, overwrite: true);
    }

    private static void CopyDirectoryPreservingConfig(string srcDir, string dstDir)
    {
        foreach (string file in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcDir, file);
            if (UpdateRules.ShouldPreserveFile(rel))
            {
                continue;
            }
            string dest = Path.Combine(dstDir, rel);
            AtomicCopyFile(file, dest);
        }
    }

    private void NotifyChanged()
    {
        Callable.From(() =>
        {
            RefreshModal();
            StateChanged?.Invoke();
        }).CallDeferred();
    }

    private void EnsureModal()
    {
        if (_layer != null && GodotObject.IsInstanceValid(_layer))
        {
            return;
        }
        if (Engine.GetMainLoop() is not SceneTree tree)
        {
            return;
        }
        bool zh = Labels.Chinese;
        _layer = new CanvasLayer { Layer = 102, Name = "SpireAdvisorUpdater", Visible = false };
        tree.Root.AddChild(_layer);

        _panel = new PanelContainer { Name = "UpdateModal", MouseFilter = Control.MouseFilterEnum.Stop };
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.065f, 0.09f, 0.96f),
            BorderColor = Hud.ThemeAccent,
            ShadowColor = new Color(0f, 0f, 0f, 0.7f),
            ShadowSize = 18,
        };
        box.SetBorderWidthAll(2);
        box.SetCornerRadiusAll(12);
        box.SetContentMarginAll(18);
        _panel.AddThemeStyleboxOverride("panel", box);
        _panel.CustomMinimumSize = new Vector2(520f, 0f);
        _layer.AddChild(_panel);

        VBoxContainer vb = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        vb.AddThemeConstantOverride("separation", 10);
        _panel.AddChild(vb);

        _titleLabel = MakeLabel(zh ? "STS2-AI-Advisor 一键更新" : "STS2-AI-Advisor Updater", 18, Hud.ThemeAccent);
        vb.AddChild(_titleLabel);

        _verLabel = MakeLabel("", 13, Hud.Cream);
        vb.AddChild(_verLabel);

        _summaryLabel = MakeLabel("", 13, Hud.Muted);
        _summaryLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        vb.AddChild(_summaryLabel);

        _bar = new ProgressBar { MinValue = 0, MaxValue = 100, Value = 0, Visible = false, CustomMinimumSize = new Vector2(0, 18) };
        vb.AddChild(_bar);

        _statusLabel = MakeLabel("", 13, Hud.Good);
        _statusLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        vb.AddChild(_statusLabel);

        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 10);
        vb.AddChild(row);

        _actionBtn = new Button { Text = zh ? "立即更新" : "Update Now", FocusMode = Control.FocusModeEnum.None };
        _actionBtn.Pressed += OnActionClicked;
        row.AddChild(_actionBtn);

        Button openBtn = new Button { Text = zh ? "打开发布页" : "Open Release Page", FocusMode = Control.FocusModeEnum.None };
        openBtn.Pressed += () =>
        {
            string url;
            lock (_lock) { url = _plan?.Remote.ReleaseUrl ?? UpdateRules.DefaultReleaseUrl; }
            try { OS.ShellOpen(url); } catch { }
        };
        row.AddChild(openBtn);

        _closeBtn = new Button { Text = zh ? "关闭" : "Close", FocusMode = Control.FocusModeEnum.None };
        _closeBtn.Pressed += () => { if (_layer != null) _layer.Visible = false; };
        row.AddChild(_closeBtn);

        Label hintLbl = MakeLabel(
            zh ? "手柄免鼠标快捷操作：按住 L3 + LT 一键检查/下载/安装；装完再按 L3 + LT 退出重启生效"
               : "Gamepad zero-mouse shortcut: hold L3 + LT to check/install; press L3 + LT again when done to quit",
            11,
            Hud.Muted);
        hintLbl.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        vb.AddChild(hintLbl);
    }

    private static Label MakeLabel(string text, int size, Color color)
    {
        Label l = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore };
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", color);
        if (Hud.BodyFont != null)
        {
            l.AddThemeFontOverride("font", Hud.BodyFont);
        }
        return l;
    }

    private void OnActionClicked()
    {
        bool waitingRestart;
        bool hasPlan;
        lock (_lock)
        {
            waitingRestart = _appliedWaitingRestart;
            hasPlan = _plan != null && _plan.Asset != null;
        }
        if (waitingRestart)
        {
            try { NGame.Instance?.Quit(); } catch { }
            return;
        }
        if (hasPlan)
        {
            StartDownload();
        }
        else
        {
            CheckInBackground(manual: true);
        }
    }

    private void ShowModal()
    {
        EnsureModal();
        if (_layer == null || _panel == null)
        {
            return;
        }
        RefreshModal();
        _layer.Visible = true;
        Vector2 vp = _panel.GetViewportRect().Size;
        if (vp.X > 100 && vp.Y > 100)
        {
            _panel.Position = new Vector2(Math.Max(20f, (vp.X - 520f) * 0.5f), Math.Max(40f, vp.Y * 0.22f));
        }
    }

    private void RefreshModal()
    {
        if (_layer == null || !GodotObject.IsInstanceValid(_layer) || _verLabel == null || _summaryLabel == null || _statusLabel == null || _bar == null || _actionBtn == null)
        {
            return;
        }
        bool zh = Labels.Chinese;
        UpdatePlan? plan;
        bool checking, downloading, applied;
        double ratio;
        string status;
        lock (_lock)
        {
            plan = _plan;
            checking = _checking;
            downloading = _downloading;
            applied = _appliedWaitingRestart;
            ratio = _ratio;
            status = _status;
        }
        string curBuild = ReadLocalBuild();
        string curModel = ReadLocalModelVersion();
        if (plan != null)
        {
            _verLabel.Text = zh
                ? $"当前：{curBuild} ({curModel})  →  最新：{plan.Remote.Build} ({plan.Remote.ModelVersion})"
                : $"Current: {curBuild} ({curModel})  ->  Latest: {plan.Remote.Build} ({plan.Remote.ModelVersion})";
            string sum = zh ? plan.Remote.SummaryZh : plan.Remote.SummaryEn;
            _summaryLabel.Text = string.IsNullOrWhiteSpace(sum) ? plan.Remote.SummaryZh : sum;
        }
        else
        {
            _verLabel.Text = zh
                ? $"当前版本：v{Entry.Version} ({curBuild} / {curModel})"
                : $"Current: v{Entry.Version} ({curBuild} / {curModel})";
            _summaryLabel.Text = "";
        }
        _statusLabel.Text = status;
        _bar.Visible = downloading;
        if (downloading && ratio >= 0)
        {
            _bar.Value = ratio * 100.0;
        }
        _actionBtn.Disabled = checking || downloading;
        if (applied)
        {
            _actionBtn.Text = zh ? "退出游戏以重启生效" : "Quit Game to Apply";
        }
        else if (plan != null && plan.Asset != null)
        {
            _actionBtn.Text = zh ? $"立即下载并安装 (~{plan.Asset.SizeMb} MB)" : $"Download & Install (~{plan.Asset.SizeMb} MB)";
        }
        else
        {
            _actionBtn.Text = zh ? "重新检查更新" : "Check Again";
        }
    }
}
