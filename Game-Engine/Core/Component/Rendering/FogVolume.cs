#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Rendering;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>Bounding shape for a localized <see cref="FogVolume"/>.</summary>
public enum FogVolumeShape
{
    Box = 0,
    Sphere = 1
}

/// <summary>
/// Packed GPU-ready uniform payload for one active <see cref="FogVolume"/>.
/// Evaluated inside <c>PostProcess/VolumetricFog.frag.glsl</c> so cave mist, indoor dust shafts,
/// and localized swamp/lava haze share the shadowed volumetric raymarch pass.
/// </summary>
public struct PackedFogVolume
{
    public SN.Matrix4x4 WorldToUnit;
    public SN.Vector4 ColorDensity; // rgb = linear color, a = density
    public SN.Vector4 Params;       // x = isSphere (0/1), y = edgeFalloff (0.01..0.99), z = scattering, w = priority
}

/// <summary>
/// Localized volumetric fog region (oriented box or sphere) for caves, interiors, and atmospheric pockets.
/// Works on flat scenes and tilted spherical planet surfaces without requiring global volumetric fog to be enabled.
/// </summary>
[ComponentCategory("Rendering")]
public sealed class FogVolume : Behavior
{
    /// <summary>Matches <c>MAX_FOG_VOLUMES</c> in <c>PostProcess/VolumetricFog.frag.glsl</c>.</summary>
    public const int MaxShaderVolumes = 8;

    static readonly List<FogVolume> s_active = new();
    public static IReadOnlyList<FogVolume> ActiveVolumes => s_active;

    [Persist] public FogVolumeShape Shape { get; set; } = FogVolumeShape.Box;
    [Persist] public Vector3 Size { get; set; } = new(24, 10, 24);
    [Persist, Range(0f, 0.5f)] public float Density { get; set; } = 0.045f;
    [Persist] public Vector3 Color { get; set; } = new(0.68f, 0.75f, 0.84f);
    [Persist, Range(0.02f, 1.0f)] public float EdgeFalloff { get; set; } = 0.25f;
    [Persist, Range(0f, 4f)] public float Scattering { get; set; } = 1.0f;
    [Persist] public int Priority { get; set; } = 0;

    public override void Awake() => Register();
    public override void OnEnable() { base.OnEnable(); Register(); }
    public override void OnDisable() { Unregister(); base.OnDisable(); }
    public override void OnDestroy() => Unregister();

    void Register()
    {
        if (!s_active.Contains(this))
            s_active.Add(this);
    }

    void Unregister() => s_active.Remove(this);

    /// <summary>True when at least one active volume has positive density.</summary>
    public static bool HasAnyActive()
    {
        for (int i = 0; i < s_active.Count; i++)
        {
            var v = s_active[i];
            if (v != null && v.IsActiveAndEnabled && v.Density > 1e-5f)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Computes the world-to-unit-local matrix mapping volume bounds into <c>[-1, +1]^3</c>
    /// (unit cube for <see cref="FogVolumeShape.Box"/>, unit sphere radius 1 for <see cref="FogVolumeShape.Sphere"/>).
    /// </summary>
    public SN.Matrix4x4 GetWorldToUnitMatrix()
    {
        var world = gameObject != null ? gameObject.Transform.LocalToWorldMatrix : SN.Matrix4x4.Identity;
        float hx = MathF.Max(0.05f, (float)(Size?.X ?? 24.0) * 0.5f);
        float hy = MathF.Max(0.05f, (float)(Size?.Y ?? 10.0) * 0.5f);
        float hz = MathF.Max(0.05f, (float)(Size?.Z ?? 24.0) * 0.5f);
        var unitToWorld = SN.Matrix4x4.CreateScale(hx, hy, hz) * world;
        return SN.Matrix4x4.Invert(unitToWorld, out var inv) ? inv : SN.Matrix4x4.Identity;
    }

    /// <summary>CPU evaluation of this volume's density contribution at <paramref name="worldPos"/> (matches GLSL).</summary>
    public float EvaluateDensity(SN.Vector3 worldPos)
    {
        if (Density <= 1e-5f) return 0f;
        var p = SN.Vector3.Transform(worldPos, GetWorldToUnitMatrix());
        float edge = Math.Clamp(EdgeFalloff, 0.02f, 1.0f);
        float distOutside;
        if (Shape == FogVolumeShape.Sphere)
        {
            float r = p.Length();
            if (r >= 1f) return 0f;
            distOutside = 1f - r;
        }
        else
        {
            float m = MathF.Max(MathF.Abs(p.X), MathF.Max(MathF.Abs(p.Y), MathF.Abs(p.Z)));
            if (m >= 1f) return 0f;
            distOutside = 1f - m;
        }
        float t = Math.Clamp(distOutside / edge, 0f, 1f);
        float smooth = t * t * (3f - 2f * t);
        return Density * smooth;
    }

    /// <summary>
    /// Pack up to <see cref="MaxShaderVolumes"/> nearest/highest-priority active volumes around <paramref name="camPos"/>.
    /// </summary>
    public static int PackNearest(SN.Vector3 camPos, bool linearColorSpace, Span<PackedFogVolume> dest)
    {
        int cap = Math.Min(dest.Length, MaxShaderVolumes);
        if (cap <= 0 || s_active.Count == 0) return 0;

        Span<(int idx, float score)> candidates = stackalloc (int, float)[Math.Min(s_active.Count, 64)];
        int count = 0;

        for (int i = 0; i < s_active.Count && count < candidates.Length; i++)
        {
            var v = s_active[i];
            if (v == null || !v.IsActiveAndEnabled || v.Density <= 1e-5f || v.gameObject == null) continue;
            var center = v.gameObject.Transform.WorldPosition;
            float dist = SN.Vector3.Distance(camPos, center);
            float maxExtent = MathF.Max((float)(v.Size?.X ?? 24.0), MathF.Max((float)(v.Size?.Y ?? 10.0), (float)(v.Size?.Z ?? 24.0))) * 0.5f;
            float edgeDist = MathF.Max(0f, dist - maxExtent);
            // Higher priority wins; closer edge distance wins ties.
            float score = v.Priority * 10000f - edgeDist;
            candidates[count++] = (i, score);
        }

        // Insertion sort descending by score (small N).
        for (int i = 1; i < count; i++)
        {
            var key = candidates[i];
            int j = i - 1;
            while (j >= 0 && candidates[j].score < key.score)
            {
                candidates[j + 1] = candidates[j];
                j--;
            }
            candidates[j + 1] = key;
        }

        int outCount = Math.Min(count, cap);
        for (int k = 0; k < outCount; k++)
        {
            var v = s_active[candidates[k].idx];
            var col = new SN.Vector3(
                Math.Clamp((float)(v.Color?.X ?? 0.68), 0f, 4f),
                Math.Clamp((float)(v.Color?.Y ?? 0.75), 0f, 4f),
                Math.Clamp((float)(v.Color?.Z ?? 0.84), 0f, 4f));
            col = ProjectQualitySettings.ColorToShader(col, linearColorSpace);
            dest[k] = new PackedFogVolume
            {
                WorldToUnit = v.GetWorldToUnitMatrix(),
                ColorDensity = new SN.Vector4(col.X, col.Y, col.Z, Math.Clamp(v.Density, 0f, 2f)),
                Params = new SN.Vector4(
                    v.Shape == FogVolumeShape.Sphere ? 1f : 0f,
                    Math.Clamp(v.EdgeFalloff, 0.02f, 1.0f),
                    Math.Clamp(v.Scattering, 0f, 4f),
                    v.Priority)
            };
        }
        return outCount;
    }
}
