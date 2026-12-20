using System;
using System.Collections.Generic;
using Godot;

namespace SpireAdvisor.Convenience;

/// <summary>Edge-triggered chord detector (pure C#, zero Godot dependencies for unit tests).</summary>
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

/// <summary>
/// Steam Deck / gamepad L3 hold-chord shortcuts (20 Hz Godot.Timer, zero allocations when no pad connected):
///   L3 + D-Pad Up    -> Single-step AI assist click (F9)
///   L3 + D-Pad Right -> Toggle full Auto-Play (F10)
///   L3 + D-Pad Down  -> Toggle combat-only Autobattle (Shift+F10)
///   L3 + D-Pad Left  -> Show / hide HUD (F8)
///   L3 + R3          -> Toggle HUD details (F7)
///   L3 + L1 / R1     -> Game speed down / up
///   L3 + Y           -> Reset game speed to 1x (disable speedup)
///   L3 + X           -> Fold / expand compact mini-pill
///   L3 + Back/View   -> Open / close Settings menu (F11)
/// </summary>
public sealed class GamepadChords : IDisposable
{
    private readonly GamepadChordTracker _tracker = new GamepadChordTracker();
    private readonly (JoyButton Button, Action Fire)[] _chords;
    private readonly Godot.Timer _timer;
    private bool _disposed;

    public bool Enabled { get; set; } = true;

    public GamepadChords(
        Node parent,
        bool enabled,
        Action onAssistOnce,
        Action onToggleAutoplay,
        Action onToggleAutobattle,
        Action onToggleHud,
        Action onToggleDetails,
        Action onSpeedDown,
        Action onSpeedUp,
        Action onSpeedReset,
        Action onToggleFold,
        Action onToggleSettings)
    {
        Enabled = enabled;
        _chords = new (JoyButton, Action)[]
        {
            (JoyButton.DpadUp, onAssistOnce),
            (JoyButton.DpadRight, onToggleAutoplay),
            (JoyButton.DpadDown, onToggleAutobattle),
            (JoyButton.DpadLeft, onToggleHud),
            (JoyButton.RightStick, onToggleDetails),
            (JoyButton.LeftShoulder, onSpeedDown),
            (JoyButton.RightShoulder, onSpeedUp),
            (JoyButton.Y, onSpeedReset),
            (JoyButton.X, onToggleFold),
            (JoyButton.Back, onToggleSettings),
        };
        _timer = new Godot.Timer
        {
            Name = "SpireAdvisorGamepadChords",
            WaitTime = 0.05,
            OneShot = false,
            Autostart = true,
        };
        _timer.Timeout += Poll;
        parent.AddChild(_timer);
    }

    private void Poll()
    {
        if (_disposed || !Enabled)
        {
            return;
        }
        try
        {
            Godot.Collections.Array<int> pads = Input.GetConnectedJoypads();
            if (pads == null || pads.Count == 0)
            {
                return;
            }
            bool l3Held = false;
            for (int i = 0; i < pads.Count; i++)
            {
                if (Input.IsJoyButtonPressed(pads[i], JoyButton.LeftStick))
                {
                    l3Held = true;
                    break;
                }
            }
            if (!l3Held)
            {
                _tracker.Reset();
                return;
            }
            for (int c = 0; c < _chords.Length; c++)
            {
                (JoyButton btn, Action fire) = _chords[c];
                bool pressed = false;
                for (int i = 0; i < pads.Count; i++)
                {
                    if (Input.IsJoyButtonPressed(pads[i], btn))
                    {
                        pressed = true;
                        break;
                    }
                }
                if (_tracker.RisingChord((int)btn, true, pressed))
                {
                    fire();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("GamepadChords poll error (non-fatal): " + ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            if (GodotObject.IsInstanceValid(_timer))
            {
                _timer.Stop();
                _timer.QueueFree();
            }
        }
        catch { }
    }
}
