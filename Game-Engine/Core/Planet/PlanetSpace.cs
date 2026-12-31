#nullable enable
using System;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Planet-local unscaled space: world position minus planet center, optionally unrotated
/// by the planet's world orientation, then divided by the planet transform's uniform scale.
/// Density sampling, voxel edits, mesh generation, and physics queries all use this space.
/// </summary>
public static class PlanetSpace
{
    public static float SanitizeScale(float worldScale)
        => MathF.Max(0.0001f, worldScale);

    public static SN.Quaternion SanitizeRotation(SN.Quaternion rotation)
    {
        float lenSq = rotation.LengthSquared();
        if (lenSq < 1e-12f || !float.IsFinite(lenSq))
            return SN.Quaternion.Identity;
        if (MathF.Abs(lenSq - 1f) < 1e-6f)
            return rotation;
        return SN.Quaternion.Normalize(rotation);
    }

    static bool IsNearIdentity(SN.Quaternion q)
        => MathF.Abs(q.X) < 1e-6f && MathF.Abs(q.Y) < 1e-6f && MathF.Abs(q.Z) < 1e-6f && MathF.Abs(q.W) > 0.999999f;

    /// <summary>World point → planet-local unscaled coordinates.</summary>
    public static SN.Vector3 WorldToLocal(SN.Vector3 worldPos, SN.Vector3 planetCenter, float worldScale)
        => (worldPos - planetCenter) / SanitizeScale(worldScale);

    /// <summary>Planet-local unscaled point → world coordinates.</summary>
    public static SN.Vector3 LocalToWorld(SN.Vector3 localPos, SN.Vector3 planetCenter, float worldScale)
        => planetCenter + localPos * SanitizeScale(worldScale);

    /// <summary>World point → planet-local unscaled coordinates, accounting for planet rotation.</summary>
    public static SN.Vector3 WorldToLocal(SN.Vector3 worldPos, SN.Vector3 planetCenter, float worldScale, SN.Quaternion planetRotation)
    {
        var q = SanitizeRotation(planetRotation);
        var rel = worldPos - planetCenter;
        if (!IsNearIdentity(q))
            rel = SN.Vector3.Transform(rel, SN.Quaternion.Conjugate(q));
        return rel / SanitizeScale(worldScale);
    }

    /// <summary>Planet-local unscaled point → world coordinates, accounting for planet rotation.</summary>
    public static SN.Vector3 LocalToWorld(SN.Vector3 localPos, SN.Vector3 planetCenter, float worldScale, SN.Quaternion planetRotation)
    {
        var q = SanitizeRotation(planetRotation);
        var scaled = localPos * SanitizeScale(worldScale);
        if (!IsNearIdentity(q))
            scaled = SN.Vector3.Transform(scaled, q);
        return planetCenter + scaled;
    }

    /// <summary>World direction → planet-local direction (rotation only).</summary>
    public static SN.Vector3 WorldDirToLocal(SN.Vector3 worldDir, SN.Quaternion planetRotation)
    {
        var q = SanitizeRotation(planetRotation);
        return IsNearIdentity(q) ? worldDir : SN.Vector3.Transform(worldDir, SN.Quaternion.Conjugate(q));
    }

    /// <summary>Planet-local direction → world direction (rotation only).</summary>
    public static SN.Vector3 LocalDirToWorld(SN.Vector3 localDir, SN.Quaternion planetRotation)
    {
        var q = SanitizeRotation(planetRotation);
        return IsNearIdentity(q) ? localDir : SN.Vector3.Transform(localDir, q);
    }

    /// <summary>Returns the sanitized world rotation quaternion of <paramref name="transform"/> (or Identity when null).</summary>
    public static SN.Quaternion GetWorldRotation(Transform? transform)
        => transform != null ? SanitizeRotation(transform.WorldRotation) : SN.Quaternion.Identity;

    /// <summary>
    /// Converts engine Euler degrees (pitch=X, yaw=Y, roll=Z) into a unit quaternion matching
    /// <see cref="Transform.GetRotationQuaternion"/> (<c>CreateFromYawPitchRoll(yaw, pitch, roll)</c>).
    /// </summary>
    public static SN.Quaternion EulerDegToQuaternion(Vector3 eulerDeg)
    {
        if (eulerDeg == null) return SN.Quaternion.Identity;
        return SN.Quaternion.CreateFromYawPitchRoll(
            TransformUtil.Deg2Rad(eulerDeg.Y),
            TransformUtil.Deg2Rad(eulerDeg.X),
            TransformUtil.Deg2Rad(eulerDeg.Z));
    }

    /// <summary>
    /// Converts Euler degrees (pitch=X, yaw=Y, roll=Z) into a unit quaternion matching
    /// <see cref="Transform.GetRotationQuaternion"/>.
    /// </summary>
    public static SN.Quaternion EulerDegToQuaternion(SN.Vector3 eulerDeg)
        => SN.Quaternion.CreateFromYawPitchRoll(
            TransformUtil.Deg2Rad(eulerDeg.Y),
            TransformUtil.Deg2Rad(eulerDeg.X),
            TransformUtil.Deg2Rad(eulerDeg.Z));

    /// <summary>World length (brush radius, etc.) → local unscaled length.</summary>
    public static float WorldToLocalLength(float worldLength, float worldScale)
        => worldLength / SanitizeScale(worldScale);

    /// <summary>Local unscaled length → world length.</summary>
    public static float LocalToWorldLength(float localLength, float worldScale)
        => localLength * SanitizeScale(worldScale);
}
