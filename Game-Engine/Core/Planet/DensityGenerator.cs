using System;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Voxel;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Fills a VoxelChunk with density on one radial shell of a cube-sphere cone.
/// Each (x,y) maps to UV on the cube-sphere face; z maps to radius.
/// Density &lt; 0 = solid, &gt; 0 = air.  The isosurface is density == 0.
/// </summary>
public sealed class DensityGenerator
{
    /// <summary>Minimum brush radius reserved in the crust so the first paint stroke has volume.</summary>
    public const float DefaultBrushReserve = 16f;

    readonly BiomeMap _biomeMap;
    readonly PlanetConfig _config;
    readonly PlanetNoiseCache _noise;
    PlanetClimateAtlas? _climateAtlas;

    public DensityGenerator(PlanetConfig config, BiomeMap biomeMap, PlanetNoiseCache? noise = null)
    {
        _config = config;
        _biomeMap = biomeMap;
        _noise = noise ?? PlanetNoiseCache.Create(config);
    }

    public void SetClimateAtlas(PlanetClimateAtlas? atlas) => _climateAtlas = atlas;

    public static float MaxAmplitude(PlanetConfig config)
    {
        float max = 0f;
        foreach (var b in config.Biomes)
            max = MathF.Max(max, b.HeightAmplitude);
        return max;
    }

    public static float MaxCaveDepth(PlanetConfig config)
    {
        float max = MathF.Max(280f, MathF.Max(0f, config.CaveDepth));
        if (config.Biomes == null) return max;
        foreach (var b in config.Biomes)
        {
            if (config.EnableCaves && b.CavesEnabled && b.CaveDensity > 0.01f)
                max = MathF.Max(max, b.CaveDepth);
        }
        return max;
    }

    /// <summary>
    /// Crust-band only: from surface − CaveDepth up past the heightfield.
    /// Full-planet solid-to-core fill is retired.
    /// </summary>
    public static void ComputeInteriorBounds(
        PlanetConfig config,
        PlanetVoxelEditStore? edits,
        out float radialMin,
        out float radialMax)
    {
        float maxAmp = MaxAmplitude(config);
        float brush = MathF.Max(edits?.MaxRadius ?? 0f, DefaultBrushReserve);
        float caveDepth = MathF.Max(8f, MaxCaveDepth(config));
        float outward = maxAmp * 0.85f + brush * 0.35f + 12f;
        radialMax = config.Radius + outward;
        radialMin = MathF.Max(16f, config.Radius - caveDepth);
        if (radialMin >= radialMax - 8f)
            radialMin = MathF.Max(16f, radialMax - MathF.Max(caveDepth, 48f));
    }

    public static void ComputeCrustBounds(
        PlanetConfig config,
        PlanetVoxelEditStore? edits,
        out float radialBase,
        out float radialSpan)
    {
        ComputeInteriorBounds(config, edits, out radialBase, out float radialMax);
        radialSpan = MathF.Max(8f, radialMax - radialBase);
    }

    /// <summary>
    /// How many radial voxel shells to stack so each shell keeps ~10 m cells
    /// instead of stretching one 32³ grid from the core to the surface.
    /// </summary>
    public static int RadialLayerCount(float radialMin, float radialMax, int voxelSize)
    {
        float span = MathF.Max(8f, radialMax - radialMin);
        float layerSpan = MathF.Max(48f, voxelSize * 10f);
        return Math.Clamp((int)MathF.Ceiling(span / layerSpan), 1, 4);
    }

    public void Generate(
        VoxelChunk chunk,
        int face,
        float u0,
        float v0,
        float u1,
        float v1,
        int lodLevel,
        PlanetVoxelEditStore? edits = null,
        PlanetDensitySampler? sampler = null,
        float? radialBaseOverride = null,
        float? radialSpanOverride = null)
    {
        int n = chunk.SamplesPerAxis;
        int size = chunk.Size;
        float radius = _config.Radius;

        ComputeInteriorBounds(_config, edits, out float radialMin, out float radialMax);
        float radialBase = radialBaseOverride ?? radialMin;
        float radialSpan = radialSpanOverride ?? MathF.Max(8f, radialMax - radialBase);

        float uStep = (u1 - u0) / size;
        float vStep = (v1 - v0) / size;

        var centreDir = CubeSphereMath.FaceUVToDirection(face, (u0 + u1) * 0.5f, (v0 + v1) * 0.5f);
        var (tangent, bitangent, _) = CubeSphereMath.GetFaceBasis(face);

        chunk.CellSize = EstimateCellSize(face, u0, v0, u1, v1, radius, size);
        chunk.CellSizeZ = radialSpan / size;

        chunk.BasisX = tangent;
        chunk.BasisY = bitangent;
        chunk.BasisZ = centreDir;
        chunk.WorldOrigin = centreDir * radialBase
            - tangent * (size * 0.5f * chunk.CellSize)
            - bitangent * (size * 0.5f * chunk.CellSize);
        chunk.LodLevel = lodLevel;
        chunk.CustomGridToWorld = (x, y, z) =>
        {
            float inv = 1f / size;
            float u = u0 + x * inv * (u1 - u0);
            float v = v0 + y * inv * (v1 - v0);
            float r = radialBase + z * inv * radialSpan;
            return CubeSphereMath.FaceUVToDirection(face, u, v) * r;
        };

        // One GetBiomes per UV column, reused across radial Z. Parallel over V rows.
        var columnBiome = new byte[n * n];
        // The surface, cave roof and cave density under each column, worked out once for
        // that column's own direction and reused down every radial step.
        var columns = sampler != null ? new PlanetDensitySampler.DensityColumn[n * n] : null;
        System.Threading.Tasks.Parallel.For(0, n, y =>
        {
            float v = v0 + y * vStep;
            for (int x = 0; x < n; x++)
            {
                float u = u0 + x * uStep;
                SN.Vector3 sphereDir = CubeSphereMath.FaceUVToDirection(face, u, v);
                float surfaceH;
                if (columns != null)
                {
                    columns[y * n + x] = sampler!.SampleColumn(sphereDir);
                    // The same surface the shell is meshed from. The graph height asked for
                    // here before was a full noise evaluation per column, only to pick a material.
                    surfaceH = sampler.SampleMeshSurfaceRadius(sphereDir) - radius;
                }
                else
                {
                    surfaceH = PlanetSurfaceUtility.SampleHeight(
                        _config, _biomeMap, _noise.BiomeNoises, _noise.ErosionNoise,
                        _noise.RidgeNoise, _noise.BasinNoise, sphereDir);
                }
                float alt = _biomeMap.NormalizeAltitude(surfaceH);
                BiomeBlend[] blends = _biomeMap.GetBiomes(sphereDir, alt);
                byte dominantMat = 0;
                float dominantWeight = 0f;
                for (int b = 0; b < blends.Length; b++)
                {
                    float w = blends[b].Weight;
                    if (w > dominantWeight)
                    {
                        dominantWeight = w;
                        dominantMat = blends[b].Biome.BiomeIndex;
                    }
                }
                columnBiome[y * n + x] = dominantMat;
            }
        });

        // Dig strokes near this chunk, copied once. Sampling the store per voxel took
        // its lock and walked every stroke on the planet 35k times per chunk, with the
        // other mesh jobs' voxel loops contending for the same lock.
        PlanetVoxelEditStore.RegionSnapshot? regionEdits = null;
        if (sampler != null)
        {
            float halfLat = size * chunk.CellSize * 0.5f * 1.5f;
            float halfRad = radialSpan * 0.5f;
            float boundR = MathF.Sqrt(2f * halfLat * halfLat + halfRad * halfRad) + 2f;
            regionEdits = sampler.SnapshotCaveEdits(centreDir * (radialBase + halfRad), boundR);
        }

        // Domain warp + cavern noise vary over hundreds of metres: sample them at a few
        // radial levels per column and interpolate down the column instead of per voxel.
        const int lowFreqLevels = 5;
        int lowFreqStep = Math.Max(1, size / (lowFreqLevels - 1));
        int lowFreqCount = size / lowFreqStep + 1;
        CrustCaveSampler.LowFrequencyField[]? lowFreq = null;
        if (columns != null)
        {
            lowFreq = new CrustCaveSampler.LowFrequencyField[n * n * lowFreqCount];
            System.Threading.Tasks.Parallel.For(0, n, y =>
            {
                for (int x = 0; x < n; x++)
                {
                    ref readonly var column = ref columns[y * n + x];
                    if (column.CaveDensity <= 0.01f)
                        continue;
                    int baseIdx = (y * n + x) * lowFreqCount;
                    for (int k = 0; k < lowFreqCount; k++)
                    {
                        float rDist = radialBase + Math.Min(size, k * lowFreqStep) / (float)size * radialSpan;
                        lowFreq[baseIdx + k] = sampler!.SampleCaveLowFrequency(column.Dir * rDist, in column);
                    }
                }
            });
        }

        System.Threading.Tasks.Parallel.For(0, n, z =>
        {
            float rT = (float)z / size;
            float rDist = radialBase + rT * radialSpan;
            int k0 = Math.Min(lowFreqCount - 1, z / lowFreqStep);
            int k1 = Math.Min(lowFreqCount - 1, k0 + 1);
            float kt = (z - k0 * lowFreqStep) / (float)lowFreqStep;

            for (int y = 0; y < n; y++)
            {
                float v = v0 + y * vStep;
                for (int x = 0; x < n; x++)
                {
                    float u = u0 + x * uStep;
                    SN.Vector3 sphereDir = CubeSphereMath.FaceUVToDirection(face, u, v);
                    SN.Vector3 localPos = sphereDir * rDist;
                    float density;
                    if (sampler != null)
                    {
                        int baseIdx = (y * n + x) * lowFreqCount;
                        var lf = CrustCaveSampler.LowFrequencyField.Lerp(
                            in lowFreq![baseIdx + k0], in lowFreq[baseIdx + k1], kt);
                        density = sampler.SampleDensity(localPos, in columns![y * n + x], regionEdits, in lf);
                    }
                    else
                        density = localPos.Length() - (radius + PlanetSurfaceUtility.SampleHeight(
                            _config,
                            _biomeMap,
                            _noise.BiomeNoises,
                            _noise.ErosionNoise,
                            _noise.RidgeNoise,
                            _noise.BasinNoise,
                            sphereDir,
                            new PlanetWaterCarveContext
                            {
                                Config = _config,
                                RiverPrimary = _noise.RiverPrimary,
                                RiverMeander = _noise.RiverMeander,
                                ClimateAtlas = _climateAtlas
                            }));

                    byte dominantMat = columnBiome[y * n + x];
                    chunk.Set(x, y, z, density);
                    chunk.SetMaterial(x, y, z, dominantMat);
                }
            }
        });
    }

    static float EstimateCellSize(int face, float u0, float v0, float u1, float v1, float radius, int chunkSize)
    {
        var a = CubeSphereMath.FaceUVToDirection(face, u0, v0) * radius;
        var b = CubeSphereMath.FaceUVToDirection(face, u1, v0) * radius;
        var c = CubeSphereMath.FaceUVToDirection(face, u0, v1) * radius;
        float sizeU = SN.Vector3.Distance(a, b);
        float sizeV = SN.Vector3.Distance(a, c);
        return Math.Max(sizeU, sizeV) / chunkSize;
    }
}
