using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// Shared runtime weather state consumed by render/vegetation systems.
/// Values are planet-local in producer components; this static snapshot
/// is used by shader-driven vegetation tinting.
/// </summary>
public static class BiomeWeatherRuntime
{
    public static float Wetness { get; set; } = 0f;
    public static float SnowCoverage { get; set; } = 0f;
    /// <summary>Live snowfall intensity (0..1). Cover shaders use max(coverage, intensity).</summary>
    public static float SnowIntensity { get; set; } = 0f;
    public static SN.Vector3 CloudTint { get; set; } = new(1f, 1f, 1f);

    /// <summary>Authoritative snow amount for vegetation/terrain cover (coverage or active flakes).</summary>
    public static float EffectiveSnowCover =>
        Math.Clamp(Math.Max(SnowCoverage, SnowIntensity > 0.05f ? Math.Max(SnowIntensity, 0.85f) : 0f), 0f, 1f);
}
