using System;

namespace SpireAdvisor.Convenience;

/// <summary>
/// Pure, game-free rules for UI hover/focus hygiene (preventing controller/Steam Deck focus fights
/// on the main menu, game-over, pause/modal screens, or CombatOnly OOC) and progressive client
/// reconnect backoff. Zero Godot or sts2.dll references so unit tests verify every branch.
/// </summary>
public static class UiHygieneRules
{
    /// <summary>
    /// Returns true only when AutoPlay's periodic hover-tooltip hygiene should run.
    /// Never runs outside an active run (main menu / game over), never runs while a modal or
    /// capstone screen (Pause/Settings/Deck) is open, never runs outside combat during CombatOnly
    /// (Fight) mode, and never runs while directional controller navigation (Steam Deck / gamepad)
    /// is active so Godot GUI focus is never stolen or rapidly re-triggered.
    /// </summary>
    public static bool ShouldRunHoverHygiene(
        bool inRun,
        bool isGameOver,
        bool combatOnly,
        bool inCombat,
        bool usingControllerNav,
        bool modalOrCapstoneOpen)
    {
        if (!inRun || isGameOver || usingControllerNav || modalOrCapstoneOpen)
        {
            return false;
        }
        if (combatOnly && !inCombat)
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// Returns true only when releasing Godot GUI focus is safe.
    /// Under directional controller navigation (Steam Deck / gamepad), calling Viewport.GuiReleaseFocus()
    /// forces STS2's NControllerManager to immediately re-focus the default button on the next frame,
    /// causing rapid clicking audio and unselectable menus.
    /// </summary>
    public static bool ShouldReleaseGuiFocus(bool requestedReleaseFocus, bool usingControllerNav)
    {
        return requestedReleaseFocus && !usingControllerNav;
    }

    /// <summary>
    /// Progressive reconnect backoff for AdvisorClient so initial server boot connects within ~200 ms
    /// instead of sleeping 3000 ms per retry, while avoiding tight spin loops when offline.
    /// </summary>
    public static int NextReconnectBackoffMs(int consecutiveFailures)
    {
        return consecutiveFailures switch
        {
            <= 1 => 200,
            2 => 400,
            3 => 800,
            _ => 1500,
        };
    }

    /// <summary>
    /// Adaptive scan cadence: runs at full <paramref name="baseScanMs"/> (default 50 ms) whenever AutoPlay
    /// is active or state is changing/settling, then smoothly relaxes once the decision has settled idle
    /// (>= 3 unchanged hashes with standing advice shown) to cut main-thread ObsEncoder CPU &amp; battery
    /// load by ~65% while keeping co-op (120 ms) and solo (150 ms) snappy. Any local player input triggers
    /// RequestImmediateScan() for 0-frame reaction.
    /// </summary>
    public static int ComputeNextScanIntervalMs(
        int baseScanMs,
        int settledIdleTicks,
        bool isMultiplayer,
        bool autoPlayEnabled)
    {
        int clampedBase = Math.Clamp(baseScanMs, 20, 2000);
        if (autoPlayEnabled || settledIdleTicks < 3)
        {
            return clampedBase;
        }
        int idleTarget = isMultiplayer ? 120 : 150;
        return Math.Max(clampedBase, idleTarget);
    }
}
