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
    /// Progressive reconnect backoff for AdvisorClient so initial server boot connects within ~300 ms
    /// instead of sleeping 3000 ms per retry, while avoiding tight spin loops when offline.
    /// </summary>
    public static int NextReconnectBackoffMs(int consecutiveFailures)
    {
        return consecutiveFailures switch
        {
            <= 1 => 300,
            2 => 600,
            3 => 1200,
            _ => 2500,
        };
    }
}
