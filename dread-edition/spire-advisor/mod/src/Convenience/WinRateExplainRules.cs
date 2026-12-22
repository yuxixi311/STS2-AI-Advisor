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

public sealed record WinRateCategoryImpact(
    string Group,
    double DeltaPwin,
    double DeltaLogit,
    int Count);

public sealed record WinRateExplainContext(
    int Act,
    int Floor,
    int Ascension,
    bool IsDread,
    bool InCombat,
    int DeckCount,
    int UpgradeCount,
    int CurseCount,
    int RelicCount,
    int PotionCount,
    int IncomingDmg,
    int Seats);

public sealed record WinRateExplainData(
    ulong FrameHash,
    double Pwin,
    double? FloorsPred,
    double? HpPred,
    int Evaluated,
    double ExplainMs,
    bool Cached,
    IReadOnlyList<WinRateFactor> Positives,
    IReadOnlyList<WinRateFactor> Negatives,
    WinRateExplainContext? Context = null,
    IReadOnlyList<WinRateCategoryImpact>? CategoryImpacts = null);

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
        "enemy_power" or "enemy_intent" => zh ? "敌方" : "Enemy",
        "orb" => zh ? "充能" : "Orb",
        "stars" => zh ? "星辉" : "Stars",
        "ally_hp" => zh ? "队友" : "Ally",
        "hp" or "max_hp" or "gold" or "max_energy" or "block" => zh ? "局势" : "State",
        _ => zh ? "因素" : "Factor",
    };

    public static string FormatCategoryGroupLabel(string group, bool zh) => (group ?? "").ToLowerInvariant() switch
    {
        "relic" => zh ? "遗物" : "Relics",
        "card" => zh ? "卡组" : "Deck",
        "potion" => zh ? "药水" : "Potions",
        "power" => zh ? "效果" : "Powers",
        "enemy" => zh ? "敌方" : "Enemy",
        "orb" => zh ? "充能" : "Orbs",
        "ally" => zh ? "队友" : "Ally",
        "state" => zh ? "局势" : "State",
        _ => zh ? "其他" : "Other",
    };

    /// <summary>Formats the compact run snapshot + neural prediction sub-line shown below the popup header.</summary>
    public static string FormatContextSummary(
        WinRateExplainContext? ctx,
        double? floorsPred,
        double? hpPred,
        bool zh)
    {
        List<string> parts = new List<string>(6);
        if (ctx != null)
        {
            string modeTag = ctx.IsDread
                ? (zh ? $"恐惧A{ctx.Ascension}" : $"Dread A{ctx.Ascension}")
                : (zh ? $"A{ctx.Ascension}" : $"A{ctx.Ascension}");
            parts.Add(zh
                ? $"{modeTag} · 第{Math.Max(1, ctx.Act)}幕 {ctx.Floor}F"
                : $"{modeTag} · Act {Math.Max(1, ctx.Act)} F{ctx.Floor}");
            if (ctx.DeckCount > 0)
            {
                string deckText = ctx.UpgradeCount > 0
                    ? (zh ? $"牌{ctx.DeckCount}(升{ctx.UpgradeCount})" : $"Deck {ctx.DeckCount} ({ctx.UpgradeCount}+)")
                    : (zh ? $"牌{ctx.DeckCount}" : $"Deck {ctx.DeckCount}");
                if (ctx.CurseCount > 0)
                {
                    deckText += zh ? $"/咒{ctx.CurseCount}" : $"/{ctx.CurseCount}C";
                }
                parts.Add(deckText);
            }
            parts.Add(zh ? $"遗{ctx.RelicCount} 药{ctx.PotionCount}" : $"R{ctx.RelicCount} P{ctx.PotionCount}");
            if (ctx.InCombat && ctx.IncomingDmg > 0)
            {
                parts.Add(zh ? $"来伤{ctx.IncomingDmg}" : $"Inc {ctx.IncomingDmg}");
            }
        }
        if (hpPred.HasValue && double.IsFinite(hpPred.Value))
        {
            double pct = Math.Clamp(hpPred.Value * 100.0, 0.0, 100.0);
            parts.Add(zh
                ? $"战后预期血 {pct.ToString("0", CultureInfo.InvariantCulture)}%"
                : $"Post-HP ~{pct.ToString("0", CultureInfo.InvariantCulture)}%");
        }
        else if (floorsPred.HasValue && double.IsFinite(floorsPred.Value) && floorsPred.Value > 0.5)
        {
            parts.Add(zh
                ? $"预计到达 {floorsPred.Value.ToString("0.0", CultureInfo.InvariantCulture)}F"
                : $"Est {floorsPred.Value.ToString("0.0", CultureInfo.InvariantCulture)}F");
        }
        return string.Join(" · ", parts);
    }

    /// <summary>Formats aggregated category-level net impacts across all evaluated candidates.</summary>
    public static string FormatCategoryRollup(IReadOnlyList<WinRateCategoryImpact>? cats, bool zh)
    {
        if (cats == null || cats.Count == 0)
        {
            return "";
        }
        List<string> items = new List<string>(4);
        for (int i = 0; i < cats.Count && items.Count < 4; i++)
        {
            WinRateCategoryImpact c = cats[i];
            string label = FormatCategoryGroupLabel(c.Group, zh);
            string delta = FormatDeltaPercent(c.DeltaPwin, c.DeltaLogit);
            items.Add($"{label} {delta}");
        }
        string prefix = zh ? "维度汇总：" : "By category: ";
        return prefix + string.Join(" · ", items);
    }

    public static string FormatFactorLabel(
        string kind,
        string resolvedName,
        int upgraded,
        int count,
        int val,
        int maxVal,
        bool zh,
        string? enchantName = null)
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
        if (k == "max_energy")
        {
            return zh ? $"能量上限 {val}费" : $"Max Energy {val}";
        }
        if (k == "block")
        {
            return zh ? $"当前护甲 {val}" : $"Block {val}";
        }
        if (k == "stars")
        {
            return zh ? $"星辉储备 ({val})" : $"Stars ({val})";
        }
        if (k == "enemy_intent")
        {
            return zh ? $"敌方进攻意图 ({val}伤)" : $"Enemy Attack ({val} dmg)";
        }
        string name = string.IsNullOrWhiteSpace(resolvedName) ? "?" : resolvedName.Trim();
        if (k == "ally_hp")
        {
            if (val <= 0)
            {
                return zh ? $"队友·{name} (已阵亡)" : $"Ally {name} (Down)";
            }
            return zh ? $"队友·{name} {val}/{maxVal}" : $"Ally {name} {val}/{maxVal}";
        }
        if (k == "enemy_power")
        {
            string baseEnemy = zh ? $"敌方·{name}" : $"Enemy {name}";
            return val != 0 ? $"{baseEnemy} ({val})" : baseEnemy;
        }
        if (k == "card")
        {
            if (upgraded > 0 && !name.EndsWith("+", StringComparison.Ordinal))
            {
                name += upgraded == 1 ? "+" : $"+{upgraded}";
            }
            if (!string.IsNullOrWhiteSpace(enchantName))
            {
                name += $" [{enchantName.Trim()}]";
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
