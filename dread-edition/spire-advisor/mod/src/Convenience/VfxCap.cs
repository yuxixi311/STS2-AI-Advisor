using System;
using System.Collections.Generic;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace SpireAdvisor.Convenience;

/// <summary>Pure eligibility and cap rules for combat VFX leak protection (unit-testable without Godot).</summary>
public static class VfxCapRules
{
    public const int SpeedupMaxVfxChildren = 64;
    public const int HumanMaxVfxChildren = 256;
    public const double MinAgeSeconds = 5.0;

    public static int MaxChildren(bool speedupsEngaged) =>
        speedupsEngaged ? SpeedupMaxVfxChildren : HumanMaxVfxChildren;

    public static bool CanTrimChild(
        bool isGameAssembly,
        bool hasGdScript,
        bool isPooled,
        double ageSeconds,
        double minAgeSeconds = MinAgeSeconds)
    {
        if (!isGameAssembly || hasGdScript || isPooled)
        {
            return false;
        }
        return ageSeconds >= minAgeSeconds;
    }
}

/// <summary>
/// Safety-net cap on NCombatRoom VFX containers so unbounded vanilla particle loops (e.g. PunchOff under 2x-8x
/// speedup or long auto-play runs) never exhaust Godot's renderer element pool. Strictly skips third-party mod
/// nodes, GDScript nodes, and pooled VFX objects.
/// </summary>
public sealed class VfxCap : IDisposable
{
    private static readonly Assembly GameAssembly = typeof(NCombatRoom).Assembly;
    private readonly Dictionary<ulong, double> _firstSeen = new Dictionary<ulong, double>(64);
    private readonly List<ulong> _staleKeys = new List<ulong>(64);
    private readonly Godot.Timer _timer;
    private bool _disposed;

    public bool Enabled { get; set; } = true;

    public VfxCap(Node parent, bool enabled)
    {
        Enabled = enabled;
        _timer = new Godot.Timer
        {
            Name = "SpireAdvisorVfxCap",
            WaitTime = 0.5,
            OneShot = false,
            Autostart = true,
        };
        _timer.Timeout += Tick;
        parent.AddChild(_timer);
    }

    private void Tick()
    {
        if (_disposed || !Enabled)
        {
            return;
        }
        try
        {
            NCombatRoom? room = NCombatRoom.Instance;
            if (room == null || !GodotObject.IsInstanceValid(room))
            {
                _firstSeen.Clear();
                return;
            }
            Control? container = room.CombatVfxContainer;
            if (container == null || !GodotObject.IsInstanceValid(container))
            {
                _firstSeen.Clear();
                return;
            }
            double now = Time.GetTicksMsec() / 1000.0;
            int count = container.GetChildCount();
            int cap = VfxCapRules.MaxChildren(GameSpeed.IsSpeedupActive);
            HashSet<ulong> alive = new HashSet<ulong>(count);
            for (int i = 0; i < count; i++)
            {
                Node ch = container.GetChild(i);
                if (!GodotObject.IsInstanceValid(ch))
                {
                    continue;
                }
                ulong id = ch.GetInstanceId();
                alive.Add(id);
                if (!_firstSeen.ContainsKey(id))
                {
                    _firstSeen[id] = now;
                }
            }
            _staleKeys.Clear();
            foreach (ulong k in _firstSeen.Keys)
            {
                if (!alive.Contains(k))
                {
                    _staleKeys.Add(k);
                }
            }
            for (int i = 0; i < _staleKeys.Count; i++)
            {
                _firstSeen.Remove(_staleKeys[i]);
            }
            if (count <= cap)
            {
                return;
            }
            int excess = count - cap;
            int trimmed = 0;
            for (int i = 0; i < count && trimmed < excess; i++)
            {
                Node ch = container.GetChild(i);
                if (!GodotObject.IsInstanceValid(ch))
                {
                    continue;
                }
                ulong id = ch.GetInstanceId();
                if (!_firstSeen.TryGetValue(id, out double born))
                {
                    continue;
                }
                bool isGameAsm = ch.GetType().Assembly == GameAssembly;
                Variant scriptVar = ch.GetScript();
                bool hasGdScript = scriptVar.VariantType == Variant.Type.Object && scriptVar.AsGodotObject() != null;
                bool isPooled = ch.HasMeta("pooled") || ch.GetType().Name.Contains("Pool", StringComparison.OrdinalIgnoreCase);
                if (VfxCapRules.CanTrimChild(isGameAsm, hasGdScript, isPooled, now - born))
                {
                    ch.QueueFree();
                    _firstSeen.Remove(id);
                    trimmed++;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("VfxCap tick error (non-fatal): " + ex.Message);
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
