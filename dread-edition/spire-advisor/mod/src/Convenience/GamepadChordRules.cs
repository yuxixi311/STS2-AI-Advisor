using System.Collections.Generic;

namespace SpireAdvisor.Convenience;

/// <summary>
/// Edge-triggered gamepad chord detector (pure C#, zero Godot dependencies for unit tests).
/// Fires strictly once on the rising edge when both the modifier (L3) and target chord button are down,
/// never repeats while held, and cleanly resets all latches as soon as the modifier is released.
/// </summary>
public sealed class GamepadChordTracker
{
    private readonly Dictionary<int, bool> _prev = new Dictionary<int, bool>();

    public bool RisingChord(int buttonKey, bool modifierHeld, bool buttonDown)
    {
        bool active = modifierHeld && buttonDown;
        bool wasActive = _prev.TryGetValue(buttonKey, out bool v) && v;
        _prev[buttonKey] = active;
        return active && !wasActive;
    }

    public void Reset() => _prev.Clear();
}
