using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Convenience;

namespace SpireHost.Driver;

// The members of the host's RunContext / EpisodeCounters that the encoder (HostSrc, unmodified) reads, implemented for
// the real client across Solo (1P) and Co-op Multiplayer (2P–4P) runs. Strictly read-only: never mutates game state.

/// <summary>Public win history (obs O3, GLOBAL 44-48): the host counts CombatManager.CombatWon; see SpireAdvisor.Game.WinHistory.</summary>
public sealed class EpisodeCounters
{
    public long CombatsWon;
    public int ElitesWon;
    public int BossesWon;
    public int LastWonRoomType = -1;
    public int LastWonTotalFloor = -1;
}

public sealed class RunContext
{
    public RunContext(RunState run, EpisodeCounters counters)
    {
        Run = run;
        Counters = counters;
    }

    public RunState Run { get; }

    public RunManager RunManager => RunManager.Instance;

    public EpisodeCounters Counters { get; }

    /// <summary>Public draw-pile position knowledge maintained by read-only Harmony hooks (DrawKnowledgeTracker).</summary>
    public DrawPileKnowledge DrawKnowledge { get; } = new DrawPileKnowledge();

    public bool IntentPerformed(Creature enemy) => SpireAdvisor.Game.IntentTracker.IntentPerformed(enemy);

    /// <summary>Potion queued flag from the live client model (works for both solo and co-op seats).</summary>
    public bool IsPotionQueued(PotionModel potion) => potion.IsQueued;

    /// <summary>
    /// Live-client implementation of obs erratum H5 (GLOBAL 52-55): public screen kind open for <paramref name="seat"/>
    /// in a 2P–4P co-op run. Matches SpireHost.Driver/RunContext.SeatScreen(int) without throwing on multi-seat runs.
    /// </summary>
    public DecisionKind SeatScreen(int seat)
    {
        try
        {
            if (Run == null || seat < 0 || seat >= Run.Players.Count)
            {
                return DecisionKind.None;
            }
            bool inCombat = CombatManager.Instance?.IsInProgress == true;
            if (inCombat)
            {
                return DecisionKind.Combat;
            }
            Player p = Run.Players[seat];
            RunManager? rm = RunManager.Instance;
            bool hasRewards = HasOpenRewards(rm, p);
            bool actReady = IsActReady(rm, seat);
            AbstractRoom? room = Run.CurrentRoom;
            bool mapOpenOrVoted = HasVotedMap(rm, p) || IsLocalSeatWithMapOpen(p) || room is MapRoom;
            int roomKind = room switch
            {
                EventRoom => CoopSeatStateRules.ScreenEvent,
                MerchantRoom => CoopSeatStateRules.ScreenShop,
                RestSiteRoom => CoopSeatStateRules.ScreenRest,
                TreasureRoom => CoopSeatStateRules.ScreenTreasure,
                _ => CoopSeatStateRules.ScreenNone,
            };
            return (DecisionKind)CoopSeatStateRules.ComputeSeatScreenKindCode(
                inCombat: false,
                hasOpenRewards: hasRewards,
                actReady: actReady,
                mapOpenOrVoted: mapOpenOrVoted,
                roomKindCode: roomKind);
        }
        catch
        {
            return DecisionKind.None;
        }
    }

    /// <summary>
    /// Live-client implementation of obs erratum H5 (GLOBAL 56-59): public <see cref="SeatStatus"/> bitmask for
    /// <paramref name="seat"/> derived purely from the live multiplayer synchronizers.
    /// </summary>
    public int SeatStatusBits(int seat)
    {
        try
        {
            if (Run == null || seat < 0 || seat >= Run.Players.Count)
            {
                return 0;
            }
            Player p = Run.Players[seat];
            RunManager? rm = RunManager.Instance;
            bool votedMap = HasVotedMap(rm, p);
            bool proceeded = votedMap || IsLocalSeatWithMapOpen(p) || Run.CurrentRoom is MapRoom;
            bool actReady = IsActReady(rm, seat);
            bool votedShared = HasVotedSharedEvent(rm, p);
            bool votedTreasure = HasVotedTreasure(rm, p);
            bool restDone = HasRestDone(rm, p);
            return CoopSeatStateRules.ComputeSeatStatusBits(
                proceededToMap: proceeded,
                votedMap: votedMap,
                actReady: actReady,
                votedSharedEvent: votedShared,
                votedTreasure: votedTreasure,
                restDone: restDone);
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsLocalSeatWithMapOpen(Player p)
    {
        try
        {
            return LocalContext.NetId is ulong localId
                && p.NetId == localId
                && NMapScreen.Instance?.IsOpen == true;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasOpenRewards(RunManager? rm, Player p)
    {
        try
        {
            RewardsSetSynchronizer? rss = rm?.RewardsSetSynchronizer;
            if (rss == null)
            {
                return false;
            }
            RewardsSetSynchronizer.PlayerRewardState? st = rss.GetRewardStateForPlayer(p);
            List<RewardsSetSynchronizer.RewardsSetState>? stack = st?.rewardsStack;
            if (stack == null || stack.Count == 0)
            {
                return false;
            }
            for (int i = stack.Count - 1; i >= 0; i--)
            {
                if (stack[i]?.set is { } set && !rss.IsRewardsSetCompleted(set))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsActReady(RunManager? rm, int seat)
    {
        try
        {
            List<bool>? ready = rm?.ActChangeSynchronizer?._readyPlayers;
            return ready != null && seat >= 0 && seat < ready.Count && ready[seat];
        }
        catch
        {
            return false;
        }
    }

    private static bool HasVotedMap(RunManager? rm, Player p)
    {
        try
        {
            MapSelectionSynchronizer? ms = rm?.MapSelectionSynchronizer;
            if (ms == null)
            {
                return false;
            }
            MapVote? vote = ms.GetVote(p);
            return vote.HasValue && vote.Value.mapGenerationCount == ms.MapGenerationCount;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasVotedSharedEvent(RunManager? rm, Player p)
    {
        try
        {
            EventSynchronizer? es = rm?.EventSynchronizer;
            return es != null && es.IsShared && es.GetPlayerVote(p).HasValue;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasVotedTreasure(RunManager? rm, Player p)
    {
        try
        {
            return rm?.TreasureRoomRelicSynchronizer?.GetPlayerVote(p)?.voteReceived == true;
        }
        catch
        {
            return false;
        }
    }

    private bool HasRestDone(RunManager? rm, Player p)
    {
        try
        {
            if (Run.CurrentRoom is not RestSiteRoom)
            {
                return false;
            }
            int choices = Run.CurrentMapPointHistoryEntry?.GetEntry(p.NetId)?.RestSiteChoices?.Count ?? 0;
            if (choices > 0)
            {
                return true;
            }
            return rm?.RestSiteSynchronizer?.GetChosenOptionIndex(p.NetId).HasValue == true;
        }
        catch
        {
            return false;
        }
    }
}
