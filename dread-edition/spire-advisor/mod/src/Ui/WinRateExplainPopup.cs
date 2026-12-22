using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using SpireAdvisor.Convenience;
using SpireAdvisor.Decisions;

namespace SpireAdvisor.Ui;

/// <summary>
/// Dismissible floating Win-Rate Attribution popup anchored beneath either the native Top-Right
/// win-rate badge or the Left Main HUD win-rate metric. Renders up to 5 green positive drivers
/// and up to 5 red negative drags sorted by neural counterfactual weight (|Δlogit|).
/// Plain engine nodes only (no custom Godot Node subclasses), zero controller focus theft.
/// </summary>
public sealed class WinRateExplainPopup : IDisposable
{
    private const int MaxFactorsPerSide = 5;
    private const float MiniBarWidth = 44f;

    private readonly CanvasLayer _layer;
    private readonly PanelContainer _panel;
    private readonly Label _titleLbl;
    private readonly Label _pwinLbl;
    private readonly Button _closeBtn;
    private readonly Label _contextLbl;
    private readonly Label _statusLbl;

    private readonly VBoxContainer _posSection;
    private readonly Label _posHeader;
    private readonly FactorRowNodes[] _posRows = new FactorRowNodes[MaxFactorsPerSide];

    private readonly HSeparator _midSep;

    private readonly VBoxContainer _negSection;
    private readonly Label _negHeader;
    private readonly FactorRowNodes[] _negRows = new FactorRowNodes[MaxFactorsPerSide];

    private readonly HSeparator _rollupSep;
    private readonly Label _rollupLbl;
    private readonly Label _footerLbl;
    private readonly float _scale;

    private Rect2 _anchorRect;
    private bool _alignRight;
    private Vector2 _lastViewportSize;
    private bool _pinned;
    private WinRateExplainData? _lastData;
    private bool _disposed;

    public bool Visible => !_disposed && _layer.Visible;

    public Action? CloseRequested;

    private sealed class FactorRowNodes
    {
        public HBoxContainer Root = null!;
        public Label Tag = null!;
        public Label Name = null!;
        public ColorRect BarFill = null!;
        public Label Delta = null!;
    }

    public WinRateExplainPopup(Node parent, float scale)
    {
        _scale = Math.Clamp(scale, 0.65f, 1.8f);
        Color accent = Hud.ThemeAccent;

        _layer = new CanvasLayer { Layer = 95, Name = "SpireAdvisorWinRateExplain", Visible = false };
        parent.AddChild(_layer);

        _panel = new PanelContainer
        {
            Name = "ExplainPanel",
            MouseFilter = Control.MouseFilterEnum.Stop,
            FocusMode = Control.FocusModeEnum.None,
        };
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = new Color(0.050f, 0.062f, 0.082f, 0.94f),
            BorderColor = new Color(accent, 0.88f),
            ShadowColor = new Color(0f, 0f, 0f, 0.58f),
            ShadowSize = (int)(12 * _scale),
        };
        box.SetBorderWidthAll(Math.Max(1, (int)(2 * _scale)));
        box.SetCornerRadiusAll((int)(9 * _scale));
        box.ContentMarginLeft = 10 * _scale;
        box.ContentMarginRight = 10 * _scale;
        box.ContentMarginTop = 7 * _scale;
        box.ContentMarginBottom = 7 * _scale;
        _panel.AddThemeStyleboxOverride("panel", box);
        _layer.AddChild(_panel);

        VBoxContainer root = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        root.AddThemeConstantOverride("separation", Math.Max(2, (int)(3 * _scale)));
        _panel.AddChild(root);

        // Header row: title + live win-rate % + compact close button
        HBoxContainer head = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddThemeConstantOverride("separation", (int)(8 * _scale));
        root.AddChild(head);

        _titleLbl = MakeLabel(head, "", 14, accent, bold: true);
        _pwinLbl = MakeLabel(head, "", 15, Hud.Cream, bold: true);
        Control spacer = new Control
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        head.AddChild(spacer);

        _closeBtn = new Button
        {
            Text = "×",
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        StyleBoxFlat closeStyle = new StyleBoxFlat
        {
            BgColor = new Color(accent, 0.12f),
            BorderColor = new Color(accent, 0.45f),
        };
        closeStyle.SetBorderWidthAll(1);
        closeStyle.SetCornerRadiusAll(Math.Max(3, (int)(4 * _scale)));
        closeStyle.ContentMarginLeft = 7 * _scale;
        closeStyle.ContentMarginRight = 7 * _scale;
        closeStyle.ContentMarginTop = 1 * _scale;
        closeStyle.ContentMarginBottom = 1 * _scale;
        _closeBtn.AddThemeStyleboxOverride("normal", closeStyle);
        _closeBtn.AddThemeStyleboxOverride("hover", closeStyle);
        _closeBtn.AddThemeStyleboxOverride("pressed", closeStyle);
        _closeBtn.AddThemeColorOverride("font_color", Hud.Cream);
        _closeBtn.AddThemeFontSizeOverride("font_size", Math.Max(11, (int)(13 * _scale)));
        _closeBtn.Pressed += () => CloseRequested?.Invoke();
        head.AddChild(_closeBtn);

        HSeparator topSep = MakeSep(new Color(accent, 0.32f));
        root.AddChild(topSep);

        // Strictly single-line clipped labels (NEVER WordSmart without fixed width, which wraps 1 char/line
        // in Godot 4 PanelContainer and stretches the popup vertically across the entire screen!).
        _contextLbl = MakeSingleLineLabel(root, "", 11, new Color(0.84f, 0.87f, 0.92f, 0.92f));
        _contextLbl.Visible = false;

        _statusLbl = MakeSingleLineLabel(root, "", 12, Hud.Muted);
        _statusLbl.Visible = false;

        // Positive section (Green)
        _posSection = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        _posSection.AddThemeConstantOverride("separation", Math.Max(1, (int)(1 * _scale)));
        root.AddChild(_posSection);
        _posHeader = MakeLabel(_posSection, "", 12, Hud.Good, bold: true);
        for (int i = 0; i < MaxFactorsPerSide; i++)
        {
            _posRows[i] = MakeFactorRow(_posSection, isPositive: true);
        }

        _midSep = MakeSep(new Color(1f, 1f, 1f, 0.12f));
        _midSep.Visible = false;
        root.AddChild(_midSep);

        // Negative section (Red)
        _negSection = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        _negSection.AddThemeConstantOverride("separation", Math.Max(1, (int)(1 * _scale)));
        root.AddChild(_negSection);
        _negHeader = MakeLabel(_negSection, "", 12, Hud.Bad, bold: true);
        for (int i = 0; i < MaxFactorsPerSide; i++)
        {
            _negRows[i] = MakeFactorRow(_negSection, isPositive: false);
        }

        _rollupSep = MakeSep(new Color(1f, 1f, 1f, 0.10f));
        _rollupSep.Visible = false;
        root.AddChild(_rollupSep);

        _rollupLbl = MakeSingleLineLabel(root, "", 11, new Color(0.86f, 0.90f, 0.95f, 0.92f));
        _rollupLbl.Visible = false;

        _footerLbl = MakeSingleLineLabel(root, "", 10, Hud.Muted);
        _footerLbl.Visible = false;
    }

    public void ShowLoading(Rect2 anchorRect, bool alignRight, double? pwin, bool pinned = false)
    {
        if (_disposed) return;
        bool zh = Labels.Chinese;
        _anchorRect = anchorRect;
        _alignRight = alignRight;
        _pinned = pinned;
        _lastData = null;
        SetHeader(pwin, zh);
        _contextLbl.Visible = false;
        _statusLbl.Text = zh
            ? "⏳ 正在反事实测算卡组 / 遗物 / 敌我状态对胜率的影响…"
            : "⏳ Computing counterfactual deck / relic / combat impact…";
        _statusLbl.AddThemeColorOverride("font_color", Hud.Cream);
        _statusLbl.Visible = true;
        _posSection.Visible = false;
        _midSep.Visible = false;
        _negSection.Visible = false;
        _rollupSep.Visible = false;
        _rollupLbl.Visible = false;
        _footerLbl.Text = FormatCloseHint(pinned, zh);
        _footerLbl.Visible = true;
        _layer.Visible = true;
        ApplyLayout();
    }

    public void ShowError(Rect2 anchorRect, bool alignRight, double? pwin, string message, bool pinned = false)
    {
        if (_disposed) return;
        bool zh = Labels.Chinese;
        _anchorRect = anchorRect;
        _alignRight = alignRight;
        _pinned = pinned;
        _lastData = null;
        SetHeader(pwin, zh);
        _contextLbl.Visible = false;
        _statusLbl.Text = message;
        _statusLbl.AddThemeColorOverride("font_color", Hud.Muted);
        _statusLbl.Visible = true;
        _posSection.Visible = false;
        _midSep.Visible = false;
        _negSection.Visible = false;
        _rollupSep.Visible = false;
        _rollupLbl.Visible = false;
        _footerLbl.Text = FormatCloseHint(pinned, zh);
        _footerLbl.Visible = true;
        _layer.Visible = true;
        ApplyLayout();
    }

    public void ShowData(Rect2 anchorRect, bool alignRight, WinRateExplainData data, bool pinned = false)
    {
        if (_disposed) return;
        bool zh = Labels.Chinese;
        _anchorRect = anchorRect;
        _alignRight = alignRight;
        _pinned = pinned;
        _lastData = data;
        SetHeader(data.Pwin, zh);

        string ctxSummary = WinRateExplainRules.FormatContextSummary(data.Context, data.FloorsPred, data.HpPred, zh);
        if (!string.IsNullOrEmpty(ctxSummary))
        {
            _contextLbl.Text = ctxSummary;
            _contextLbl.Visible = true;
        }
        else
        {
            _contextLbl.Visible = false;
        }

        int posCount = Math.Min(data.Positives.Count, MaxFactorsPerSide);
        int negCount = Math.Min(data.Negatives.Count, MaxFactorsPerSide);

        double maxAbsLogit = 0.0;
        for (int i = 0; i < posCount; i++) maxAbsLogit = Math.Max(maxAbsLogit, Math.Abs(data.Positives[i].DeltaLogit));
        for (int i = 0; i < negCount; i++) maxAbsLogit = Math.Max(maxAbsLogit, Math.Abs(data.Negatives[i].DeltaLogit));

        if (posCount == 0 && negCount == 0)
        {
            _statusLbl.Text = zh
                ? "当前各项因素较为均衡，暂无单一显著拉高或压低胜率的因素。"
                : "Balanced run state — no single factor strongly shifts win rate.";
            _statusLbl.AddThemeColorOverride("font_color", Hud.Muted);
            _statusLbl.Visible = true;
        }
        else
        {
            _statusLbl.Visible = false;
        }

        _posSection.Visible = posCount > 0;
        if (posCount > 0)
        {
            _posHeader.Text = zh ? "▲ 拉高胜率（优势权重）" : "▲ Lifting Win Rate";
            for (int i = 0; i < MaxFactorsPerSide; i++)
            {
                if (i < posCount)
                {
                    FillRow(_posRows[i], data.Positives[i], maxAbsLogit, zh);
                }
                else
                {
                    _posRows[i].Root.Visible = false;
                }
            }
        }

        _midSep.Visible = posCount > 0 && negCount > 0;

        _negSection.Visible = negCount > 0;
        if (negCount > 0)
        {
            _negHeader.Text = zh ? "▼ 压低胜率（短板权重）" : "▼ Dragging Win Rate Down";
            for (int i = 0; i < MaxFactorsPerSide; i++)
            {
                if (i < negCount)
                {
                    FillRow(_negRows[i], data.Negatives[i], maxAbsLogit, zh);
                }
                else
                {
                    _negRows[i].Root.Visible = false;
                }
            }
        }

        string rollup = WinRateExplainRules.FormatCategoryRollup(data.CategoryImpacts, zh);
        if (!string.IsNullOrEmpty(rollup))
        {
            _rollupLbl.Text = rollup;
            _rollupSep.Visible = true;
            _rollupLbl.Visible = true;
        }
        else
        {
            _rollupSep.Visible = false;
            _rollupLbl.Visible = false;
        }

        string timing = data.Cached
            ? (zh ? "缓存" : "cached")
            : data.ExplainMs.ToString("0", CultureInfo.InvariantCulture) + "ms";
        _footerLbl.Text = zh
            ? $"评估{data.Evaluated}项 · {timing} · {FormatCloseHint(pinned, true)}"
            : $"{data.Evaluated} factors · {timing} · {FormatCloseHint(pinned, false)}";
        _footerLbl.Visible = true;

        _layer.Visible = true;
        ApplyLayout();
    }

    public void SetPinned(bool pinned)
    {
        if (_disposed || !_layer.Visible || _pinned == pinned) return;
        _pinned = pinned;
        bool zh = Labels.Chinese;
        if (_lastData != null)
        {
            string timing = _lastData.Cached
                ? (zh ? "缓存" : "cached")
                : _lastData.ExplainMs.ToString("0", CultureInfo.InvariantCulture) + "ms";
            _footerLbl.Text = zh
                ? $"评估{_lastData.Evaluated}项 · {timing} · {FormatCloseHint(pinned, true)}"
                : $"{_lastData.Evaluated} factors · {timing} · {FormatCloseHint(pinned, false)}";
        }
        else
        {
            _footerLbl.Text = FormatCloseHint(pinned, zh);
        }
        ApplyLayout();
    }

    private static string FormatCloseHint(bool pinned, bool zh) => pinned
        ? (zh ? "已固定 · 再点/×/L3+B关闭" : "Pinned · click/×/L3+B to close")
        : (zh ? "移开关闭 · 点击固定 · L3+B" : "Leave to close · click to pin");

    public void Reposition(Rect2 anchorRect, bool alignRight)
    {
        if (_disposed || !_layer.Visible || !GodotObject.IsInstanceValid(_panel)) return;
        Vector2 vp = _panel.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        if (_alignRight == alignRight
            && _lastViewportSize == vp
            && MathF.Abs(_anchorRect.Position.X - anchorRect.Position.X) < 0.5f
            && MathF.Abs(_anchorRect.Position.Y - anchorRect.Position.Y) < 0.5f
            && MathF.Abs(_anchorRect.Size.X - anchorRect.Size.X) < 0.5f
            && MathF.Abs(_anchorRect.Size.Y - anchorRect.Size.Y) < 0.5f)
        {
            return;
        }
        _anchorRect = anchorRect;
        _alignRight = alignRight;
        ApplyLayout();
    }

    public void Hide()
    {
        if (!_disposed && _layer.Visible)
        {
            _layer.Visible = false;
        }
    }

    public bool IsMouseInside()
    {
        if (_disposed || !_layer.Visible || !GodotObject.IsInstanceValid(_panel))
        {
            return false;
        }
        Viewport? vp = _panel.GetViewport();
        if (vp == null)
        {
            return false;
        }
        Rect2 rect = _panel.GetGlobalRect();
        // Slight 6px padding bridge so moving cursor diagonally from badge to popup feels forgiving.
        return rect.Grow(6f).HasPoint(vp.GetMousePosition());
    }

    private void SetHeader(double? pwin, bool zh)
    {
        _titleLbl.Text = zh ? "◆ 胜率构成分析" : "◆ Win-Rate Drivers";
        if (pwin.HasValue && double.IsFinite(pwin.Value))
        {
            double clamped = Math.Clamp(pwin.Value, 0.0, 1.0);
            _pwinLbl.Text = (clamped * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";
            _pwinLbl.AddThemeColorOverride("font_color", Hud.WinColor(clamped));
        }
        else
        {
            _pwinLbl.Text = "--%";
            _pwinLbl.AddThemeColorOverride("font_color", Hud.Muted);
        }
    }

    private static Color TagColorForKind(string kind) => (kind ?? "").ToLowerInvariant() switch
    {
        "relic" => new Color(0.97f, 0.80f, 0.36f),          // Gold
        "card" => new Color(0.54f, 0.82f, 0.99f),           // Sky blue
        "potion" => new Color(0.38f, 0.90f, 0.78f),         // Teal
        "power" => new Color(0.80f, 0.66f, 0.99f),          // Violet
        "enemy_power" or "enemy_intent" => new Color(0.99f, 0.56f, 0.44f), // Coral-red
        "orb" or "stars" => new Color(0.42f, 0.92f, 0.98f), // Cyan
        "ally_hp" => new Color(0.99f, 0.76f, 0.42f),        // Amber
        _ => new Color(0.92f, 0.90f, 0.80f),                // Warm cream (State)
    };

    private void FillRow(FactorRowNodes r, WinRateFactor f, double maxAbsLogit, bool zh)
    {
        r.Root.Visible = true;
        r.Tag.Text = "[" + WinRateExplainRules.FormatKindTag(f.Kind, zh) + "]";
        r.Tag.AddThemeColorOverride("font_color", TagColorForKind(f.Kind));
        r.Name.Text = f.DisplayName;
        r.Name.TooltipText = f.DisplayName;
        float ratio = WinRateExplainRules.ComputeBarRatio(Math.Abs(f.DeltaLogit), maxAbsLogit);
        r.BarFill.Size = new Vector2(ratio * MiniBarWidth * _scale, 5f * _scale);
        r.Delta.Text = WinRateExplainRules.FormatDeltaPercent(f.DeltaPwin, f.DeltaLogit);
    }

    private void ApplyLayout()
    {
        if (!GodotObject.IsInstanceValid(_panel)) return;
        Vector2 vp = _panel.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
        if (vp.X <= 0 || vp.Y <= 0) vp = new Vector2(1920f, 1080f);
        _lastViewportSize = vp;

        float targetW = MathF.Min(404f * _scale, MathF.Max(296f, vp.X - 24f));
        float innerW = MathF.Max(240f, targetW - 24f * _scale);
        _contextLbl.CustomMinimumSize = new Vector2(innerW, 0f);
        _statusLbl.CustomMinimumSize = new Vector2(innerW, 0f);
        _rollupLbl.CustomMinimumSize = new Vector2(innerW, 0f);
        _footerLbl.CustomMinimumSize = new Vector2(innerW, 0f);

        _panel.CustomMinimumSize = new Vector2(targetW, 0f);
        _panel.Size = new Vector2(targetW, 0f);
        _panel.ResetSize();
        Vector2 sz = _panel.GetCombinedMinimumSize();
        float popW = MathF.Max(targetW, sz.X);
        float maxH = MathF.Max(220f, vp.Y - 24f);
        float popH = MathF.Min(sz.Y, maxH);
        _panel.Size = new Vector2(popW, popH);

        (float x, float y) = WinRateExplainRules.ComputePopupPosition(
            anchorLeft: _anchorRect.Position.X,
            anchorTop: _anchorRect.Position.Y,
            anchorRight: _anchorRect.Position.X + _anchorRect.Size.X,
            anchorBottom: _anchorRect.Position.Y + _anchorRect.Size.Y,
            popupW: popW,
            popupH: popH,
            viewportW: vp.X,
            viewportH: vp.Y,
            alignRight: _alignRight,
            gap: 8f * _scale,
            margin: 12f);
        _panel.Position = new Vector2(x, y);
    }

    private Label MakeSingleLineLabel(Control parent, string text, int size, Color color, bool bold = false)
    {
        Label l = MakeLabel(parent, text, size, color, bold);
        l.AutowrapMode = TextServer.AutowrapMode.Off;
        l.ClipText = true;
        l.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        l.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        return l;
    }

    private HSeparator MakeSep(Color color)
    {
        HSeparator sep = new HSeparator { MouseFilter = Control.MouseFilterEnum.Ignore };
        sep.AddThemeStyleboxOverride("separator", new StyleBoxLine { Color = color, Thickness = Math.Max(1, (int)_scale) });
        return sep;
    }

    private Label MakeLabel(Control parent, string text, int size, Color color, bool bold = false)
    {
        Label l = new Label
        {
            Text = text,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Font? font = bold ? Hud.BoldFont ?? Hud.BodyFont : Hud.BodyFont;
        if (font != null)
        {
            l.AddThemeFontOverride("font", font);
        }
        l.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(size * _scale)));
        l.AddThemeColorOverride("font_color", color);
        l.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
        l.AddThemeConstantOverride("outline_size", Math.Max(1, (int)(2 * _scale)));
        parent.AddChild(l);
        return l;
    }

    private FactorRowNodes MakeFactorRow(Control parent, bool isPositive)
    {
        Color tone = isPositive ? Hud.Good : Hud.Bad;
        FactorRowNodes r = new FactorRowNodes();
        r.Root = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        r.Root.AddThemeConstantOverride("separation", (int)(6 * _scale));
        parent.AddChild(r.Root);

        r.Tag = MakeLabel(r.Root, "", 11, new Color(tone.R, tone.G, tone.B, 0.85f));
        r.Tag.CustomMinimumSize = new Vector2(36 * _scale, 0);

        r.Name = MakeLabel(r.Root, "", 13, Hud.Cream);
        r.Name.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        r.Name.ClipText = true;
        r.Name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        r.Name.CustomMinimumSize = new Vector2(128 * _scale, 0);

        Control barWrap = new Control
        {
            CustomMinimumSize = new Vector2(MiniBarWidth * _scale, 5f * _scale),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        ColorRect barBg = new ColorRect
        {
            Color = new Color(1f, 1f, 1f, 0.08f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Size = new Vector2(MiniBarWidth * _scale, 5f * _scale),
        };
        r.BarFill = new ColorRect
        {
            Color = new Color(tone.R, tone.G, tone.B, 0.88f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Size = new Vector2(0f, 5f * _scale),
        };
        barWrap.AddChild(barBg);
        barWrap.AddChild(r.BarFill);
        r.Root.AddChild(barWrap);

        r.Delta = MakeLabel(r.Root, "", 13, tone, bold: true);
        r.Delta.CustomMinimumSize = new Vector2(52 * _scale, 0);
        r.Delta.HorizontalAlignment = HorizontalAlignment.Right;
        return r;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (GodotObject.IsInstanceValid(_layer))
            {
                _layer.GetParent()?.RemoveChild(_layer);
                _layer.QueueFree();
            }
        }
        catch { }
    }
}
