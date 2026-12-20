using System;

namespace SpireAdvisor.Convenience;

/// <summary>
/// Oriented 2D rectangle in viewport coordinates computed from a Godot Control's 4 transformed corners.
/// Preserves the exact fan-arc tilt angle of hand cards instead of collapsing them into an inflated upright AABB.
/// Pure C# with zero Godot references so unit tests verify every geometric invariant.
/// </summary>
public readonly struct OrientedBox2D
{
    public readonly float CenterX;
    public readonly float CenterY;
    public readonly float Width;
    public readonly float Height;
    public readonly float AngleRad;
    public readonly float TopMidX;
    public readonly float TopMidY;
    public readonly float BotMidX;
    public readonly float BotMidY;
    public readonly float UpOutX;
    public readonly float UpOutY;
    public readonly float AabbX;
    public readonly float AabbY;
    public readonly float AabbW;
    public readonly float AabbH;
    public readonly bool IsOriented;

    public OrientedBox2D(
        float centerX, float centerY, float width, float height, float angleRad,
        float topMidX, float topMidY, float botMidX, float botMidY,
        float upOutX, float upOutY,
        float aabbX, float aabbY, float aabbW, float aabbH,
        bool isOriented)
    {
        CenterX = centerX;
        CenterY = centerY;
        Width = width;
        Height = height;
        AngleRad = angleRad;
        TopMidX = topMidX;
        TopMidY = topMidY;
        BotMidX = botMidX;
        BotMidY = botMidY;
        UpOutX = upOutX;
        UpOutY = upOutY;
        AabbX = aabbX;
        AabbY = aabbY;
        AabbW = aabbW;
        AabbH = aabbH;
        IsOriented = isOriented;
    }

    public bool IsValid => AabbW >= 4f && AabbH >= 4f;

    /// <summary>True when the control is meaningfully tilted (beyond ~0.3 degrees) and has clean orthogonal axes.</summary>
    public bool HasTilt => IsOriented && MathF.Abs(AngleRad) > 0.005f;
}

public static class HighlightGeometry
{
    /// <summary>
    /// Computes an oriented bounding box (plus its AABB) from a Control's 4 transformed viewport corners
    /// <c>TL = T*(0,0)</c>, <c>TR = T*(w,0)</c>, <c>BL = T*(0,h)</c>, <c>BR = T*(w,h)</c>.
    /// </summary>
    public static OrientedBox2D FromCorners(
        float tlX, float tlY,
        float trX, float trY,
        float blX, float blY,
        float brX, float brY)
    {
        float minX = MathF.Min(MathF.Min(tlX, trX), MathF.Min(blX, brX));
        float maxX = MathF.Max(MathF.Max(tlX, trX), MathF.Max(blX, brX));
        float minY = MathF.Min(MathF.Min(tlY, trY), MathF.Min(blY, brY));
        float maxY = MathF.Max(MathF.Max(tlY, trY), MathF.Max(blY, brY));
        float aabbW = maxX - minX;
        float aabbH = maxY - minY;

        float vxX = trX - tlX;
        float vxY = trY - tlY;
        float vyX = blX - tlX;
        float vyY = blY - tlY;
        float w = MathF.Sqrt(vxX * vxX + vxY * vxY);
        float h = MathF.Sqrt(vyX * vyX + vyY * vyY);
        float cross = vxX * vyY - vxY * vyX;
        float dot = vxX * vyX + vxY * vyY;

        bool isOriented = w >= 4f && h >= 4f && cross > 0f && MathF.Abs(dot) <= 0.05f * w * h;
        if (!isOriented)
        {
            float cx = minX + aabbW * 0.5f;
            float cy = minY + aabbH * 0.5f;
            return new OrientedBox2D(
                cx, cy, aabbW, aabbH, 0f,
                cx, minY, cx, maxY,
                0f, -1f,
                minX, minY, aabbW, aabbH,
                isOriented: false);
        }

        float angleRad = MathF.Atan2(vxY, vxX);
        float centerX = (tlX + brX) * 0.5f;
        float centerY = (tlY + brY) * 0.5f;
        float topMidX = (tlX + trX) * 0.5f;
        float topMidY = (tlY + trY) * 0.5f;
        float botMidX = (blX + brX) * 0.5f;
        float botMidY = (blY + brY) * 0.5f;
        float upOutX = -vyX / h;
        float upOutY = -vyY / h;

        return new OrientedBox2D(
            centerX, centerY, w, h, angleRad,
            topMidX, topMidY, botMidX, botMidY,
            upOutX, upOutY,
            minX, minY, aabbW, aabbH,
            isOriented: true);
    }

    /// <summary>
    /// Computes the badge top-left position anchored above a tilted (or upright) target's top edge,
    /// flipping below the bottom edge if placing above would clip off the top of the viewport.
    /// </summary>
    public static (float X, float Y) PlaceCompactBadge(
        OrientedBox2D box,
        float badgeW,
        float badgeH,
        float offsetFromEdge,
        float viewportW,
        float viewportH)
    {
        float cx = box.TopMidX + box.UpOutX * (offsetFromEdge + badgeH * 0.5f);
        float cy = box.TopMidY + box.UpOutY * (offsetFromEdge + badgeH * 0.5f);
        float x = cx - badgeW * 0.5f;
        float y = cy - badgeH * 0.5f;
        if (y < 0f)
        {
            cx = box.BotMidX - box.UpOutX * (offsetFromEdge + badgeH * 0.5f);
            cy = box.BotMidY - box.UpOutY * (offsetFromEdge + badgeH * 0.5f);
            x = cx - badgeW * 0.5f;
            y = cy - badgeH * 0.5f;
        }
        if (viewportW > 0f)
        {
            x = Math.Clamp(x, 0f, MathF.Max(0f, viewportW - badgeW));
        }
        if (viewportH > 0f)
        {
            y = Math.Clamp(y, 0f, MathF.Max(0f, viewportH - badgeH));
        }
        return (x, y);
    }
}
