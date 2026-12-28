#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core;

/// <summary>
/// Tangent heading for walking a sphere.
/// A world-horizontal yaw vector collapses once radial up turns into that plane,
/// which flips the camera and swaps the move axes. Keep a transported forward instead.
/// </summary>
internal static class PlanetSurfaceFrame
{
    const float MinLengthSq = 1e-8f;

    public static SN.Vector3 WorldYawForward(float yawDeg)
    {
        float yawRad = yawDeg * (MathF.PI / 180f);
        return new SN.Vector3(-MathF.Sin(yawRad), 0f, -MathF.Cos(yawRad));
    }

    public static SN.Vector3 NormalizeOr(SN.Vector3 value, SN.Vector3 fallback)
    {
        float lenSq = value.LengthSquared();
        if (lenSq <= 1e-12f) return fallback;
        return value / MathF.Sqrt(lenSq);
    }

    public static bool TryProject(SN.Vector3 direction, SN.Vector3 up, out SN.Vector3 tangent)
    {
        up = NormalizeOr(up, SN.Vector3.UnitY);
        var projected = direction - up * SN.Vector3.Dot(direction, up);
        if (projected.LengthSquared() <= MinLengthSq)
        {
            tangent = default;
            return false;
        }

        tangent = SN.Vector3.Normalize(projected);
        return true;
    }

    public static SN.Vector3 SeedForward(SN.Vector3 up)
    {
        up = NormalizeOr(up, SN.Vector3.UnitY);
        var seed = MathF.Abs(up.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        var forward = SN.Vector3.Cross(seed, up);
        if (forward.LengthSquared() <= MinLengthSq)
            forward = SN.Vector3.Cross(SN.Vector3.UnitZ, up);
        return NormalizeOr(forward, new SN.Vector3(0f, 0f, -1f));
    }

    /// <summary>Carry a heading onto a new radial up without choosing a world axis.</summary>
    public static SN.Vector3 Transport(SN.Vector3 forward, SN.Vector3 up)
    {
        if (TryProject(forward, up, out var tangent))
            return tangent;
        return SeedForward(up);
    }

    /// <summary>
    /// Yaw around local up. Positive degrees matches the old world-yaw convention
    /// near the spawn pole, where increasing yaw turns left.
    /// </summary>
    public static SN.Vector3 RotateYaw(SN.Vector3 forward, SN.Vector3 up, float deltaDeg)
    {
        up = NormalizeOr(up, SN.Vector3.UnitY);
        forward = Transport(forward, up);
        if (MathF.Abs(deltaDeg) <= 1e-6f)
            return forward;

        float rad = deltaDeg * (MathF.PI / 180f);
        var rotated = forward * MathF.Cos(rad) + SN.Vector3.Cross(up, forward) * MathF.Sin(rad);
        return Transport(rotated, up);
    }
}
