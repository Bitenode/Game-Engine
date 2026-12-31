#nullable enable
using System;
using Game_Engine.Core.Biome;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Bakes <see cref="PlanetSurfaceCubemap"/> height + 8-weight splat from the biome graph.
/// Climate LUTs remain <see cref="PlanetClimateAtlas.Bake"/> (companion, not mesh-driving).
/// </summary>
public static class PlanetCubemapBaker
{
    public readonly struct BakeResult
    {
        public BakeResult(PlanetSurfaceCubemap surface, PlanetClimateAtlas climate)
        {
            Surface = surface;
            Climate = climate;
        }

        public PlanetSurfaceCubemap Surface { get; }
        public PlanetClimateAtlas Climate { get; }
    }

    public static BakeResult Bake(
        PlanetConfig config,
        BiomeMap biomeMap,
        PlanetNoiseCache? noise,
        int resolution = PlanetSurfaceCubemap.DefaultResolution,
        PlanetSurfaceCubemap? preserveDeltasFrom = null,
        System.Threading.CancellationToken cancellation = default,
        PlanetBakeProgress? progress = null)
    {
        progress ??= new PlanetBakeProgress();
        var surface = BakeSurface(config, biomeMap, noise, resolution, preserveDeltasFrom, cancellation, progress);
        var climate = PlanetClimateAtlas.Bake(config, biomeMap, noise, ClimateResolution(surface.Resolution), cancellation, progress);
        return new BakeResult(surface, climate);
    }

    static int ClimateResolution(int surfaceResolution) => Math.Min(PlanetClimateAtlas.DefaultResolution, surfaceResolution);

    /// <summary>
    /// Cores are left for the game thread and the chunk jobs that run while a bake is under way.
    /// Asked again for every batch: a bake goes on when Play is pressed or stopped.
    /// </summary>
    internal static System.Threading.Tasks.ParallelOptions ThreadOptions(System.Threading.CancellationToken cancellation) => new()
    {
        CancellationToken = cancellation,
#if XBOX_UWP
        // The console bakes during the first seconds of play, with chunk jobs
        // and the frame itself competing for the same cores.
        MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2 - 1)
#else
        MaxDegreeOfParallelism = SceneService.PlayMode
            ? Math.Max(1, Environment.ProcessorCount / 2)
            : Math.Max(1, Environment.ProcessorCount - 2)
#endif
    };

    public static PlanetSurfaceCubemap BakeSurface(
        PlanetConfig config,
        BiomeMap biomeMap,
        PlanetNoiseCache? noise,
        int resolution = PlanetSurfaceCubemap.DefaultResolution,
        PlanetSurfaceCubemap? preserveDeltasFrom = null,
        System.Threading.CancellationToken cancellation = default,
        PlanetBakeProgress? progress = null)
    {
        cancellation.ThrowIfCancellationRequested();
        progress ??= new PlanetBakeProgress();
        resolution = Math.Clamp(resolution, PlanetSurfaceCubemap.MinResolution, PlanetSurfaceCubemap.MaxResolution);
        var surface = new PlanetSurfaceCubemap(resolution, config.RecipeHash);

        int res = surface.Resolution;

        // Pad elevations must be known before texel bake so landmark flatten can
        // level every sample toward the building foundation instead of local height.
        if (noise != null && config.LandmarkPois is { Length: > 0 })
        {
            PlanetSurfaceUtility.EnsureLandmarkPadHeights(
                config, biomeMap,
                noise.BiomeNoises, noise.ErosionNoise,
                noise.RidgeNoise, noise.BasinNoise);
        }
        else
        {
            config.LandmarkPadHeights = null;
        }

        // Every texel is worked out from its own direction alone, so rows can be baked on
        // several cores and the result is the same whatever order they finish in.
        progress.Begin(surface, ClimateResolution(res));
        while (progress.TryTakeBatch(out int faceIndex, out int firstRow, out int endRow))
        {
            var fHeight = surface.Height[faceIndex];
            var fSplat0 = surface.Splat0[faceIndex];
            var fSplat1 = surface.Splat1[faceIndex];
            System.Threading.Tasks.Parallel.For(firstRow, endRow, ThreadOptions(cancellation), LowerThreadPriority, (y, _, previous) =>
            {
                Span<float> weights = stackalloc float[8];
                for (int x = 0; x < res; x++)
                {
                    // The direction this texel is read back for, not the chunk-grid direction.
                    // PlanetDensitySampler works out the same texels on demand before the
                    // bake is ready, so both must take the direction from this one place.
                    var dir = PlanetSurfaceCubemap.TexelDirection(res, faceIndex, x, y);
                    int idx = y * res + x;

                    float height = 0f;
                    if (noise != null)
                    {
                        height = PlanetSurfaceUtility.SampleHeight(
                            config, biomeMap,
                            noise.BiomeNoises, noise.ErosionNoise,
                            noise.RidgeNoise, noise.BasinNoise, dir);
                    }

                    fHeight[idx] = height;

                    float alt = biomeMap.NormalizeAltitude(height);
                    var blends = biomeMap.GetBiomes(dir, alt);
                    WriteNormalizedSplat(blends, weights);
                    int s = idx * 4;
                    fSplat0[s] = weights[0];
                    fSplat0[s + 1] = weights[1];
                    fSplat0[s + 2] = weights[2];
                    fSplat0[s + 3] = weights[3];
                    fSplat1[s] = weights[4];
                    fSplat1[s + 1] = weights[5];
                    fSplat1[s + 2] = weights[6];
                    fSplat1[s + 3] = weights[7];
                }
                progress.RowDone(faceIndex, y);
                return previous;
            }, RestoreThreadPriority);
        }

        if (preserveDeltasFrom != null)
            surface.CopyHeightDeltasFrom(preserveDeltasFrom);

        surface.MarkBaseHeightsReady();
        surface.BumpVersion();
        return surface;
    }

    /// <summary>
    /// A bake runs for minutes on half the cores or more. At normal priority it took turns with the
    /// frame and the graphics driver's threads; below them it only uses what they leave over.
    /// </summary>
    internal static System.Threading.ThreadPriority LowerThreadPriority()
    {
        var thread = System.Threading.Thread.CurrentThread;
        var previous = thread.Priority;
        thread.Priority = System.Threading.ThreadPriority.Lowest;
        return previous;
    }

    internal static void RestoreThreadPriority(System.Threading.ThreadPriority previous)
        => System.Threading.Thread.CurrentThread.Priority = previous;

    /// <summary>
    /// Map top biome blends into 8 splat slots by <see cref="BiomeDefinition.BiomeIndex"/>.
    /// Unused layers stay 0; weights are renormalized.
    /// </summary>
    public static void WriteNormalizedSplat(BiomeBlend[] blends, Span<float> weights)
    {
        for (int i = 0; i < 8; i++)
            weights[i] = 0f;

        if (blends == null || blends.Length == 0)
        {
            weights[0] = 1f;
            return;
        }

        float sum = 0f;
        for (int b = 0; b < blends.Length && b < 4; b++)
        {
            int slot = Math.Clamp((int)blends[b].Biome.BiomeIndex, 0, 7);
            float w = MathF.Max(0f, blends[b].Weight);
            weights[slot] += w;
            sum += w;
        }

        if (sum < 1e-5f)
        {
            weights[0] = 1f;
            return;
        }

        float inv = 1f / sum;
        for (int i = 0; i < 8; i++)
            weights[i] *= inv;
    }
}
