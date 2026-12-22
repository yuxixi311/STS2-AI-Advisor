using System;
using System.Collections.Generic;

namespace SpireAdvisor.Convenience;

public enum CoopWaitKind
{
    VulnerableBeforeAttack,
    WeakBeforeBlock,
    AllyBlockBeforeBlock,
    AllyActiveBeforeEndTurn,
}

public sealed record CoopCardBrief(string Id, string Name, int Cost, bool CostsX);

public sealed record CoopAllyHandSnapshot(
    string CharacterId,
    string DisplayName,
    bool IsAlive,
    bool EndedTurn,
    int Energy,
    IReadOnlyList<CoopCardBrief> Hand);

public sealed record CoopAllyVitalSnapshot(
    string CharacterId,
    string DisplayName,
    bool IsAlive,
    bool EndedTurn,
    int Hp,
    int MaxHp,
    int Block,
    int IncomingDamage);

public sealed record CoopAllyWaitHint(
    string CharacterId,
    string DisplayName,
    string CardId,
    string CardName,
    CoopWaitKind Kind,
    int MaxMs);

public sealed record CoopTeamSummary(
    int LivingAllies,
    int ActiveAllies,
    int TotalAllies,
    string StatusLine,
    IReadOnlyList<string> DangerAlerts,
    bool HasLethalDanger);

/// <summary>
/// Pure, game-free co-op coordination rules ported from SpireMentor (sts2-advisor/src/coop.rs + TravelGuard.cs):
///   1. Teammate setup-card detection (26 Vulnerable cards, 23 Weak cards, 5 Ally-Block/Intercept cards) so both
///      HUD advice and Auto-Play hold briefly when an active teammate can play Vulnerable before our Attack or
///      Weak / Ally-Block before our Block.
///   2. Teammate HP &amp; lethal incoming-damage danger alerts + active/ended-turn status summary.
///   3. Per-round wait budget (2.5 s per hold, 6.0 s max per round) so co-op autoplay never stalls.
///   4. Map travel stuck-flag timeout guard (120 s).
/// Zero Godot or sts2.dll dependencies so AdvisorUnitTests pins every rule.
/// </summary>
public static class CoopCoordinationRules
{
    public const int DefaultHoldMs = 2500;
    public const int EndTurnHoldMs = 1200;
    public const int RoundBudgetMs = 6000;

    /// <summary>Cards whose OnPlay applies Vulnerable to an enemy (v0.107.1–v0.115.0 including The Fool).</summary>
    public static readonly HashSet<string> EnemyVulnerableCards = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ASSASSINATE", "BASH", "BEAM_CELL", "BREAK", "COMET", "DOMINATE",
        "EXPOSE", "FALLING_STAR", "FEAR", "GAMMA_BLAST", "HIGH_FIVE",
        "HOBBLING_SHOT", "KNOW_THY_PLACE", "METEOR_SHOWER", "MOLTEN_FIST",
        "NAIL", "PUTREFY", "SHOCKWAVE", "SQUASH", "TAUNT", "THE_EMPRESS",
        "THUNDERCLAP", "TREMBLE", "UPPERCUT", "UPROOT", "WAH_TOUCH",
    };

    /// <summary>Cards whose OnPlay applies Weak to an enemy (v0.107.1–v0.115.0 including The Fool).</summary>
    public static readonly HashSet<string> EnemyWeakCards = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "COMET", "DEATHBRINGER", "DEFY", "FALLING_STAR", "GAMMA_BLAST",
        "GO_FOR_THE_EYES", "HAZE", "HOBBLING_SHOT", "KNOW_THY_PLACE",
        "LEG_SWEEP", "MALAISE", "METEOR_SHOWER", "NAIL", "NEUTRALIZE",
        "NULL", "PUTREFY", "SCARE", "SHOCKWAVE", "SUCKER_PUNCH",
        "SUPPRESS", "THE_EMPRESS", "UPPERCUT", "VITRIOL",
    };

    /// <summary>Multiplayer cards that grant block to allies or intercept hits for us.</summary>
    public static readonly HashSet<string> AllyBlockCards = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "CONSTELLATION", "DEMONIC_SHIELD", "LIFT", "RALLY", "INTERCEPT",
    };

    public static double BusyGraceMsForPlayers(int playerCount) =>
        playerCount >= 3 ? 650.0 : 500.0;

    /// <summary>
    /// True only for transient teammate-action animation/queue busy notes where keeping our standing highlights
    /// visible prevents HUD flicker. Terminal/non-acting states (ReadyToEndTurn, Dead, EnemySide, vote waits)
    /// must clear standing highlights immediately.
    /// </summary>
    public static bool IsTransientCoopBusyNote(string? note) => note switch
    {
        "ExecutorRunning" or "QueueNotEmpty" or "ExecutingEffect" or "busy" or "QueuePaused" => true,
        _ => false,
    };

    public static bool IsAffordable(CoopCardBrief card, int energy)
    {
        if (card.CostsX)
        {
            return energy > 0;
        }
        return card.Cost >= 0 && card.Cost <= energy;
    }

    /// <summary>
    /// Returns a <see cref="CoopAllyWaitHint"/> when a living teammate who has not ended their turn can afford
    /// a setup card that improves our recommended play (Vulnerable before our Attack; Weak or Ally-Block before our Block).
    /// </summary>
    public static CoopAllyWaitHint? EvaluateAllyWait(
        bool ourCardIsAttack,
        bool ourCardBlocks,
        string? ourCardId,
        bool allAliveEnemiesVulnerable,
        bool allAliveEnemiesWeak,
        IReadOnlyList<CoopAllyHandSnapshot> allies)
    {
        if (allies == null || allies.Count == 0)
        {
            return null;
        }
        string cleanOurs = (ourCardId ?? "").Trim().ToUpperInvariant();
        if (EnemyVulnerableCards.Contains(cleanOurs) || EnemyWeakCards.Contains(cleanOurs))
        {
            // Never hold our own Vulnerable/Weak enabler (avoids mutual deadlock between two players).
            return null;
        }

        bool wantVuln = ourCardIsAttack && !allAliveEnemiesVulnerable;
        bool wantWeak = ourCardBlocks && !allAliveEnemiesWeak;
        bool wantAllyBlock = ourCardBlocks;
        if (!wantVuln && !wantWeak && !wantAllyBlock)
        {
            return null;
        }

        for (int a = 0; a < allies.Count; a++)
        {
            CoopAllyHandSnapshot ally = allies[a];
            if (!ally.IsAlive || ally.EndedTurn || ally.Hand == null || ally.Hand.Count == 0)
            {
                continue;
            }
            for (int c = 0; c < ally.Hand.Count; c++)
            {
                CoopCardBrief card = ally.Hand[c];
                if (!IsAffordable(card, ally.Energy))
                {
                    continue;
                }
                string cid = (card.Id ?? "").Trim().ToUpperInvariant();
                if (wantVuln && EnemyVulnerableCards.Contains(cid))
                {
                    return new CoopAllyWaitHint(
                        ally.CharacterId,
                        ally.DisplayName,
                        cid,
                        string.IsNullOrWhiteSpace(card.Name) ? cid : card.Name,
                        CoopWaitKind.VulnerableBeforeAttack,
                        DefaultHoldMs);
                }
                if (wantWeak && EnemyWeakCards.Contains(cid))
                {
                    return new CoopAllyWaitHint(
                        ally.CharacterId,
                        ally.DisplayName,
                        cid,
                        string.IsNullOrWhiteSpace(card.Name) ? cid : card.Name,
                        CoopWaitKind.WeakBeforeBlock,
                        DefaultHoldMs);
                }
                if (wantAllyBlock && AllyBlockCards.Contains(cid))
                {
                    return new CoopAllyWaitHint(
                        ally.CharacterId,
                        ally.DisplayName,
                        cid,
                        string.IsNullOrWhiteSpace(card.Name) ? cid : card.Name,
                        CoopWaitKind.AllyBlockBeforeBlock,
                        DefaultHoldMs);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Short bounded grace when our recommended action is End Turn while an active living teammate still holds
    /// an affordable team-affecting setup card (Ally-Block / Vulnerable / Weak), so co-op AutoPlay does not
    /// prematurely end turn right before a teammate buffs or combos with us.
    /// </summary>
    public static CoopAllyWaitHint? EvaluateEndTurnAllyWait(IReadOnlyList<CoopAllyHandSnapshot> allies)
    {
        if (allies == null || allies.Count == 0)
        {
            return null;
        }
        for (int a = 0; a < allies.Count; a++)
        {
            CoopAllyHandSnapshot ally = allies[a];
            if (!ally.IsAlive || ally.EndedTurn || ally.Energy <= 0 || ally.Hand == null || ally.Hand.Count == 0)
            {
                continue;
            }
            for (int c = 0; c < ally.Hand.Count; c++)
            {
                CoopCardBrief card = ally.Hand[c];
                if (!IsAffordable(card, ally.Energy))
                {
                    continue;
                }
                string cid = (card.Id ?? "").Trim().ToUpperInvariant();
                if (AllyBlockCards.Contains(cid) || EnemyVulnerableCards.Contains(cid) || EnemyWeakCards.Contains(cid))
                {
                    return new CoopAllyWaitHint(
                        ally.CharacterId,
                        ally.DisplayName,
                        cid,
                        string.IsNullOrWhiteSpace(card.Name) ? cid : card.Name,
                        CoopWaitKind.AllyActiveBeforeEndTurn,
                        EndTurnHoldMs);
                }
            }
        }
        return null;
    }

    public static string FormatWaitBanner(CoopAllyWaitHint hint, bool zh)
    {
        string reason = hint.Kind switch
        {
            CoopWaitKind.VulnerableBeforeAttack => zh ? "先挂易伤再攻击" : "Vulnerable before attack",
            CoopWaitKind.WeakBeforeBlock => zh ? "先挂虚弱再起防" : "Weak before block",
            CoopWaitKind.AllyBlockBeforeBlock => zh ? "先由队友叠甲/代抗" : "ally block/intercept first",
            CoopWaitKind.AllyActiveBeforeEndTurn => zh ? "等队友先出关键牌再结束回合" : "let ally play key card before End Turn",
            _ => "",
        };
        return zh
            ? $"⏳ 联机配合：等【{hint.DisplayName}】打出「{hint.CardName}」（{reason}）"
            : $"⏳ Co-op wait: {hint.DisplayName} holds [{hint.CardName}] ({reason})";
    }

    /// <summary>
    /// Formats live multi-seat vote progress for Map, Shared Event, and Treasure Relic screens.
    /// </summary>
    public static string FormatCoopVoteSummary(
        string phaseZh,
        string phaseEn,
        int votedCount,
        int totalPlayers,
        IReadOnlyList<string> pendingNames,
        IReadOnlyList<string> allyPicks,
        bool waitingForOthers,
        bool zh)
    {
        int total = Math.Max(1, totalPlayers);
        int voted = Math.Clamp(votedCount, 0, total);
        List<string> parts = new List<string>(3);
        if (allyPicks != null && allyPicks.Count > 0)
        {
            parts.Add((zh ? "队友已投: " : "allies: ") + string.Join(", ", allyPicks));
        }
        if (pendingNames != null && pendingNames.Count > 0)
        {
            parts.Add((zh ? "待投: " : "pending: ") + string.Join("/", pendingNames));
        }
        string extra = parts.Count > 0 ? " · " + string.Join(" · ", parts) : "";
        if (waitingForOthers)
        {
            return zh
                ? $"等待队友{phaseZh} ({voted}/{total}{extra})"
                : $"waiting for {phaseEn} ({voted}/{total}{extra})";
        }
        return zh
            ? $"联机{phaseZh} {voted}/{total}{extra}"
            : $"Co-op {phaseEn} {voted}/{total}{extra}";
    }

    /// <summary>
    /// Formats live teammate turn progress after the local player ends turn in co-op combat.
    /// </summary>
    public static string FormatCoopEndTurnWaiting(
        int endedCount,
        int livingCount,
        IReadOnlyList<string> activeAllyTags,
        bool zh)
    {
        int living = Math.Max(1, livingCount);
        int ended = Math.Clamp(endedCount, 0, living);
        string extra = activeAllyTags != null && activeAllyTags.Count > 0
            ? " · " + string.Join(", ", activeAllyTags)
            : "";
        return zh
            ? $"已结束回合 · 等待队友 ({ended}/{living}{extra})"
            : $"ended turn · waiting for allies ({ended}/{living}{extra})";
    }

    public static CoopTeamSummary EvaluateTeamSummary(IReadOnlyList<CoopAllyVitalSnapshot> allies, bool zh)
    {
        int total = allies.Count;
        int living = 0;
        int active = 0;
        bool hasLethal = false;
        List<string> alerts = new List<string>();

        for (int i = 0; i < allies.Count; i++)
        {
            CoopAllyVitalSnapshot a = allies[i];
            if (!a.IsAlive || a.Hp <= 0)
            {
                continue;
            }
            living++;
            if (!a.EndedTurn)
            {
                active++;
            }
            int maxHp = Math.Max(1, Math.Max(a.MaxHp, a.Hp));
            int unblocked = Math.Max(0, a.IncomingDamage - Math.Max(0, a.Block));
            if (unblocked <= 0)
            {
                continue;
            }
            if (unblocked >= a.Hp)
            {
                hasLethal = true;
                alerts.Add(zh
                    ? $"⚠ 队友【{a.DisplayName}】面临斩杀 -{unblocked} ({a.Hp}/{maxHp})"
                    : $"⚠ Ally {a.DisplayName} LETHAL -{unblocked} ({a.Hp}/{maxHp})");
            }
            else if (unblocked * 2 >= a.Hp || (a.Hp - unblocked) * 10 <= maxHp * 3)
            {
                alerts.Add(zh
                    ? $"⚠ 队友【{a.DisplayName}】预计重伤 -{unblocked} HP ({a.Hp}/{maxHp})"
                    : $"⚠ Ally {a.DisplayName} heavy hit -{unblocked} HP ({a.Hp}/{maxHp})");
            }
        }

        string status = living == 0
            ? (zh ? "联机 · 队友已阵亡" : "Co-op · allies down")
            : active == 0
                ? (zh ? "联机 · 队友已结束回合" : "Co-op · allies ended turn")
                : (zh ? $"联机 · {active}名队友行动中" : $"Co-op · {active} ally acting");

        return new CoopTeamSummary(living, active, total, status, alerts, hasLethal);
    }
}

/// <summary>Per-round wait budget so co-op AutoPlay holds for teammate setup cards without ever stalling.</summary>
public sealed class CoopWaitBudget
{
    private int _round = -1;
    private int _usedMs;

    public int RemainingForRound(int round) =>
        round == _round ? Math.Max(0, CoopCoordinationRules.RoundBudgetMs - _usedMs) : CoopCoordinationRules.RoundBudgetMs;

    public int TryAllocate(int round, int requestedMs)
    {
        if (requestedMs <= 0)
        {
            return 0;
        }
        if (round != _round)
        {
            _round = round;
            _usedMs = 0;
        }
        int grant = Math.Min(requestedMs, Math.Max(0, CoopCoordinationRules.RoundBudgetMs - _usedMs));
        if (grant <= 0)
        {
            return 0;
        }
        _usedMs += grant;
        return grant;
    }

    public void Reset()
    {
        _round = -1;
        _usedMs = 0;
    }
}

/// <summary>
/// Guards against a permanently stuck NMapScreen.IsTraveling flag (e.g. a co-op sync hiccup or exception mid-travel)
/// so the advisor / autoplay never hangs indefinitely. Ported from SpireMentor TravelGuard.cs (120 s ceiling).
/// </summary>
public sealed class TravelGuard
{
    public const ulong StuckAfterMs = 120_000UL;

    private ulong? _since;
    private int _move = int.MinValue;
    private bool _stuck;

    public bool JustGaveUp { get; private set; }

    public bool Suppress(bool traveling, int moveCount, ulong nowMs)
    {
        JustGaveUp = false;
        if (!traveling)
        {
            _since = null;
            _stuck = false;
            return false;
        }
        if (moveCount != _move)
        {
            _move = moveCount;
            _since = nowMs;
            _stuck = false;
        }
        _since ??= nowMs;
        if (_stuck)
        {
            return false;
        }
        if (nowMs >= _since.Value && nowMs - _since.Value < StuckAfterMs)
        {
            return true;
        }
        _stuck = true;
        JustGaveUp = true;
        return false;
    }

    public void Reset()
    {
        _since = null;
        _move = int.MinValue;
        _stuck = false;
        JustGaveUp = false;
    }
}

/// <summary>
/// Pure obs-schema-v1 (Erratum H5) per-seat screen &amp; status bit computation shared between the live
/// multi-seat <c>RunContext</c> shim and unit tests. Numeric values match <c>SpireHost.Driver.DecisionKind</c>
/// and <c>SpireHost.Driver.SeatStatus</c> exactly.
/// </summary>
public static class CoopSeatStateRules
{
    public const int ScreenNone = 0;
    public const int ScreenMap = 1;
    public const int ScreenCombat = 2;
    public const int ScreenReward = 4;
    public const int ScreenEvent = 6;
    public const int ScreenShop = 7;
    public const int ScreenRest = 8;
    public const int ScreenTreasure = 9;

    public const int BitProceeded = 1 << 0;
    public const int BitVotedMap = 1 << 1;
    public const int BitActReady = 1 << 2;
    public const int BitVotedSharedPage = 1 << 3;
    public const int BitVotedTreasure = 1 << 4;
    public const int BitRestDone = 1 << 5;

    /// <summary>
    /// Computes GLOBAL[56 + s] (<c>SeatStatus</c> bitmask) from public read-only multiplayer synchronizer state.
    /// Casting a map vote always implies the seat has proceeded to the map.
    /// </summary>
    public static int ComputeSeatStatusBits(
        bool proceededToMap,
        bool votedMap,
        bool actReady,
        bool votedSharedEvent,
        bool votedTreasure,
        bool restDone)
    {
        int bits = 0;
        if (proceededToMap || votedMap) bits |= BitProceeded;
        if (votedMap) bits |= BitVotedMap;
        if (actReady) bits |= BitActReady;
        if (votedSharedEvent) bits |= BitVotedSharedPage;
        if (votedTreasure) bits |= BitVotedTreasure;
        if (restDone) bits |= BitRestDone;
        return bits;
    }

    /// <summary>
    /// Computes GLOBAL[52 + s] (<c>DecisionKind</c> code) matching SpireHost.Driver/RunContext.SeatScreen(int).
    /// </summary>
    public static int ComputeSeatScreenKindCode(
        bool inCombat,
        bool hasOpenRewards,
        bool actReady,
        bool mapOpenOrVoted,
        int roomKindCode)
    {
        if (inCombat) return ScreenCombat;
        if (hasOpenRewards) return ScreenReward;
        if (actReady) return ScreenNone;
        if (mapOpenOrVoted) return ScreenMap;
        return roomKindCode;
    }
}
