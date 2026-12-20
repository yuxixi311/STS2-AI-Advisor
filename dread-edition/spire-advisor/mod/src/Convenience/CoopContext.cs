using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;
using SpireHost.Driver;

namespace SpireAdvisor.Convenience;

/// <summary>
/// Resolves the local player seat, co-op vote completion state, and live teammate hand/vital snapshots
/// in Solo (1P) and Co-op Multiplayer (2P–4P) runs.
/// </summary>
public static class CoopContext
{
    public const double CoopBusyGraceMs = 350.0;

    private static readonly Creature[] NoCreatures = Array.Empty<Creature>();

    public static bool IsMultiplayer(RunState? run) => run != null && run.Players.Count > 1;

    public static Player? ResolveLocalPlayer(RunState? run, out int seatIndex)
    {
        seatIndex = 0;
        if (run == null || run.Players.Count == 0)
        {
            return null;
        }
        if (run.Players.Count == 1)
        {
            return run.Players[0];
        }
        try
        {
            Player? me = LocalContext.GetMe(run);
            if (me != null)
            {
                for (int i = 0; i < run.Players.Count; i++)
                {
                    if (ReferenceEquals(run.Players[i], me) || run.Players[i].NetId == me.NetId)
                    {
                        seatIndex = i;
                        return run.Players[i];
                    }
                }
                return me;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("CoopContext.ResolveLocalPlayer fallback to seat 0: " + ex.Message);
        }
        return run.Players[0];
    }

    /// <summary>Pure helper: whether transient Busy frames in co-op should keep the standing HUD recommendation visible.</summary>
    public static bool ShouldPreserveStandingInCoop(bool isMultiplayer, bool hasStandingAdvice, double busyElapsedMs, int playerCount = 2, string? busyNote = null) =>
        isMultiplayer
        && hasStandingAdvice
        && (busyNote == null || CoopCoordinationRules.IsTransientCoopBusyNote(busyNote))
        && busyElapsedMs >= 0.0
        && busyElapsedMs <= CoopCoordinationRules.BusyGraceMsForPlayers(playerCount);

    /// <summary>Co-op map vote guard: true once the local player has already cast a vote for the current map.</summary>
    public static bool HasVotedOnMap(RunState? run, Player? me)
    {
        if (me == null || !IsMultiplayer(run))
        {
            return false;
        }
        try
        {
            MapSelectionSynchronizer? sync = RunManager.Instance?.MapSelectionSynchronizer;
            if (sync == null)
            {
                return false;
            }
            MapVote? vote = sync.GetVote(me);
            return vote.HasValue && vote.Value.mapGenerationCount == sync.MapGenerationCount;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Co-op shared-event vote guard: true once the local player has already cast a vote on a shared event page.</summary>
    public static bool HasVotedOnEvent(RunState? run, Player? me)
    {
        if (me == null || !IsMultiplayer(run))
        {
            return false;
        }
        try
        {
            EventSynchronizer? sync = RunManager.Instance?.EventSynchronizer;
            return sync != null && sync.IsShared && sync.GetPlayerVote(me).HasValue;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Co-op treasure-relic vote guard: true once the local player has already picked or skipped a treasure relic.</summary>
    public static bool HasVotedOnTreasure(RunState? run, Player? me)
    {
        if (me == null || !IsMultiplayer(run))
        {
            return false;
        }
        try
        {
            return RunManager.Instance?.TreasureRoomRelicSynchronizer?.GetPlayerVote(me)?.voteReceived == true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Inspects live teammates in a co-op combat turn to compute:
    ///   1. <paramref name="waitHint"/>: whether an active teammate holds an affordable Vulnerable / Weak / Ally-Block card
    ///      that improves our recommended <paramref name="topAction"/>.
    ///   2. <paramref name="teamSummary"/>: active/ended-turn status and lethal/heavy incoming-damage alerts for teammates.
    /// Always restores <see cref="LocalContext.NetId"/> and never mutates game state.
    /// </summary>
    public static void InspectCoopCombat(
        RunState run,
        Player me,
        CombatState cs,
        LegalAction? topAction,
        bool zh,
        out CoopAllyWaitHint? waitHint,
        out CoopTeamSummary? teamSummary)
    {
        waitHint = null;
        teamSummary = null;
        if (!IsMultiplayer(run))
        {
            return;
        }
        try
        {
            CombatManager cm = CombatManager.Instance;
            List<Creature> aliveEnemies = new List<Creature>();
            bool allVuln = true;
            bool allWeak = true;
            IReadOnlyList<Creature> enemies = cs.Enemies;
            for (int i = 0; i < enemies.Count; i++)
            {
                Creature e = enemies[i];
                if (!e.IsAlive || e.CurrentHp <= 0)
                {
                    continue;
                }
                aliveEnemies.Add(e);
                bool hasVuln = false;
                bool hasWeak = false;
                if (e.Powers != null)
                {
                    for (int p = 0; p < e.Powers.Count; p++)
                    {
                        string pid = e.Powers[p].Id?.Entry ?? "";
                        if (pid.StartsWith("VULNERABLE", StringComparison.OrdinalIgnoreCase)) hasVuln = true;
                        if (pid.StartsWith("WEAK", StringComparison.OrdinalIgnoreCase)) hasWeak = true;
                    }
                }
                if (!hasVuln) allVuln = false;
                if (!hasWeak) allWeak = false;
            }
            if (aliveEnemies.Count == 0)
            {
                allVuln = true;
                allWeak = true;
            }

            List<CoopAllyHandSnapshot> handSnaps = new List<CoopAllyHandSnapshot>(run.Players.Count);
            List<CoopAllyVitalSnapshot> vitalSnaps = new List<CoopAllyVitalSnapshot>(run.Players.Count);

            ulong? savedNetId = LocalContext.NetId;
            try
            {
                for (int i = 0; i < run.Players.Count; i++)
                {
                    Player p = run.Players[i];
                    if (ReferenceEquals(p, me) || p.NetId == me.NetId)
                    {
                        continue;
                    }
                    string charId = Labels.NormalizeCharacterId(p.Character?.Id?.Entry);
                    string display = string.IsNullOrEmpty(charId) ? (zh ? $"队友{i + 1}" : $"Ally {i + 1}") : Labels.CharacterName(charId);
                    Creature c = p.Creature;
                    bool alive = c != null && c.IsAlive && c.CurrentHp > 0;
                    bool ended = cm.IsPlayerReadyToEndTurn(p);

                    int incoming = alive ? ComputeIncomingDamageForPlayer(p, aliveEnemies) : 0;
                    vitalSnaps.Add(new CoopAllyVitalSnapshot(
                        charId,
                        display,
                        alive,
                        ended,
                        c?.CurrentHp ?? 0,
                        c?.MaxHp ?? 1,
                        c?.Block ?? 0,
                        incoming));

                    List<CoopCardBrief> handBriefs = new List<CoopCardBrief>();
                    PlayerCombatState? pcs = p.PlayerCombatState;
                    int energy = pcs?.Energy ?? 0;
                    if (alive && !ended && pcs?.Hand?.Cards != null)
                    {
                        IReadOnlyList<CardModel> cards = pcs.Hand.Cards;
                        for (int k = 0; k < cards.Count; k++)
                        {
                            CardModel card = cards[k];
                            bool costsX = card.EnergyCost?.CostsX ?? false;
                            int cost = 0;
                            try
                            {
                                cost = card.EnergyCost != null ? card.EnergyCost.GetWithModifiers(CostModifiers.All) : 0;
                            }
                            catch { }
                            handBriefs.Add(new CoopCardBrief(
                                card.Id?.Entry ?? "",
                                Labels.Card(card),
                                cost,
                                costsX));
                        }
                    }
                    handSnaps.Add(new CoopAllyHandSnapshot(charId, display, alive, ended, energy, handBriefs));
                }
            }
            finally
            {
                LocalContext.NetId = savedNetId;
            }

            teamSummary = CoopCoordinationRules.EvaluateTeamSummary(vitalSnaps, zh);

            if (topAction.HasValue && topAction.Value.Verb == Verb.PlayCard && topAction.Value.Source.Card is CardModel ourCard)
            {
                bool isAttack = ourCard.Type == CardType.Attack;
                bool blocks = ourCard.GainsBlock;
                waitHint = CoopCoordinationRules.EvaluateAllyWait(
                    ourCardIsAttack: isAttack,
                    ourCardBlocks: blocks,
                    ourCardId: ourCard.Id?.Entry,
                    allAliveEnemiesVulnerable: allVuln,
                    allAliveEnemiesWeak: allWeak,
                    allies: handSnaps);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("CoopContext.InspectCoopCombat skipped (non-fatal): " + ex.Message);
        }
    }

    private static int ComputeIncomingDamageForPlayer(Player player, List<Creature> aliveEnemies)
    {
        int total = 0;
        LocalContext.NetId = player.NetId;
        for (int i = 0; i < aliveEnemies.Count; i++)
        {
            Creature e = aliveEnemies[i];
            IReadOnlyList<AbstractIntent>? intents = e.Monster?.NextMove?.Intents;
            if (intents == null)
            {
                continue;
            }
            for (int k = 0; k < intents.Count; k++)
            {
                if (intents[k] is AttackIntent atk)
                {
                    try
                    {
                        int single = atk.GetSingleDamage(NoCreatures, e);
                        if (single > 0)
                        {
                            total += single * Math.Max(1, atk.Repeats);
                        }
                    }
                    catch { }
                }
            }
        }
        return total;
    }
}
