using System;
using System.Globalization;
using System.Reflection;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Nodes.Vfx.Utilities;

namespace SpireAdvisor.Convenience;

/// <summary>Pure speed-step ladder (zero Godot references so unit tests pin every edge case).</summary>
public static class SpeedSteps
{
    public static readonly double[] Stops = { 0.5, 1.0, 1.5, 2.0, 3.0, 4.0, 6.0, 8.0 };

    public static double Step(double current, int direction)
    {
        if (direction == 0)
        {
            return Math.Clamp(Math.Round(current, 1), 0.1, 8.0);
        }
        if (direction > 0)
        {
            for (int i = 0; i < Stops.Length; i++)
            {
                if (Stops[i] > current + 0.05)
                {
                    return Stops[i];
                }
            }
            return Stops[^1];
        }
        for (int i = Stops.Length - 1; i >= 0; i--)
        {
            if (Stops[i] < current - 0.05)
            {
                return Stops[i];
            }
        }
        return Stops[0];
    }

    public static string Label(double scale) =>
        Math.Abs(scale - Math.Round(scale)) < 0.05
            ? $"{(int)Math.Round(scale)}x"
            : $"{scale.ToString("0.0", CultureInfo.InvariantCulture)}x";
}

/// <summary>
/// Live game-speed controller (Engine.TimeScale 0.5x–8.0x) with NHitStop preservation and one-click Reset to 1x
/// ("关闭倍速"). Never mutates save files; starts at vanilla 1.0x on every launch.
/// </summary>
public static class GameSpeed
{
    public const double Min = 0.5;
    public const double Max = 8.0;

    private static double _desired = 1.0;

    public static double Desired => Volatile.Read(ref _desired);

    public static bool IsSpeedupActive => Desired > 1.05;

    public static event Action<double>? Changed;

    public static void Install(Harmony h)
    {
        try
        {
            MethodInfo? setTs = AccessTools.Method(typeof(NHitStop), "SetTimeScale", new[] { typeof(float) });
            if (setTs != null)
            {
                h.Patch(setTs, prefix: new HarmonyMethod(typeof(GameSpeed), nameof(HitStopSetTimeScalePrefix)));
            }
        }
        catch (Exception e)
        {
            Log.Warn("GameSpeed HitStop patch skipped: " + e.Message);
        }
    }

    private static bool HitStopSetTimeScalePrefix(float timeScale)
    {
        double desired = Desired;
        if (Math.Abs(desired - 1.0) < 1e-9)
        {
            return true;
        }
        Engine.TimeScale = timeScale * desired;
        return false;
    }

    public static void Apply(double scale, bool showVfx = true)
    {
        double value = Math.Clamp(Math.Round(scale, 1), Min, Max);
        if (NGame.IsMainThread())
        {
            ApplyOnMainThread(value, showVfx);
        }
        else
        {
            Callable.From(() => ApplyOnMainThread(value, showVfx)).CallDeferred();
        }
    }

    public static void Step(int direction) => Apply(SpeedSteps.Step(Desired, direction), showVfx: true);

    public static void ResetTo1x(bool showVfx = true) => Apply(1.0, showVfx);

    private static void ApplyOnMainThread(double value, bool showVfx)
    {
        try
        {
            bool changed = Math.Abs(Desired - value) > 1e-9;
            Volatile.Write(ref _desired, value);
            Engine.TimeScale = value;
            if (changed)
            {
                if (showVfx && NGame.Instance != null)
                {
                    NFullscreenTextVfx? vfx = NFullscreenTextVfx.Create($"TimeScale:{SpeedSteps.Label(value)}");
                    if (vfx != null)
                    {
                        ((Node)NGame.Instance).AddChildSafely(vfx);
                    }
                }
                Changed?.Invoke(value);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("GameSpeed.Apply failed: " + ex.Message);
        }
    }
}
