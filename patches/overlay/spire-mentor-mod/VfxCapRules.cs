// VfxCapRules.cs -- pure eligibility & cap rules for SimVfxCap.
//
// Third-party skin/VFX mods (for example ClaudeFool) legitimately place
// combat-long Godot nodes (Node2D, BackBufferCopy, ColorRect) and their own
// GDScript-pooled hit-burst Node2Ds inside NCombatRoom.CombatVfxContainer.
// Freeing those nodes from an external safety cap causes native release-build
// use-after-free crashes (0xc0000005) when the mod later reuses them inside a
// synchronous Spine animation_started signal callback.
//
// Keeping SimVfxCap restricted to non-pooled, non-GDScript nodes defined in
// the game's own sts2.dll assembly preserves leak protection for vanilla
// effects (such as PunchOff's NHitSparkVfx) while never touching third-party
// mod nodes. Raising the cap during normal human/co-op play avoids triggering
// on legitimate 3-4 player large-hand VFX bursts.

namespace SpireMentor;

internal static class VfxCapRules
{
    /// <summary>Cap while unattended speedups are engaged (PunchOff leak backstop).</summary>
    public const int SpeedupMaxVfxChildren = 64;

    /// <summary>Cap during normal attended / co-op play (3-4 player large-hand bursts
    /// legitimately reach 70-100 transient VFX children without leaking).</summary>
    public const int HumanMaxVfxChildren = 256;

    /// <summary>Minimum residence time before a leaked vanilla VFX node may be freed.</summary>
    public const double MinAgeSeconds = 5.0;

    public static int MaxChildren(bool speedupsEngaged) =>
        speedupsEngaged ? SpeedupMaxVfxChildren : HumanMaxVfxChildren;

    /// <summary>
    /// Whether a CombatVfxContainer child is eligible for safety-net trimming.
    /// Only non-pooled, non-GDScript nodes whose C# type lives in sts2.dll may
    /// ever be freed.
    /// </summary>
    public static bool CanTrimChild(
        bool isGameAssembly,
        bool hasGdScript,
        bool isPooled,
        double ageSeconds,
        double minAgeSeconds = MinAgeSeconds)
    {
        if (!isGameAssembly)
        {
            return false;
        }
        if (hasGdScript)
        {
            return false;
        }
        if (isPooled)
        {
            return false;
        }
        return ageSeconds >= minAgeSeconds;
    }
}
