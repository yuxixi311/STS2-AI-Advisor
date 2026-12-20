using System;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAdvisor.Convenience;

/// <summary>
/// Resolves the local player seat in both Solo (1P) and Co-op Multiplayer (2P–4P) runs.
/// Falls back cleanly to seat 0 if LocalContext is unavailable.
/// </summary>
public static class CoopContext
{
    public const double CoopBusyGraceMs = 350.0;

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
    public static bool ShouldPreserveStandingInCoop(bool isMultiplayer, bool hasStandingAdvice, double busyElapsedMs) =>
        isMultiplayer && hasStandingAdvice && busyElapsedMs >= 0.0 && busyElapsedMs <= CoopBusyGraceMs;
}
