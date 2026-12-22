using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Convenience;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireAdvisor.Net;
using SpireAdvisor.Ui;
using SpireHost.Driver;

namespace SpireAdvisor.Advisor;

/// <summary>
/// Per-frame loop (SceneTree.process_frame): scan the game for a decision point, encode the public observation frame,
/// query the local inference server asynchronously, update the HUD + Top-K UI highlights, and optionally drive
/// watchable auto-play (F10). Runs on the main thread and never blocks on network I/O.
/// </summary>
public sealed class AdvisorLoop : IDisposable
{
    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly FrameSource _frames;
    private readonly Node _root;
    private readonly Scanner _scanner;
    private readonly AdvisorClient _client;
    private readonly ManagedServer? _server;
    private Hud _hud = null!;
    private readonly TopBarWinRate _topBarWinRate;
    private WinRateExplainPopup _winExplain = null!;
    private SettingsPanel _settings = null!;
    private Highlighter _marks = null!;
    private bool _pendingUiRebuild;
    private readonly AutoPlay _autoPlay;
    private readonly VfxCap _vfxCap;
    private readonly GamepadChords _gamepadChords;
    private readonly Action<double> _onSpeedChanged;
    private readonly Action _onUpdaterChanged;
    private readonly Key _highlightKey, _toggleKey, _detailKey, _assistKey, _autoplayKey, _settingsKey;
    private readonly Key _speedDownKey, _speedUpKey, _speedResetKey;
    private bool _highlightDown, _toggleDown, _detailDown, _assistDown, _autoplayDown, _settingsDown;
    private bool _speedDownDown, _speedUpDown, _speedResetDown;
    private double _coopBusySinceMs = -1.0;
    private bool _coopKeepStandingRows;
    private int _settledIdleTicks;
    private double _lastCoopInspectMs = -1000.0;
    private string _lastUxNote = "";
    private string _lastRouteSuffix = "";
    private string _lastCoopContextSuffix = "";

    private enum ExplainAnchorKind { None, TopBar, MainHud }
    private ExplainAnchorKind _explainAnchor;
    private ExplainAnchorKind _explainHoverCandidate;
    private ExplainAnchorKind _explainSuppressHoverAnchor;
    private bool _explainPinned;
    private double _explainHoverStartMs = -1.0;
    private double _explainAwaySinceMs = -1.0;
    private long _pendingExplainSerial;
    private ulong _pendingExplainHash;
    private ulong _shownExplainHash;
    private double _lastReplyLandedMs = -10000.0;
    private bool _serverIsCuda;
    private long _pendingMapRouteSerial;
    private ulong _pendingMapRouteHash;
    private byte[]? _lastFrameBytes;
    private readonly Dictionary<(ulong Hash, string Model), WinRateExplainData> _explainCache = new();
    private int _seenConnectGen = -1;
    private string _liveModelName = "";
    private string _liveModelFile = "";
    private int _liveModelVersion;
    private string _liveModelCharacter = "";
    private bool? _liveModelIsDread;
    private string _liveFrameCharacter = "";
    private string _liveSelectionMode = "auto";
    private string _liveSelectedModel = "auto";
    private string _autoSwitchError = "";
    private string _modelSwitchError = "";
    private readonly List<ModelOption> _availableModels = new List<ModelOption>();
    private long _controlSerial;
    private long _pendingSelectSerial;
    private bool _modelSwitching;
    private bool _autoPlayMismatchPaused;
    private int _rfMismatchStreak;
    private int _lastMismatchRf;
    private double _lastFrameMs;
    private CardSelectKind _shownSelKind;
    private readonly List<CardModel> _shownPicked = new List<CardModel>();
    private CardSelectBuilder? _shownSelection;
    private int _shownAutoIndex = -1;
    private readonly string _session = Guid.NewGuid().ToString("N").Substring(0, 8);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _nextScan;

    // ---- the decision point on screen ----
    private ulong _lastHash;
    private int _lastEpisode = -1;
    private int _step;
    private int _autoSteps;
    private bool _skipNextStepIncrement;
    private long _serial;
    private long _shownSerial = -1;
    private readonly List<LegalAction> _shownActions = new List<LegalAction>();
    private readonly List<string> _shownLabels = new List<string>();
    private DecisionKind _shownKind;
    private ScanState _shownState;
    private string _contextLine = "";
    private JsonObject? _reply;
    private double? _runPwin;
    private double _encodeMs;

    // ---- the previous ASKED decision, until the action taken there is known ----
    private readonly List<LegalAction> _asked = new List<LegalAction>();
    private readonly List<string> _askedLabels = new List<string>();
    private DecisionKind _askedKind;
    private CardSelectBuilder? _askedSelection;
    private int[] _askedPicked = Array.Empty<int>();
    private bool _askedOpen;
    private ulong _askedHash;
    private int _askedStep = -1;
    private int _prevAction = -1;
    private int _prevStepId = -1;
    private bool _shownMapPeek;
    private JsonObject? _askedReply;

    private string _lastError = "";
    private string _serverError = "";
    private string _autoPlayWarning = "";

    /// <summary>The current ASK decision with its reply, for assist / auto-play (null otherwise).</summary>
    public Decision? AskDecision { get; private set; }

    /// <summary>Live co-op setup-card hold hint (e.g. teammate holds affordable Vulnerable before our attack).</summary>
    public CoopAllyWaitHint? CurrentCoopWait { get; private set; }

    /// <summary>Live co-op teammate status &amp; lethal/heavy danger summary.</summary>
    public CoopTeamSummary? CurrentCoopSummary { get; private set; }

    public JsonObject? AskReply => _shownState == ScanState.Ask && _shownSerial == _serial ? _reply : null;

    public ScanResult? LastScan { get; private set; }

    /// <summary>Incremented on every scanner Step() so AutoPlay never double-fires on a stale LastScan.</summary>
    public long ScanGeneration { get; private set; }

    /// <summary>Active run context for read-only Harmony trackers (e.g. DrawKnowledgeTracker).</summary>
    public RunContext? CurrentRunContext => _scanner.EnsureRunContext();

    /// <summary>Active run context queried inside Harmony draw-knowledge hooks (never wipes in-flight _op.Value).</summary>
    public RunContext? CurrentRunContextFromHook => _scanner.EnsureRunContext(fromHook: true);

    /// <summary>Content hash of the most recently encoded decision frame (changes on every distinct game state).</summary>
    public ulong DecisionHash => _lastHash;

    public void RequestImmediateScan()
    {
        _nextScan = 0;
        _settledIdleTicks = 0;
    }

    public AdvisorLoop(Config cfg, string configPath, FrameSource frames, Node root, ManagedServer? server = null)
    {
        _cfg = cfg;
        _configPath = configPath;
        _frames = frames;
        _root = root;
        _server = server;
        _scanner = new Scanner(frames);
        _autoPlay = new AutoPlay(cfg);
        RefreshBackgroundGuard();
        _client = new AdvisorClient(cfg.ServerHost, server != null && cfg.AutoManageServer ? server.EffectivePort : cfg.ServerPort);
        if (server != null)
        {
            server.EffectivePortChanged += port => _client.SetPort(port);
            server.ServerReady += () => _client.WakeReconnect();
        }
        _highlightKey = ParseKeyOrDefault(cfg.HighlightKey, Key.F6);
        _detailKey = ParseKeyOrDefault(cfg.DetailKey, Key.F7);
        _toggleKey = ParseKeyOrDefault(cfg.ToggleKey, Key.F8);
        _assistKey = ParseKeyOrDefault(cfg.AssistKey, Key.F9);
        _autoplayKey = ParseKeyOrDefault(cfg.AutoplayKey, Key.F10);
        _settingsKey = ParseKeyOrDefault(cfg.SettingsKey, Key.F11);
        _speedDownKey = ParseKeyOrDefault(cfg.SpeedDownKey, Key.Bracketleft);
        _speedUpKey = ParseKeyOrDefault(cfg.SpeedUpKey, Key.Bracketright);
        _speedResetKey = ParseKeyOrDefault(cfg.SpeedResetKey, Key.Backspace);
        _topBarWinRate = new TopBarWinRate(cfg.ShowTopbarWinrate);
        _topBarWinRate.Clicked += () => OnWinRateClicked(ExplainAnchorKind.TopBar);
        _vfxCap = new VfxCap(root, cfg.VfxCapEnabled);
        _gamepadChords = new GamepadChords(
            root,
            cfg.GamepadChordsEnabled,
            onAssistOnce: () => { if (_cfg.AssistClickEnabled) AssistTop(); },
            onToggleAutoplay: () => SetAutoPlayMode(!(_autoPlay.Enabled && !_autoPlay.CombatOnly), combatOnly: false, source: "gamepad"),
            onToggleAutobattle: () => SetAutoPlayMode(!(_autoPlay.Enabled && _autoPlay.CombatOnly), combatOnly: true, source: "gamepad"),
            onToggleHud: () => { _hud.Toggle(); Render(); },
            onToggleDetails: () => { _hud.ToggleDetail(); Render(); },
            onSpeedDown: () => GameSpeed.Step(-1),
            onSpeedUp: () => GameSpeed.Step(1),
            onSpeedReset: () => GameSpeed.ResetTo1x(),
            onToggleFold: () => _hud.SetCollapsed(!_hud.Collapsed, notify: true),
            onToggleSettings: () => _settings.Toggle(),
            onQuickUpdate: () => SelfUpdater.Instance.TriggerQuickUpdate(),
            onToggleWinRateExplain: ToggleWinRateExplainFromGamepad);
        _onSpeedChanged = scale =>
        {
            _hud?.SetSpeedState(scale);
            _settings?.RefreshFromConfig();
            UpdateHeaderModel();
        };
        _onUpdaterChanged = () =>
        {
            _hud?.SetUpdateBanner(SelfUpdater.Instance.HasUpdateAvailable ? SelfUpdater.Instance.ShortStatus : null);
            _settings?.RefreshFromConfig();
        };
        GameSpeed.Changed += _onSpeedChanged;
        SelfUpdater.Instance.StateChanged += _onUpdaterChanged;
        _autoPlay.OnAutoPaused = msg =>
        {
            _autoPlayWarning = msg;
            RefreshBackgroundGuard();
            _settings.RefreshFromConfig();
            ConnectionStatus(null);
            Render();
        };
        BuildUi(
            hudPos: new Vector2(cfg.HudX, cfg.HudY),
            hudVisible: cfg.StartVisible,
            hudDetailed: cfg.StartDetailed,
            hudCollapsed: cfg.HudCollapsed,
            settingsPos: null,
            reopenSettings: false);
    }

    private void BuildUi(
        Vector2 hudPos,
        bool hudVisible,
        bool hudDetailed,
        bool hudCollapsed,
        Vector2? settingsPos,
        bool reopenSettings)
    {
        _hud = new Hud(_root, _cfg.HudScale, hudPos, hudVisible, hudDetailed, hudCollapsed);
        _hud.SetKeysHint(_cfg.DetailKey, _cfg.ToggleKey, _cfg.SettingsKey);
        _winExplain = new WinRateExplainPopup(_root, _cfg.HudScale);
        _winExplain.CloseRequested = () => DismissWinRateExplain(_explainAnchor);
        _marks = new Highlighter(_root, _cfg.HudScale) { Enabled = _cfg.HighlightEnabled, ShowMapRoute = _cfg.ShowMapRoute };
        _settings = new SettingsPanel(
            _root,
            _cfg,
            _configPath,
            _cfg.HudScale,
            () => _autoPlay.Enabled,
            en => SetAutoPlayMode(en, _cfg.AutoplayCombatOnly, source: "settings"),
            _server,
            initialPosition: settingsPos);
        _settings.Changed = () =>
        {
            _autoPlay.ApplyConfig(_cfg);
            _vfxCap.Enabled = _cfg.VfxCapEnabled;
            _gamepadChords.Enabled = _cfg.GamepadChordsEnabled;
            _marks.Enabled = _cfg.HighlightEnabled;
            _marks.ShowMapRoute = _cfg.ShowMapRoute;
            _topBarWinRate.Enabled = _cfg.ShowTopbarWinrate;
            _topBarWinRate.Sync(IsInActiveRun());
            _hud.SetAutoplayButtons(_autoPlay.Enabled, _autoPlay.CombatOnly);
            _lastMarked = -1;
            RefreshBackgroundGuard();
            Render();
        };
        _settings.UiRebuildRequested = () => _pendingUiRebuild = true;
        _settings.Closed = () =>
        {
            _lastMarked = -1;
            _nextScan = 0;
        };
        _settings.SelectModelRequested = RequestSelectModel;
        _settings.RefreshModelsRequested = () => RequestListModels(refresh: true);
        _hud.OpenSettings = () => _settings.Toggle();
        _hud.DetailToggled = () => Render();
        _hud.SpeedDownClicked = () => GameSpeed.Step(-1);
        _hud.SpeedUpClicked = () => GameSpeed.Step(1);
        _hud.SpeedResetClicked = () => GameSpeed.ResetTo1x();
        _hud.AutobattleToggleClicked = () => SetAutoPlayMode(!(_autoPlay.Enabled && _autoPlay.CombatOnly), combatOnly: true, source: "hud");
        _hud.AutoplayToggleClicked = () => SetAutoPlayMode(!(_autoPlay.Enabled && !_autoPlay.CombatOnly), combatOnly: false, source: "hud");
        _hud.UpdateBannerClicked = () => SelfUpdater.Instance.OpenModal();
        _hud.WinClicked = () => OnWinRateClicked(ExplainAnchorKind.MainHud);
        _hud.SetSpeedState(GameSpeed.Desired);
        _hud.SetAutoplayButtons(_autoPlay.Enabled, _autoPlay.CombatOnly);
        _hud.SetUpdateBanner(SelfUpdater.Instance.HasUpdateAvailable ? SelfUpdater.Instance.ShortStatus : null);
        _hud.CollapsedChanged = collapsed =>
        {
            _cfg.HudCollapsed = collapsed;
            try { _cfg.Save(_configPath); } catch { }
        };
        _hud.Moved = p =>
        {
            _cfg.HudX = p.X;
            _cfg.HudY = p.Y;
            try { _cfg.Save(_configPath); } catch { }
        };
        SyncSettingsModelState();
        if (reopenSettings)
        {
            _settings.Show();
        }
    }

    private void RebuildUiNow()
    {
        _pendingUiRebuild = false;
        bool wasSettingsOpen = _settings.Visible;
        Vector2 settingsPos = _settings.PanelPosition;
        Vector2 hudPos = _hud.Position;
        bool hudVisible = _hud.Visible;
        bool hudDetailed = _hud.Detailed;
        bool hudCollapsed = _hud.Collapsed;

        Labels.Detect(_cfg.Language);
        Entry.EnsureFontsForCurrentLanguage();
        _explainCache.Clear();
        DismissWinRateExplain();

        try { _settings.Dispose(); } catch { }
        try { _winExplain?.Dispose(); } catch { }
        try { _hud.Dispose(); } catch { }
        try { _marks.Dispose(); } catch { }

        BuildUi(hudPos, hudVisible, hudDetailed, hudCollapsed, settingsPos, wasSettingsOpen);

        if (AskDecision != null && LastScan != null)
        {
            _shownLabels.Clear();
            for (int i = 0; i < AskDecision.Actions.Count; i++)
            {
                _shownLabels.Add(Labels.Of(AskDecision, i));
            }
            _contextLine = ContextLine(AskDecision, LastScan);
        }
        _lastMarked = -1;
        _topBarWinRate.Sync(IsInActiveRun());
        UpdateHeaderModel();
        UpdateMismatchWarning();
        if (_shownState is ScanState.NoRun or ScanState.Multiplayer)
        {
            if (_shownState == ScanState.Multiplayer)
            {
                _hud.SetStatus(Labels.Chinese ? "多人联机协同已关闭（可在设置 F11 中开启）" : "co-op advisor disabled (enable in F11 Settings)");
            }
            else if (!_client.Connected)
            {
                ConnectionStatus(null);
            }
            else
            {
                string readyText = Labels.Chinese ? "本地 AI 已就绪 · 等待对局开始" : "AI server ready · waiting for a run";
                _hud.SetStatus(!string.IsNullOrEmpty(_autoPlayWarning) ? _autoPlayWarning : readyText);
            }
            _hud.SetMetrics(null, null, null, null, null);
        }
        else
        {
            ConnectionStatus(null);
            Render();
        }
    }

    public void Dispose()
    {
        GameSpeed.Changed -= _onSpeedChanged;
        SelfUpdater.Instance.StateChanged -= _onUpdaterChanged;
        try { _gamepadChords.Dispose(); } catch { }
        try { _vfxCap.Dispose(); } catch { }
        try { _settings.Dispose(); } catch { }
        try { _winExplain?.Dispose(); } catch { }
        try { _hud.Dispose(); } catch { }
        try { _marks.Dispose(); } catch { }
        try { _topBarWinRate.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
    }

    private void SetAutoPlayMode(bool enabled, bool combatOnly, string source)
    {
        bool changed = _autoPlay.Enabled != enabled || _autoPlay.CombatOnly != combatOnly;
        _autoPlay.Enabled = enabled;
        _autoPlay.CombatOnly = combatOnly;
        if (_cfg.AutoplayCombatOnly != combatOnly)
        {
            _cfg.AutoplayCombatOnly = combatOnly;
            try { _cfg.Save(_configPath); } catch { }
        }
        _autoPlay.ResetPending();
        _autoPlayWarning = "";
        if (enabled && _cfg.AutoplayResetSpeed1x && GameSpeed.IsSpeedupActive)
        {
            GameSpeed.ResetTo1x(showVfx: true);
            _autoPlayWarning = Labels.Chinese
                ? "ℹ 已自动关闭倍速并恢复 1x（防止高速连点错位，可在 F11 设置关闭此项）"
                : "ℹ Speed auto-reset to 1x for reliable Auto-Play (toggle in F11 Settings)";
        }
        _autoPlayMismatchPaused = enabled && IsSevereCharacterMismatch();
        RefreshBackgroundGuard();
        if (changed)
        {
            string modeName = !enabled ? "OFF" : (combatOnly ? "COMBAT-ONLY" : "FULL");
            Log.Info($"{source} auto-play -> {modeName}" + (_autoPlayMismatchPaused ? " (paused: mismatch)" : ""));
        }
        _hud.SetAutoplayButtons(_autoPlay.Enabled, _autoPlay.CombatOnly);
        _settings.RefreshFromConfig();
        UpdateHeaderModel();
        UpdateMismatchWarning();
        ConnectionStatus(null);
        Render();
    }

    private bool IsInActiveRun()
    {
        RunManager? rm = RunManager.Instance;
        if (rm == null || !rm.IsInProgress)
        {
            return false;
        }
        RunState? state = rm.DebugOnlyGetState();
        return state != null && state.Players.Count >= 1 && (state.Players.Count == 1 || _cfg.CoopEnabled);
    }

    private void RefreshBackgroundGuard()
    {
        BackgroundGuard.SetActive(_cfg.BackgroundKeepAlive && _autoPlay.Enabled);
    }

    private static Key ParseKeyOrDefault(string? name, Key fallback) =>
        !string.IsNullOrWhiteSpace(name) && Enum.TryParse(name, true, out Key k) ? k : fallback;

    /// <summary>Applies one recommended action through the game's UI entry points.</summary>
    public Action<Decision, int>? Assist;

    private bool _firstFrame = true;

    public void OnFrame()
    {
        bool didStep = false;
        try
        {
            if (_firstFrame)
            {
                _firstFrame = false;
                Log.Info("first frame");
            }
            if (_pendingUiRebuild)
            {
                RebuildUiNow();
            }
            double now = _clock.Elapsed.TotalMilliseconds;
            Keys();
            _gamepadChords.Tick();
            CheckReconnect();
            PollControlReplies();
            PollReply();
            PollBackgroundReplies();
            if (!_client.Connected && _runPwin.HasValue)
            {
                _runPwin = null;
                _topBarWinRate.SetWinRate(null);
            }
            _topBarWinRate.Sync(IsInActiveRun());
            if (now >= _nextScan)
            {
                Step(now);
                bool transitioning = _shownState == ScanState.Busy
                    || LastScan?.State == ScanState.Busy
                    || InputLog.Events.Count > 0;
                int nextIntervalMs = UiHygieneRules.ComputeNextScanIntervalMs(
                    _cfg.ScanIntervalMs,
                    _settledIdleTicks,
                    inActiveRun: _shownState is not (ScanState.NoRun or ScanState.Multiplayer),
                    autoPlayEnabled: _autoPlay.Enabled,
                    transitioning: transitioning);
                _nextScan = now + nextIntervalMs;
                didStep = true;
            }
            if (_settings.Visible)
            {
                if (_lastMarked >= 0)
                {
                    _marks.Clear();
                    _lastMarked = -1;
                }
            }
            else
            {
                RefreshMarks(now);
                _marks.Update((now - _lastFrameMs) / 1000.0);
            }
            _lastFrameMs = now;
            _settings.Tick(now);
            TickWinRateExplain(now);
            bool mismatchPaused = _autoPlay.Enabled && IsSevereCharacterMismatch();
            if (mismatchPaused != _autoPlayMismatchPaused)
            {
                _autoPlayMismatchPaused = mismatchPaused;
                if (mismatchPaused)
                {
                    Log.Warn($"autoplay paused due to character/model mismatch (run={CurrentRunCharacterId()}, model={_liveModelCharacter}, file={_liveModelFile})");
                }
                else if (_autoPlay.Enabled)
                {
                    Log.Info($"autoplay resumed after character/model match (run={CurrentRunCharacterId()}, model={_liveModelCharacter}, file={_liveModelFile})");
                }
                UpdateHeaderModel();
                UpdateMismatchWarning();
                ConnectionStatus(null);
            }
            _autoPlay.Tick(this, now, paused: _settings.Visible || mismatchPaused || _modelSwitching);
            if (didStep)
            {
                _lastError = "";
            }
        }
        catch (Exception e)
        {
            string msg = e.GetType().Name + ": " + e.Message;
            if (msg != _lastError)
            {
                _lastError = msg;
                Log.Error("advisor loop: " + e);
            }
            _hud.SetStatus((Labels.Chinese ? "内部错误（已记录日志）: " : "internal error (logged): ") + msg);
        }
    }

    private bool ApplyResetFlags(int flags)
    {
        if (!_frames.SetResetFlags(flags))
        {
            return false;
        }
        _lastHash = 0;
        _reply = null;
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _nextScan = 0;
        Log.Info($"encoder reset_flags -> {flags} (known_draw={_frames.Encoder.Options.KnownDrawPositions}, structured_refs={_frames.Encoder.Options.StructuredRefs}, public_inputs_v2={_frames.Encoder.Options.PublicInputsV2}, calc3_bits=0x{((flags >> 14) & 0x3FF):X3}, calc4={_frames.Encoder.Options.Calc4Truth}, calc5={_frames.Encoder.Options.Calc5Truth}, calc6={_frames.Encoder.Options.Calc6Truth}, calc6r5={_frames.Encoder.Options.UseCalc6r5}, calc6r6={_frames.Encoder.Options.Calc6r6Truth})");
        return true;
    }

    private void CheckReconnect()
    {
        if (!_client.Connected)
        {
            return;
        }
        int cgen = _client.ConnectGeneration;
        if (cgen == _seenConnectGen)
        {
            return;
        }
        _seenConnectGen = cgen;
        _rfMismatchStreak = 0;
        _lastMismatchRf = 0;
        _modelSwitching = false;
        _modelSwitchError = "";
        _liveModelName = "";
        _liveModelFile = "";
        _liveModelVersion = 0;
        _liveModelCharacter = "";
        _liveModelIsDread = null;
        _liveFrameCharacter = "";
        _autoSwitchError = "";
        if (_client.Hello != null)
        {
            ApplyModelMetaFromReply(_client.Hello, isFullHello: true);
        }
        if (_client.Hello?["model"]?["tokenizer"]?["reset_flags"] is JsonValue hrf && hrf.TryGetValue(out int helloRf))
        {
            ApplyResetFlags(helloRf);
        }
        // Force immediate re-query of the current decision point after a fresh connection or server restart
        // without double-incrementing _step for the same decision.
        bool hadAskDecision = _shownState == ScanState.Ask && (_lastHash != 0 || _step > 0);
        if (hadAskDecision)
        {
            _skipNextStepIncrement = true;
        }
        _lastHash = 0;
        _reply = null;
        _serverError = "";
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _nextScan = 0;

        // Re-apply persisted manual model selection automatically on fresh server connection.
        string wanted = (_cfg.SelectedModel ?? "auto").Trim();
        if (!string.IsNullOrEmpty(wanted)
            && !string.Equals(wanted, "auto", StringComparison.OrdinalIgnoreCase)
            && (!string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase)
                || (!string.Equals(_liveModelFile, wanted, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(_liveSelectedModel, wanted, StringComparison.OrdinalIgnoreCase))))
        {
            RequestSelectModel(wanted);
        }
        else
        {
            SyncSettingsModelState();
            UpdateHeaderModel();
            UpdateMismatchWarning();
        }
    }

    private string CurrentRunCharacterId()
    {
        if (_shownState is ScanState.NoRun or ScanState.Multiplayer)
        {
            return "";
        }
        try
        {
            RunState? run = RunManager.Instance?.DebugOnlyGetState();
            Player? me = CoopContext.ResolveLocalPlayer(run, out _);
            if (run != null && me?.Character?.Id != null)
            {
                return Labels.NormalizeCharacterId(me.Character.Id.Entry);
            }
        }
        catch { }
        return _liveFrameCharacter;
    }

    private GameMode CurrentRunGameModeEnum()
    {
        if (_shownState == ScanState.Multiplayer)
        {
            return GameMode.None;
        }
        try
        {
            RunManager? rm = RunManager.Instance;
            if (rm == null || !rm.IsInProgress || rm.HasRunEnded)
            {
                return GameMode.None;
            }
            RunState? run = rm.DebugOnlyGetState();
            if (run != null && run.Players.Count >= 1 && (run.Players.Count == 1 || _cfg.CoopEnabled))
            {
                return run.GameMode;
            }
        }
        catch { }
        return GameMode.None;
    }

    private string CurrentRunGameMode()
    {
        GameMode gm = CurrentRunGameModeEnum();
        return gm == GameMode.None ? "" : gm.ToString();
    }

    private void RequestListModels(bool refresh)
    {
        if (!_client.Connected)
        {
            PopulateLocalFallbackModels();
            SyncSettingsModelState();
            return;
        }
        Request req = new Request { Serial = ++_controlSerial };
        req.Header["op"] = "list_models";
        req.Header["refresh"] = refresh;
        _client.PostControl(req);
    }

    private void RequestSelectModel(string target)
    {
        string normalized = string.IsNullOrWhiteSpace(target) ? "auto" : target.Trim();
        _cfg.SelectedModel = normalized;
        _modelSwitchError = "";
        if (!_client.Connected)
        {
            SyncSettingsModelState();
            return;
        }
        _modelSwitching = true;
        Request req = new Request { Serial = ++_controlSerial };
        _pendingSelectSerial = req.Serial;
        req.Header["op"] = "select_model";
        req.Header["model"] = normalized;
        if (string.Equals(normalized, "auto", StringComparison.OrdinalIgnoreCase))
        {
            string runChar = CurrentRunCharacterId();
            if (!string.IsNullOrEmpty(runChar))
            {
                req.Header["character"] = runChar;
            }
            string runMode = CurrentRunGameMode();
            if (!string.IsNullOrEmpty(runMode))
            {
                req.Header["game_mode"] = runMode;
            }
        }
        _client.PostControl(req);
        Log.Info($"requesting model switch -> {normalized}");
        SyncSettingsModelState();
        UpdateMismatchWarning();
        ConnectionStatus(null);
        Render();
    }

    private void PopulateLocalFallbackModels()
    {
        if (_server == null)
        {
            return;
        }
        List<string> files = _server.ScanLocalModelFiles();
        _availableModels.Clear();
        for (int i = 0; i < files.Count; i++)
        {
            string f = files[i];
            bool active = !string.IsNullOrEmpty(_liveModelFile) && string.Equals(f, _liveModelFile, StringComparison.OrdinalIgnoreCase);
            _availableModels.Add(new ModelOption(f, GuessCharFromFileName(f), active, false, isDread: GuessIsDreadFromFileName(f)));
        }
    }

    private static bool GuessIsDreadFromFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.Contains("恐惧")) return true;
        string stem = Path.GetFileNameWithoutExtension(name);
        return Regex.IsMatch(stem, "(?<![a-z])dread(?![a-z])", RegexOptions.IgnoreCase);
    }

    private static string GuessCharFromFileName(string name)
    {
        string low = (name ?? "").ToLowerInvariant();
        if (low.Contains("defect") || low.Contains("robot") || low.Contains("故障") || low.Contains("机器人")) return "DEFECT";
        if (low.Contains("ironclad") || low.Contains("warrior") || low.Contains("铁甲") || low.Contains("战士")) return "IRONCLAD";
        if (low.Contains("fool") || low.Contains("愚者")) return "FOOL";
        if (low.Contains("regent") || low.Contains("储君")) return "REGENT";
        if (low.Contains("necrobinder") || low.Contains("necro") || low.Contains("亡灵") || low.Contains("契约师")) return "NECROBINDER";
        if (low.Contains("silent") || low.Contains("静默") || low.Contains("猎手")) return "SILENT";
        return "";
    }

    private void ApplyModelMetaFromReply(JsonObject reply, bool isFullHello)
    {
        if (reply["model"] is JsonObject mo)
        {
            string? name = (string?)mo["name"];
            if (!string.IsNullOrEmpty(name)) _liveModelName = name;
            string? file = (string?)mo["file"];
            if (!string.IsNullOrEmpty(file)) _liveModelFile = file;
            string? ch = (string?)mo["character"];
            if (!string.IsNullOrEmpty(ch)) _liveModelCharacter = Labels.NormalizeCharacterId(ch);
            else if (isFullHello) _liveModelCharacter = "";
            if (mo["version"] is JsonValue mv && mv.TryGetValue(out int mvi))
            {
                _liveModelVersion = mvi;
            }
            if (mo["is_dread"] is JsonValue mid && mid.TryGetValue(out bool midVal))
            {
                _liveModelIsDread = midVal;
            }
            else if (isFullHello)
            {
                _liveModelIsDread = null;
            }
        }
        else if (reply["model"] is JsonValue rmn && rmn.TryGetValue(out string? rmName) && !string.IsNullOrEmpty(rmName))
        {
            _liveModelName = rmName;
        }
        if (reply["version"] is JsonValue rmv && rmv.TryGetValue(out int rmVer))
        {
            _liveModelVersion = rmVer;
        }
        if (reply["model_file"] is JsonValue mf && mf.TryGetValue(out string? mfStr) && !string.IsNullOrEmpty(mfStr))
        {
            _liveModelFile = mfStr;
        }
        if (reply.ContainsKey("model_character"))
        {
            string? mc = reply["model_character"] is JsonValue mcv && mcv.TryGetValue(out string? mcs) ? mcs : null;
            _liveModelCharacter = string.IsNullOrEmpty(mc) ? "" : Labels.NormalizeCharacterId(mc);
        }
        if (reply.ContainsKey("model_is_dread"))
        {
            _liveModelIsDread = reply["model_is_dread"] is JsonValue mdv && mdv.TryGetValue(out bool mdVal) ? mdVal : null;
        }
        if (reply.ContainsKey("frame_character"))
        {
            string? fc = reply["frame_character"] is JsonValue fcv && fcv.TryGetValue(out string? fcs) ? fcs : null;
            if (!string.IsNullOrEmpty(fc))
            {
                _liveFrameCharacter = Labels.NormalizeCharacterId(fc);
            }
        }
        if (reply["selection_mode"] is JsonValue smv && smv.TryGetValue(out string? smStr) && !string.IsNullOrEmpty(smStr))
        {
            _liveSelectionMode = smStr;
        }
        if (reply["selected_model"] is JsonValue selV && selV.TryGetValue(out string? selStr) && !string.IsNullOrEmpty(selStr))
        {
            _liveSelectedModel = selStr;
        }
        if (reply["device"] is JsonValue devV && devV.TryGetValue(out string? devStr) && !string.IsNullOrEmpty(devStr))
        {
            _serverIsCuda = devStr.StartsWith("cuda", StringComparison.OrdinalIgnoreCase);
        }
        if (reply.ContainsKey("auto_switch_error"))
        {
            string? err = reply["auto_switch_error"] is JsonValue ev && ev.TryGetValue(out string? es) ? es : null;
            _autoSwitchError = err ?? "";
        }
        if (reply["available_models"] is JsonArray arr)
        {
            _availableModels.Clear();
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject item) continue;
                string file = (string?)item["file"] ?? "";
                if (string.IsNullOrEmpty(file)) continue;
                string id = (string?)item["id"] ?? file;
                string ch = item["character"] is JsonValue cv && cv.TryGetValue(out string? cs) && !string.IsNullOrEmpty(cs)
                    ? Labels.NormalizeCharacterId(cs)
                    : "";
                bool active = item["active"]?.GetValue<bool>() == true;
                bool failed = item["failed"]?.GetValue<bool>() == true;
                bool isDread = item["is_dread"] is JsonValue idv && idv.TryGetValue(out bool idb) && idb;
                _availableModels.Add(new ModelOption(file, ch, active, failed, id, isDread));
            }
        }
        else if (!string.IsNullOrEmpty(_liveModelFile) && _availableModels.Count > 0)
        {
            // Keep Active indicator synced after infer auto-switches even before list_models runs.
            for (int i = 0; i < _availableModels.Count; i++)
            {
                ModelOption cur = _availableModels[i];
                bool act = string.Equals(cur.File, _liveModelFile, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cur.Id, _liveSelectedModel, StringComparison.OrdinalIgnoreCase);
                if (cur.Active != act)
                {
                    _availableModels[i] = new ModelOption(cur.File, cur.Character, act, cur.Failed, cur.Id, cur.IsDread);
                }
            }
        }
    }

    private void PollControlReplies()
    {
        while (true)
        {
            JsonObject? reply = _client.TakeControlReply(out long cserial);
            if (reply == null)
            {
                return;
            }
            string replyOp = (string?)reply["op"] ?? "";
            if (replyOp == "explain_pwin" || cserial == _pendingExplainSerial)
            {
                HandleWinRateExplainReply(cserial, reply);
                continue;
            }
            if (reply["ok"]?.GetValue<bool>() != true)
            {
                string err = (string?)reply["error"] ?? "unknown error";
                Log.Warn($"control request #{cserial} failed: {err}");
                if (cserial == _pendingSelectSerial)
                {
                    _modelSwitching = false;
                    _modelSwitchError = err;
                }
                else if (_availableModels.Count == 0)
                {
                    PopulateLocalFallbackModels();
                }
                SyncSettingsModelState();
                UpdateMismatchWarning();
                ConnectionStatus(null);
                continue;
            }
            string op = (string?)reply["op"] ?? "";
            ApplyModelMetaFromReply(reply, isFullHello: op == "select_model");
            if (op == "select_model" || cserial == _pendingSelectSerial)
            {
                _modelSwitching = false;
                _modelSwitchError = "";
                _serverError = "";
                _rfMismatchStreak = 0;
                _lastMismatchRf = 0;
                if (reply["reset_flags"] is JsonValue rfv && rfv.TryGetValue(out int rf))
                {
                    ApplyResetFlags(rf);
                }
                else if (reply["model"]?["tokenizer"]?["reset_flags"] is JsonValue mrf && mrf.TryGetValue(out int mrfVal))
                {
                    ApplyResetFlags(mrfVal);
                }
                if (_shownState == ScanState.Ask && (_lastHash != 0 || _step > 0))
                {
                    _skipNextStepIncrement = true;
                }
                _lastHash = 0;
                _reply = null;
                _runPwin = null;
                _topBarWinRate.SetWinRate(null);
                _askedOpen = false;
                _askedHash = 0;
                _askedStep = -1;
                _prevAction = -1;
                _prevStepId = -1;
                _shownMapPeek = false;
                _nextScan = 0;
                Log.Info($"model switched -> file={_liveModelFile} char={_liveModelCharacter} mode={_liveSelectionMode} rf={_frames.CurrentResetFlags}");
            }
            SyncSettingsModelState();
            UpdateHeaderModel();
            UpdateMismatchWarning();
            ConnectionStatus(null);
            Render();
        }
    }

    private bool IsSevereCharacterMismatch()
    {
        if (!string.IsNullOrEmpty(_modelSwitchError))
        {
            return true;
        }
        if (!_client.Connected)
        {
            return false;
        }
        string runChar = CurrentRunCharacterId();
        string modelChar = _liveModelCharacter;
        return !string.IsNullOrEmpty(runChar)
            && !string.IsNullOrEmpty(modelChar)
            && !string.Equals(runChar, modelChar, StringComparison.OrdinalIgnoreCase);
    }

    private string? BuildMismatchWarning(out bool severe)
    {
        severe = false;
        bool zh = Labels.Chinese;
        string pausedNote = _autoPlay.Enabled
            ? (zh ? "（自动爬塔已暂停）" : " (Auto-Play paused)")
            : "";
        if (!string.IsNullOrEmpty(_modelSwitchError))
        {
            severe = true;
            return (zh ? $"⚠ 切换模型失败：{_modelSwitchError}" : $"⚠ Model switch failed: {_modelSwitchError}") + pausedNote;
        }
        if (!_client.Connected)
        {
            return null;
        }
        string runChar = CurrentRunCharacterId();
        string modelChar = _liveModelCharacter;
        if (!string.IsNullOrEmpty(runChar) && !string.IsNullOrEmpty(modelChar)
            && !string.Equals(runChar, modelChar, StringComparison.OrdinalIgnoreCase))
        {
            severe = true;
            string runName = Labels.CharacterName(runChar);
            string modelName = Labels.CharacterName(modelChar);
            string fileNote = string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : _liveModelFile;
            if (string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return (zh
                    ? $"⚠ 角色与模型不匹配：当前【{runName}】，已手动固定【{modelName}】模型（{fileNote}）— 请按 {_cfg.SettingsKey} 切回自动或更换模型"
                    : $"⚠ Character/model mismatch: playing [{runName}] with pinned [{modelName}] model ({fileNote}) — press {_cfg.SettingsKey} to switch or restore Auto") + pausedNote;
            }
            if (!string.IsNullOrEmpty(_autoSwitchError))
            {
                return (zh
                    ? $"⚠ 自动切换【{runName}】模型失败：{_autoSwitchError}（当前仍使用【{modelName}】模型）"
                    : $"⚠ Auto-switch for [{runName}] failed: {_autoSwitchError} (still using [{modelName}] model)") + pausedNote;
            }
            return (zh
                ? $"⚠ 角色与模型不匹配：当前【{runName}】，模型目录未找到对应权重，当前使用【{modelName}】模型 — 请放入对应 .pt 或按 {_cfg.SettingsKey} 手动切换"
                : $"⚠ Character/model mismatch: playing [{runName}], no matching .pt in models/ (using [{modelName}] model) — add {runName} .pt or press {_cfg.SettingsKey}") + pausedNote;
        }
        if (!string.IsNullOrEmpty(_autoSwitchError) && !string.IsNullOrEmpty(runChar))
        {
            severe = false;
            return zh
                ? $"⚠ 自动切换模型异常：{_autoSwitchError}"
                : $"⚠ Auto-switch warning: {_autoSwitchError}";
        }
        if (_liveModelIsDread.HasValue
            && string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase))
        {
            GameMode runMode = CurrentRunGameModeEnum();
            string fileNote = string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : _liveModelFile;
            if (runMode == GameMode.Standard && _liveModelIsDread.Value)
            {
                severe = false;
                return zh
                    ? $"ℹ 当前为标准模式，已手动固定【恐惧】模型（{fileNote}）— 可按 {_cfg.SettingsKey} 切回自动匹配"
                    : $"ℹ Standard run with pinned [Dread] model ({fileNote}) — press {_cfg.SettingsKey} to restore Auto";
            }
            if (runMode == GameMode.Dread && !_liveModelIsDread.Value)
            {
                severe = false;
                return zh
                    ? $"ℹ 当前为恐惧模式，已手动固定【标准】模型（{fileNote}）— 可按 {_cfg.SettingsKey} 切回自动匹配"
                    : $"ℹ Dread run with pinned [Standard] model ({fileNote}) — press {_cfg.SettingsKey} to restore Auto";
            }
        }
        // Co-op teammate lethal/heavy danger alerts & setup-card coordination hints
        List<string>? coopLines = null;
        if (_cfg.CoopShowAllyDanger && CurrentCoopSummary != null && CurrentCoopSummary.DangerAlerts.Count > 0)
        {
            coopLines = new List<string>(CurrentCoopSummary.DangerAlerts);
            if (CurrentCoopSummary.HasLethalDanger)
            {
                severe = true;
            }
        }
        if (_cfg.CoopWaitForAlly && CurrentCoopWait != null)
        {
            coopLines ??= new List<string>(1);
            coopLines.Add(CoopCoordinationRules.FormatWaitBanner(CurrentCoopWait, zh));
        }
        if (coopLines != null && coopLines.Count > 0)
        {
            return string.Join("\n", coopLines);
        }
        return null;
    }

    private void UpdateMismatchWarning()
    {
        string? warn = BuildMismatchWarning(out bool severe);
        _hud.SetWarning(warn, severe);
        SyncSettingsModelState(warn, severe);
    }

    private void SyncSettingsModelState()
    {
        string? warn = BuildMismatchWarning(out bool severe);
        SyncSettingsModelState(warn, severe);
    }

    private string CurrentProtocolTag()
    {
        SpireHost.Obs.Encoding.EncoderOptions o = _frames.Encoder.Options;
        if (o.Calc6r6Truth) return "Calc6r6";
        if (o.UseCalc6r5) return "Calc6r5";
        if (o.Calc6Truth) return "Calc6r4";
        if (o.Calc5Truth) return "Calc5";
        if (o.Calc4Truth) return "Calc4";
        if (o.PublicInputsV2 && o.Calc) return "Calc3";
        if (o.PublicInputsV2) return "PubV2";
        return o.Calc ? "Calc" : "";
    }

    private void SyncSettingsModelState(string? warn, bool severe)
    {
        if (!_client.Connected && _availableModels.Count == 0)
        {
            PopulateLocalFallbackModels();
        }
        string mode = _client.Connected
            ? _liveSelectionMode
            : (string.Equals(_cfg.SelectedModel, "auto", StringComparison.OrdinalIgnoreCase) ? "auto" : "manual");
        string selected = _client.Connected ? _liveSelectedModel : (_cfg.SelectedModel ?? "auto");
        _settings.SetModelState(
            _availableModels,
            mode,
            selected,
            _client.Connected ? (string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : _liveModelFile) : "",
            _liveModelCharacter,
            CurrentRunCharacterId(),
            _modelSwitching,
            warn,
            severe,
            _liveModelVersion,
            _client.Connected ? CurrentProtocolTag() : null);
    }

    private void Keys()
    {
        bool h = Input.IsKeyPressed(_highlightKey);
        bool d = Input.IsKeyPressed(_detailKey);
        bool t = Input.IsKeyPressed(_toggleKey);
        bool a = Input.IsKeyPressed(_assistKey);
        bool ap = Input.IsKeyPressed(_autoplayKey);
        bool st = Input.IsKeyPressed(_settingsKey);
        bool sd = Input.IsKeyPressed(_speedDownKey);
        bool su = Input.IsKeyPressed(_speedUpKey);
        bool sr = Input.IsKeyPressed(_speedResetKey);
        bool shiftHeld = Input.IsKeyPressed(Key.Shift);

        if (h && !_highlightDown)
        {
            _marks.Enabled = !_marks.Enabled;
            _cfg.HighlightEnabled = _marks.Enabled;
            _cfg.Save(_configPath);
            _lastMarked = -1;
            _settings.RefreshFromConfig();
            Render();
        }
        if (t && !_toggleDown)
        {
            _hud.Toggle();
            Render();
        }
        if (d && !_detailDown)
        {
            _hud.ToggleDetail();
            Render();
        }
        if (a && !_assistDown && _cfg.AssistClickEnabled)
        {
            AssistTop();
        }
        if (ap && !_autoplayDown)
        {
            if (shiftHeld)
            {
                bool nextCombatOnly = !(_autoPlay.Enabled && _autoPlay.CombatOnly);
                SetAutoPlayMode(nextCombatOnly, combatOnly: true, source: "hotkey-shift");
            }
            else
            {
                bool nextFull = !(_autoPlay.Enabled && !_autoPlay.CombatOnly);
                SetAutoPlayMode(nextFull, combatOnly: false, source: "hotkey");
            }
        }
        if (st && !_settingsDown)
        {
            _settings.Toggle();
        }
        if (!_settings.Visible)
        {
            if (sd && !_speedDownDown) GameSpeed.Step(-1);
            if (su && !_speedUpDown) GameSpeed.Step(1);
            if (sr && !_speedResetDown && GameSpeed.IsSpeedupActive) GameSpeed.ResetTo1x();
        }

        _highlightDown = h;
        _detailDown = d;
        _toggleDown = t;
        _assistDown = a;
        _autoplayDown = ap;
        _settingsDown = st;
        _speedDownDown = sd;
        _speedUpDown = su;
        _speedResetDown = sr;
    }

    /// <summary>Applies the recommended action of the current decision (only when assist_click_enabled is true).</summary>
    public bool AssistTop()
    {
        JsonObject? reply = AskReply;
        Decision? d = AskDecision;
        if (reply == null || d == null || Assist == null)
        {
            return false;
        }
        if (reply["actions"] is not JsonArray acts || acts.Count == 0 || acts[0]?["row"] is not JsonValue rv || !rv.TryGetValue(out int row))
        {
            return false;
        }
        if (row < 0 || row >= d.Actions.Count)
        {
            return false;
        }
        Assist(d, row);
        return true;
    }

    private void ResetRunState()
    {
        AskDecision = null;
        CurrentCoopWait = null;
        CurrentCoopSummary = null;
        _coopKeepStandingRows = false;
        _settledIdleTicks = 0;
        _lastCoopInspectMs = -1000.0;
        _lastUxNote = "";
        _lastRouteSuffix = "";
        _lastCoopContextSuffix = "";
        _lastFrameBytes = null;
        _explainCache.Clear();
        _pendingExplainSerial = 0;
        _pendingExplainHash = 0;
        _shownExplainHash = 0;
        DismissWinRateExplain();
        _lastHash = 0;
        _shownSerial = -1;
        _reply = null;
        _runPwin = null;
        _topBarWinRate.SetWinRate(null);
        _shownActions.Clear();
        _shownLabels.Clear();
        _shownPicked.Clear();
        _shownSelection = null;
        _shownAutoIndex = -1;
        _ranked.Clear();
        _lastMarked = -1;
        _asked.Clear();
        _askedLabels.Clear();
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        _askedSelection = null;
        _askedReply = null;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _step = 0;
        _autoSteps = 0;
        _skipNextStepIncrement = false;
        _serverError = "";
        _liveFrameCharacter = "";
        _rfMismatchStreak = 0;
        _lastMismatchRf = 0;
        InputLog.Events.Clear();
    }

    private void Step(double nowMs)
    {
        ScanGeneration++;
        ScanResult r = _scanner.Scan();
        LastScan = r;
        if (r.State is ScanState.NoRun or ScanState.Multiplayer)
        {
            int nextIdle = _shownState == r.State ? Math.Min(_settledIdleTicks + 1, 16) : 0;
            _coopBusySinceMs = -1.0;
            ResetRunState();
            _settledIdleTicks = nextIdle;
            _shownState = r.State;
            if (r.State == ScanState.Multiplayer)
            {
                _hud.SetStatus(Labels.Chinese ? "多人联机协同已关闭（可在设置 F11 中开启）" : "co-op advisor disabled (enable in F11 Settings)");
                _hud.SetQuickActions(null);
            }
            else if (!_client.Connected)
            {
                ConnectionStatus(null);
            }
            else
            {
                UpdateHeaderModel();
                string readyText = Labels.Chinese ? "本地 AI 已就绪 · 等待对局开始" : "AI server ready · waiting for a run";
                _hud.SetStatus(!string.IsNullOrEmpty(_autoPlayWarning) ? _autoPlayWarning : readyText);
                _hud.SetQuickActions(null);
            }
            _hud.SetContext("");
            _hud.ClearRows();
            _hud.SetMetrics(null, null, null, null, null);
            _marks.Clear();
            UpdateMismatchWarning();
            return;
        }
        if (r.State == ScanState.Busy)
        {
            _settledIdleTicks = 0;
            AskDecision = null;
            RunState? busyRun = RunManager.Instance?.DebugOnlyGetState();
            bool isCoop = CoopContext.IsMultiplayer(busyRun);
            if (_coopBusySinceMs < 0.0)
            {
                _coopBusySinceMs = nowMs;
            }
            bool preserveStanding = CoopContext.ShouldPreserveStandingInCoop(
                isCoop,
                hasStandingAdvice: _shownState == ScanState.Ask && _reply != null,
                busyElapsedMs: nowMs - _coopBusySinceMs,
                playerCount: busyRun?.Players.Count ?? 2,
                busyNote: r.Note);
            if (!preserveStanding)
            {
                _coopKeepStandingRows = false;
                _marks.Clear();
                _lastMarked = -1;
            }
            Player? busyMe = isCoop ? CoopContext.ResolveLocalPlayer(busyRun, out _) : null;
            string? coopDetail = isCoop ? CoopContext.FormatCoopBusyDetail(busyRun, busyMe, r.Note, Labels.Chinese) : null;
            ConnectionStatus(coopDetail ?? (Labels.Chinese ? "等待中 · " + BusyText(r.Note) : "waiting · " + r.Note));
            UpdateMismatchWarning();
            return;
        }
        _coopBusySinceMs = -1.0;
        Decision d = r.Decision;
        int episode = _scanner.Episode;
        if (episode != _lastEpisode)
        {
            _lastEpisode = episode;
            ResetRunState();
            _autoPlayWarning = "";
        }
        bool isMapPeek = r.State == ScanState.Ask
            && d.Kind == DecisionKind.Map
            && (r.MapPeek || (_askedOpen && _askedKind != DecisionKind.Map && InputLog.Events.Count == 0));
        long t0 = Stopwatch.GetTimestamp();
        int encodedStep = (_skipNextStepIncrement && r.State == ScanState.Ask && !isMapPeek && _step > 0) ? _step : _step + 1;
        byte[] frame = _frames.Encode(d, episode, encodedStep, _autoSteps);
        _encodeMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        ulong hash = FrameSource.ContentHash(frame);
        AskDecision = r.State == ScanState.Ask ? d : null;
        if (hash == _lastHash)
        {
            if (_askedOpen && _shownState == ScanState.Ask && !_shownMapPeek && InputLog.Events.Count > 0)
            {
                InputLog.PruneUnmatched(_asked);
            }
            bool settled = ((_shownSerial == _serial && _reply != null) || _shownState == ScanState.Auto)
                && InputLog.Events.Count == 0
                && !_modelSwitching;
            _settledIdleTicks = settled ? Math.Min(_settledIdleTicks + 1, 16) : 0;
            if (_cfg.CoopEnabled && CoopContext.IsMultiplayer(d.Episode?.Run) && nowMs - _lastCoopInspectMs >= 200.0)
            {
                _lastCoopInspectMs = nowMs;
                if (_shownKind == DecisionKind.Combat && _shownSerial == _serial && _reply?["actions"] is JsonArray liveActs)
                {
                    RefreshCoopCombatCoordination(_reply, liveActs);
                }
                else if (_shownKind is DecisionKind.Map or DecisionKind.Event or DecisionKind.Treasure)
                {
                    RefreshCoopActiveVoteContext();
                }
            }
            ConnectionStatus(null);
            UpdateMismatchWarning();
            if (!_settings.Visible && _lastMarked < 0 && ((_shownSerial == _serial && _reply != null) || _shownState == ScanState.Auto))
            {
                Render();
            }
            return;
        }
        _settledIdleTicks = 0;
        bool uiConfirmHold = r.State == ScanState.Auto && r.UiOnly;
        bool returnToAsked = r.State == ScanState.Ask && !isMapPeek && _askedOpen && hash == _askedHash && InputLog.Events.Count == 0;
        bool holdAsked = uiConfirmHold || isMapPeek || returnToAsked;
        if (returnToAsked && _askedStep > 0 && encodedStep != _askedStep)
        {
            frame = _frames.Encode(d, episode, _askedStep, _autoSteps);
        }
        _lastHash = hash;
        _lastFrameBytes = frame;
        _pendingMapRouteSerial = 0;
        _pendingMapRouteHash = 0;
        _serverError = "";
        if (!holdAsked)
        {
            ResolvePrevious(r);
        }
        bool preserveCoopStandingRows = CoopContext.IsMultiplayer(d.Episode?.Run)
            && _shownState == ScanState.Ask
            && r.State == ScanState.Ask
            && _shownKind == d.Kind
            && d.Kind is DecisionKind.Combat or DecisionKind.Map or DecisionKind.Event or DecisionKind.Treasure or DecisionKind.Shop or DecisionKind.Rest
            && _reply != null
            && InputLog.Events.Count == 0;
        _coopKeepStandingRows = preserveCoopStandingRows;
        _shownState = r.State;
        _shownKind = d.Kind;
        _shownMapPeek = isMapPeek;
        _shownActions.Clear();
        _shownActions.AddRange(d.Actions);
        _shownAutoIndex = r.AutoIndex;
        _shownSelection = d.Kind == DecisionKind.CardSelect ? r.Selection : null;
        _shownSelKind = d.Context is CardSelectContext scx ? scx.Kind : CardSelectKind.Unknown;
        _shownPicked.Clear();
        if (d.Context is CardSelectContext scx2)
        {
            _shownPicked.AddRange(scx2.Picked);
        }
        if (!preserveCoopStandingRows)
        {
            _lastMarked = -1;
        }
        _shownLabels.Clear();
        for (int i = 0; i < d.Actions.Count; i++)
        {
            _shownLabels.Add(Labels.Of(d, i));
        }
        _contextLine = ContextLine(d, r);
        _reply = null;
        Request req = new Request { Serial = ++_serial, Frame = frame };
        req.Header["op"] = "infer";
        req.Header["id"] = _serial;
        req.Header["game"] = _session + "-" + episode;
        req.Header["reset_flags"] = _frames.CurrentResetFlags;
        string runGameMode = CurrentRunGameMode();
        if (!string.IsNullOrEmpty(runGameMode))
        {
            req.Header["game_mode"] = runGameMode;
        }
        if (d.Kind == DecisionKind.Map)
        {
            // Never block initial Map strategy & win-rate behind Act-Boss route lookahead;
            // server still returns cached routes inline in 0ms and computes misses via background op='map_route'.
            req.Header["want_map_route"] = false;
        }
        if (_winExplain.Visible)
        {
            if (_serverIsCuda)
            {
                // GPU CUDA Graph: joint B=25 costs only ~3ms more than B=1 (~18ms total), so both render together!
                _client.CancelBackground();
                _pendingExplainSerial = 0;
                _pendingExplainHash = 0;
                req.Header["with_explain"] = true;
                req.Header["explain_max_items"] = 5;
                req.Header["frame_hash"] = hash.ToString("X16");
            }
            else
            {
                // CPU / Steam Deck: deliver B=1 strategy immediately (~39-110ms) instead of blocking on B=17;
                // still attach cached attribution inline in 0ms, and pipeline misses at 0ms delay on PollReply.
                req.Header["explain_cached_only"] = true;
                req.Header["explain_max_items"] = 5;
                req.Header["frame_hash"] = hash.ToString("X16");
            }
        }
        bool advanceAsk = r.State == ScanState.Ask && !isMapPeek && !returnToAsked;
        int loggedPrev = advanceAsk ? _prevAction : -1;
        if (advanceAsk)
        {
            if (_skipNextStepIncrement && _step > 0)
            {
                _skipNextStepIncrement = false;
            }
            else
            {
                _step++;
                _skipNextStepIncrement = false;
            }
            req.Header["prev_action"] = _prevAction;
            if (_prevStepId >= 0)
            {
                req.Header["prev_step_id"] = _prevStepId;
            }
            req.Header["peek"] = false;
            _autoSteps = 0;
            _asked.Clear();
            _asked.AddRange(d.Actions);
            _askedLabels.Clear();
            _askedLabels.AddRange(_shownLabels);
            _askedKind = d.Kind;
            _askedSelection = r.Selection;
            _askedPicked = r.Selection != null ? (int[])r.Selection.Context.OptionPicked.Clone() : Array.Empty<int>();
            _askedHash = hash;
            _askedStep = _step;
            _askedOpen = true;
            _askedReply = null;
            _prevAction = -1;
            _prevStepId = -1;
        }
        else
        {
            if (r.State == ScanState.Auto && !r.UiOnly)
            {
                _autoSteps++;
            }
            req.Header["prev_action"] = -1;
            req.Header["peek"] = true;
        }
        if (_cfg.DumpFrames)
        {
            string dir = Path.Combine(Log.Dir, "frames", _session + "-" + episode);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, $"{_serial:D5}-{d.Kind}{(r.State == ScanState.Auto ? "-auto" : "")}.bin"), frame);
        }
        _client.Post(req);
        Log.Info($"decision #{_serial} {r.State} {d.Kind} actions={d.Actions.Count} prev={loggedPrev} peek={!advanceAsk} encode={_encodeMs:0.00}ms bytes={frame.Length}");
        ConnectionStatus(null);
        Render();
        _ = nowMs;
    }

    private void ResolvePrevious(ScanResult now)
    {
        if (!_askedOpen)
        {
            InputLog.Events.Clear();
            return;
        }
        int resolvedStep = _askedStep;
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        int action = _askedKind == DecisionKind.CardSelect && _askedSelection != null
            ? SelectionStep(now)
            : InputLog.Match(_asked, InputLog.Events);
        InputLog.Events.Clear();
        _prevAction = action;
        _prevStepId = action >= 0 ? resolvedStep : -1;
        if (_cfg.LogDecisions)
        {
            DecisionLog(action);
        }
    }

    private int SelectionStep(ScanResult now)
    {
        CardSelectBuilder sel = _askedSelection!;
        if (now.Selection != null && ReferenceEquals(now.Selection.Prompt, sel.Prompt))
        {
            int[] picked = now.Selection.Context.OptionPicked;
            int changed = -1;
            for (int i = 0; i < picked.Length; i++)
            {
                int diff = picked[i] - _askedPicked[i];
                if (diff == 0)
                {
                    continue;
                }
                if (diff != 1 || changed >= 0)
                {
                    return -1;
                }
                changed = i;
            }
            return changed < 0 ? -1 : FindAsked(Verb.SelectCard, changed);
        }
        if (sel.Prompt.Task == null || !sel.Prompt.Task.IsCompletedSuccessfully)
        {
            return -1;
        }
        int before = 0;
        foreach (int c in _askedPicked)
        {
            before += c;
        }
        object? result = sel.Prompt.Task.GetType().GetProperty("Result")!.GetValue(sel.Prompt.Task);
        List<CardModel> final = result switch
        {
            CardModel one => new List<CardModel> { one },
            IEnumerable<CardModel> many => new List<CardModel>(many),
            _ => new List<CardModel>(),
        };
        if (final.Count == 0)
        {
            int skip = FindAsked(Verb.Skip, -1);
            return skip >= 0 ? skip : FindAsked(Verb.Cancel, -1);
        }
        if (final.Count == before)
        {
            return FindAsked(Verb.ConfirmSelection, -1);
        }
        if (final.Count == before + 1)
        {
            foreach (CardModel c in final)
            {
                int o = sel.OrdinalOf(c);
                if (o >= 0 && _askedPicked[o] < CountIn(final, sel, o))
                {
                    return FindAsked(Verb.SelectCard, o);
                }
            }
        }
        return -1;
    }

    private static int CountIn(List<CardModel> cards, CardSelectBuilder sel, int ordinal)
    {
        int n = 0;
        foreach (CardModel c in cards)
        {
            if (sel.OrdinalOf(c) == ordinal)
            {
                n++;
            }
        }
        return n;
    }

    private int FindAsked(Verb verb, int sourceIndex)
    {
        for (int i = 0; i < _asked.Count; i++)
        {
            if (_asked[i].Verb == verb && (sourceIndex < 0 || _asked[i].Source.Index == sourceIndex))
            {
                return i;
            }
        }
        return -1;
    }

    private void DecisionLog(int action)
    {
        JsonObject? reply = _askedReply;
        JsonArray top = new JsonArray();
        if (reply?["actions"] is JsonArray acts)
        {
            for (int i = 0; i < Math.Min(3, acts.Count); i++)
            {
                int row = (int)acts[i]!["row"]!;
                top.Add(new JsonObject { ["row"] = row, ["label"] = row < _askedLabels.Count ? _askedLabels[row] : "?", ["prob"] = (double)acts[i]!["prob"]! });
            }
        }
        JsonObject line = new JsonObject
        {
            ["t"] = DateTime.Now.ToString("o"),
            ["game"] = _session + "-" + _lastEpisode,
            ["step"] = _step,
            ["kind"] = _askedKind.ToString(),
            ["pwin"] = reply?["pwin"]?.DeepClone(),
            ["ux_guard_event"] = reply?["ux_guard_event"]?.DeepClone(),
            ["top3"] = top,
            ["chosen"] = action,
            ["chosen_label"] = action >= 0 && action < _askedLabels.Count ? _askedLabels[action] : null,
            ["agrees"] = top.Count > 0 && action >= 0 && (int)top[0]!["row"]! == action,
        };
        File.AppendAllText(Path.Combine(Log.Dir, "decisions-" + DateTime.Now.ToString("yyyyMMdd") + ".jsonl"), line.ToJsonString() + "\n");
    }

    private void PollReply()
    {
        JsonObject? reply = _client.TakeReply(out long serial);
        if (reply == null)
        {
            return;
        }
        // Always sync model metadata and reset_flags even if a newer scan superseded this serial,
        // so a slow auto-switch / reset_flags_mismatch negotiation is never dropped.
        ApplyModelMetaFromReply(reply, isFullHello: false);
        if (reply["reset_flags"] is JsonValue rfv && rfv.TryGetValue(out int rf))
        {
            bool changed = ApplyResetFlags(rf);
            if (reply["ok"]?.GetValue<bool>() != true && string.Equals((string?)reply["error"], "reset_flags_mismatch", StringComparison.Ordinal))
            {
                if (changed)
                {
                    _rfMismatchStreak = 0;
                    _lastMismatchRf = rf;
                }
                else
                {
                    if (_lastMismatchRf == rf)
                    {
                        _rfMismatchStreak++;
                    }
                    else
                    {
                        _lastMismatchRf = rf;
                        _rfMismatchStreak = 1;
                    }
                    if (_rfMismatchStreak >= 2)
                    {
                        _shownSerial = serial;
                        _reply = null;
                        _serverError = Labels.Chinese
                            ? $"观测协议不匹配 (reset_flags={rf})：请确认 SpireAdvisor Mod 与本地推理服务已同步更新到同一版本"
                            : $"Frame schema mismatch (reset_flags={rf}): ensure SpireAdvisor mod and inference server are updated to the same version";
                        UpdateHeaderModel();
                        UpdateMismatchWarning();
                        ConnectionStatus(null);
                        Render();
                        return;
                    }
                    _lastHash = 0;
                    _reply = null;
                    _askedOpen = false;
                    _askedHash = 0;
                    _askedStep = -1;
                    _prevAction = -1;
                    _prevStepId = -1;
                    _shownMapPeek = false;
                }
                _serverError = "";
                if (_shownState == ScanState.Ask && _step > 0)
                {
                    _skipNextStepIncrement = true;
                }
                _nextScan = 0;
                UpdateHeaderModel();
                UpdateMismatchWarning();
                return;
            }
        }
        if (serial != _serial)
        {
            return;
        }
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            _shownSerial = serial;
            _reply = null;
            _serverError = (Labels.Chinese ? "推理服务报错: " : "server error: ") + (string?)reply["error"];
            UpdateHeaderModel();
            UpdateMismatchWarning();
            ConnectionStatus(null);
            Render();
            return;
        }
        _rfMismatchStreak = 0;
        _lastMismatchRf = 0;
        _serverError = "";
        _coopKeepStandingRows = false;
        _settledIdleTicks = 0;
        _shownSerial = serial;
        _reply = reply;
        _lastReplyLandedMs = _clock.Elapsed.TotalMilliseconds;
        if (_shownState == ScanState.Ask && !_shownMapPeek)
        {
            _askedReply = reply;
        }
        ConnectionStatus(null);
        Render();
        if (reply["explain"] is JsonObject inlineExplain)
        {
            HandleWinRateExplainReply(0, inlineExplain);
        }
        if (_shownKind == DecisionKind.Map && _cfg.ShowMapRoute
            && reply["map_route_pending"]?.GetValue<bool>() == true
            && _lastHash != 0 && _lastFrameBytes != null && _lastFrameBytes.Length > 0)
        {
            int bestRow = 0;
            if (reply["actions"] is JsonArray mapActs)
            {
                for (int i = 0; i < mapActs.Count; i++)
                {
                    if (mapActs[i] is JsonObject ao && ao["banned"]?.GetValue<bool>() != true && ao["row"] is JsonValue rv && rv.TryGetValue(out int rIdx))
                    {
                        bestRow = rIdx;
                        break;
                    }
                }
            }
            RequestMapRoute(_lastHash, _lastFrameBytes, bestRow);
        }
    }

    private void ConnectionStatus(string? busy)
    {
        if (_client.Connected)
        {
            _hud.SetQuickActions(null);
            string? status = busy;
            if (string.IsNullOrEmpty(status))
            {
                bool waitingInfer = _shownState is ScanState.Ask or ScanState.Auto && (_shownSerial != _serial || _reply == null);
                status = !string.IsNullOrEmpty(_serverError) ? _serverError
                    : _modelSwitching ? (Labels.Chinese ? "⏳ 正在切换并加载模型…" : "⏳ Switching & loading model…")
                    : waitingInfer ? (Labels.Chinese ? "⏳ 正在推理 / 切换模型…" : "⏳ Thinking / switching model…")
                    : _autoPlayMismatchPaused ? (Labels.Chinese ? "⏸ 自动爬塔已暂停：角色与模型不匹配（切换匹配模型后自动恢复）" : "⏸ Auto-Play paused: character/model mismatch (resumes once matched)")
                    : !string.IsNullOrEmpty(_autoPlayWarning) ? _autoPlayWarning
                    : null;
            }
            _hud.SetStatus(status);
            return;
        }

        bool zh = Labels.Chinese;
        ManagedServer? srv = _server;
        if (srv == null)
        {
            _hud.SetQuickActions(null);
            _hud.SetStatus((zh ? "未连接推理服务（自动重连中）" : "inference server not connected (retrying) ") + _cfg.ServerHost + ":" + _client.Port);
            return;
        }

        switch (srv.State)
        {
            case ManagedServerState.WaitingForModels:
                _hud.SetStatus(zh
                    ? "未找到模型权重 (.pt)：请从 GitHub 下载角色权重放入 models 目录（放好后几秒内自动启动，无需重启游戏）"
                    : "No .pt model weights found: download weights from GitHub into the models folder (auto-starts in seconds, no restart needed)");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "📂 打开模型目录" : "📂 Open Models Folder", srv.OpenModelsFolder),
                    (zh ? "🌐 下载模型" : "🌐 Download Models", srv.OpenDownloadPage),
                });
                break;

            case ManagedServerState.InstallingPython:
                _hud.SetStatus(zh
                    ? "首次启动：未检测到本机 Python，正在自动下载绿色便携版 Python 3.11（仅约 11 MB，免安装不改系统）…"
                    : "First-time setup: downloading portable Python 3.11 (~11 MB, isolated, no system install)…");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "📄 查看进度日志" : "📄 View Setup Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.CreatingVenv:
                _hud.SetStatus(zh
                    ? "首次启动：正在自动创建独立 Python 虚拟环境，请稍候…"
                    : "First-time setup: creating isolated Python environment…");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "📄 查看进度日志" : "📄 View Setup Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.InstallingDeps:
                {
                    string prog = srv.Detail;
                    _hud.SetStatus(string.IsNullOrEmpty(prog)
                        ? (zh
                            ? "首次启动：正在安装 PyTorch / NumPy（自动测速选源，仅首次需 1~3 分钟）…"
                            : "First-time setup: installing PyTorch / NumPy (auto-selecting fastest mirror)…")
                        : (zh
                            ? $"首次启动：{prog}"
                            : $"First-time setup: {prog}"));
                    _hud.SetQuickActions(new (string, Action)[]
                    {
                        (zh ? "📄 查看进度日志" : "📄 View Setup Log", srv.OpenLogFile),
                    });
                    break;
                }

            case ManagedServerState.Starting:
            case ManagedServerState.Idle:
                _hud.SetStatus(zh
                    ? "正在自动启动本地 AI 推理服务并加载模型…"
                    : "Starting local AI inference server & loading model…");
                _hud.SetQuickActions(null);
                break;

            case ManagedServerState.Running:
                _client.WakeReconnect();
                _hud.SetStatus(zh
                    ? "本地 AI 推理服务已就绪，正在连接…"
                    : "Local AI inference server ready, connecting…");
                _hud.SetQuickActions(null);
                break;

            case ManagedServerState.NoPython:
                _hud.SetStatus(zh
                    ? "未检测到 Python 3.10+：请安装 Python 3.11/3.12（务必勾选 Add python.exe to PATH）后点击重试"
                    : "Python 3.10+ not found: install Python 3.11/3.12 (check 'Add to PATH') then click Retry");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "🌐 下载 Python" : "🌐 Get Python", srv.OpenPythonDownloadPage),
                    (zh ? "🔄 重试" : "🔄 Retry", srv.RequestRestart),
                    (zh ? "📄 日志" : "📄 Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.InstallFailed:
            case ManagedServerState.Failed:
                string err = string.IsNullOrEmpty(srv.Detail) ? "" : $" ({srv.Detail})";
                _hud.SetStatus((zh ? "本地推理服务启动失败" : "Local inference server failed") + err);
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "🔄 重试" : "🔄 Retry", srv.RequestRestart),
                    (zh ? "📂 模型目录" : "📂 Models", srv.OpenModelsFolder),
                    (zh ? "📄 查看日志" : "📄 View Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.NoServerFiles:
                _hud.SetStatus(zh
                    ? "未找到内置推理服务文件 (server/)，请手动启动推理服务或重新订阅最新工坊版本"
                    : "Bundled server/ files not found; start inference server manually or re-subscribe Workshop");
                _hud.SetQuickActions(null);
                break;

            default:
                _hud.SetQuickActions(null);
                _hud.SetStatus((zh ? "未连接推理服务（自动重连中）" : "inference server not connected (retrying) ") + _cfg.ServerHost + ":" + _client.Port);
                break;
        }
    }

    private void UpdateHeaderModel()
    {
        JsonObject? hello = _client.Hello;
        string modelLabel = string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : Path.GetFileNameWithoutExtension(_liveModelFile);
        int modelVer = _liveModelVersion;
        if (string.IsNullOrEmpty(modelLabel) && hello?["model"] is JsonObject m)
        {
            modelLabel = (string?)m["name"] ?? "";
            if (m["version"] is JsonValue hv && hv.TryGetValue(out int hvi))
            {
                modelVer = hvi;
            }
        }
        string modePrefix = string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase)
            ? (Labels.Chinese ? "[手动] " : "[Pin] ")
            : "";
        string autoBadge = !_autoPlay.Enabled
            ? ""
            : _autoPlayMismatchPaused
                ? (Labels.Chinese ? " · 自动暂停(不匹配)" : " · AUTO PAUSED")
                : _autoPlay.CombatOnly
                    ? (Labels.Chinese ? " · 仅战自动" : " · FIGHT AUTO")
                    : (Labels.Chinese ? " · 自动运行" : " · AUTO");
        string coopTag = "";
        try
        {
            RunState? run = RunManager.Instance?.DebugOnlyGetState();
            if (CoopContext.IsMultiplayer(run))
            {
                CoopContext.ResolveLocalPlayer(run, out int seatIdx);
                coopTag = Labels.Chinese ? $" · [联机 {run!.Players.Count}P·座位{seatIdx + 1}]" : $" · [Co-op {run!.Players.Count}P·P{seatIdx + 1}]";
            }
        }
        catch { }
        string proto = _client.Connected ? CurrentProtocolTag() : "";
        string portNote = _server != null && _cfg.AutoManageServer && _server.EffectivePort != _cfg.ServerPort
            ? $" · :{_server.EffectivePort}"
            : "";
        if (!string.IsNullOrEmpty(modelLabel))
        {
            string formatted = Labels.FormatModelVersion(modelLabel, modelVer, proto);
            string fullTooltip = Labels.FormatModelVersion(string.IsNullOrEmpty(_liveModelFile) ? modelLabel : _liveModelFile, modelVer, proto);
            _hud.SetModel(modePrefix + formatted + coopTag + autoBadge + portNote, fullTooltip);
        }
        else if (_autoPlay.Enabled || !string.IsNullOrEmpty(coopTag))
        {
            string txt = (coopTag + autoBadge).TrimStart(' ', '·');
            _hud.SetModel(txt + portNote, txt + portNote);
        }
        else
        {
            _hud.SetModel("", "");
        }
    }

    private void Render()
    {
        UpdateHeaderModel();
        UpdateMismatchWarning();
        if (_shownState is ScanState.NoRun or ScanState.Multiplayer)
        {
            return;
        }
        JsonObject? reply = _shownSerial == _serial ? _reply : null;
        string? uxEv = reply?["ux_guard_event"]?.GetValue<string>();
        string? uxReason = reply?["ux_guard_reason"]?.GetValue<string>();
        string uxNote = uxEv switch
        {
            "poison_lethal" => Labels.Chinese ? " · [UXGuard 毒杀收尾]" : " · [UXGuard poison lethal]",
            "reward_reopen" => Labels.Chinese ? " · [UXGuard 防重开]" : " · [UXGuard no-reopen]",
            "pointless_potion_discard" => Labels.Chinese ? " · [UXGuard 防弃药]" : " · [UXGuard keep potion]",
            "trial_double_down" => Labels.Chinese ? " · [UXGuard 拦截审判弃局]" : " · [UXGuard blocked Trial abandon]",
            "dollys_mirror_curse" => Labels.Chinese ? " · [UXGuard 禁复制诅咒]" : " · [UXGuard no Curse copy]",
            "fiddle_gambling_chip" => Labels.Chinese ? " · [UXGuard 提琴禁弃牌]" : " · [UXGuard Fiddle keep hand]",
            "reward_relic_order" or "relic_before_card" =>
                (string.Equals(uxReason, "BOWLER_HAT", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(uxReason, "DRAGON_FRUIT", StringComparison.OrdinalIgnoreCase))
                    ? (Labels.Chinese ? " · [UXGuard 先领遗物再领金币]" : " · [UXGuard claim relic before gold]")
                    : (Labels.Chinese ? " · [UXGuard 先领遗物再选牌]" : " · [UXGuard claim relic before card]"),
            _ => "",
        };
        _lastUxNote = uxNote;
        _lastRouteSuffix = "";
        _lastCoopContextSuffix = "";
        ApplyHudContext();
        if (reply == null)
        {
            if (_coopKeepStandingRows)
            {
                // Co-op anti-flicker: teammate card play triggered a ~50ms re-inference while our turn is active;
                // keep the standing HUD rows & card highlights steady until the fresh reply lands.
                return;
            }
            List<HudRow> pending = new List<HudRow>();
            for (int i = 0; i < Math.Min(_shownLabels.Count, _cfg.TopN); i++)
            {
                pending.Add(new HudRow { Text = _shownLabels[i], Prob = 0, DeltaLogit = 0, Pending = true });
            }
            string waitFooter = _modelSwitching
                ? (Labels.Chinese ? "切换模型中…" : "switching model…")
                : (Labels.Chinese ? "推理中…" : "thinking…");
            _hud.SetRows(pending, Array.Empty<HudRow>(), "", waitFooter);
            if (_shownState == ScanState.Auto && !_settings.Visible && _shownAutoIndex >= 0 && _shownAutoIndex < _shownActions.Count)
            {
                MarkOnGameUi(Array.Empty<(HudRow, int, int, int)>());
            }
            return;
        }
        bool inCombat = reply["hp_pred"] != null && reply["hp_pred"]!.GetValueKind() != System.Text.Json.JsonValueKind.Null;
        double? pwin = Num(reply["pwin"]);
        if (pwin.HasValue)
        {
            _runPwin = pwin;
            _topBarWinRate.SetWinRate(_runPwin);
        }
        _hud.SetMetrics(pwin, Num(reply["value"]), inCombat ? Num(reply["hp_pred"]) : null, Num(reply["floors_pred"]),
            Num(reply["infer_ms"]) + _encodeMs);
        JsonArray acts = (JsonArray)reply["actions"]!;
        // Collapse identical actions (e.g. duplicate cards in hand) while STRICTLY preserving the server's
        // single-action policy order (firstOrder) so HUD Top-1, gold highlight, F9 AssistTop, and F10 AutoPlay
        // ALWAYS agree on the exact same action.
        List<(HudRow row, int count, int first, int firstOrder)> merged = new List<(HudRow, int, int, int)>();
        for (int i = 0; i < acts.Count; i++)
        {
            JsonObject a = (JsonObject)acts[i]!;
            int row = (int)a["row"]!;
            string text = row < _shownLabels.Count ? _shownLabels[row] : "#" + row;
            double prob = (double)a["prob"]!, delta = (double)a["delta_logit"]!;
            bool banned = a["banned"]?.GetValue<bool>() == true;
            int k = merged.FindIndex(m => m.row.Text == text && m.row.Banned == banned && Math.Abs(m.row.DeltaLogit - delta) < 1e-5);
            if (k >= 0)
            {
                HudRow r0 = merged[k].row;
                r0.Prob += prob;
                merged[k] = (r0, merged[k].count + 1, merged[k].first, merged[k].firstOrder);
                continue;
            }
            merged.Add((new HudRow { Text = text, Prob = prob, DeltaLogit = delta, Banned = banned }, 1, row, i));
        }
        merged.Sort((x, y) =>
            x.row.Banned != y.row.Banned ? x.row.Banned.CompareTo(y.row.Banned) :
            x.firstOrder.CompareTo(y.firstOrder));
        List<HudRow> rows = new List<HudRow>();
        List<HudRow> extra = new List<HudRow>();
        bool useTopP = _cfg.TopP < 0.999f;
        double cumProb = 0.0;
        for (int i = 0; i < merged.Count; i++)
        {
            HudRow h = merged[i].row;
            if (merged[i].count > 1)
            {
                h.Text += Labels.Chinese ? $"（同牌{merged[i].count}张）" : $" ({merged[i].count} copies)";
            }
            h.Best = i == 0 && _shownState == ScanState.Ask;
            int first = merged[i].first;
            bool withinTopP = !useTopP || i == 0 || (!h.Banned && cumProb < _cfg.TopP);
            if (rows.Count < _cfg.TopN && withinTopP)
            {
                rows.Add(h);
                if (!h.Banned)
                {
                    cumProb += h.Prob;
                }
            }
            else if (_cfg.ShowCombatExtraRows && _shownKind == DecisionKind.Combat && first < _shownActions.Count
                     && _shownActions[first].Verb is Verb.EndTurn or Verb.UsePotion)
            {
                extra.Add(h);
            }
        }
        string modelFooter = string.IsNullOrEmpty(_liveModelFile)
            ? ""
            : " · " + Labels.FormatModelVersion(_liveModelFile, _liveModelVersion, CurrentProtocolTag());
        string footer = (Labels.Chinese
            ? $"熵 {Num(reply["entropy"]):0.00} (归一 {Num(reply["entropy_norm"]):0.00}) · 合法动作 {acts.Count} · 步 {_step} · 编码 {_encodeMs:0.0} ms"
            : $"entropy {Num(reply["entropy"]):0.00} (norm {Num(reply["entropy_norm"]):0.00}) · {acts.Count} legal · step {_step} · encode {_encodeMs:0.0} ms")
            + modelFooter;
        _hud.SetRows(rows, extra, "", footer);
        RefreshCoopCombatCoordination(reply, acts);
        UpdateMismatchWarning();
        MarkOnGameUi(merged, reply);
        if (_shownKind is DecisionKind.Map or DecisionKind.Event or DecisionKind.Treasure)
        {
            RefreshCoopActiveVoteContext();
        }
    }

    private void ApplyHudContext()
    {
        string kind = Labels.Kind(_shownKind);
        string baseCtx = _shownState == ScanState.Auto
            ? kind + (Labels.Chinese ? " · 自动推进（训练时不询问模型）" : " · auto-advanced (not asked in training)")
            : kind + _contextLine;
        _hud.SetContext(baseCtx + _lastUxNote + _lastRouteSuffix + _lastCoopContextSuffix);
    }

    private void RefreshCoopActiveVoteContext()
    {
        if (!_cfg.CoopEnabled || _shownKind is not (DecisionKind.Map or DecisionKind.Event or DecisionKind.Treasure))
        {
            return;
        }
        try
        {
            RunState? run = RunManager.Instance?.DebugOnlyGetState();
            if (!CoopContext.IsMultiplayer(run))
            {
                return;
            }
            Player? me = CoopContext.ResolveLocalPlayer(run, out _);
            string? voteLine = CoopContext.FormatCoopActiveVoteLine(run, me, _shownKind, Labels.Chinese);
            string suffix = !string.IsNullOrEmpty(voteLine) ? " · " + voteLine : "";
            if (suffix != _lastCoopContextSuffix)
            {
                _lastCoopContextSuffix = suffix;
                ApplyHudContext();
            }
        }
        catch { }
    }

    private void RefreshCoopCombatCoordination(JsonObject reply, JsonArray acts)
    {
        CurrentCoopWait = null;
        CurrentCoopSummary = null;
        if (_shownKind != DecisionKind.Combat || !_cfg.CoopEnabled)
        {
            return;
        }
        _lastCoopInspectMs = _clock.Elapsed.TotalMilliseconds;
        try
        {
            RunState? run = RunManager.Instance?.DebugOnlyGetState();
            Player? me = CoopContext.ResolveLocalPlayer(run, out _);
            MegaCrit.Sts2.Core.Combat.CombatState? cs = MegaCrit.Sts2.Core.Combat.CombatManager.Instance?.DebugOnlyGetState();
            if (run == null || me == null || cs == null || !CoopContext.IsMultiplayer(run))
            {
                return;
            }
            LegalAction? topAct = null;
            if (acts.Count > 0 && acts[0]?["row"] is JsonValue rv && rv.TryGetValue(out int topRow)
                && topRow >= 0 && topRow < _shownActions.Count)
            {
                topAct = _shownActions[topRow];
            }
            CoopContext.InspectCoopCombat(run, me, cs, topAct, Labels.Chinese, out CoopAllyWaitHint? waitHint, out CoopTeamSummary? summary);
            CurrentCoopWait = _cfg.CoopWaitForAlly ? waitHint : null;
            CurrentCoopSummary = summary;
            string suffix = summary != null && !string.IsNullOrEmpty(summary.StatusLine) ? " · " + summary.StatusLine : "";
            if (suffix != _lastCoopContextSuffix)
            {
                _lastCoopContextSuffix = suffix;
                ApplyHudContext();
            }
        }
        catch { }
    }

    private long _lastMarked = -1;
    private readonly List<(int row, double prob)> _ranked = new List<(int, double)>();
    private double _nextResolve;

    private void RefreshMarks(double now)
    {
        if (now < _nextResolve || _lastMarked < 0 || _lastMarked != _serial || _ranked.Count == 0)
        {
            return;
        }
        _nextResolve = now + 150;
        _marks.Set(_shownKind, _shownActions, _shownSelKind, _shownPicked, _shownSelection, _ranked, _shownState == ScanState.Auto);
    }

    private static List<MapRouteStop>? ParseProjectedPath(JsonObject? reply)
    {
        if (reply?["projected_path"] is not JsonArray arr || arr.Count < 2)
        {
            return null;
        }
        List<MapRouteStop> stops = new List<MapRouteStop>(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonObject obj)
            {
                continue;
            }
            if (obj["col"] is JsonValue cv && cv.TryGetValue(out int col)
                && obj["row"] is JsonValue rv && rv.TryGetValue(out int row))
            {
                int hop = obj["hop"] is JsonValue hv && hv.TryGetValue(out int hVal) ? hVal : i;
                int? hp = obj["hp"] is JsonValue hpv && hpv.TryGetValue(out int hpVal) ? hpVal : (int?)null;
                stops.Add(new MapRouteStop(col, row, hop, hp));
            }
        }
        return stops.Count >= 2 ? stops : null;
    }

    private void MarkOnGameUi(IReadOnlyList<(HudRow row, int count, int first, int firstOrder)> merged, JsonObject? reply = null)
    {
        if (_settings.Visible || _lastMarked == _serial)
        {
            return;
        }
        _lastMarked = _serial;
        List<(int row, double prob)> ranked = _ranked;
        ranked.Clear();
        if (_shownState == ScanState.Auto)
        {
            if (_shownAutoIndex >= 0 && _shownAutoIndex < _shownActions.Count)
            {
                ranked.Add((_shownAutoIndex, 1.0));
            }
        }
        else
        {
            int maxMarks = _cfg.HighlightTopK;
            for (int i = 0; i < merged.Count && ranked.Count < maxMarks; i++)
            {
                if (!merged[i].row.Banned)
                {
                    ranked.Add((merged[i].first, merged[i].row.Prob));
                }
            }
        }
        _marks.Set(_shownKind, _shownActions, _shownSelKind, _shownPicked, _shownSelection, ranked, _shownState == ScanState.Auto);
        if (_shownKind == DecisionKind.Map && _cfg.ShowMapRoute)
        {
            ApplyProjectedPathToUi(reply);
        }
        else
        {
            _marks.ClearMapRoute();
        }
    }

    private void ApplyProjectedPathToUi(JsonObject? reply)
    {
        List<MapRouteStop>? stops = ParseProjectedPath(reply);
        _marks.SetMapRoute(stops);
        if (stops != null && stops.Count >= 2)
        {
            int? endHp = stops[stops.Count - 1].Hp;
            _lastRouteSuffix = endHp.HasValue
                ? (Labels.Chinese ? $" · 规划 {stops.Count} 层 → 约 {endHp.Value} HP" : $" · route {stops.Count} floors → ~{endHp.Value} HP")
                : (Labels.Chinese ? $" · 规划 {stops.Count} 层" : $" · route {stops.Count} floors");
            ApplyHudContext();
        }
    }

    private static double? Num(JsonNode? n) => n == null || n.GetValueKind() == System.Text.Json.JsonValueKind.Null ? null : (double)n;

    private static string ContextLine(Decision d, ScanResult r)
    {
        bool zh = Labels.Chinese;
        RunState? run = d.Episode?.Run;
        string floor = run == null ? "" : (zh ? $" · 第{run.CurrentActIndex + 1}幕 {run.TotalFloor}层" : $" · act {run.CurrentActIndex + 1} floor {run.TotalFloor}");
        if (d.Context is CombatContext cc && cc.State != null)
        {
            Player? acting = run != null && d.ActingSeat >= 0 && d.ActingSeat < run.Players.Count ? run.Players[d.ActingSeat] : run?.Players[0];
            var pcs = acting?.PlayerCombatState;
            return floor + (zh ? $" · 回合 {cc.State.RoundNumber}" : $" · turn {cc.State.RoundNumber}") + (pcs != null ? (zh ? $" · 能量 {pcs.Energy}" : $" · energy {pcs.Energy}") : "");
        }
        if (d.Context is CardSelectContext sc)
        {
            return floor + (zh ? $" · 已选 {sc.Picked.Count}/{sc.MaxSelect}" : $" · picked {sc.Picked.Count}/{sc.MaxSelect}");
        }
        return floor;
    }

    private static string BusyText(string note) => note switch
    {
        "EnemySide" => "敌方回合",
        "ExecutorRunning" or "QueueNotEmpty" or "busy" => "动作执行中",
        "EndingPlayerTurn" => "回合结束中",
        "ReadyToEndTurn" => "已结束回合 · 等待队友",
        "NotInExtraTurn" => "队友额外回合中",
        "Dead" => "已阵亡 · 等待队友",
        "ActionsDisabledLocally" => "等待行动解锁",
        "QueuePaused" or "QueueCancelling" or "ExecutorPaused" => "动作队列同步中",
        "ExecutingEffect" => "卡牌效果结算中",
        "PhaseNotPlay" or "SynchronizerNotPlayPhase" => "回合切换中",
        "CombatOverOrEnding" => "战斗结算中",
        "hand selection" => "手牌选择中",
        "event option running" => "事件结算中",
        "relic obtain" => "遗物获取中",
        "relic picking" => "等待遗物选择",
        "chest opening" => "打开宝箱中",
        "room change" => "切换房间",
        "popup" => "弹窗",
        "paused" => "已暂停",
        "overlay" => "界面打开中",
        "event loading" => "事件加载中",
        "rest" => "火堆动画中",
        "card select" => "选牌准备中",
        "card reward" => "卡牌奖励准备中",
        "crystal sphere" => "水晶球动画中",
        "selection screen opening" => "选择界面打开中",
        "reviving" => "复活中",
        "game over" => "对局结束",
        "waiting for teammates' map vote" => "等待队友地图投票",
        "waiting for teammates' event vote" => "等待队友事件投票",
        "waiting for teammates' relic vote" => "等待队友宝箱投票",
        _ => note,
    };

    private Rect2 ResolveExplainAnchorRect(ExplainAnchorKind anchor, out bool alignRight)
    {
        if (anchor == ExplainAnchorKind.MainHud)
        {
            alignRight = false;
            Rect2? r = _hud.GetWinAnchorRect();
            if (r.HasValue) return r.Value;
        }
        alignRight = true;
        Rect2? topRect = _topBarWinRate.GetAnchorRect();
        if (topRect.HasValue) return topRect.Value;
        Vector2 vp = _root.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
        if (vp.X <= 0 || vp.Y <= 0) vp = new Vector2(1920f, 1080f);
        return new Rect2(vp.X - 24f, 64f, 0f, 0f);
    }

    private void DismissWinRateExplain(ExplainAnchorKind suppressHoverAnchor = ExplainAnchorKind.None)
    {
        _explainPinned = false;
        _explainAnchor = ExplainAnchorKind.None;
        _explainHoverCandidate = ExplainAnchorKind.None;
        _explainSuppressHoverAnchor = suppressHoverAnchor;
        _explainHoverStartMs = -1.0;
        _explainAwaySinceMs = -1.0;
        _shownExplainHash = 0;
        _pendingExplainSerial = 0;
        _pendingExplainHash = 0;
        _client?.CancelBackground();
        _winExplain?.Hide();
    }

    private void ToggleWinRateExplainFromGamepad()
    {
        if (_winExplain.Visible && _explainPinned)
        {
            DismissWinRateExplain(_explainAnchor);
            return;
        }
        if (!IsInActiveRun() || _settings.Visible)
        {
            return;
        }
        OpenWinRateExplain(ExplainAnchorKind.TopBar, pinned: true);
    }

    private void OnWinRateClicked(ExplainAnchorKind anchor)
    {
        if (!IsInActiveRun() || _settings.Visible)
        {
            return;
        }
        _explainSuppressHoverAnchor = ExplainAnchorKind.None;
        WinRateExplainRules.ExplainClickAction action = WinRateExplainRules.DecideClickAction(
            popupVisible: _winExplain.Visible,
            sameAnchor: _explainAnchor == anchor,
            currentlyPinned: _explainPinned);
        switch (action)
        {
            case WinRateExplainRules.ExplainClickAction.Close:
                DismissWinRateExplain(suppressHoverAnchor: anchor);
                break;
            case WinRateExplainRules.ExplainClickAction.PromoteHoverToPinned:
                _explainPinned = true;
                _explainAwaySinceMs = -1.0;
                _winExplain.SetPinned(true);
                break;
            default:
                OpenWinRateExplain(anchor, pinned: true);
                break;
        }
    }

    private void OpenWinRateExplain(ExplainAnchorKind anchor, bool pinned)
    {
        _explainAnchor = anchor;
        _explainPinned = pinned;
        _explainSuppressHoverAnchor = ExplainAnchorKind.None;
        _explainAwaySinceMs = -1.0;
        Rect2 rect = ResolveExplainAnchorRect(anchor, out bool alignRight);

        if (!_client.Connected)
        {
            _winExplain.ShowError(rect, alignRight, _runPwin,
                Labels.Chinese ? "本地 AI 推理服务未连接，暂无法分析胜率构成。" : "AI server offline — win-rate breakdown unavailable.",
                pinned);
            return;
        }
        if (_lastHash == 0 || _lastFrameBytes == null || _lastFrameBytes.Length == 0)
        {
            _winExplain.ShowError(rect, alignRight, _runPwin,
                Labels.Chinese ? "等待当前局势采样完成后即可查看胜率构成。" : "Waiting for the current decision frame…",
                pinned);
            return;
        }

        string modelKey = _liveModelFile ?? "";
        if (_explainCache.TryGetValue((_lastHash, modelKey), out WinRateExplainData? cached))
        {
            _shownExplainHash = _lastHash;
            _winExplain.ShowData(rect, alignRight, cached with { Cached = true }, pinned);
            return;
        }

        _winExplain.ShowLoading(rect, alignRight, _runPwin, pinned);
        RequestWinRateExplain(_lastHash, _lastFrameBytes);
    }

    private void RequestWinRateExplain(ulong hash, byte[] frameBytes)
    {
        if (!_client.Connected || frameBytes.Length == 0)
        {
            return;
        }
        if (_pendingExplainSerial != 0 && _pendingExplainHash == hash)
        {
            return;
        }
        Request req = new Request { Serial = ++_controlSerial, Frame = frameBytes };
        _pendingExplainSerial = req.Serial;
        _pendingExplainHash = hash;
        req.Header["op"] = "explain_pwin";
        req.Header["game"] = _session + "-" + _lastEpisode;
        req.Header["frame_hash"] = hash.ToString("X16");
        req.Header["max_items"] = 5;
        req.Header["max_candidates"] = 32;
        string runMode = CurrentRunGameMode();
        if (!string.IsNullOrEmpty(runMode))
        {
            req.Header["game_mode"] = runMode;
        }
        // Lowest-priority single-slot background channel: NEVER blocks strategy infer requests!
        _client.PostBackground(req);
    }

    private void RequestMapRoute(ulong hash, byte[] frameBytes, int bestRow)
    {
        if (!_client.Connected || frameBytes.Length == 0)
        {
            return;
        }
        if (_pendingMapRouteSerial != 0 && _pendingMapRouteHash == hash)
        {
            return;
        }
        Request req = new Request { Serial = ++_controlSerial, Frame = frameBytes };
        _pendingMapRouteSerial = req.Serial;
        _pendingMapRouteHash = hash;
        req.Header["op"] = "map_route";
        req.Header["game"] = _session + "-" + _lastEpisode;
        req.Header["best_row"] = bestRow;
        req.Header["frame_hash"] = hash.ToString("X16");
        string runMode = CurrentRunGameMode();
        if (!string.IsNullOrEmpty(runMode))
        {
            req.Header["game_mode"] = runMode;
        }
        _client.PostBackground(req);
    }

    private void HandleMapRouteReply(long cserial, JsonObject reply)
    {
        ulong reqHash = cserial == _pendingMapRouteSerial ? _pendingMapRouteHash : 0UL;
        if (cserial == _pendingMapRouteSerial)
        {
            _pendingMapRouteSerial = 0;
            _pendingMapRouteHash = 0;
        }
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            return;
        }
        if (reqHash == 0UL && reply["frame_hash"] is JsonValue fhv && fhv.TryGetValue(out string? fhHex) && !string.IsNullOrEmpty(fhHex))
        {
            ulong.TryParse(fhHex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out reqHash);
        }
        if (reqHash != 0UL && reqHash != _lastHash)
        {
            return;
        }
        if (_shownKind == DecisionKind.Map && _cfg.ShowMapRoute && !_settings.Visible)
        {
            if (_reply != null && reply["projected_path"] is JsonArray pathArr)
            {
                _reply["projected_path"] = pathArr.DeepClone();
            }
            ApplyProjectedPathToUi(reply);
        }
    }

    private void PollBackgroundReplies()
    {
        JsonObject? reply = _client.TakeBackgroundReply(out long serial);
        if (reply == null)
        {
            return;
        }
        string bgOp = (string?)reply["op"] ?? "";
        if (bgOp == "map_route" || (serial != 0 && serial == _pendingMapRouteSerial))
        {
            HandleMapRouteReply(serial, reply);
            return;
        }
        HandleWinRateExplainReply(serial, reply);
    }

    private void TickWinRateExplain(double now)
    {
        if (!IsInActiveRun() || _settings.Visible)
        {
            if (_winExplain.Visible || _explainHoverStartMs >= 0)
            {
                DismissWinRateExplain();
            }
            return;
        }

        bool overTop = _topBarWinRate.IsMouseOver();
        bool overHud = _hud.IsMouseOverWin();
        bool overPopup = _winExplain.IsMouseInside();

        if (!_winExplain.Visible)
        {
            ExplainAnchorKind cand = overTop ? ExplainAnchorKind.TopBar
                : overHud ? ExplainAnchorKind.MainHud
                : ExplainAnchorKind.None;
            if (cand != _explainSuppressHoverAnchor)
            {
                _explainSuppressHoverAnchor = ExplainAnchorKind.None;
            }
            if (cand == ExplainAnchorKind.None || cand == _explainSuppressHoverAnchor)
            {
                _explainHoverCandidate = ExplainAnchorKind.None;
                _explainHoverStartMs = -1.0;
                return;
            }
            if (cand != _explainHoverCandidate || _explainHoverStartMs < 0.0)
            {
                _explainHoverCandidate = cand;
                _explainHoverStartMs = now;
                return;
            }
            if (now - _explainHoverStartMs >= WinRateExplainRules.HoverDwellMs)
            {
                OpenWinRateExplain(cand, pinned: false);
            }
            return;
        }

        if (!_explainPinned)
        {
            if (overTop && _explainAnchor != ExplainAnchorKind.TopBar)
            {
                _explainAnchor = ExplainAnchorKind.TopBar;
                _explainAwaySinceMs = -1.0;
            }
            else if (overHud && _explainAnchor != ExplainAnchorKind.MainHud)
            {
                _explainAnchor = ExplainAnchorKind.MainHud;
                _explainAwaySinceMs = -1.0;
            }

            bool overCurrentTrigger = _explainAnchor == ExplainAnchorKind.TopBar ? overTop : overHud;
            if (overCurrentTrigger || overPopup)
            {
                _explainAwaySinceMs = -1.0;
            }
            else
            {
                if (_explainAwaySinceMs < 0.0)
                {
                    _explainAwaySinceMs = now;
                }
                if (WinRateExplainRules.ShouldDismissHover(overCurrentTrigger, overPopup, false, now - _explainAwaySinceMs))
                {
                    DismissWinRateExplain();
                    return;
                }
            }
        }

        Rect2 rect = ResolveExplainAnchorRect(_explainAnchor, out bool alignRight);
        _winExplain.Reposition(rect, alignRight);

        // If game state advanced while the popup stayed open (e.g. pinned by click or L3+B),
        // wait until the new strategy infer reply has ALREADY landed before running background explain_pwin:
        // on CPU we pipeline immediately (0 ms delay) because infer ran fast B=1 first; on GPU joint infer
        // already handled it inline unless a fallback refresh is needed.
        if (_lastHash != 0 && _lastHash != _shownExplainHash && _lastHash != _pendingExplainHash
            && _pendingMapRouteHash != _lastHash
            && _lastFrameBytes != null && _lastFrameBytes.Length > 0 && _client.Connected)
        {
            string modelKey = _liveModelFile ?? "";
            if (_explainCache.TryGetValue((_lastHash, modelKey), out WinRateExplainData? cached))
            {
                _shownExplainHash = _lastHash;
                _winExplain.ShowData(rect, alignRight, cached with { Cached = true }, _explainPinned);
            }
            else if (WinRateExplainRules.ShouldSchedulePinnedRefresh(
                strategyReplyLanded: _shownSerial == _serial && _reply != null,
                msSinceReplyLanded: now - _lastReplyLandedMs,
                debounceMs: _serverIsCuda ? WinRateExplainRules.PinnedAutoRefreshDebounceMs : 0.0))
            {
                _winExplain.ShowLoading(rect, alignRight, _runPwin, _explainPinned);
                RequestWinRateExplain(_lastHash, _lastFrameBytes);
            }
        }
    }

    private void HandleWinRateExplainReply(long cserial, JsonObject reply)
    {
        ulong reqHash = cserial == _pendingExplainSerial ? _pendingExplainHash : 0UL;
        if (cserial == _pendingExplainSerial)
        {
            _pendingExplainSerial = 0;
            _pendingExplainHash = 0;
        }
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            string err = (string?)reply["error"] ?? "unknown error";
            Log.Warn($"explain_pwin #{cserial} failed: {err}");
            if (_winExplain.Visible)
            {
                Rect2 rect = ResolveExplainAnchorRect(_explainAnchor, out bool alignRight);
                _winExplain.ShowError(rect, alignRight, _runPwin,
                    Labels.Chinese ? $"胜率构成分析暂不可用 ({err})" : $"Win-rate breakdown unavailable ({err})",
                    _explainPinned);
            }
            return;
        }

        if (reqHash == 0UL && reply["frame_hash"] is JsonValue fhv && fhv.TryGetValue(out string? fhHex) && !string.IsNullOrEmpty(fhHex))
        {
            ulong.TryParse(fhHex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out reqHash);
        }
        if (reqHash == 0UL) reqHash = _lastHash;

        RunState? run = RunManager.Instance?.DebugOnlyGetState();
        bool zh = Labels.Chinese;
        double pwin = Num(reply["pwin"]) ?? _runPwin ?? 0.5;
        double? floorsPred = Num(reply["floors_pred"]);
        double? hpPred = Num(reply["hp_pred"]);
        int evaluated = reply["evaluated"] is JsonValue ev && ev.TryGetValue(out int evi) ? evi : 0;
        double explainMs = Num(reply["explain_ms"]) ?? 0.0;
        bool cached = reply["cached"] is JsonValue cv && cv.TryGetValue(out bool cb) && cb;
        string modelFile = (string?)reply["model_file"] ?? _liveModelFile ?? "";

        List<WinRateFactor> positives = ParseExplainFactors(reply["positives"] as JsonArray, run, zh);
        List<WinRateFactor> negatives = ParseExplainFactors(reply["negatives"] as JsonArray, run, zh);
        WinRateExplainContext? ctx = ParseExplainContext(reply["context"] as JsonObject);
        List<WinRateCategoryImpact> catImpacts = ParseCategoryImpacts(reply["category_impacts"] as JsonArray);

        var data = new WinRateExplainData(reqHash, pwin, floorsPred, hpPred, evaluated, explainMs, cached, positives, negatives, ctx, catImpacts);
        if (reqHash != 0UL)
        {
            if (_explainCache.Count >= 12)
            {
                _explainCache.Clear();
            }
            _explainCache[(reqHash, modelFile)] = data;
        }

        if (_winExplain.Visible && (reqHash == _lastHash || _lastHash == 0UL))
        {
            _shownExplainHash = reqHash;
            Rect2 rect = ResolveExplainAnchorRect(_explainAnchor, out bool alignRight);
            _winExplain.ShowData(rect, alignRight, data, _explainPinned);
        }
    }

    private static WinRateExplainContext? ParseExplainContext(JsonObject? obj)
    {
        if (obj == null) return null;
        int IntField(string key, int def = 0) => obj[key] is JsonValue v && v.TryGetValue(out int x) ? x : def;
        bool BoolField(string key) => obj[key] is JsonValue v && v.TryGetValue(out bool b) && b;
        return new WinRateExplainContext(
            Act: IntField("act", 1),
            Floor: IntField("floor", 0),
            Ascension: IntField("ascension", 0),
            IsDread: BoolField("is_dread"),
            InCombat: BoolField("in_combat"),
            DeckCount: IntField("deck_count", 0),
            UpgradeCount: IntField("upgrade_count", 0),
            CurseCount: IntField("curse_count", 0),
            RelicCount: IntField("relic_count", 0),
            PotionCount: IntField("potion_count", 0),
            IncomingDmg: IntField("incoming_dmg", 0),
            Seats: IntField("n_seats", 1));
    }

    private static List<WinRateCategoryImpact> ParseCategoryImpacts(JsonArray? arr)
    {
        List<WinRateCategoryImpact> list = new List<WinRateCategoryImpact>(5);
        if (arr == null) return list;
        for (int i = 0; i < arr.Count && list.Count < 5; i++)
        {
            if (arr[i] is not JsonObject obj) continue;
            string grp = (string?)obj["group"] ?? "";
            if (string.IsNullOrEmpty(grp)) continue;
            double dPwin = Num(obj["delta_pwin"]) ?? 0.0;
            double dLogit = Num(obj["delta_logit"]) ?? 0.0;
            int cnt = obj["count"] is JsonValue cv && cv.TryGetValue(out int ci) ? ci : 1;
            list.Add(new WinRateCategoryImpact(grp, dPwin, dLogit, cnt));
        }
        return list;
    }

    private static List<WinRateFactor> ParseExplainFactors(JsonArray? arr, RunState? run, bool zh)
    {
        List<WinRateFactor> list = new List<WinRateFactor>(5);
        if (arr == null)
        {
            return list;
        }
        for (int i = 0; i < arr.Count && list.Count < 5; i++)
        {
            if (arr[i] is not JsonObject obj) continue;
            string kind = (string?)obj["kind"] ?? "";
            string id = (string?)obj["id"] ?? "";
            double dPwin = Num(obj["delta_pwin"]) ?? 0.0;
            double dLogit = Num(obj["delta_logit"]) ?? 0.0;
            int count = obj["count"] is JsonValue cntV && cntV.TryGetValue(out int cntI) ? cntI : 1;
            int upgraded = obj["upgraded"] is JsonValue upgV && upgV.TryGetValue(out int upgI) ? upgI : 0;
            int val = obj["val"] is JsonValue valV && valV.TryGetValue(out int valI) ? valI : 0;
            int maxVal = obj["max_val"] is JsonValue mvV && mvV.TryGetValue(out int mvI) ? mvI : 0;
            string enchantId = (string?)obj["enchant_id"] ?? "";
            string? enchantName = !string.IsNullOrEmpty(enchantId)
                ? Labels.ResolveEntityDisplayName("enchantment", enchantId, run)
                : null;

            string rawName = Labels.ResolveEntityDisplayName(kind, id, run);
            string displayName = WinRateExplainRules.FormatFactorLabel(kind, rawName, upgraded, count, val, maxVal, zh, enchantName);
            list.Add(new WinRateFactor(kind, id, displayName, dPwin, dLogit, count, upgraded, val, maxVal));
        }
        return list;
    }
}
