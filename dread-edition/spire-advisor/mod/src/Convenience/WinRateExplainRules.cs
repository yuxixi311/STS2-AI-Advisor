using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SpireAdvisor.Convenience;

public sealed record WinRateFactor(
    string Kind,
    string Id,
    string DisplayName,
    double DeltaPwin,
    double DeltaLogit,
    int Count,
    int Upgraded,
    int Val,
    int MaxVal);

public sealed record WinRateExplainData(
    ulong FrameHash,
    double Pwin,
    double? FloorsPred,
    double? HpPred,
    int Evaluated,
    double ExplainMs,
    bool Cached,
    IReadOnlyList<WinRateFactor> Positives,
    IReadOnlyList<WinRateFactor> Negatives);

/// <summary>
/// Pure, game-free formatting, layout clamping, and hover-dismissal rules for the Win-Rate Attribution
/// popup (Top-5 green positive drivers &amp; Top-5 red negative drags). Zero Godot or sts2.dll dependencies
/// so AdvisorUnitTests pins every branch.
/// </summary>
public static class WinRateExplainRules
{
    public const double HoverDwellMs = 120.0;
    public const double HoverAwayGraceMs = 180.0;
    public const double PinnedAutoRefreshDebounceMs = 450.0;

    /// <summary>
    /// Returns true only when a pinned/open popup should fire a background auto-refresh:
    /// requires the current strategy inference reply to have ALREADY landed and settled for at least
    /// <paramref name="debounceMs"/> so rapid card plays never contend with explain_pwin on the server.
    /// </summary>
    public static bool ShouldSchedulePinnedRefresh(
        bool strategyReplyLanded,
        double msSinceReplyLanded,
        double debounceMs = PinnedAutoRefreshDebounceMs)
    {
        return strategyReplyLanded && msSinceReplyLanded >= debounceMs;
    }

    /// <summary>
    /// Formats a signed win-rate delta percentage (e.g. "+12.4%", "-4.6%").
    /// When the win rate is saturated near 99% or 1% so raw |deltaPwin| rounds to 0.0% despite a
    /// meaningful logit shift, shows "+&lt;0.1%" / "-&lt;0.1%" instead of a misleading "0.0%".
    /// </summary>
    public static string FormatDeltaPercent(double deltaPwin, double deltaLogit)
    {
        bool pos = deltaLogit != 0.0 ? deltaLogit > 0.0 : deltaPwin >= 0.0;
        string sign = pos ? "+" : "-";
        double absPct = Math.Abs(deltaPwin) * 100.0;
        if (absPct < 0.05)
        {
            return sign + "<0.1%";
        }
        return sign + absPct.ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    public static string FormatKindTag(string kind, bool zh) => (kind ?? "").ToLowerInvariant() switch
    {
        "relic" => zh ? "遗物" : "Relic",
        "card" => zh ? "卡牌" : "Card",
        "potion" => zh ? "药水" : "Potion",
        "power" => zh ? "效果" : "Power",
        "hp" or "max_hp" or "gold" => zh ? "局势" : "State",
        _ => zh ? "因素" : "Factor",
    };

    public static string FormatFactorLabel(
        string kind,
        string resolvedName,
        int upgraded,
        int count,
        int val,
        int maxVal,
        bool zh)
    {
        string k = (kind ?? "").ToLowerInvariant();
        if (k == "hp")
        {
            return zh ? $"当前血量 {val}/{maxVal}" : $"HP {val}/{maxVal}";
        }
        if (k == "max_hp")
        {
            return zh ? $"最大生命 {val}" : $"Max HP {val}";
        }
        if (k == "gold")
        {
            return zh ? $"金币储备 {val}金" : $"Gold {val}g";
        }
        string name = string.IsNullOrWhiteSpace(resolvedName) ? "?" : resolvedName.Trim();
        if (k == "card")
        {
            if (upgraded > 0 && !name.EndsWith("+", StringComparison.Ordinal))
            {
                name += upgraded == 1 ? "+" : $"+{upgraded}";
            }
            if (count > 1)
            {
                name += $" ×{count}";
            }
            return name;
        }
        if (k == "power")
        {
            return val != 0 ? $"{name} ({val})" : name;
        }
        if (count > 1)
        {
            return $"{name} ×{count}";
        }
        return name;
    }

    /// <summary>Converts a canonical vocab ID like "SNECKO_EYE" into readable "Snecko Eye" as a safe fallback.</summary>
    public static string HumanizeCanonicalId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return "?";
        }
        string clean = id.Trim();
        if (clean.EndsWith("_POWER", StringComparison.OrdinalIgnoreCase) && clean.Length > 6)
        {
            clean = clean.Substring(0, clean.Length - 6);
        }
        string[] parts = clean.Split('_', StringSplitOptions.RemoveEmptyEntries);
        StringBuilder sb = new StringBuilder(clean.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            string p = parts[i];
            sb.Append(char.ToUpperInvariant(p[0]));
            if (p.Length > 1)
            {
                sb.Append(p.Substring(1).ToLowerInvariant());
            }
        }
        return sb.Length > 0 ? sb.ToString() : clean;
    }

    /// <summary>
    /// Computes viewport-clamped popup coordinates anchored directly below the trigger rect
    /// (right-aligned for Top-Right TopBar, left-aligned for Left Main HUD), flipping above only
    /// if the bottom edge would clip.
    /// </summary>
    public static (float X, float Y) ComputePopupPosition(
        float anchorLeft,
        float anchorTop,
        float anchorRight,
        float anchorBottom,
        float popupW,
        float popupH,
        float viewportW,
        float viewportH,
        bool alignRight,
        float gap = 8f,
        float margin = 12f)
    {
        float x = alignRight ? (anchorRight - popupW) : anchorLeft;
        float maxX = MathF.Max(margin, viewportW - popupW - margin);
        x = Math.Clamp(x, margin, maxX);

        float y = anchorBottom + gap;
        if (y + popupH > viewportH - margin)
        {
            float aboveY = anchorTop - gap - popupH;
            y = aboveY >= margin ? aboveY : MathF.Max(margin, viewportH - popupH - margin);
        }
        float maxY = MathF.Max(margin, viewportH - popupH - margin);
        y = Math.Clamp(y, margin, maxY);
        return (x, y);
    }

    /// <summary>Action decided when the user clicks/taps a win-rate badge (TopBar or Main HUD).</summary>
    public enum ExplainClickAction
    {
        OpenPinned,
        PromoteHoverToPinned,
        Close,
    }

    /// <summary>
    /// Hover opens transient (closes on mouse leave); clicking either opens pinned or promotes a
    /// hover-opened popup to pinned (stays open persistently); clicking a pinned popup on the same
    /// anchor closes it cleanly.
    /// </summary>
    public static ExplainClickAction DecideClickAction(bool popupVisible, bool sameAnchor, bool currentlyPinned)
    {
        if (!popupVisible || !sameAnchor)
        {
            return ExplainClickAction.OpenPinned;
        }
        return currentlyPinned ? ExplainClickAction.Close : ExplainClickAction.PromoteHoverToPinned;
    }

    /// <summary>
    /// Returns true when a hover-opened popup should auto-dismiss.
    /// Never auto-dismisses while pinned (by click or L3+B chord), nor while the cursor rests on
    /// either the trigger badge or the popup panel itself.
    /// </summary>
    public static bool ShouldDismissHover(
        bool overTrigger,
        bool overPopup,
        bool pinned,
        double mouseAwayMs,
        double graceMs = HoverAwayGraceMs)
    {
        if (pinned || overTrigger || overPopup)
        {
            return false;
        }
        return mouseAwayMs >= graceMs;
    }

    /// <summary>Computes a proportional mini-bar fill fraction in [0.14, 1.0] from |deltaLogit|.</summary>
    public static float ComputeBarRatio(double absDeltaLogit, double maxAbsLogit)
    {
        if (maxAbsLogit <= 1e-6 || absDeltaLogit <= 0.0)
        {
            return 0.14f;
        }
        return (float)Math.Clamp(absDeltaLogit / maxAbsLogit, 0.14, 1.0);
    }
}
