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
    /// Forgotten Ritual (0 cards exhausted earlier this turn). Spending
    /// &gt;= 1 energy to dry-play Forgotten Ritual for 0 energy is blocked even
    /// when Dark Embrace / Feel No Pain / Charon's Ashes / Dead Branch / Joss
    /// Paper is active; only a free (0-cost) dry play with an active exhaust
    /// payoff is allowed.
    /// </summary>
    public static bool IsDryForgottenRitualCombatPlay(
        string? cardId,
        int cardsExhaustedThisTurn,
        IEnumerable<string>? activePowerIds,
        IEnumerable<string>? relicIds,
        int effectiveCardCost = 1)
    {
        if (!IsForgottenRitual(cardId))
        {
            return false;
        }
        if (cardsExhaustedThisTurn > 0)
        {
            return false;
        }
        if (effectiveCardCost > 0)
        {
            return true;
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

    /// <summary>
    /// True when a post-combat <c>SpecialCardReward</c> is an optional stolen
    /// card returned by Act 2's Thieving Hopper (so leaving it unclaimed acts
    /// as a free card removal and should be evaluated by Instinct + Win Probe).
    /// Excludes quest/event special cards such as Lantern Key.
    /// </summary>
    public static bool ShouldEvaluateStolenCardReward(
        string? encounterSourceId,
        string? cardId,
        string? cardRarity)
    {
        if (string.IsNullOrWhiteSpace(cardId))
        {
            return false;
        }
        string normCard = NormId(cardId);
        if (normCard == "LANTERNKEY" || NormId(cardRarity) == "QUEST")
        {
            return false;
        }
        return NormId(encounterSourceId).Contains("THIEVINGHOPPER", StringComparison.Ordinal);
    }

    public static string StolenCardReclaimLabel(string cardTitle, bool zh) =>
        zh ? $"拿回 {cardTitle}" : $"Reclaim {cardTitle}";

    public static string StolenCardAbandonLabel(string cardTitle, bool zh) =>
        zh ? $"舍弃 {cardTitle}（免费删牌）" : $"Leave {cardTitle} (free remove)";

    public static string StolenCardAdviceNote(string cardTitle, bool recommendReclaim, bool zh) =>
        recommendReclaim
            ? (zh ? $"偷牌怪返还：建议拿回「{cardTitle}」" : $"Stolen card: reclaim {cardTitle}")
            : (zh ? $"偷牌怪返还：建议顺势舍弃「{cardTitle}」（免费删牌）" : $"Stolen card: leave {cardTitle} (free card removal)");

    // =========================================================================
    // Niche exponential Clone / Copy win-route strategy (v0.115.0)
    // =========================================================================
    //
    // Why PPO alone under-exploits Pael's Growth (CLONE enchantment) + 0-cost
    // self-chaining / exponential engines (e.g. Act 1 Flash of Steel -> Act 2
    // Pael's Growth -> campfire doubling 1->2->4->8->16):
    //   - Joint encounter rate is <0.5% of runs, AND realization requires 4-5
    //     consecutive cross-act decisions (pick Pael's Growth, enchant the
    //     low-base-damage cantrip, route into campfires, click CLONE repeatedly).
    // These pure evaluators only fire when the verified synergy is genuinely
    // live, with strict copy caps and HP safety guards.

    internal readonly record struct CloneEngineSpec(int Priority, int Cap, bool RequiresUpgraded);

    internal readonly record struct CloneCardSnapshot(
        string CardId,
        string Title,
        bool IsUpgraded,
        string? EnchantmentId);

    internal readonly record struct CloneActiveEngine(
        string NormCardId,
        string DisplayTitle,
        int Priority,
        int ClonedCopies,
        int Cap);

    internal readonly record struct CloneDecision(
        int OptionIndex,
        string Note);

    /// <summary>
    /// Verified STS2 v0.115.0 cards whose value scales super-linearly or goes
    /// near-infinite when exponentially duplicated with the <c>CLONE</c>
    /// enchantment. Keyed by <see cref="NormId"/>.
    /// Excludes HP-loss cards (Offering), per-turn capped cards (FTL), and
    /// StS1-only cards not present in STS2.
    /// </summary>
    internal static readonly Dictionary<string, CloneEngineSpec> CloneEngines = new(StringComparer.Ordinal)
    {
        ["FLASHOFSTEEL"]     = new(100, 16, false),
        ["ADRENALINE"]       = new(96,  12, false),
        ["APPARITION"]       = new(94,   8, false),
        ["FINESSE"]          = new(92,  12, false),
        ["CLAW"]             = new(90,  12, false),
        ["ESCAPEPLAN"]       = new(86,  12, false),
        ["MASTEROFSTRATEGY"] = new(84,   8, false),
        ["CALCULATEDGAMBLE"] = new(78,   4, true),
        ["PREPARED"]         = new(76,   6, true),
        ["WHISTLINGARROWS"]  = new(75,   8, false),
    };

    public const int PaelsGrowthMinPriority = 84;

    public static bool IsCloneEnchantment(string? enchantmentId) =>
        NormId(enchantmentId) == "CLONE";

    public static bool TryGetCloneEngine(string? cardId, bool isUpgraded, out CloneEngineSpec spec)
    {
        if (CloneEngines.TryGetValue(NormId(cardId), out CloneEngineSpec found) &&
            (!found.RequiresUpgraded || isUpgraded))
        {
            spec = found;
            return true;
        }
        spec = default;
        return false;
    }

    /// <summary>
    /// Inspect the player's current deck for the highest-priority
    /// <c>CLONE</c>-enchanted Tier-S engine card that is still below its
    /// target copy cap. Also returns <paramref name="totalClonedCards"/> so
    /// callers avoid exponentially multiplying bloated non-engine cloned decks.
    /// </summary>
    public static bool TryFindActiveClonedEngine(
        IReadOnlyList<CloneCardSnapshot> deck,
        out CloneActiveEngine bestEngine,
        out int totalClonedCards)
    {
        bestEngine = default;
        totalClonedCards = 0;
        if (deck == null || deck.Count == 0)
        {
            return false;
        }

        var counts = new Dictionary<string, (int Count, CloneEngineSpec Spec, string Title)>(StringComparer.Ordinal);
        foreach (CloneCardSnapshot card in deck)
        {
            if (!IsCloneEnchantment(card.EnchantmentId))
            {
                continue;
            }
            totalClonedCards++;
            if (!TryGetCloneEngine(card.CardId, card.IsUpgraded, out CloneEngineSpec spec))
            {
                continue;
            }
            string norm = NormId(card.CardId);
            if (counts.TryGetValue(norm, out var cur))
            {
                counts[norm] = (cur.Count + 1, spec, string.IsNullOrEmpty(cur.Title) ? card.Title : cur.Title);
            }
            else
            {
                counts[norm] = (1, spec, string.IsNullOrWhiteSpace(card.Title) ? card.CardId : card.Title);
            }
        }

        bool found = false;
        foreach (var kv in counts)
        {
            (int count, CloneEngineSpec spec, string title) = kv.Value;
            if (count >= spec.Cap)
            {
                continue;
            }
            if (!found || spec.Priority > bestEngine.Priority ||
                (spec.Priority == bestEngine.Priority && count > bestEngine.ClonedCopies))
            {
                bestEngine = new CloneActiveEngine(kv.Key, title, spec.Priority, count, spec.Cap);
                found = true;
            }
        }
        return found;
    }

    /// <summary>
    /// Hook 1 (Act 1 / Act 2 Ancient Event — Pael): if the deck holds a
    /// Tier-S exponential Clone engine (priority &gt;= 84, e.g. Flash of Steel,
    /// Adrenaline, Apparition, Finesse, Claw, Escape Plan, Master of Strategy)
    /// and a non-lethal option offers <c>PAELS_GROWTH</c>, promote it.
    /// Also handles <c>REFLECTIONS</c> event (<c>SHATTER</c>) once the deck is
    /// already dominated by &gt;=4 cloned copies of a Tier-S engine.
    /// </summary>
    public static CloneDecision? EvaluateCloneEventOffer(
        string? eventId,
        int actIndex,
        IReadOnlyList<CloneCardSnapshot> deck,
        IReadOnlyDictionary<int, string>? optionRelicIdsByIndex,
        IReadOnlyDictionary<int, string>? optionTextKeysByIndex,
        IReadOnlyDictionary<int, bool?>? optionWillKillByIndex,
        bool zh)
    {
        if (deck == null || deck.Count == 0)
        {
            return null;
        }

        // Case A: Pael's Growth in Act 1 or Act 2 (actIndex 0 or 1).
        if (actIndex <= 1 && optionRelicIdsByIndex != null)
        {
            int paelIdx = -1;
            foreach (var kv in optionRelicIdsByIndex)
            {
                bool kills = optionWillKillByIndex != null &&
                             optionWillKillByIndex.TryGetValue(kv.Key, out bool? wk) && wk == true;
                if (kills)
                {
                    continue;
                }
                if (NormId(kv.Value) == "PAELSGROWTH")
                {
                    paelIdx = kv.Key;
                    break;
                }
            }
            if (paelIdx < 0 && optionTextKeysByIndex != null)
            {
                foreach (var kv in optionTextKeysByIndex)
                {
                    bool kills = optionWillKillByIndex != null &&
                                 optionWillKillByIndex.TryGetValue(kv.Key, out bool? wk) && wk == true;
                    if (kills)
                    {
                        continue;
                    }
                    if (NormId(kv.Value).Contains("PAELSGROWTH", StringComparison.Ordinal))
                    {
                        paelIdx = kv.Key;
                        break;
                    }
                }
            }
            if (paelIdx >= 0)
            {
                CloneCardSnapshot? best = null;
                int bestPri = -1;
                foreach (CloneCardSnapshot card in deck)
                {
                    if (IsCloneEnchantment(card.EnchantmentId))
                    {
                        continue;
                    }
                    if (TryGetCloneEngine(card.CardId, card.IsUpgraded, out CloneEngineSpec spec) &&
                        spec.Priority >= PaelsGrowthMinPriority &&
                        spec.Priority > bestPri)
                    {
                        bestPri = spec.Priority;
                        best = card;
                    }
                }
                if (best != null)
                {
                    string name = string.IsNullOrWhiteSpace(best.Value.Title) ? best.Value.CardId : best.Value.Title;
                    string note = zh
                        ? $"克隆质变路线：卡组已有「{name}」，选帕埃尔的成长后多走火堆可指数翻倍"
                        : $"Clone win-route: deck has {name} — take Pael's Growth and double at campfires";
                    return new CloneDecision(paelIdx, note);
                }
            }
        }

        // Case B: Reflections event ("SHATTER" doubles entire deck) when an
        // active cloned Tier-S engine already comprises >=1/3 of the deck (>=4 copies).
        if (NormId(eventId) == "REFLECTIONS" && optionTextKeysByIndex != null &&
            TryFindActiveClonedEngine(deck, out CloneActiveEngine active, out int totalCloned) &&
            active.ClonedCopies >= 4 &&
            active.ClonedCopies * 3 >= deck.Count &&
            totalCloned <= 16)
        {
            foreach (var kv in optionTextKeysByIndex)
            {
                bool kills = optionWillKillByIndex != null &&
                             optionWillKillByIndex.TryGetValue(kv.Key, out bool? wk) && wk == true;
                if (!kills && NormId(kv.Value).Contains("SHATTER", StringComparison.Ordinal))
                {
                    int after = active.ClonedCopies * 2;
                    string note = zh
                        ? $"克隆质变路线：碎镜直接将「{active.DisplayTitle}」{active.ClonedCopies}→{after} 张"
                        : $"Clone win-route: Shatter doubles {active.DisplayTitle} ({active.ClonedCopies}->{after})";
                    return new CloneDecision(kv.Key, note);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Hook 2 (Card Select — <c>pending_enchantment == CLONE</c>): pick the
    /// highest-priority Tier-S exponential Clone engine among offered cards
    /// (preferring upgraded on tie, then neural ranking order).
    /// </summary>
    public static CloneDecision? EvaluateCloneEnchantTarget(
        string? pendingEnchantment,
        int actIndex,
        int totalFloor,
        IReadOnlyList<CloneCardSnapshot> offeredCards,
        IReadOnlyList<int> neuralOrder,
        bool zh)
    {
        if (!IsCloneEnchantment(pendingEnchantment) || offeredCards == null || offeredCards.Count == 0)
        {
            return null;
        }
        // Only override while enough floors/campfires remain to multiply (Act 1/2 or early Act 3).
        if (actIndex > 1 && totalFloor > 38)
        {
            return null;
        }

        var rankOf = new Dictionary<int, int>();
        for (int r = 0; r < neuralOrder.Count; r++)
        {
            rankOf.TryAdd(neuralOrder[r], r);
        }

        int bestIdx = -1;
        int bestPri = -1;
        bool bestUpg = false;
        int bestRank = int.MaxValue;
        string bestTitle = "";

        for (int i = 0; i < offeredCards.Count; i++)
        {
            CloneCardSnapshot card = offeredCards[i];
            if (!TryGetCloneEngine(card.CardId, card.IsUpgraded, out CloneEngineSpec spec))
            {
                continue;
            }
            int rank = rankOf.TryGetValue(i, out int r) ? r : int.MaxValue;
            bool better = bestIdx < 0
                || spec.Priority > bestPri
                || (spec.Priority == bestPri && card.IsUpgraded && !bestUpg)
                || (spec.Priority == bestPri && card.IsUpgraded == bestUpg && rank < bestRank);
            if (better)
            {
                bestIdx = i;
                bestPri = spec.Priority;
                bestUpg = card.IsUpgraded;
                bestRank = rank;
                bestTitle = string.IsNullOrWhiteSpace(card.Title) ? card.CardId : card.Title;
            }
        }

        if (bestIdx < 0)
        {
            return null;
        }
        string note = zh
            ? $"克隆附魔核心：给「{bestTitle}」贴克隆，火堆 1→2→4→8 指数滚雪球"
            : $"Clone engine target: enchant {bestTitle} for exponential campfire doubling";
        return new CloneDecision(bestIdx, note);
    }

    /// <summary>
    /// Hook 3 (Rest Site): promote the <c>CLONE</c> campfire action when the
    /// deck holds a <c>CLONE</c>-enchanted Tier-S engine below its target cap
    /// and the player's HP is safe (or the neural model wasn't trying to heal).
    /// </summary>
    public static CloneDecision? EvaluateCloneRestSite(
        IReadOnlyList<CloneCardSnapshot> deck,
        IReadOnlyDictionary<int, string>? restOptionIdsByIndex,
        int neuralTopIndex,
        int currentHp,
        int maxHp,
        bool zh)
    {
        if (restOptionIdsByIndex == null || restOptionIdsByIndex.Count == 0)
        {
            return null;
        }
        int cloneIdx = -1;
        foreach (var kv in restOptionIdsByIndex)
        {
            if (NormId(kv.Value) == "CLONE")
            {
                cloneIdx = kv.Key;
                break;
            }
        }
        if (cloneIdx < 0)
        {
            return null;
        }
        if (!TryFindActiveClonedEngine(deck, out CloneActiveEngine active, out int totalCloned))
        {
            return null;
        }
        // Guard against runaway total deck bloat if many non-engine cards also carry CLONE.
        if (totalCloned > 20 || active.ClonedCopies >= active.Cap)
        {
            return null;
        }

        bool neuralWantsHeal = restOptionIdsByIndex.TryGetValue(neuralTopIndex, out string? topId) &&
                               NormId(topId) == "HEAL";
        bool hpSafe = maxHp <= 0 || currentHp * 100 >= maxHp * 42 || currentHp >= 30;
        if (neuralWantsHeal && !hpSafe)
        {
            return null;
        }

        int nextCount = active.ClonedCopies * 2;
        string note = zh
            ? $"克隆质变路线：「{active.DisplayTitle}」{active.ClonedCopies}→{nextCount} 张（建议持续走火堆）"
            : $"Clone win-route: double {active.DisplayTitle} ({active.ClonedCopies}->{nextCount})";
        return new CloneDecision(cloneIdx, note);
    }

    /// <summary>
    /// Hook 4 (Map Select): when the deck already holds an active
    /// <c>CLONE</c>-enchanted Tier-S engine below its copy cap, steer toward
    /// the path with strictly more reachable campfires (<c>RestSite</c>) on
    /// the current act map — while avoiding lethal low-HP Elite detours.
    /// </summary>
    public static CloneDecision? EvaluateCloneMapRoute(
        IReadOnlyList<CloneCardSnapshot> deck,
        IReadOnlyList<int> restCountsByOption,
        IReadOnlyList<bool> isEliteByOption,
        IReadOnlyList<int> neuralOrder,
        int currentHp,
        int maxHp,
        bool zh)
    {
        if (restCountsByOption == null || restCountsByOption.Count < 2 || neuralOrder == null || neuralOrder.Count == 0)
        {
            return null;
        }
        if (!TryFindActiveClonedEngine(deck, out CloneActiveEngine active, out int totalCloned) || totalCloned > 20)
        {
            return null;
        }

        int neuralTop = neuralOrder[0];
        if (neuralTop < 0 || neuralTop >= restCountsByOption.Count)
        {
            return null;
        }
        int currentTopRests = restCountsByOption[neuralTop];
        bool lowHpForElite = maxHp > 0 && currentHp * 100 < maxHp * 50 && currentHp < 35;

        int maxSafeRests = -1;
        for (int i = 0; i < restCountsByOption.Count; i++)
        {
            bool isElite = isEliteByOption != null && i < isEliteByOption.Count && isEliteByOption[i];
            if (lowHpForElite && isElite)
            {
                continue;
            }
            if (restCountsByOption[i] > maxSafeRests)
            {
                maxSafeRests = restCountsByOption[i];
            }
        }
        if (maxSafeRests <= currentTopRests || maxSafeRests <= 0)
        {
            return null;
        }

        // Among safe nodes achieving maxSafeRests, pick the one highest in neural preference.
        int chosen = -1;
        foreach (int idx in neuralOrder)
        {
            if (idx < 0 || idx >= restCountsByOption.Count)
            {
                continue;
            }
            bool isElite = isEliteByOption != null && idx < isEliteByOption.Count && isEliteByOption[idx];
            if (lowHpForElite && isElite)
            {
                continue;
            }
            if (restCountsByOption[idx] == maxSafeRests)
            {
                chosen = idx;
                break;
            }
        }
        if (chosen < 0)
        {
            for (int i = 0; i < restCountsByOption.Count; i++)
            {
                bool isElite = isEliteByOption != null && i < isEliteByOption.Count && isEliteByOption[i];
                if (!(lowHpForElite && isElite) && restCountsByOption[i] == maxSafeRests)
                {
                    chosen = i;
                    break;
                }
            }
        }
        if (chosen < 0 || chosen == neuralTop)
        {
            return null;
        }

        string note = zh
            ? $"克隆路线寻路：此线最多 {maxSafeRests} 个火堆（原首选 {currentTopRests} 个），加速「{active.DisplayTitle}」翻倍"
            : $"Clone route: {maxSafeRests} campfires ahead (vs {currentTopRests}) to double {active.DisplayTitle}";
        return new CloneDecision(chosen, note);
    }

    /// <summary>
    /// Hook 5 (Card Select — Duplication e.g. <c>DOLLYS_MIRROR</c>): when
    /// duplicating a deck card, prioritize an already-<c>CLONE</c>-enchanted
    /// Tier-S engine below its cap (because duplicating it preserves
    /// <c>CLONE</c> and yields a free extra campfire step!).
    /// </summary>
    public static CloneDecision? EvaluateCloneDuplicateTarget(
        string? sourceModel,
        string? promptKey,
        IReadOnlyList<CloneCardSnapshot> deck,
        IReadOnlyList<CloneCardSnapshot> offeredCards,
        IReadOnlyList<int> neuralOrder,
        bool zh)
    {
        if (offeredCards == null || offeredCards.Count == 0)
        {
            return null;
        }
        string normSrc = NormId(sourceModel);
        string normPrompt = NormId(promptKey);
        bool isDuplicate = normSrc == "DOLLYSMIRROR" ||
                           normPrompt.Contains("DUPLICATE", StringComparison.Ordinal) ||
                           normPrompt.Contains("DOLLYSMIRROR", StringComparison.Ordinal);
        if (!isDuplicate)
        {
            return null;
        }
        if (!TryFindActiveClonedEngine(deck, out CloneActiveEngine active, out int totalCloned) || totalCloned > 20)
        {
            return null;
        }

        var rankOf = new Dictionary<int, int>();
        for (int r = 0; r < neuralOrder.Count; r++)
        {
            rankOf.TryAdd(neuralOrder[r], r);
        }

        int bestIdx = -1;
        int bestPri = -1;
        bool bestUpg = false;
        int bestRank = int.MaxValue;
        string bestTitle = "";

        for (int i = 0; i < offeredCards.Count; i++)
        {
            CloneCardSnapshot card = offeredCards[i];
            if (!IsCloneEnchantment(card.EnchantmentId))
            {
                continue;
            }
            if (!TryGetCloneEngine(card.CardId, card.IsUpgraded, out CloneEngineSpec spec))
            {
                continue;
            }
            int deckCount = 0;
            foreach (CloneCardSnapshot d in deck)
            {
                if (IsCloneEnchantment(d.EnchantmentId) && NormId(d.CardId) == NormId(card.CardId))
                {
                    deckCount++;
                }
            }
            if (deckCount >= spec.Cap)
            {
                continue;
            }
            int rank = rankOf.TryGetValue(i, out int r) ? r : int.MaxValue;
            bool better = bestIdx < 0
                || spec.Priority > bestPri
                || (spec.Priority == bestPri && card.IsUpgraded && !bestUpg)
                || (spec.Priority == bestPri && card.IsUpgraded == bestUpg && rank < bestRank);
            if (better)
            {
                bestIdx = i;
                bestPri = spec.Priority;
                bestUpg = card.IsUpgraded;
                bestRank = rank;
                bestTitle = string.IsNullOrWhiteSpace(card.Title) ? card.CardId : card.Title;
            }
        }

        if (bestIdx < 0)
        {
            return null;
        }
        string note = zh
            ? $"克隆叠加：复制带克隆附魔的「{bestTitle}」，下次火堆继续翻倍"
            : $"Clone synergy: duplicate CLONE-enchanted {bestTitle} to accelerate campfire doubling";
        return new CloneDecision(bestIdx, note);
    }
}
