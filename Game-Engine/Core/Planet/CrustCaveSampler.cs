#nullable enable
using System;
using Game_Engine.Core.Biome;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Crust-band cave occupancy under the heightfield surface.
/// Solid rock fills <c>[surfaceR - CaveDepth, surfaceR]</c>; worm noise + dig edits carve air.
/// Density convention matches the rest of the planet: negative = solid, positive = air.
/// </summary>
public sealed class CrustCaveSampler
{
    readonly PlanetConfig _config;
    readonly BiomeMap _biomeMap;
    readonly PlanetNoiseCache _noise;
    readonly PlanetVoxelEditStore? _caveEdits;
    PlanetSurfaceCubemap? _surface;

    public CrustCaveSampler(
        PlanetConfig config,
        BiomeMap biomeMap,
        PlanetNoiseCache noise,
        PlanetVoxelEditStore? caveEdits = null)
    {
        _config = config;
        _biomeMap = biomeMap;
        _noise = noise;
        _caveEdits = caveEdits;
    }

    public void SetSurfaceCubemap(PlanetSurfaceCubemap? surface) => _surface = surface;

    /// <summary>
    /// Authored surface height (no water carve) from the density sampler that owns this
    /// cave sampler, so the roof of the crust band is the same surface the shell is
    /// meshed from, before the height bake lands as well as after.
    /// </summary>
    internal Func<SN.Vector3, float>? AuthoredHeight { get; set; }

    public float SampleSurfaceRadius(SN.Vector3 sphereDir)
    {
        var authored = AuthoredHeight;
        if (authored != null)
            return MathF.Max(1f, _config.Radius + authored(sphereDir));

        var surface = _surface;
        // The graph height is only needed while there is no baked map to read. It used to
        // be worked out for every sample regardless and then thrown away, which was most
        // of the cost of building a cave chunk.
        if (surface != null && surface.HasBaseHeights)
            return MathF.Max(1f, _config.Radius + surface.SampleAuthoredHeight(sphereDir, 0f));
        float live = PlanetSurfaceUtility.SampleHeight(
            _config, _biomeMap,
            _noise.BiomeNoises, _noise.ErosionNoise,
            _noise.RidgeNoise, _noise.BasinNoise, sphereDir);
        if (surface != null)
            return MathF.Max(1f, _config.Radius + surface.SampleAuthoredHeight(sphereDir, live));
        return MathF.Max(1f, _config.Radius + live);
    }

    /// <summary>
    /// Blended cave density of the biomes over this column: 0 when none of them has caves.
    /// It is the same for every depth of a column, so a voxel chunk asks once per column.
    /// </summary>
    public float SampleColumnCaveDensity(SN.Vector3 sphereDir)
    {
        if (!_config.EnableCaves)
            return 0f;
        var blends = _biomeMap.GetBiomes(sphereDir);
        float blended = 0f;
        bool anyCaves = false;
        for (int b = 0; b < blends.Length; b++)
        {
            var biome = blends[b].Biome;
            float w = blends[b].Weight;
            if (biome.CavesEnabled && biome.CaveDensity > 0.01f)
            {
                blended += biome.CaveDensity * w;
                anyCaves = true;
            }
        }
        return anyCaves ? blended : 0f;
    }

    /// <summary>
    /// Occupancy density in the crust band. Above the surface → air.
    /// Below the band floor → treated as solid wall (no deep interior caves).
    /// </summary>
    public float SampleOccupancy(SN.Vector3 localPos)
    {
        float len = localPos.Length();
        if (len < 1e-5f)
            return 1f;

        var dir = localPos / len;
        return SampleOccupancy(localPos, len, dir, SampleSurfaceRadius(dir), float.NaN);
    }

    /// <summary>
    /// <see cref="SampleOccupancy(SN.Vector3)"/> for a caller walking down one column that
    /// already has the column's surface radius (<see cref="SampleSurfaceRadius"/>) and
    /// cave density (<see cref="SampleColumnCaveDensity"/>).
    /// </summary>
    public float SampleOccupancy(SN.Vector3 localPos, SN.Vector3 columnDir, float columnSurfaceRadius, float columnCaveDensity,
        float[]? columnCaveBiomeWeights = null, PlanetVoxelEditStore.RegionSnapshot? edits = null)
        => SampleOccupancy(localPos, columnDir, columnSurfaceRadius, columnCaveDensity, columnCaveBiomeWeights, edits, default);

    /// <summary>
    /// <see cref="SampleOccupancy(SN.Vector3, SN.Vector3, float, float, float[], PlanetVoxelEditStore.RegionSnapshot)"/>
    /// with the slow low-frequency part of the carve (<see cref="SampleLowFrequency"/>) supplied by the caller.
    /// </summary>
    public float SampleOccupancy(SN.Vector3 localPos, SN.Vector3 columnDir, float columnSurfaceRadius, float columnCaveDensity,
        float[]? columnCaveBiomeWeights, PlanetVoxelEditStore.RegionSnapshot? edits, in LowFrequencyField lowFreq)
    {
        float len = localPos.Length();
        if (len < 1e-5f)
            return 1f;
        return SampleOccupancy(localPos, len, columnDir, columnSurfaceRadius, columnCaveDensity, columnCaveBiomeWeights, edits, lowFreq);
    }

    /// <summary>Strokes near a chunk, snapshotted once, for its per-voxel occupancy loop.</summary>
    public PlanetVoxelEditStore.RegionSnapshot? SnapshotEdits(SN.Vector3 localCenter, float radius)
        => _caveEdits?.SnapshotRegion(localCenter, radius);

    /// <summary>
    /// The domain warp and cavern noise of the cave carve. Their wavelengths are hundreds
    /// of metres, yet they were 17 of the 27 simplex octaves evaluated at every voxel.
    /// A voxel chunk samples them at a few radial levels per column and interpolates.
    /// </summary>
    public readonly struct LowFrequencyField
    {
        public LowFrequencyField(SN.Vector3 warp, float cavernNoise)
        {
            Warp = warp;
            CavernNoise = cavernNoise;
            Valid = true;
        }

        public SN.Vector3 Warp { get; }
        public float CavernNoise { get; }
        public bool Valid { get; }

        public static LowFrequencyField Lerp(in LowFrequencyField a, in LowFrequencyField b, float t)
        {
            if (!a.Valid) return b;
            if (!b.Valid) return a;
            return new LowFrequencyField(
                SN.Vector3.Lerp(a.Warp, b.Warp, t),
                a.CavernNoise + (b.CavernNoise - a.CavernNoise) * t);
        }
    }

    /// <summary>Low-frequency carve terms at one point of a column (see <see cref="LowFrequencyField"/>).</summary>
    public LowFrequencyField SampleLowFrequency(SN.Vector3 localPos, SN.Vector3 sphereDir, float surfaceRadius,
        float[]? columnCaveBiomeWeights)
    {
        float below = surfaceRadius - localPos.Length();
        SampleCaveBiomeModifiers(_config, _biomeMap, sphereDir, below,
            out _, out float cavernScale, out _, columnCaveBiomeWeights);
        float graphFreq = MathF.Max(0.002f, _config.CaveFrequency);
        float freqMul = Math.Clamp(graphFreq / 0.02f, 0.35f, 2.5f);
        var warp = SampleWarp(localPos);
        var p = localPos + warp * 28f;
        float cavFreq = CavernFrequency(freqMul, cavernScale);
        float cavernN = _noise.CaveCavernNoise.Sample3D(p.X * cavFreq, p.Y * cavFreq, p.Z * cavFreq);
        return new LowFrequencyField(warp, cavernN);
    }

    SN.Vector3 SampleWarp(SN.Vector3 localPos)
        => new(
            _noise.CaveDetailNoise.Sample3D(localPos.X * 0.0014f + 11f, localPos.Y * 0.0014f, localPos.Z * 0.0014f),
            _noise.CaveDetailNoise.Sample3D(localPos.X * 0.0014f, localPos.Y * 0.0014f + 19f, localPos.Z * 0.0014f),
            _noise.CaveDetailNoise.Sample3D(localPos.X * 0.0014f, localPos.Y * 0.0014f, localPos.Z * 0.0014f + 7f));

    static float CavernFrequency(float freqMul, float cavernScale)
        => (0.0011f * MathF.Max(0.5f, freqMul * 0.85f)) / MathF.Max(0.25f, cavernScale);

    float SampleOccupancy(SN.Vector3 localPos, float len, SN.Vector3 dir, float surfaceR, float columnCaveDensity,
        float[]? columnCaveBiomeWeights = null, PlanetVoxelEditStore.RegionSnapshot? edits = null,
        LowFrequencyField lowFreq = default)
    {
        float caveDepth = MathF.Max(8f, DensityGenerator.MaxCaveDepth(_config));
        float bandFloor = MathF.Max(16f, surfaceR - caveDepth);

        // Outside the planet → air. Just above the shell, dig air still counts: a
        // tunnel mouth otherwise has density exactly 0 on the old wall skin, which
        // spherecasts and the capsule treat as solid, so the bore cannot be entered.
        if (len >= surfaceR)
        {
            float above = len - surfaceR;
            if (above < 2f)
            {
                if (edits != null)
                    above += MathF.Max(0f, edits.Sample(localPos));
                else if (_caveEdits != null)
                    above += MathF.Max(0f, _caveEdits.SampleDensityDelta(localPos));
            }
            return above;
        }

        // Below crust band → solid (no core caves)
        if (len < bandFloor)
            return len - bandFloor;

        // Inside band: start solid, carve caves
        float density = len - surfaceR; // negative (solid) under surface
        density = ApplyCaveCarve(localPos, dir, surfaceR, density, columnCaveDensity, columnCaveBiomeWeights, lowFreq);

        if (edits != null)
            density += edits.Sample(localPos);
        else if (_caveEdits != null)
            density += _caveEdits.SampleDensityDelta(localPos);

        return density;
    }

    public SN.Vector3 SampleGradient(SN.Vector3 localPos, float epsilon = 0.45f)
    {
        float e = MathF.Max(0.05f, epsilon);
        var ex = new SN.Vector3(e, 0f, 0f);
        var ey = new SN.Vector3(0f, e, 0f);
        var ez = new SN.Vector3(0f, 0f, e);
        var g = new SN.Vector3(
            SampleOccupancy(localPos + ex) - SampleOccupancy(localPos - ex),
            SampleOccupancy(localPos + ey) - SampleOccupancy(localPos - ey),
            SampleOccupancy(localPos + ez) - SampleOccupancy(localPos - ez));
        float len = g.Length();
        if (len < 1e-8f)
        {
            float r = localPos.Length();
            return r > 1e-6f ? localPos / r : SN.Vector3.UnitY;
        }
        return g / len;
    }

    /// <summary>True when dig/edit air sits just under the shell (natural roofs stay sealed).</summary>
    public bool IsSurfaceMouth(SN.Vector3 sphereDir, float probeDepth = 6f)
    {
        if (!_config.EnableCaves)
            return false;
        float surfaceR = SampleSurfaceRadius(sphereDir);
        var probe = sphereDir * MathF.Max(1f, surfaceR - probeDepth);
        return SampleOccupancy(probe) > 0.05f;
    }

    /// <summary>
    /// A mouth the player can fall into: air just under the shell and still air
    /// further down, so the opening is a shaft rather than a one-sample notch.
    /// </summary>
    public bool IsEnterableMouth(SN.Vector3 sphereDir)
        => IsSurfaceMouth(sphereDir, 5f) && IsSurfaceMouth(sphereDir, 14f);

    /// <param name="columnCaveDensity">Cave density of the column if the caller has it, NaN to look it up here.</param>
    float ApplyCaveCarve(SN.Vector3 localPos, SN.Vector3 sphereDir, float surfaceRadius, float density, float columnCaveDensity,
        float[]? columnCaveBiomeWeights = null, LowFrequencyField lowFreq = default)
    {
        if (!_config.EnableCaves)
            return density;

        float blendedCaveDensity = float.IsNaN(columnCaveDensity)
            ? SampleColumnCaveDensity(sphereDir)
            : columnCaveDensity;
        if (blendedCaveDensity <= 0.01f)
            return density;

        float below = surfaceRadius - localPos.Length();
        // Solid natural lid — dig voxel edits open entrances through this band.
        if (below < 4f)
            return density;
        float deep = Smooth01(6f, 18f, below);
        float depthFrac = Math.Clamp(below / MathF.Max(1f, DensityGenerator.MaxCaveDepth(_config)), 0f, 1f);

        SampleCaveBiomeModifiers(_config, _biomeMap, sphereDir, below,
            out float tunnelFreqScale, out float cavernScale, out float opennessScale, columnCaveBiomeWeights);

        // BiomeGraph Cave node: higher frequency packs tunnels tighter, higher threshold
        // keeps more rock (narrower valleys).
        float graphFreq = MathF.Max(0.002f, _config.CaveFrequency);
        float graphThresh = Math.Clamp(_config.CaveThreshold, 0.05f, 0.85f);
        float freqMul = Math.Clamp(graphFreq / 0.02f, 0.35f, 2.5f);
        // Worm noise is ridged and already in about [0, 1.6]. Valleys (low) are tunnels.
        // Treating it as signed noise and adding 0.5 opened the entire crust (hollow shell).
        float valleyLo = Math.Clamp(0.16f + graphThresh * 0.55f, 0.18f, 0.62f);
        float valleyHi = valleyLo + 0.16f;

        var warp = lowFreq.Valid ? lowFreq.Warp : SampleWarp(localPos);
        var p = localPos + warp * 28f;

        float smallFreq = 0.0085f * tunnelFreqScale * freqMul;
        float smallRaw = _noise.CaveWormNoise.Sample3D(p.X * smallFreq, p.Y * smallFreq, p.Z * smallFreq);
        float small = 1f - Smooth01(valleyLo, valleyHi, smallRaw);

        float medFreq = 0.0036f * tunnelFreqScale * freqMul;
        float medRaw = _noise.CaveWormNoise.Sample3D(p.X * medFreq + 17f, p.Y * medFreq, p.Z * medFreq);
        float medium = 1f - Smooth01(valleyLo + 0.06f, valleyHi + 0.08f, medRaw);

        float cavernN;
        if (lowFreq.Valid)
        {
            cavernN = lowFreq.CavernNoise;
        }
        else
        {
            float cavFreq = CavernFrequency(freqMul, cavernScale);
            cavernN = _noise.CaveCavernNoise.Sample3D(p.X * cavFreq, p.Y * cavFreq, p.Z * cavFreq);
        }
        cavernN = Math.Clamp(cavernN * 0.5f + 0.5f, 0f, 1f);
        // Occasional rooms, not a second full-volume void.
        float caverns = Smooth01(0.78f, 0.92f, cavernN) * (0.55f + 0.45f * depthFrac);

        float open = MathF.Max(small * 0.95f, MathF.Max(medium * 0.72f, caverns));
        open *= Math.Clamp(0.55f + blendedCaveDensity * 0.55f, 0.55f, 1.15f) * opennessScale;
        float detail = _noise.CaveDetailNoise.Sample3D(p.X * 0.018f, p.Y * 0.018f, p.Z * 0.018f);
        open = Math.Clamp(open + detail * 0.05f * open, 0f, 1.35f);
        open *= deep;

        if (open > 0.22f)
            density = Math.Max(density, open * 1.35f - 0.2f);

        return density;
    }

    /// <summary>
    /// Evaluates compiled <see cref="PlanetConfig.CaveBiomes"/> for a subterranean depth and sphere direction.
    /// Thread-safe and allocation-free.
    /// </summary>
    internal static void SampleCaveBiomeModifiers(
        PlanetConfig config,
        BiomeMap biomeMap,
        SN.Vector3 sphereDir,
        float depthBelowSurface,
        out float tunnelFreqScale,
        out float cavernScale,
        out float opennessScale,
        float[]? columnWeights = null)
    {
        tunnelFreqScale = 1f;
        cavernScale = 1f;
        opennessScale = 1f;

        var caveBiomes = config.CaveBiomes;
        if (caveBiomes is not { Length: > 0 })
            return;
        if (columnWeights != null && columnWeights.Length < caveBiomes.Length)
            columnWeights = null;

        float wSum = 0f;
        float freqAcc = 0f;
        float cavAcc = 0f;
        float openAcc = 0f;
        BiomeBlend[]? blends = null;

        for (int i = 0; i < caveBiomes.Length; i++)
        {
            var cb = caveBiomes[i];
            float minD = MathF.Min(cb.MinDepth, cb.MaxDepth);
            float maxD = MathF.Max(cb.MinDepth, cb.MaxDepth);
            float margin = 8f;
            if (depthBelowSurface < minD - margin || depthBelowSurface > maxD + margin)
                continue;

            float depthW = Smooth01(minD - margin, minD + margin * 0.5f, depthBelowSurface)
                         * (1f - Smooth01(maxD - margin * 0.5f, maxD + margin, depthBelowSurface));
            if (depthW <= 1e-3f)
                continue;

            float w;
            if (columnWeights != null)
            {
                // Direction-only factors were worked out once for this column.
                w = depthW * columnWeights[i];
                if (w <= 1e-3f)
                    continue;
            }
            else
            {
                float mask = PlanetSurfaceUtility.SampleNodeMask(config, cb.NodeId, sphereDir, 0.5f);
                w = depthW * mask;
                if (w <= 1e-3f)
                    continue;

                if (!string.IsNullOrWhiteSpace(cb.TargetSurfaceBiome))
                {
                    blends ??= biomeMap.GetBiomes(sphereDir);
                    w *= SurfaceBiomeWeight(blends, cb.TargetSurfaceBiome);
                    if (w <= 1e-3f) continue;
                }
            }

            wSum += w;
            freqAcc += Math.Clamp(cb.TunnelFrequency / 0.003f, 0.25f, 4f) * w;
            cavAcc += Math.Clamp(cb.CavernScale, 0.35f, 4f) * w;
            openAcc += Math.Clamp(cb.Openness / 0.65f, 0.35f, 2.2f) * w;
        }

        if (wSum > 1e-4f)
        {
            float blend = Math.Clamp(wSum, 0f, 1f);
            tunnelFreqScale = 1f + (freqAcc / wSum - 1f) * blend;
            cavernScale = 1f + (cavAcc / wSum - 1f) * blend;
            opennessScale = 1f + (openAcc / wSum - 1f) * blend;
        }
    }

    static float SurfaceBiomeWeight(BiomeBlend[] blends, string targetBiome)
    {
        float bw = 0f;
        for (int b = 0; b < blends.Length; b++)
        {
            if (string.Equals(blends[b].Biome.Name, targetBiome, StringComparison.OrdinalIgnoreCase))
                bw += blends[b].Weight;
        }
        return Math.Clamp(bw * 1.5f, 0f, 1f);
    }

    /// <summary>
    /// The direction-only part of each cave biome's weight (graph node mask × surface
    /// biome match) for one column. Evaluating these per voxel was the bulk of a cave
    /// chunk's density pass; only the depth window still varies down the column.
    /// Returns null when the config has no cave biomes.
    /// </summary>
    public float[]? SampleCaveBiomeColumnWeights(SN.Vector3 sphereDir)
    {
        var caveBiomes = _config.CaveBiomes;
        if (!_config.EnableCaves || caveBiomes is not { Length: > 0 })
            return null;

        var weights = new float[caveBiomes.Length];
        BiomeBlend[]? blends = null;
        for (int i = 0; i < caveBiomes.Length; i++)
        {
            var cb = caveBiomes[i];
            float w = PlanetSurfaceUtility.SampleNodeMask(_config, cb.NodeId, sphereDir, 0.5f);
            if (w > 1e-3f && !string.IsNullOrWhiteSpace(cb.TargetSurfaceBiome))
            {
                blends ??= _biomeMap.GetBiomes(sphereDir);
                w *= SurfaceBiomeWeight(blends, cb.TargetSurfaceBiome);
            }
            weights[i] = w;
        }
        return weights;
    }

    static float Smooth01(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
