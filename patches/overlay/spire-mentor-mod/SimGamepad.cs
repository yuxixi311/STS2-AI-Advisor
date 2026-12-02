// SimGamepad.cs -- Steam Deck / controller chord controls (no physical keyboard required).
//
// Plain C# + built-in Godot.Timer (no Node subclass -- project has no Godot source
// generators). Polls connected joypads at 20 Hz; when no joypad is attached it exits
// immediately with zero allocations.
//
// Every shortcut uses L3 (Left Stick Click) as the hold modifier, which Slay the Spire 2
// leaves unbound across all screens:
//   L3 + D-Pad Up    -> AI takes one decision (F6)
//   L3 + D-Pad Right -> AI full autoplay toggle (F7)
//   L3 + D-Pad Down  -> Combat autobattle toggle (Shift+F7)
//   L3 + D-Pad Left  -> AI on / off (F8)
//   L3 + R3          -> Show / hide HUD (F4)
//   L3 + L1 / R1     -> Game speed down / up (F9 / F10)
//   L3 + Y           -> Coach peek (F5)
//   L3 + X           -> Hide / show all panels (Ctrl+H)
//   L3 + B           -> Undo combat turn (Ctrl+Z)
//   L3 + Back/View   -> Toggle help panel (F1)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Nodes;

namespace SpireMentor;

/// <summary>Edge-triggered chord detector (pure C#, testable without Godot).</summary>
internal sealed class GamepadChordTracker
{
    private readonly Dictionary<int, bool> _prev = new();

    /// <summary>
    /// Returns true on the rising edge of <paramref name="buttonKey"/> while
    /// <paramref name="modifierHeld"/> is true.
    /// </summary>
    public bool RisingChord(int buttonKey, bool modifierHeld, bool buttonDown)
    {
        bool active = modifierHeld && buttonDown;
        bool wasActive = _prev.TryGetValue(buttonKey, out bool v) && v;
        _prev[buttonKey] = active;
        return active && !wasActive;
    }

    public void Reset() => _prev.Clear();
}

internal static class SimGamepad
{
    private static readonly GamepadChordTracker Tracker = new();
    private static Godot.Timer? _timer;
    private static bool _installed;

    private static readonly (JoyButton Button, Action Fire)[] Chords =
    {
        (JoyButton.DpadUp, () => SimActions.AiOnce("Gamepad")),
        (JoyButton.DpadRight, () => SimActions.ToggleAutoplay("Gamepad")),
        (JoyButton.DpadDown, () => SimActions.ToggleAutobattle("Gamepad")),
        (JoyButton.DpadLeft, SimActions.ToggleAdvisor),
        (JoyButton.RightStick, SimActions.ToggleHud),
        (JoyButton.LeftShoulder, () => SimActions.StepSpeed(-1)),
        (JoyButton.RightShoulder, () => SimActions.StepSpeed(1)),
        (JoyButton.Y, SimActions.Peek),
        (JoyButton.X, SimActions.ToggleHideAll),
        (JoyButton.B, SimActions.UndoTurn),
        (JoyButton.Back, SimActions.ToggleHelp),
    };

    /// <summary>Install the 20 Hz gamepad chord poller once the game tree is ready.</summary>
    public static async Task InstallWhenReadyAsync()
    {
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await WaitHelper.Until(
            () => NGame.Instance != null,
            cts.Token, TimeSpan.FromSeconds(120), "NGame.Instance not available for SimGamepad");
        Callable.From(Install).CallDeferred();
    }

    private static void Install()
    {
        if (_installed)
        {
            return;
        }
        try
        {
            if (Engine.GetMainLoop() is not SceneTree tree)
            {
                return;
            }
            var timer = new Godot.Timer
            {
                Name = "SpireMentorGamepadPoller",
                WaitTime = 0.05,
                OneShot = false,
                Autostart = true,
            };
            timer.Timeout += Poll;
            tree.Root.AddChild(timer);
            _timer = timer;
            _installed = true;
            GD.Print("[SpireMentor] Steam Deck / Gamepad chords installed (hold L3 + D-Pad/R3/L1/R1/Y/X/B/View).");
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[SpireMentor] Gamepad install failed (non-fatal): {ex.Message}");
        }
    }

    private static void Poll()
    {
        try
        {
            var pads = Input.GetConnectedJoypads();
            if (pads == null || pads.Count == 0)
            {
                return;
            }
            bool l3Held = false;
            foreach (int device in pads)
            {
                if (Input.IsJoyButtonPressed(device, JoyButton.LeftStick))
                {
                    l3Held = true;
                    break;
                }
            }
            if (!l3Held)
            {
                Tracker.Reset();
                return;
            }
            foreach (var (button, fire) in Chords)
            {
                bool pressed = false;
                foreach (int device in pads)
                {
                    if (Input.IsJoyButtonPressed(device, button))
                    {
                        pressed = true;
                        break;
                    }
                }
                if (Tracker.RisingChord((int)button, true, pressed))
                {
                    fire();
                }
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[SpireMentor] Gamepad poll error: {ex.Message}");
        }
    }
}
