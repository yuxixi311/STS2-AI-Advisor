// AdviceGuards.cs -- pure, game-free post-inference guardrails that protect
// live recommendations from two verified out-of-distribution / version-drift
// blindspots:
//
//   1. Cross-class Osty-only Necrobinder cards (POKE, FETCH, RIGHT_HAND_HAND,
//      BONE_SHARDS, etc.) offered to a non-Necrobinder character who has no
//      Osty and no Summon card/relic in deck. Without Osty these cards deal
//      0 damage (and FETCH does not even draw), yet neural priors trained on
//      Necrobinder score 0-cost Osty attacks at ~98-100%.
//   2. FORGOTTEN_RITUAL (v0.113+/v0.114.0): Mega Crit reverted v0.111.0's
//      unconditional +3/+4 energy back to requiring an exhaust earlier in the
//      same turn (`WasCardExhaustedThisTurn`). Models trained on v0.111.0
//      (allchar_e2e_d4500) still snap-pick it with 0 exhaust enablers and
//      recommend playing it dry (`cards_exhausted_this_turn == 0`) at 100%,
//      wasting 1 energy + self-exhausting for 0 energy.
//
// Zero Godot or sts2.dll dependencies so tests/unit pins every rule.

using System;
using System.Collections.Generic;
using System.Text;

namespace SpireMentor;

internal readonly record struct GuardReorderResult<T>(
    List<T> Ordered,
    bool TopChanged,
    int BlockedCount);

internal static class AdviceGuards
{
    public const string ReasonOstyMissing = "osty_missing";
    public const string ReasonForgottenRitualNoExhaust = "forgotten_ritual_no_exhaust";
    public const string ReasonForgottenRitualDryCombat = "forgotten_ritual_dry_combat";

    /// <summary>
    /// Normalized IDs of Necrobinder cards that depend on Osty being alive and
    /// CANNOT summon Osty on their own. Verified against sts2-content v0.114.0.
    /// </summary>
    internal static readonly HashSet<string> OstyDependentDeadCardIds = new(StringComparer.Ordinal)
    {
        "BONESHARDS",
        "CALCIFY",
        "CALCIFYCARD",
        "FETCH",
        "FLATTEN",
        "HIGHFIVE",
        "POKE",
        "PROTECTOR",
        "RATTLE",
        "RIGHTHANDHAND",
        "SACRIFICE",
        "SICEM",
        "SNAP",
        "SQUEEZE",
        "SWEEPINGGAZE",
        "UNLEASH",
    };

    /// <summary>
    /// Normalized IDs of cards that can summon Osty for any character.
    /// </summary>
    internal static readonly HashSet<string> OstySummonEnablerCardIds = new(StringComparer.Ordinal)
    {
        "AFTERLIFE",
        "BODYGUARD",
        "CLEANSE",
        "DEVOURLIFE",
        "DEVOURLIFECARD",
        "DIRGE",
        "INVOKE",
        "LEGIONOFBONE",
        "NECROMASTERY",
        "NECROMASTERYCARD",
        "PULLAGGRO",
        "REANIMATE",
        "SPUR",
    };

    /// <summary>
    /// Normalized IDs of relics that summon Osty automatically.
    /// </summary>
    internal static readonly HashSet<string> OstySummonEnablerRelicIds = new(StringComparer.Ordinal)
    {
        "BOUNDPHYLACTERY",
        "PHYLACTERYUNBOUND",
    };

    /// <summary>
    /// Powers or relics that grant direct combat payoff from exhausting a card
    /// even when Forgotten Ritual itself yields 0 energy.
    /// </summary>
    internal static readonly HashSet<string> ExhaustPayoffPowerOrRelicIds = new(StringComparer.Ordinal)
    {
        "DARKEMBRACE",
        "DARKEMBRACEPOWER",
        "FEELNOPAIN",
        "FEELNOPAINPOWER",
        "CHARONSASHES",
        "DEADBRANCH",
        "JOSSPAPER",
    };

    /// <summary>
    /// Normalized IDs of cards that actively exhaust other cards (or generate
    /// 0-cost Exhaust tokens like Shivs) during your turn, even if the card
    /// itself does not carry the Exhaust keyword.
    /// </summary>
    internal static readonly HashSet<string> ExhaustOtherCardIds = new(StringComparer.Ordinal)
    {
        "BLADEDANCE",
        "BURNINGPACT",
        "CINDER",
        "CLEANSE",
        "CLOAKANDDAGGER",
        "CORRUPTION",
        "CORRUPTIONCARD",
        "EXHUME",
        "FIENDFIRE",
        "HAVOC",
        "HIDDENDAGGERS",
        "INFINITEBLADES",
        "INFINITEBLADESCARD",
        "PURITY",
        "RECYCLE",
        "SECONDWIND",
        "SEVERSOUL",
        "STORMOFSTEEL",
        "THRASH",
        "TRUEGRIT",
        "WARCRY",
    };

    /// <summary>
    /// Relics that reliably let the player exhaust cards during their turn.
    /// </summary>
    internal static readonly HashSet<string> ExhaustEnablerRelicIds = new(StringComparer.Ordinal)
    {
        "BLUECANDLE",
        "CHARONSASHES",
        "DEADBRANCH",
        "MEDICALKIT",
    };

    /// <summary>
    /// Curses and statuses whose Ethereal/end-of-turn exhaust does NOT trigger
    /// Forgotten Ritual during the player's own turn (especially Ascender's Bane).
    /// </summary>
    internal static readonly HashSet<string> PassiveNonEnablerCardIds = new(StringComparer.Ordinal)
    {
        "ASCENDERSBANE",
        "BURN",
        "CLUMSY",
        "DAZED",
        "DECAY",
        "DOUBT",
        "INJURY",
        "NORMALITY",
        "PAIN",
        "PARASITE",
        "REGRET",
        "SHAME",
        "SLIMED",
        "VOID",
        "WOUND",
        "WRITHE",
    };

    /// <summary>
    /// Normalize any card/relic/power/character identifier (e.g. "CARD.FORGOTTEN_RITUAL",
    /// "ForgottenRitual", "FORGOTTEN_RITUAL") to uppercase alphanumerics.
    /// </summary>
    public static string NormId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }
        int dot = raw.LastIndexOf('.');
        string tail = dot >= 0 && dot + 1 < raw.Length ? raw[(dot + 1)..] : raw;
        var sb = new StringBuilder(tail.Length);
        foreach (char c in tail)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(char.ToUpperInvariant(c));
            }
        }
        return sb.ToString();
    }

    public static bool IsOstyDependentDeadCard(string? cardId) =>
        OstyDependentDeadCardIds.Contains(NormId(cardId));

    public static bool IsForgottenRitual(string? cardId) =>
        NormId(cardId) == "FORGOTTENRITUAL";

    /// <summary>
    /// True if the player is Necrobinder, currently has an alive Osty pet in
    /// combat, or owns any Summon card or Osty-summoning relic.
    /// </summary>
    public static bool HasOstyAccess(
        string? characterId,
        IEnumerable<string>? deckCardIds,
        IEnumerable<string>? relicIds,
        bool ostyAliveNow = false)
    {
        if (ostyAliveNow || NormId(characterId) == "NECROBINDER")
        {
            return true;
        }
        if (relicIds != null)
        {
            foreach (string r in relicIds)
            {
                if (OstySummonEnablerRelicIds.Contains(NormId(r)))
                {
                    return true;
                }
            }
        }
        if (deckCardIds != null)
        {
            foreach (string c in deckCardIds)
            {
                if (OstySummonEnablerCardIds.Contains(NormId(c)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// True if the player has an active power or relic that gets value from
    /// exhausting a card even when Forgotten Ritual itself yields 0 energy.
    /// </summary>
    public static bool HasExhaustPayoff(
        IEnumerable<string>? activePowerIds,
        IEnumerable<string>? relicIds)
    {
        if (activePowerIds != null)
        {
            foreach (string p in activePowerIds)
            {
                if (ExhaustPayoffPowerOrRelicIds.Contains(NormId(p)))
                {
                    return true;
                }
            }
        }
        if (relicIds != null)
        {
            foreach (string r in relicIds)
            {
                if (ExhaustPayoffPowerOrRelicIds.Contains(NormId(r)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// True if a deck card counts as an active turn-time exhaust enabler for
    /// Forgotten Ritual (excludes Forgotten Ritual itself and Ethereal/Curse
    /// cards such as Ascender's Bane that exhaust only at end of turn).
    /// </summary>
    public static bool IsActiveExhaustEnablerCard(string? cardId, bool hasExhaustKeyword, bool isCurseOrStatus = false)
    {
        string norm = NormId(cardId);
        if (string.IsNullOrEmpty(norm) || norm == "FORGOTTENRITUAL")
        {
            return false;
        }
        if (isCurseOrStatus || PassiveNonEnablerCardIds.Contains(norm))
        {
            return false;
        }
        return hasExhaustKeyword || ExhaustOtherCardIds.Contains(norm);
    }

    public static bool HasExhaustEnablerRelic(IEnumerable<string>? relicIds)
    {
        if (relicIds == null)
        {
            return false;
        }
        foreach (string r in relicIds)
        {
            if (ExhaustEnablerRelicIds.Contains(NormId(r)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when playing <paramref name="cardId"/> in combat would dry-fire
    /// Forgotten Ritual (0 cards exhausted earlier this turn, and no active
    /// Dark Embrace / Feel No Pain / Charon's Ashes / Dead Branch / Joss Paper).
    /// </summary>
    public static bool IsDryForgottenRitualCombatPlay(
        string? cardId,
        int cardsExhaustedThisTurn,
        IEnumerable<string>? activePowerIds,
        IEnumerable<string>? relicIds)
    {
        if (!IsForgottenRitual(cardId))
        {
            return false;
        }
        if (cardsExhaustedThisTurn > 0)
        {
            return false;
        }
        return !HasExhaustPayoff(activePowerIds, relicIds);
    }

    /// <summary>
    /// True when an offered card on card_reward / choose_a_card / shop should
    /// be demoted behind viable alternatives or skip.
    /// </summary>
    public static bool ShouldBlockCardOffer(
        string? cardId,
        bool hasOstyAccess,
        bool deckHasExhaustEnabler,
        bool isInCombatChoose,
        int cardsExhaustedThisTurn,
        out string reasonKey)
    {
        if (!hasOstyAccess && IsOstyDependentDeadCard(cardId))
        {
            reasonKey = ReasonOstyMissing;
            return true;
        }
        if (IsForgottenRitual(cardId))
        {
            if (!isInCombatChoose && !deckHasExhaustEnabler)
            {
                reasonKey = ReasonForgottenRitualNoExhaust;
                return true;
            }
            if (isInCombatChoose && cardsExhaustedThisTurn <= 0 && !deckHasExhaustEnabler)
            {
                reasonKey = ReasonForgottenRitualNoExhaust;
                return true;
            }
        }
        reasonKey = "";
        return false;
    }

    /// <summary>
    /// Move all blocked options behind all non-blocked options while preserving
    /// relative neural preference order within each group. If every option is
    /// blocked (e.g. a mandatory pick with no skip), returns the original list
    /// unchanged so callers never lose a legal move.
    /// </summary>
    public static GuardReorderResult<T> ReorderBlockedToBottom<T>(
        IReadOnlyList<T> options,
        Func<T, bool> isBlocked)
    {
        if (options.Count == 0)
        {
            return new GuardReorderResult<T>(new List<T>(), false, 0);
        }
        var kept = new List<T>(options.Count);
        var blocked = new List<T>();
        bool firstBlocked = false;
        for (int i = 0; i < options.Count; i++)
        {
            T item = options[i];
            if (isBlocked(item))
            {
                if (i == 0)
                {
                    firstBlocked = true;
                }
                blocked.Add(item);
            }
            else
            {
                kept.Add(item);
            }
        }
        if (kept.Count == 0 || blocked.Count == 0)
        {
            return new GuardReorderResult<T>(new List<T>(options), false, blocked.Count);
        }
        kept.AddRange(blocked);
        return new GuardReorderResult<T>(kept, firstBlocked, blocked.Count);
    }

    public static string GuardNote(string reasonKey, bool zh) => reasonKey switch
    {
        ReasonOstyMissing => zh
            ? "已过滤无奥斯提失效牌"
            : "Filtered Osty-only card (no Osty)",
        ReasonForgottenRitualNoExhaust => zh
            ? "卡组无消耗手段，已跳过被遗忘的仪式"
            : "No exhaust enablers in deck — skipped Forgotten Ritual",
        ReasonForgottenRitualDryCombat => zh
            ? "本回合未消耗牌，已跳过空打被遗忘的仪式"
            : "No exhaust this turn — skipped dry Forgotten Ritual",
        _ => "",
    };
}
