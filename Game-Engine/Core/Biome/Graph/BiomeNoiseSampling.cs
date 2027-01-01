using System;
using Game_Engine.Core.Noise;

namespace Game_Engine.Core.Biome.Graph;

/// <summary>
/// Shared sampling for the optional biome-graph noise nodes. Existing
/// <see cref="BiomeNoiseNode"/> / <see cref="BiomeCellularNoiseNode"/> paths
/// stay on simplex and cellular so current planets keep the same heights.
/// </summary>
internal static class BiomeNoiseSampling
{
    public static float SampleCoords(float sphere, float freq) => sphere * MathF.Max(0.00001f, freq) * 1000f;

    public static float FbmValue(ValueNoise noise, float x, float y, float z, int octaves)
    {
        int nOct = Math.Clamp(octaves, 1, 12);
        float amp = 1f, sum = 0f, norm = 0f;
        for (int o = 0; o < nOct; o++)
        {
            sum += noise.Noise3D(x, y, z) * amp;
            norm += amp;
            amp *= 0.5f;
            x *= 2f; y *= 2f; z *= 2f;
        }
        return norm > 1e-6f ? sum / norm : 0f;
    }

    public static float FbmPerlin(PerlinNoise noise, float x, float y, float z, int octaves)
    {
        int nOct = Math.Clamp(octaves, 1, 12);
        float amp = 1f, sum = 0f, norm = 0f;
        for (int o = 0; o < nOct; o++)
        {
            sum += noise.Noise3D(x, y, z) * amp;
            norm += amp;
            amp *= 0.5f;
            x *= 2f; y *= 2f; z *= 2f;
        }
        return norm > 1e-6f ? sum / norm : 0f;
    }

    public static float White(WhiteNoise noise, float x, float y, float z, bool signed)
        => signed ? noise.Sample3D(x, y, z) : noise.Sample01_3D(x, y, z);

    public static float Periodic(PeriodicNoise noise, float x, float y, float z, int period)
    {
        int p = Math.Clamp(period, 1, 256);
        return noise.Noise3D(x, y, z, p, p, p);
    }

    public static float Curl(CurlNoise noise, float x, float y, float z, int outKind)
    {
        var c = noise.Sample3D(x, y, z);
        return outKind switch
        {
            1 => c.Y,
            2 => c.Z,
            3 => MathF.Sqrt(c.X * c.X + c.Y * c.Y + c.Z * c.Z),
            _ => c.X,
        };
    }
}
