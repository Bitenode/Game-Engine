#nullable enable
using System;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>
/// GL-free budget for volumetric fog in-scattering from clustered point/spot lights
/// (<c>PostProcess/VolumetricFog.frag.glsl</c>, <see cref="ProjectQualitySettings.VolumetricFogLocalLights"/>).
/// </summary>
public static class FogLocalLights
{
    /// <summary>Ray-march samples per pixel that evaluate local lights (the others reuse the sun-only path).</summary>
    public const int MaxSamples = 16;

    /// <summary>Lights per sample this frame: 0 (legacy sun-only fog) unless the tier enables it and clusters are built.</summary>
    public static int LightsPerSample(ProjectQualitySettings q, bool clustersReady)
        => clustersReady && q.ClusteredLighting
            ? Math.Clamp(q.VolumetricFogLocalLights, 0, ProjectQualitySettings.MaxFogLocalLightsCap)
            : 0;

    /// <summary>Steps between local-light evaluations so at most <see cref="MaxSamples"/> of <paramref name="steps"/> pay for them.</summary>
    public static int Stride(int steps) => Math.Max(1, (Math.Max(1, steps) + MaxSamples - 1) / MaxSamples);
}
