using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace SpireAdvisor.Convenience;

/// <summary>
/// Steam Deck / gamepad L3 hold-chord shortcuts (polled at 60 Hz from AdvisorLoop.OnFrame):
/// Supports ALL three STS2 controller backends simultaneously:
///   1. Steam Input API (SteamControllerInputStrategy._pressedInputs — used on Steam Deck Game Mode &amp; Steam Big Picture)
///   2. Godot InputMap actions (Controller.* / MegaInput.peek — used by both Steam Input and GodotControllerInputStrategy)
///   3. Raw Godot Joypad buttons/axes (direct SDL/XInput fallback without Steam Input)
///
/// While L3 is held, game hotkeys that overlap with chord buttons (End Turn / View Map / Deck / Exhaust / Discard / Top Panel)
/// are temporarily shielded via NHotkeyManager so chords never accidentally end turns or open menus.
///
/// Shortcuts (hold Left Stick click L3 + ...):
///   L3 + D-Pad Up / Right Stick Up       -> Single-step AI assist click (F9)
///   L3 + D-Pad Right / Right Stick Right -> Toggle full Auto-Play (F10)
///   L3 + D-Pad Down / Right Stick Down   -> Toggle combat-only Autobattle (Shift+F10)
///   L3 + D-Pad Left / Right Stick Left   -> Show / hide HUD (F8)
///   L3 + R3 / RT                         -> Toggle HUD details (F7)
///   L3 + L1 / R1                         -> Game speed down / up ([ / ])
///   L3 + Y                               -> Reset game speed to 1x (Backspace)
///   L3 + X                               -> Fold / expand compact mini-pill
///   L3 + Back/View                       -> Open / close Settings menu (F11)
///   L3 + LT (L2)                         -> Zero-mouse one-click quick update (check -> auto-install -> quit to apply)
///   L3 + B                               -> Toggle Win-Rate Attribution breakdown popup under top-right win rate
/// </summary>
public sealed class GamepadChords : IDisposable
{
    private readonly struct ChordBinding
    {
        public readonly int Id;
        public readonly string Name;
        public readonly JoyButton JoyBtn;
        public readonly string? SteamAction;
        public readonly string? SteamAltAction;
        public readonly StringName? ControllerAction;
        public readonly StringName? ControllerAltAction;
        public readonly JoyAxis RawAxis;
        public readonly int RawAxisSign;
        public readonly Action Fire;

        public ChordBinding(
            int id,
            string name,
            JoyButton joyBtn,
            string? steamAction,
            StringName? controllerAction,
            Action fire,
            string? steamAltAction = null,
            StringName? controllerAltAction = null,
            JoyAxis rawAxis = JoyAxis.Invalid,
            int rawAxisSign = 0)
        {
            Id = id;
            Name = name;
            JoyBtn = joyBtn;
            SteamAction = steamAction;
            SteamAltAction = steamAltAction;
            ControllerAction = controllerAction;
            ControllerAltAction = controllerAltAction;
            RawAxis = rawAxis;
            RawAxisSign = rawAxisSign;
            Fire = fire;
        }
    }

    private static readonly StringName[] GuardedMegaInputs =
    {
        MegaInput.confirm,
        MegaInput.endTurn,
        MegaInput.viewMap,
        MegaInput.topPanel,
        MegaInput.viewDeckAndTabLeft,
        MegaInput.viewExhaustPileAndTabRight,
        MegaInput.viewDrawPile,
        MegaInput.viewDiscardPile,
        MegaInput.cancel,
        MegaInput.back,
    };

    private const float StickThreshold = 0.65f;

    private readonly GamepadChordTracker _tracker = new GamepadChordTracker();
    private readonly ChordBinding[] _chords;
    private readonly CanvasLayer _guardLayer;
    private readonly Action _noop = static () => { };
    private bool _guardActive;
    private bool _loggedStrategy;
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
        Action onToggleSettings,
        Action onQuickUpdate,
        Action onToggleWinRateExplain)
    {
        Enabled = enabled;
        _chords = new[]
        {
            new ChordBinding(1, "AssistOnce", JoyButton.DpadUp, "Up", Controller.dPadUp, onAssistOnce,
                steamAltAction: "Alt_Up", controllerAltAction: Controller.rStickUp, rawAxis: JoyAxis.RightY, rawAxisSign: -1),
            new ChordBinding(2, "ToggleAutoPlay", JoyButton.DpadRight, "Right", Controller.dPadRight, onToggleAutoplay,
                steamAltAction: "Alt_Right", controllerAltAction: Controller.rStickRight, rawAxis: JoyAxis.RightX, rawAxisSign: +1),
            new ChordBinding(3, "ToggleFight", JoyButton.DpadDown, "Down", Controller.dPadDown, onToggleAutobattle,
                steamAltAction: "Alt_Down", controllerAltAction: Controller.rStickDown, rawAxis: JoyAxis.RightY, rawAxisSign: +1),
            new ChordBinding(4, "ToggleHud", JoyButton.DpadLeft, "Left", Controller.dPadLeft, onToggleHud,
                steamAltAction: "Alt_Left", controllerAltAction: Controller.rStickLeft, rawAxis: JoyAxis.RightX, rawAxisSign: -1),
            new ChordBinding(5, "ToggleDetails", JoyButton.RightStick, "View_Discard_Pile", Controller.rightTrigger, onToggleDetails,
                rawAxis: JoyAxis.TriggerRight, rawAxisSign: +1),
            new ChordBinding(6, "SpeedDown", JoyButton.LeftShoulder, "Tab_Left", Controller.leftBumper, onSpeedDown),
            new ChordBinding(7, "SpeedUp", JoyButton.RightShoulder, "Tab_Right", Controller.rightBumper, onSpeedUp),
            new ChordBinding(8, "SpeedReset1x", JoyButton.Y, "Confirm", Controller.faceButtonNorth, onSpeedReset),
            new ChordBinding(9, "ToggleFold", JoyButton.X, "Top_Panel", Controller.faceButtonWest, onToggleFold),
            new ChordBinding(10, "ToggleSettings", JoyButton.Back, "View_Map", Controller.selectButton, onToggleSettings),
            new ChordBinding(11, "QuickUpdate", JoyButton.Invalid, "View_Draw_Pile", Controller.leftTrigger, onQuickUpdate,
                controllerAltAction: MegaInput.viewDrawPile, rawAxis: JoyAxis.TriggerLeft, rawAxisSign: +1),
            new ChordBinding(12, "ToggleWinRateExplain", JoyButton.B, "Cancel", Controller.faceButtonEast, onToggleWinRateExplain,
                controllerAltAction: MegaInput.cancel),
        };
        _guardLayer = new CanvasLayer
        {
            Name = "SpireAdvisorGamepadChordGuard",
            Layer = 96,
            Visible = true,
        };
        parent.AddChild(_guardLayer);
    }

    /// <summary>Called once per Godot process frame from AdvisorLoop.OnFrame (60 Hz, zero allocations when idle).</summary>
    public void Tick()
    {
        if (_disposed)
        {
            return;
        }
        if (!Enabled)
        {
            ReleaseHotkeyGuard();
            _tracker.Reset();
            return;
        }
        try
        {
            List<string>? steamPressed = GetSteamPressedInputs();
            Godot.Collections.Array<int>? pads = Input.GetConnectedJoypads();

            bool l3Held = IsL3Held(steamPressed, pads);
            if (!l3Held)
            {
                ReleaseHotkeyGuard();
                _tracker.Reset();
                return;
            }

            if (!_loggedStrategy)
            {
                _loggedStrategy = true;
                string stratName = NControllerManager.Instance?._inputStrategy?.GetType().Name ?? "none";
                Log.Info($"gamepad chords: L3 active (strategy={stratName}, steamPressed={steamPressed?.Count ?? -1}, rawPads={pads?.Count ?? 0})");
            }

            EngageHotkeyGuard();

            for (int c = 0; c < _chords.Length; c++)
            {
                ChordBinding b = _chords[c];
                bool pressed = IsChordButtonPressed(in b, steamPressed, pads);
                if (_tracker.RisingChord(b.Id, true, pressed))
                {
                    Log.Info($"gamepad chord fired: {b.Name}");
                    b.Fire();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("GamepadChords tick error (non-fatal): " + ex.Message);
        }
    }

    private static List<string>? GetSteamPressedInputs()
    {
        try
        {
            NControllerManager? cm = NControllerManager.Instance;
            if (cm != null && GodotObject.IsInstanceValid(cm) && cm._inputStrategy is SteamControllerInputStrategy sc)
            {
                return sc._pressedInputs;
            }
        }
        catch { }
        return null;
    }

    private static bool IsActionHeld(StringName? action)
    {
        return action != null && InputMap.HasAction(action) && Input.IsActionPressed(action);
    }

    private static bool IsL3Held(List<string>? steamPressed, Godot.Collections.Array<int>? pads)
    {
        if (steamPressed != null && steamPressed.Contains("Peek"))
        {
            return true;
        }
        if (IsActionHeld(Controller.lStickPress) || IsActionHeld(MegaInput.peek))
        {
            return true;
        }
        if (pads != null)
        {
            for (int i = 0; i < pads.Count; i++)
            {
                if (Input.IsJoyButtonPressed(pads[i], JoyButton.LeftStick))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsChordButtonPressed(in ChordBinding b, List<string>? steamPressed, Godot.Collections.Array<int>? pads)
    {
        if (steamPressed != null)
        {
            if (b.SteamAction != null && steamPressed.Contains(b.SteamAction))
            {
                return true;
            }
            if (b.SteamAltAction != null && steamPressed.Contains(b.SteamAltAction))
            {
                return true;
            }
        }
        if (IsActionHeld(b.ControllerAction) || IsActionHeld(b.ControllerAltAction))
        {
            return true;
        }
        if (pads != null)
        {
            for (int i = 0; i < pads.Count; i++)
            {
                int pad = pads[i];
                if (b.JoyBtn != JoyButton.Invalid && Input.IsJoyButtonPressed(pad, b.JoyBtn))
                {
                    return true;
                }
                if (b.RawAxis != JoyAxis.Invalid && b.RawAxisSign != 0)
                {
                    float val = Input.GetJoyAxis(pad, b.RawAxis);
                    if ((b.RawAxisSign > 0 && val >= StickThreshold) || (b.RawAxisSign < 0 && val <= -StickThreshold))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private void EngageHotkeyGuard()
    {
        if (_guardActive || !GodotObject.IsInstanceValid(_guardLayer))
        {
            return;
        }
        NHotkeyManager? hm = NHotkeyManager.Instance;
        if (hm == null || !GodotObject.IsInstanceValid(hm))
        {
            return;
        }
        for (int i = 0; i < GuardedMegaInputs.Length; i++)
        {
            hm.PushHotkeyPressedBinding(GuardedMegaInputs[i], _guardLayer, _noop);
            hm.PushHotkeyReleasedBinding(GuardedMegaInputs[i], _guardLayer, _noop);
        }
        _guardActive = true;
    }

    private void ReleaseHotkeyGuard()
    {
        if (!_guardActive)
        {
            return;
        }
        _guardActive = false;
        try
        {
            NHotkeyManager? hm = NHotkeyManager.Instance;
            if (hm != null && GodotObject.IsInstanceValid(hm) && GodotObject.IsInstanceValid(_guardLayer))
            {
                for (int i = 0; i < GuardedMegaInputs.Length; i++)
                {
                    hm.RemoveHotkeyPressedBinding(GuardedMegaInputs[i], _guardLayer, _noop);
                    hm.RemoveHotkeyReleasedBinding(GuardedMegaInputs[i], _guardLayer, _noop);
                }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ReleaseHotkeyGuard();
        try
        {
            if (GodotObject.IsInstanceValid(_guardLayer))
            {
                _guardLayer.GetParent()?.RemoveChild(_guardLayer);
                _guardLayer.QueueFree();
            }
        }
        catch { }
    }
}
