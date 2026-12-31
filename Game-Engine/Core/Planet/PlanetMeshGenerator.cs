using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Voxel;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

public readonly struct PlanetChunkBuildResult
{
    public PlanetChunkBuildResult(
        TransvoxelMeshData mesh,
        VoxelChunk? chunk,
        TransvoxelMeshData? water = null,
        TransvoxelMeshData? cave = null)
    {
        Mesh = mesh;
        Chunk = chunk;
        Water = water;
        Cave = cave;
    }

    public TransvoxelMeshData Mesh { get; }
    public VoxelChunk? Chunk { get; }
    public TransvoxelMeshData? Water { get; }
    public TransvoxelMeshData? Cave { get; }
}

/// <summary>
/// Builds leaf meshes: height-cubemap shell for the outer crust, plus optional
/// Transvoxel crust-band caves under the heightfield on fine leaves.
/// </summary>
public sealed class PlanetMeshGenerator
{
    readonly PlanetConfig _config;
    readonly BiomeMap _biomeMap;
    readonly PlanetVoxelEditStore? _editStore;
    readonly PlanetNoiseCache _noise;
    readonly DensityGenerator _densityGen;
    readonly PlanetDensitySampler _sampler;
    readonly PlanetVoxelWaterGenerator _voxelWaterGen;
    PlanetClimateAtlas? _climateAtlas;
    PlanetSurfaceCubemap? _surfaceCubemap;

    public PlanetDensitySampler Sampler => _sampler;
    public PlanetNoiseCache Noise => _noise;

    public PlanetMeshGenerator(PlanetConfig config, BiomeMap biomeMap, PlanetVoxelEditStore? editStore = null)
    {
        _config = config;
        _biomeMap = biomeMap;
        _editStore = editStore;
        if (_config.GeologyNoise == null)
            _config.GeologyNoise = new Noise.SimplexNoise(_config.Seed + 11000);
        _noise = PlanetNoiseCache.Create(config);
        if (_config.GeologyCellular == null)
            _config.GeologyCellular = _noise.GeologyCellular;
        _densityGen = new DensityGenerator(config, biomeMap, _noise);
        _sampler = new PlanetDensitySampler(config, biomeMap, _noise, editStore);
        _voxelWaterGen = new PlanetVoxelWaterGenerator(config, biomeMap, _noise, _sampler);
        // Ensure biome map has climate coupling even when constructed outside PlanetTerrain rebuild.
        _biomeMap.BindClimateCoupling(config, _noise.RiverPrimary, _noise.RiverMeander, _noise.RidgeNoise);
    }

    public void SetClimateAtlas(PlanetClimateAtlas? atlas)
    {
        _climateAtlas = atlas;
        _sampler.SetClimateAtlas(atlas);
        _densityGen.SetClimateAtlas(atlas);
    }

    public void SetSurfaceCubemap(PlanetSurfaceCubemap? surface)
    {
        _surfaceCubemap = surface;
        _sampler.SetSurfaceCubemap(surface);
    }

    public PlanetChunkBuildResult Generate(
        int face,
        float u0,
        float v0,
        float u1,
        float v1,
        int resolution,
        byte transitionMask = 0,
        int lodLevel = 0,
        int transitionStride = 0)
    {
        long tp0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var water = GenerateWaterPatch(face, u0, v0, u1, v1, resolution, transitionMask, transitionStride);
        long tp1 = System.Diagnostics.Stopwatch.GetTimestamp();
        var shell = GenerateShell(face, u0, v0, u1, v1, resolution, transitionMask, transitionStride);
        long tp2 = System.Diagnostics.Stopwatch.GetTimestamp();
        System.Threading.Interlocked.Add(ref PhaseWaterMs, (long)System.Diagnostics.Stopwatch.GetElapsedTime(tp0, tp1).TotalMilliseconds);
        System.Threading.Interlocked.Add(ref PhaseShellMs, (long)System.Diagnostics.Stopwatch.GetElapsedTime(tp1, tp2).TotalMilliseconds);

        TransvoxelMeshData? cave = null;
        VoxelChunk? caveChunk = null;
#if XBOX_UWP
        // Surface chunks stay a solid shell unless a dig opened a tunnel mouth.
        // Cave voxels on the intact crust were the blocky white patches.
        bool digMouth = false;
        if (_editStore != null)
        {
            var mid = CubeSphereMath.FaceUVToDirection(face, (u0 + u1) * 0.5f, (v0 + v1) * 0.5f);
            float leafR = MathF.Max(EstimateCell(face, u0, v0, u1, v1, 1), _config.Radius * 0.01f);
            digMouth = _editStore.OverlapsShellMouth(mid * _config.Radius, leafR);
        }
        if ((_config.CameraBelowCrust || digMouth) && ShouldGenerateCrustCaves(face, u0, v0, u1, v1, resolution))
#else
        if (ShouldGenerateCrustCaves(face, u0, v0, u1, v1, resolution))
#endif
        {
            // Caves live under an intact shell. ShouldGenerateCrustCaves already
            // gates on VolumetricMaxCellSize — do not also require an 8 m leaf or
            // CameraBelowCrust, or surface play never builds chamber meshes.
            var built = GenerateCrustCave(face, u0, v0, u1, v1, lodLevel, transitionMask);
            cave = built.Mesh;
            caveChunk = built.Chunk;
        }

        return new PlanetChunkBuildResult(shell, caveChunk, water, cave);
    }

    /// <summary>
    /// Water overlay on the same cube-sphere patch as the terrain leaf.
    /// Vertices sit on the water table (same sampler as underwater), so the
    /// shoreline matches the visible LOD instead of a planet-wide 48-subdiv mesh.
    /// </summary>
    public TransvoxelMeshData? GenerateWaterPatch(
        int face, float u0, float v0, float u1, float v1, int resolution,
        byte transitionMask = 0, int transitionStride = 0)
    {
        float vertexSpacing = EstimateCell(face, u0, v0, u1, v1, resolution);
        // When Voxel Water is enabled on the biome graph, build true 3D volumetric
        // Transvoxel water chunks for all surface & mid-range LOD leaves. Far orbit
        // leaves (or distant planets in a multi-planet solar system) keep the lightweight
        // heightfield patch silhouette until approached.
        if (_config.UseVoxelWater && !_config.CameraIsFarFromPlanet && vertexSpacing <= 140f)
            return _voxelWaterGen.Generate(face, u0, v0, u1, v1, vertexSpacing, _climateAtlas);

        int size = Math.Max(1, resolution);
        int n = size + 1;
        // Rivers follow the bed, so adjacent verts can differ by many meters.
        // A tight span cull deleted those faces (holes in the river sheet).
        float maxSpan = MathF.Max(48f, vertexSpacing * 12f);
        float oceanFillR = PlanetWaterSampler.GetOceanFillRadius(_config);

        var positions = new SN.Vector3[n * n];
        var terrainPos = new SN.Vector3[n * n];
        var uvs = new SN.Vector2[n * n];
        var wet = new bool[n * n];
        var terrainRAt = new float[n * n];
        var undugRAt = new float[n * n];
        var waterRAt = new float[n * n];

        int ResolveBiomeIndex(string name)
        {
            var biomes = _config.Biomes;
            if (biomes == null || string.IsNullOrWhiteSpace(name))
                return 0;
            for (int i = 0; i < biomes.Length; i++)
            {
                if (string.Equals(biomes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return 0;
        }

        for (int iy = 0; iy < n; iy++)
        {
            float vt = (float)iy / size;
            float v = v0 + vt * (v1 - v0);
            if (iy == 0) v = v0;
            else if (iy == size) v = v1;
            for (int ix = 0; ix < n; ix++)
            {
                float ut = (float)ix / size;
                float u = u0 + ut * (u1 - u0);
                if (ix == 0) u = u0;
                else if (ix == size) u = u1;

                var dir = CubeSphereMath.FaceUVToDirection(face, u, v);
                float terrainR = _sampler.SampleEditedSurfaceRadius(dir, vertexSpacing);
                // Classify ocean/biome from undug height so digging a dry pit below
                // sea level does not turn grassland into an instant ocean fill.
                float undugR = _sampler.SampleUndugSurfaceRadius(dir, vertexSpacing);
                var sample = PlanetWaterSampler.SampleWaterSurface(
                    dir,
                    _config,
                    _biomeMap,
                    undugR,
                    _noise.RiverPrimary,
                    _noise.RiverMeander,
                    ResolveBiomeIndex,
                    _climateAtlas,
                    d => _sampler.SampleUncarvedSurfaceRadius(d, vertexSpacing));
                // Streams/rivers must only exist inside an actually carved trench and never
                // stick above the uncarved bank lip on steep hills. Compare undug-carved vs
                // undug-uncarved so player digs below the bed still keep their river via RestRiverOnDugBed.
                if (sample.Kind == PlanetWaterKind.River
                    && MathF.Abs(sample.Radius - oceanFillR) > 0.01f)
                {
                    float uncarvedR = _sampler.SampleUndugUncarvedSurfaceRadius(dir);
                    float maxStreamR = uncarvedR - 0.20f;
                    if (undugR >= uncarvedR - 0.12f || maxStreamR <= undugR + 0.06f)
                        sample = PlanetWaterSurfaceSample.Empty;
                    else if (sample.Radius > maxStreamR)
                        sample = new PlanetWaterSurfaceSample(maxStreamR, sample.Mask, sample.ShoreBiomeIndex, sample.Kind, sample.BodyIndex);
                }
                sample = PlanetWaterSampler.RestRiverOnDugBed(sample, undugR, terrainR, _config);

                // Classify lava against the visible bowl, not undug height.
                if (sample.Kind != PlanetWaterKind.Lava
                    && PlanetSurfaceUtility.TryGetLavaLake(_config, dir, terrainR, out float lavaR, out float magma, out _)
                    && magma > 0.05f
                    && lavaR > terrainR + 0.05f)
                {
                    int shoreIdx = ResolveBiomeIndex("Volcanic");
                    sample = new PlanetWaterSurfaceSample(
                        lavaR,
                        Math.Clamp(magma, 0.42f, 1f),
                        shoreIdx,
                        PlanetWaterKind.Lava,
                        6);
                }

                int idx = iy * n + ix;
                terrainRAt[idx] = terrainR;
                undugRAt[idx] = undugR;
                terrainPos[idx] = dir * MathF.Max(1f, terrainR);
                bool isLava = sample.Kind == PlanetWaterKind.Lava;
                if (isLava
                    && PlanetSurfaceUtility.SampleContinentLand(_config, dir) < 0.55f
                    && (_config.LavaRivers is not { Length: > 0 }
                        || PlanetSurfaceUtility.SampleLavaRiverMask(_config, dir, _biomeMap) <= 0.12f))
                {
                    sample = PlanetWaterSurfaceSample.Empty;
                    isLava = false;
                }
                if (!isLava && sample.Kind == PlanetWaterKind.None
                    && undugR < oceanFillR - 0.2f
                    && terrainR < oceanFillR - 0.05f
                    && PlanetSurfaceUtility.SampleMagmaBowl(_config, dir) <= 0.18f)
                {
                    int shoreIdx = ResolveBiomeIndex("Beach");
                    sample = new PlanetWaterSurfaceSample(oceanFillR, 0.85f, shoreIdx, PlanetWaterKind.Ocean, 0);
                }

                if (sample.Kind == PlanetWaterKind.Lava
                    && !PlanetSurfaceUtility.LavaRiverSurface(_config, dir, _biomeMap)
                    && !PlanetSurfaceUtility.CraterWallsHoldLava(
                        _config, dir, sample.Radius, d => _sampler.SampleEditedSurfaceRadius(d)))
                {
                    sample = PlanetWaterSurfaceSample.Empty;
                    isLava = false;
                }

                // Rivers rest on the edited bed, so they are not measured against the undug one.
                bool spawnWater = sample.Mask >= 0.01f && (
                    isLava || sample.Kind == PlanetWaterKind.River
                        ? sample.Radius > terrainR + 0.06f
                        : sample.Radius > undugR + 0.05f && sample.Radius > terrainR + 0.05f);
                if (spawnWater)
                {
                    // Oceans share one sea-level sphere. Lakes/ponds keep the
                    // sampler radius so they stay in the hole instead of flooding
                    // the continent at sea level. Rivers follow the bed.
                    float radius = sample.Kind == PlanetWaterKind.Ocean
                        ? oceanFillR
                        : sample.Kind is PlanetWaterKind.Lava or PlanetWaterKind.River
                            ? sample.Radius
                            : MathF.Max(sample.Radius, terrainR + 0.2f);
                    positions[idx] = dir * radius;
                    waterRAt[idx] = radius;
                    int packedId = sample.Kind == PlanetWaterKind.Lava
                        ? 6
                        : sample.Kind == PlanetWaterKind.River
                            ? 7
                            : Math.Clamp(sample.BodyIndex, 0, 5);
                    uvs[idx] = new SN.Vector2(
                        Math.Clamp(sample.ShoreBiomeIndex, 0, 7) + packedId * 8f,
                        Math.Clamp(sample.Mask, 0.35f, 1f));
                    wet[idx] = true;
                }
                else
                {
                    positions[idx] = terrainPos[idx];
                    waterRAt[idx] = 0f;
                    uvs[idx] = SN.Vector2.Zero;
                }
            }
        }

        // Coarse LOD can skip the caldera center — seed lava from the visible bowl directly.
        for (int iy = 0; iy < n; iy++)
        {
            for (int ix = 0; ix < n; ix++)
            {
                int idx = iy * n + ix;
                if (wet[idx] && (int)(uvs[idx].X / 8f) == 6)
                    continue;

                var dir = terrainPos[idx].LengthSquared() > 1e-8f
                    ? SN.Vector3.Normalize(terrainPos[idx])
                    : SN.Vector3.UnitY;
                float terrainR = terrainRAt[idx];
                if (PlanetSurfaceUtility.SampleContinentLand(_config, dir) < 0.55f)
                    continue;
                if (!PlanetSurfaceUtility.TryGetLavaLake(_config, dir, terrainR, out float lavaR, out float magma, out _))
                    continue;
                if (magma < 0.05f || lavaR <= terrainR + 0.05f)
                    continue;
                if (!PlanetSurfaceUtility.CraterWallsHoldLava(
                        _config, dir, lavaR, d => _sampler.SampleEditedSurfaceRadius(d)))
                    continue;

                positions[idx] = dir * lavaR;
                waterRAt[idx] = lavaR;
                int shoreIdx = ResolveBiomeIndex("Volcanic");
                uvs[idx] = new SN.Vector2(
                    Math.Clamp(shoreIdx, 0, 7) + 6f * 8f,
                    Math.Clamp(MathF.Max(magma, 0.42f), 0.35f, 1f));
                wet[idx] = true;
            }
        }

        // Match the terrain shell's T-junction ramps so water corners sit on
        // the same stretched LOD edge the player sees (including sloped river/stream edges).
        float[]? preSnapTerrainR = transitionMask != 0 ? (float[])terrainRAt.Clone() : null;
        SnapWaterTerrainLod(terrainPos, terrainRAt, n, size, transitionMask, transitionStride);
        for (int i = 0; i < terrainPos.Length; i++)
        {
            if (!wet[i])
                continue;
            var dir = terrainPos[i].LengthSquared() > 1e-8f
                ? SN.Vector3.Normalize(terrainPos[i])
                : SN.Vector3.UnitY;
            if ((int)(uvs[i].X / 8f) >= 7)
            {
                if (preSnapTerrainR != null && MathF.Abs(terrainRAt[i] - preSnapTerrainR[i]) > 1e-3f)
                {
                    float depthAboveBed = MathF.Max(0.15f, waterRAt[i] - preSnapTerrainR[i]);
                    waterRAt[i] = terrainRAt[i] + depthAboveBed;
                    positions[i] = dir * waterRAt[i];
                }
                continue;
            }
            positions[i] = dir * waterRAt[i];
        }

        // Biome classification stops at Ocean/Beach cells. The visible crest is
        // further inland on the interpolated slope (biome height stretch). Walk
        // ocean water along that ramp until terrain actually leaves the sea.
        int sealPasses = vertexSpacing > 8f ? 4 : 7;
        for (int pass = 0; pass < sealPasses; pass++)
        {
            int grown = 0;
            var grow = new bool[n * n];
            for (int iy = 0; iy < n; iy++)
            {
                for (int ix = 0; ix < n; ix++)
                {
                    int idx = iy * n + ix;
                    if (wet[idx]) continue;
                    // Dig pits on dry land stay dry — only grow into cells that were
                    // already below sea before dig deltas.
                    if (undugRAt[idx] >= oceanFillR - 0.02f) continue;
                    if (terrainRAt[idx] >= oceanFillR - 0.02f) continue;

                    bool nearOcean = false;
                    SN.Vector2 neighborUv = default;
                    for (int dy = -1; dy <= 1 && !nearOcean; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int nx = ix + dx, ny = iy + dy;
                            if ((uint)nx >= (uint)n || (uint)ny >= (uint)n) continue;
                            int nidx = ny * n + nx;
                            if (!wet[nidx] || waterRAt[nidx] <= 1e-4f) continue;
                            if ((int)(uvs[nidx].X / 8f) >= 6) continue;
                            nearOcean = true;
                            neighborUv = uvs[nidx];
                            break;
                        }
                    }
                    if (!nearOcean) continue;

                    var dir = terrainPos[idx].LengthSquared() > 1e-8f
                        ? SN.Vector3.Normalize(terrainPos[idx])
                        : SN.Vector3.UnitY;
                    if (PlanetSurfaceUtility.SampleMagmaBowl(_config, dir) > 0.18f)
                        continue;
                    positions[idx] = dir * oceanFillR;
                    waterRAt[idx] = oceanFillR;
                    uvs[idx] = new SN.Vector2(neighborUv.X, MathF.Max(0.35f, neighborUv.Y));
                    grow[idx] = true;
                    grown++;
                }
            }
            for (int i = 0; i < grow.Length; i++)
            {
                if (grow[i])
                    wet[i] = true;
            }
            if (grown == 0)
                break;
        }

        // Guarantee lava fills the whole caldera bowl once any cell seeds it.
        // Ocean seal skips magma bowls, so lava must grow on its own.
        for (int pass = 0; pass < 6; pass++)
        {
            int grown = 0;
            var grow = new bool[n * n];
            for (int iy = 0; iy < n; iy++)
            {
                for (int ix = 0; ix < n; ix++)
                {
                    int idx = iy * n + ix;
                    if (wet[idx]) continue;

                    float neighborLavaR = 0f;
                    SN.Vector2 neighborUv = default;
                    bool nearLava = false;
                    for (int dy = -1; dy <= 1 && !nearLava; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int nx = ix + dx, ny = iy + dy;
                            if ((uint)nx >= (uint)n || (uint)ny >= (uint)n) continue;
                            int nidx = ny * n + nx;
                            if (!wet[nidx] || waterRAt[nidx] <= 1e-4f) continue;
                            if ((int)(uvs[nidx].X / 8f) != 6) continue;
                            nearLava = true;
                            neighborLavaR = waterRAt[nidx];
                            neighborUv = uvs[nidx];
                            break;
                        }
                    }
                    if (!nearLava) continue;

                    var dir = terrainPos[idx].LengthSquared() > 1e-8f
                        ? SN.Vector3.Normalize(terrainPos[idx])
                        : SN.Vector3.UnitY;
                    if (PlanetSurfaceUtility.SampleContinentLand(_config, dir) < 0.55f)
                        continue;
                    if (PlanetSurfaceUtility.SampleMagmaBowl(_config, dir) < 0.04f)
                        continue;
                    if (terrainRAt[idx] >= neighborLavaR - 0.04f)
                        continue;

                    positions[idx] = dir * neighborLavaR;
                    waterRAt[idx] = neighborLavaR;
                    uvs[idx] = new SN.Vector2(neighborUv.X, MathF.Max(0.4f, neighborUv.Y));
                    grow[idx] = true;
                    grown++;
                }
            }
            for (int i = 0; i < grow.Length; i++)
            {
                if (grow[i])
                    wet[i] = true;
            }
            if (grown == 0)
                break;
        }

        // Lava rivers plastered on cliffs / hanging over the sea: keep caldera lakes only.
        // Fine LOD used to require absurd slopes (Max(0.72, 14/spacing)), so orange
        // flecks survived on cliff faces above water — strip those aggressively.
        const float lavaCliffSlope = 0.52f; // rise/run ≈ 27°
        float lavaCoastClear = MathF.Max(6f, vertexSpacing * 1.25f);
        float cellStep = MathF.Max(1f, vertexSpacing);

        void ClearOrOceanizeLava(int idx)
        {
            var dir = terrainPos[idx].LengthSquared() > 1e-8f
                ? SN.Vector3.Normalize(terrainPos[idx])
                : SN.Vector3.UnitY;
            if (undugRAt[idx] < oceanFillR - 0.02f
                && terrainRAt[idx] < oceanFillR - 0.05f
                && PlanetSurfaceUtility.SampleMagmaBowl(_config, dir) <= 0.18f)
            {
                int shoreIdx = ResolveBiomeIndex("Beach");
                positions[idx] = dir * oceanFillR;
                waterRAt[idx] = oceanFillR;
                uvs[idx] = new SN.Vector2(Math.Clamp(shoreIdx, 0, 7), 0.85f);
                wet[idx] = true;
            }
            else
            {
                positions[idx] = terrainPos[idx];
                waterRAt[idx] = 0f;
                uvs[idx] = SN.Vector2.Zero;
                wet[idx] = false;
            }
        }

        for (int iy = 0; iy < n; iy++)
        {
            for (int ix = 0; ix < n; ix++)
            {
                int idx = iy * n + ix;
                if (!wet[idx] || (int)(uvs[idx].X / 8f) != 6)
                    continue;

                var dir = terrainPos[idx].LengthSquared() > 1e-8f
                    ? SN.Vector3.Normalize(terrainPos[idx])
                    : SN.Vector3.UnitY;
                if (PlanetSurfaceUtility.SampleMagmaBowl(_config, dir) >= 0.04f)
                    continue;

                // A lava river is a carved channel. The cliff, coast-neighbor, and
                // isolation tests below are for stray caldera flecks. Applying them
                // to the channel deletes every sloped or chunk-edge sample and leaves
                // one flat corner sitting on the nearby water river.
                if (PlanetSurfaceUtility.LavaRiverSurface(_config, dir, _biomeMap))
                {
                    // Keep the inland channel, including sloped banks. Drop samples
                    // that touch the sea or another water body.
                    bool dropRiver = terrainRAt[idx] <= oceanFillR + lavaCoastClear;
                    for (int dy = -1; dy <= 1 && !dropRiver; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int nx = ix + dx, ny = iy + dy;
                            if ((uint)nx >= (uint)n || (uint)ny >= (uint)n) continue;
                            int nidx = ny * n + nx;
                            if (terrainRAt[nidx] <= oceanFillR + lavaCoastClear)
                                dropRiver = true;
                            if (!wet[nidx] || waterRAt[nidx] <= 1e-4f) continue;
                            if ((int)(uvs[nidx].X / 8f) != 6)
                                dropRiver = true;
                        }
                    }
                    if (dropRiver)
                        ClearOrOceanizeLava(idx);
                    continue;
                }

                bool drop = terrainRAt[idx] <= oceanFillR + lavaCoastClear;
                float maxDh = 0f;
                int lavaN = 0;
                for (int dy = -1; dy <= 1 && !drop; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = ix + dx, ny = iy + dy;
                        if ((uint)nx >= (uint)n || (uint)ny >= (uint)n) continue;
                        int nidx = ny * n + nx;
                        maxDh = MathF.Max(maxDh, MathF.Abs(terrainRAt[nidx] - terrainRAt[idx]));
                        // Cliff above a coastal shelf / sea — even if THIS cell is high.
                        if (terrainRAt[nidx] <= oceanFillR + lavaCoastClear)
                            drop = true;
                        if (!wet[nidx] || waterRAt[nidx] <= 1e-4f) continue;
                        int npid = (int)(uvs[nidx].X / 8f);
                        if (npid == 6) lavaN++;
                        else
                            drop = true; // shares a cell edge/corner with ocean/river
                    }
                }
                if (!drop && maxDh / cellStep > lavaCliffSlope)
                    drop = true;
                // Completely isolated lava samples → tiny orange cliff triangles.
                // (Require zero lava neighbors so chunk borders don't chew real rivers.)
                if (!drop && lavaN == 0)
                    drop = true;

                if (drop)
                    ClearOrOceanizeLava(idx);
            }
        }

        // Second pass: stripping neighbors creates new orphans — sweep again.
        for (int iy = 0; iy < n; iy++)
        {
            for (int ix = 0; ix < n; ix++)
            {
                int idx = iy * n + ix;
                if (!wet[idx] || (int)(uvs[idx].X / 8f) != 6)
                    continue;
                var dir = terrainPos[idx].LengthSquared() > 1e-8f
                    ? SN.Vector3.Normalize(terrainPos[idx])
                    : SN.Vector3.UnitY;
                if (PlanetSurfaceUtility.SampleMagmaBowl(_config, dir) >= 0.04f)
                    continue;
                if (PlanetSurfaceUtility.LavaRiverSurface(_config, dir, _biomeMap))
                    continue;

                int lavaN = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = ix + dx, ny = iy + dy;
                        if ((uint)nx >= (uint)n || (uint)ny >= (uint)n) continue;
                        int nidx = ny * n + nx;
                        if (wet[nidx] && (int)(uvs[nidx].X / 8f) == 6)
                            lavaN++;
                    }
                }
                if (lavaN == 0)
                    ClearOrOceanizeLava(idx);
            }
        }

        var data = new TransvoxelMeshData();

        int AddVert(SN.Vector3 pos, SN.Vector2 uv)
        {
            int i = data.Positions.Count;
            data.Positions.Add(pos);
            var nrm = pos.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(pos) : SN.Vector3.UnitY;
            data.Normals.Add(nrm);
            data.UVs.Add(uv);
            return i;
        }

        var remap = new int[n * n];
        Array.Fill(remap, -1);
        for (int i = 0; i < positions.Length; i++)
        {
            if (!wet[i]) continue;
            remap[i] = AddVert(positions[i], uvs[i]);
        }

        if (data.Positions.Count == 0)
            return null;

        var dryOceanRemap = new int[n * n];
        Array.Fill(dryOceanRemap, -1);

        int GetQuadCornerVert(int idx, float wr, SN.Vector2 baseUv)
        {
            if (wet[idx]) return remap[idx];
            bool isOceanR = MathF.Abs(wr - oceanFillR) < 1e-3f;
            if (isOceanR && dryOceanRemap[idx] >= 0)
                return dryOceanRemap[idx];
            var p = terrainPos[idx];
            var dir = p.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(p) : SN.Vector3.UnitY;
            var uv = baseUv;
            uv.Y = MathF.Max(0.35f, uv.Y * 0.75f);
            int vIdx = AddVert(dir * wr, uv);
            if (isOceanR)
                dryOceanRemap[idx] = vIdx;
            return vIdx;
        }

        // Place the shore on the visible terrain-edge / sea-sphere intersection.
        // Direction-lerp onto the sphere misses the stretched biome ramp, so
        // water corners sat off the crest the player sees.
        int ShoreEdgeVert(int wetIdx, int dryIdx)
        {
            float wr = waterRAt[wetIdx] > 1e-4f ? waterRAt[wetIdx] : oceanFillR;
            var pW = terrainPos[wetIdx];
            var pD = terrainPos[dryIdx];
            if (pW.LengthSquared() < 1e-8f) pW = positions[wetIdx];
            if (pD.LengthSquared() < 1e-8f) pD = positions[dryIdx];
            float trW = terrainRAt[wetIdx];
            float trD = terrainRAt[dryIdx];
            bool riverEdge = (int)(uvs[wetIdx].X / 8f) >= 7;

            float t;
            bool lavaEdge = (int)(uvs[wetIdx].X / 8f) == 6;
            if (!TryTerrainEdgeSeaT(pW, pD, wr, trW, trD, out t))
            {
                var dirD = pD.LengthSquared() > 1e-8f
                    ? SN.Vector3.Normalize(pD)
                    : SN.Vector3.Normalize(pW);
                if (trD < wr - 0.02f && !riverEdge && !lavaEdge
                    && PlanetSurfaceUtility.IsOceanBasinColumn(_config, dirD))
                {
                    var uvFill = uvs[wetIdx];
                    uvFill.Y = MathF.Max(0.35f, uvFill.Y * 0.8f);
                    return AddVert(dirD * wr, uvFill);
                }
                t = lavaEdge ? 0.12f : (riverEdge ? 0.22f : 0.12f);
            }
            if (riverEdge)
                // Rivers are narrow marching-squares ribbons. Extending an edge to
                // 55–92% of a coarse cell turned isolated wet samples into the huge
                // white strips seen across the planet.
                t = Math.Clamp(t, 0.08f, 0.38f);
            else if (lavaEdge)
                t = Math.Clamp(t, 0.04f, 0.22f);
            else if (trD > wr + 0.02f)
                // Extend the water sheet to the dry corner at sea radius so it tucks cleanly
                // into steep cliffs and beaches; the opaque terrain depth-clips it at the exact
                // intersection with zero gap (even under wave displacement).
                t = 1f;

            float shoreR = wr;
            if (riverEdge && trD < wr)
                // Downhill dry neighbor below the water level: hug the ground instead of
                // cantilevering a sharp blue fin out into thin air off the hillside.
                shoreR = MathF.Min(wr, trW + (trD - trW) * t + 0.02f);

            var shorePos = ProjectToRadius(SN.Vector3.Lerp(pW, pD, t), shoreR);
            var uv = uvs[wetIdx];
            uv.Y = MathF.Max(0.35f, uv.Y * 0.75f);
            return AddVert(shorePos, uv);
        }

        bool LavaRiverCorner(SN.Vector3 pos)
        {
            if (pos.LengthSquared() < 1e-8f)
                return false;
            var dir = SN.Vector3.Normalize(pos);
            return PlanetSurfaceUtility.LavaRiverSurface(_config, dir, _biomeMap);
        }

        // Wind every tri so its face points outward (seam was flipping "up" on mixed cells).
        void AddTriIds(int ia, int ib, int ic)
        {
            if (ia < 0 || ib < 0 || ic < 0) return;
            // Never bridge lava into ocean/river — that yields the orange/blue cliff wedges.
            int ka = (int)(data.UVs[ia].X / 8f);
            int kb = (int)(data.UVs[ib].X / 8f);
            int kc = (int)(data.UVs[ic].X / 8f);
            bool lavaA = ka == 6, lavaB = kb == 6, lavaC = kc == 6;
            if (lavaA != lavaB || lavaA != lavaC)
                return;

            var pa = data.Positions[ia];
            var pb = data.Positions[ib];
            var pc = data.Positions[ic];
            float ra = pa.Length(), rb = pb.Length(), rc = pc.Length();
            float span = MathF.Max(ra, MathF.Max(rb, rc)) - MathF.Min(ra, MathF.Min(rb, rc));
            // Caldera lava stays nearly flat. Lava rivers follow a downhill bed, so
            // they use the same span allowance as water rivers. The old flat cull
            // dropped every sloped channel face and left a single corner.
            // Shore vertices are slid toward the bank, so requiring every corner
            // to stay inside the channel culled the ribbon and left shoreline scraps.
            var lavaMid = (pa + pb + pc) * (1f / 3f);
            bool lavaRiverFace = lavaA
                && (LavaRiverCorner(lavaMid)
                    || LavaRiverCorner(pa)
                    || LavaRiverCorner(pb)
                    || LavaRiverCorner(pc));
            float faceMax = lavaA && !lavaRiverFace
                ? MathF.Max(10f, vertexSpacing * 2.5f)
                : maxSpan;
            if (span > faceMax) return;
            // Cull near-vertical spikes/walls on rivers and lava (a channel lies on the bed,
            // never standing vertically like a fence on a hillside).
            bool riverFace = ka >= 7 && kb >= 7 && kc >= 7;
            if (riverFace && span > MathF.Max(1.6f, vertexSpacing * 1.15f))
            {
                var faceN = SN.Vector3.Cross(pb - pa, pc - pa);
                if (faceN.LengthSquared() > 1e-8f)
                {
                    faceN = SN.Vector3.Normalize(faceN);
                    var radial = pa.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(pa) : SN.Vector3.UnitY;
                    if (MathF.Abs(SN.Vector3.Dot(faceN, radial)) < 0.32f)
                        return;
                }
            }
            // Cull near-vertical lava faces only (ocean still needs steep coastal ramps).
            if (lavaA)
            {
                float ab = (pb - pa).Length();
                float ac = (pc - pa).Length();
                float bc = (pc - pb).Length();
                float footprint = MathF.Max(ab, MathF.Max(ac, bc));
                float steep = lavaRiverFace ? 1.85f : 0.9f;
                float floor = lavaRiverFace ? 0f : faceMax * 0.35f;
                if (span > MathF.Max(floor, footprint * steep))
                    return;
                // A channel lies on the bed, so its face points outward. A slab
                // stuck on a cliff beside the water points sideways.
                var faceN = SN.Vector3.Cross(pb - pa, pc - pa);
                if (faceN.LengthSquared() > 1e-8f)
                {
                    faceN = SN.Vector3.Normalize(faceN);
                    var radial = pa.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(pa) : SN.Vector3.UnitY;
                    if (MathF.Abs(SN.Vector3.Dot(faceN, radial)) < 0.38f)
                        return;
                }
            }
            var nrm = SN.Vector3.Cross(pb - pa, pc - pa);
            if (SN.Vector3.Dot(nrm, pa) < 0f)
                (ib, ic) = (ic, ib);
            data.Indices.Add(ia);
            data.Indices.Add(ib);
            data.Indices.Add(ic);
        }

        for (int iy = 0; iy < size; iy++)
        {
            for (int ix = 0; ix < size; ix++)
            {
                int a = iy * n + ix;
                int b = a + 1;
                int c = a + n;
                int d = c + 1;
                int mask = (wet[a] ? 1 : 0) | (wet[b] ? 2 : 0) | (wet[c] ? 4 : 0) | (wet[d] ? 8 : 0);
                if (mask == 0) continue;

                if (mask == 15)
                {
                    AddTriIds(remap[a], remap[b], remap[c]);
                    AddTriIds(remap[b], remap[d], remap[c]);
                    continue;
                }

                // For ocean/lake/pond/lava shoreline cells, emit the full 4-corner quad at water
                // radius instead of marching-squares corner cutoffs. On 1-wet-corner cells,
                // marching squares skips the opposite dry corner (leaving triangular notches
                // against diagonal cliffs or turning circular caldera lava lakes into diamonds).
                // Dry corners above the surface are cleanly depth-clipped by the opaque terrain
                // mesh at the exact cliff/crater-wall intersection.
                bool hasRiver = false;
                bool hasLava = false;
                bool hasOtherWater = false;
                float wrSum = 0f;
                int wetCount = 0;
                SN.Vector2 wetUv = default;

                void InspectWetCorner(int idx)
                {
                    if (!wet[idx]) return;
                    int pid = (int)(uvs[idx].X / 8f);
                    if (pid == 7) hasRiver = true;
                    else if (pid == 6) hasLava = true;
                    else hasOtherWater = true;
                    wrSum += waterRAt[idx] > 1e-4f ? waterRAt[idx] : oceanFillR;
                    if (wetCount == 0) wetUv = uvs[idx];
                    wetCount++;
                }

                InspectWetCorner(a);
                InspectWetCorner(b);
                InspectWetCorner(c);
                InspectWetCorner(d);

                // Mixed lava + ocean/river in one cell: never average radii into one quad.
                // Fall through to marching squares; AddTriIds drops cross-kind faces.
                if (wetCount > 0 && !(hasLava && (hasOtherWater || hasRiver)))
                {
                    float cellWr = wrSum / wetCount;
                    bool DryCornerSafe(int idx)
                    {
                        if (wet[idx]) return true;
                        // Above water/lava/river: buried inside opaque terrain and depth-clipped cleanly.
                        if (terrainRAt[idx] >= cellWr - 0.02f) return true;
                        if (hasLava || hasRiver) return false;
                        // Naturally submerged coastal shelf (not a player-dug pit or magma bowl).
                        if (undugRAt[idx] < cellWr - 0.02f)
                        {
                            var p = terrainPos[idx];
                            var dir = p.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(p) : SN.Vector3.UnitY;
                            if (PlanetSurfaceUtility.SampleMagmaBowl(_config, dir) <= 0.18f)
                                return true;
                        }
                        return false;
                    }

                    if (DryCornerSafe(a) && DryCornerSafe(b) && DryCornerSafe(c) && DryCornerSafe(d))
                    {
                        int ia = GetQuadCornerVert(a, cellWr, wetUv);
                        int ib = GetQuadCornerVert(b, cellWr, wetUv);
                        int ic = GetQuadCornerVert(c, cellWr, wetUv);
                        int id = GetQuadCornerVert(d, cellWr, wetUv);
                        AddTriIds(ia, ib, ic);
                        AddTriIds(ib, id, ic);
                        continue;
                    }
                }

                var poly = new int[8];
                int pc = 0;
                if (wet[a]) poly[pc++] = remap[a];
                if (wet[a] != wet[b])
                    poly[pc++] = ShoreEdgeVert(wet[a] ? a : b, wet[a] ? b : a);
                if (wet[b]) poly[pc++] = remap[b];
                if (wet[b] != wet[d])
                    poly[pc++] = ShoreEdgeVert(wet[b] ? b : d, wet[b] ? d : b);
                if (wet[d]) poly[pc++] = remap[d];
                if (wet[d] != wet[c])
                    poly[pc++] = ShoreEdgeVert(wet[d] ? d : c, wet[d] ? c : d);
                if (wet[c]) poly[pc++] = remap[c];
                if (wet[c] != wet[a])
                    poly[pc++] = ShoreEdgeVert(wet[c] ? c : a, wet[c] ? a : c);

                if (pc < 3) continue;
                for (int t = 1; t < pc - 1; t++)
                    AddTriIds(poly[0], poly[t], poly[t + 1]);
            }
        }

        return data.Indices.Count >= 3 ? data : null;
    }

    public TransvoxelMeshData Remesh(VoxelChunk chunk, byte transitionMask)
    {
        TransvoxelMesher.EnableTransitionCells = _config.EnableTransvoxelTransitions;
        var mesh = TransvoxelMesher.GenerateMesh(chunk, transitionMask);
        ApplyBiomeBlends(mesh);
        mesh.RecalculateNormals();
        return mesh;
    }

    /// <summary>
    /// Drop vertices no triangle references (after <see cref="StripShellSkin"/>) and
    /// remap the index list. Keeps per-vertex work proportional to what is drawn.
    /// </summary>
    static void CompactUnreferencedVertices(TransvoxelMeshData mesh)
    {
        int vertCount = mesh.Positions.Count;
        if (vertCount == 0)
            return;
        if (mesh.Indices.Count == 0)
        {
            mesh.Positions.Clear();
            mesh.Normals.Clear();
            mesh.UVs.Clear();
            mesh.BlendIndices.Clear();
            mesh.BlendWeights.Clear();
            return;
        }

        var remap = new int[vertCount];
        Array.Fill(remap, -1);
        int kept = 0;
        var idx = mesh.Indices;
        for (int i = 0; i < idx.Count; i++)
        {
            int v = idx[i];
            if ((uint)v >= (uint)vertCount)
                continue;
            if (remap[v] < 0)
                remap[v] = kept++;
        }
        if (kept == vertCount)
            return;

        var pos = new List<SN.Vector3>(kept);
        var nrm = new List<SN.Vector3>(kept);
        var uv = new List<SN.Vector2>(kept);
        var bi = new List<SN.Vector4>(kept);
        var bw = new List<SN.Vector4>(kept);
        for (int i = 0; i < kept; i++)
        {
            pos.Add(default); nrm.Add(default); uv.Add(default); bi.Add(default); bw.Add(default);
        }
        bool hasN = mesh.Normals.Count == vertCount;
        bool hasUv = mesh.UVs.Count == vertCount;
        bool hasBi = mesh.BlendIndices.Count == vertCount;
        bool hasBw = mesh.BlendWeights.Count == vertCount;
        for (int v = 0; v < vertCount; v++)
        {
            int to = remap[v];
            if (to < 0) continue;
            pos[to] = mesh.Positions[v];
            if (hasN) nrm[to] = mesh.Normals[v];
            if (hasUv) uv[to] = mesh.UVs[v];
            if (hasBi) bi[to] = mesh.BlendIndices[v];
            if (hasBw) bw[to] = mesh.BlendWeights[v];
        }
        for (int i = 0; i < idx.Count; i++)
        {
            int v = idx[i];
            idx[i] = (uint)v < (uint)vertCount ? remap[v] : 0;
        }
        mesh.Positions = pos;
        mesh.Normals = hasN ? nrm : new List<SN.Vector3>();
        mesh.UVs = hasUv ? uv : new List<SN.Vector2>();
        mesh.BlendIndices = hasBi ? bi : new List<SN.Vector4>();
        mesh.BlendWeights = hasBw ? bw : new List<SN.Vector4>();
    }

    void ApplyBiomeBlends(TransvoxelMeshData data)
    {
        if (data.Positions.Count == 0)
            return;
        // Cave walls share columns: neighbouring verts (within ~1.5 m of arc) get
        // the same biome lookup instead of a full classifier call each.
        float cellArc = 1.5f / MathF.Max(1f, _config.Radius);
        var cache = new Dictionary<(int, int, int, int), (SN.Vector4 idx, SN.Vector4 wt)>(256);
        for (int i = 0; i < data.Positions.Count; i++)
        {
            var p = data.Positions[i];
            float len = p.Length();
            var dir = len > 1e-8f ? p / len : SN.Vector3.UnitY;
            float alt = _biomeMap.NormalizeAltitude(len - _config.Radius);
            var key = ((int)MathF.Floor(dir.X / cellArc), (int)MathF.Floor(dir.Y / cellArc),
                       (int)MathF.Floor(dir.Z / cellArc), (int)MathF.Floor(alt * 32f));
            if (!cache.TryGetValue(key, out var cached))
            {
                var blends = _biomeMap.GetBiomes(dir, alt);
                var blendIdx = SN.Vector4.Zero;
                var blendWt = SN.Vector4.Zero;
                for (int b = 0; b < blends.Length && b < 4; b++)
                {
                    float idx = blends[b].Biome.BiomeIndex;
                    float w = blends[b].Weight;
                    switch (b)
                    {
                        case 0: blendIdx.X = idx; blendWt.X = w; break;
                        case 1: blendIdx.Y = idx; blendWt.Y = w; break;
                        case 2: blendIdx.Z = idx; blendWt.Z = w; break;
                        case 3: blendIdx.W = idx; blendWt.W = w; break;
                    }
                }
                if (blendWt.X + blendWt.Y + blendWt.Z + blendWt.W < 1e-4f)
                {
                    blendIdx.X = 0;
                    blendWt.X = 1f;
                }
                // Shore sand / volcanic rock only matter where the cave mesh meets the
                // shell (mouth rims). Deep walls never show beach, and the shore stack
                // (water table, river banks, lava, volcano match) was most of the
                // post-mesh cost of every cave chunk.
                if (_sampler.SampleMeshSurfaceRadius(dir) - len < 2f)
                    ApplyShoreSand(dir, len, ref blendIdx, ref blendWt);
                cached = (blendIdx, blendWt);
                cache[key] = cached;
            }
            var bIdx = cached.idx;
            var bWt = cached.wt;
            if (i < data.BlendIndices.Count) data.BlendIndices[i] = bIdx;
            else data.BlendIndices.Add(bIdx);
            if (i < data.BlendWeights.Count) data.BlendWeights[i] = bWt;
            else data.BlendWeights.Add(bWt);
        }
    }

    /// <summary>
    /// Largest voxel cell (m) that still gets a crust-cave mesh. Shared by the
    /// generator and the chunk manager's "shell without caves" rebuild pass so the
    /// two never disagree (which would rebuild the same leaf forever).
    /// </summary>
    public static float CaveCellLimit(PlanetConfig config)
    {
        if (config.CameraIsFarFromPlanet)
            return 0f;
        float maxCell = MathF.Max(8f, config.VolumetricMaxCellSize);
        // Above the surface (both Play and Edit): a 25–50 m cell chunk's caves sit under
        // tens of metres of rock and are never seen, yet each one cost seconds of density
        // sampling and skin stripping across the entire globe.
        if (!config.CameraBelowCrust)
            maxCell = MathF.Min(maxCell, 7f);
        return maxCell;
    }

    bool ShouldGenerateCrustCaves(int face, float u0, float v0, float u1, float v1, int resolution)
    {
        if (!_config.EnableCaves)
            return false;
        float cell = EstimateCell(face, u0, v0, u1, v1, resolution);
        float maxCell = CaveCellLimit(_config);
        if (cell > maxCell)
            return false;

        // Always generate near-camera fine caves when enabled; also when cave digs overlap.
        if (_editStore != null && (_editStore.SphereEditCount > 0 || _editStore.BakedCellCount > 0))
        {
            var dir = CubeSphereMath.FaceUVToDirection(face, (u0 + u1) * 0.5f, (v0 + v1) * 0.5f);
            float leafR = MathF.Max(EstimateCell(face, u0, v0, u1, v1, 1) * 0.75f, _config.Radius * 0.01f);
            if (_editStore.OverlapsSphere(dir * _config.Radius, leafR + _editStore.MaxRadius + 8f))
                return true;
        }

        return true;
    }

    PlanetChunkBuildResult GenerateCrustCave(
        int face, float u0, float v0, float u1, float v1, int lodLevel, byte transitionMask)
    {
        DensityGenerator.ComputeInteriorBounds(_config, _editStore, out float radialMin, out float radialMax);
        int voxelSize = 32;
        float usable = MathF.Max(8f, radialMax - radialMin);
        var chunk = new VoxelChunk(voxelSize);
        long tc0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _densityGen.Generate(
            chunk,
            face,
            u0,
            v0,
            u1,
            v1,
            lodLevel,
            _editStore,
            _sampler,
            radialMin,
            usable);
        long tc1 = System.Diagnostics.Stopwatch.GetTimestamp();
        // Dig deltas are already folded into SampleDensity / CrustCaveSampler.
        // Mesh first, then strip the surface skin and drop its vertices, and only
        // then classify biomes. Blending every raw Transvoxel vertex (most of them
        // the skin that is thrown away) was ~20 s per root chunk.
        TransvoxelMesher.EnableTransitionCells = _config.EnableTransvoxelTransitions;
        var mesh = TransvoxelMesher.GenerateMesh(chunk, transitionMask);
        long tc2 = System.Diagnostics.Stopwatch.GetTimestamp();
        StripShellSkin(mesh, chunk);
        CompactUnreferencedVertices(mesh);
        ApplyBiomeBlends(mesh);
        mesh.RecalculateNormals();
        long tc3 = System.Diagnostics.Stopwatch.GetTimestamp();
        System.Threading.Interlocked.Add(ref PhaseCaveDensityMs, (long)System.Diagnostics.Stopwatch.GetElapsedTime(tc0, tc1).TotalMilliseconds);
        System.Threading.Interlocked.Add(ref PhaseCaveRemeshMs, (long)System.Diagnostics.Stopwatch.GetElapsedTime(tc1, tc2).TotalMilliseconds);
        System.Threading.Interlocked.Add(ref PhaseCaveStripMs, (long)System.Diagnostics.Stopwatch.GetElapsedTime(tc2, tc3).TotalMilliseconds);
        return new PlanetChunkBuildResult(mesh, chunk);
    }

    // Cumulative per-phase generation time (ms) across all threads. Diagnostic;
    // PlanetChunkManager reads and resets these for its periodic summary.
    public static long PhaseWaterMs, PhaseShellMs, PhaseCaveDensityMs, PhaseCaveRemeshMs, PhaseCaveStripMs;

    public static string TakePhaseSummary()
    {
        long w = System.Threading.Interlocked.Exchange(ref PhaseWaterMs, 0);
        long s = System.Threading.Interlocked.Exchange(ref PhaseShellMs, 0);
        long d = System.Threading.Interlocked.Exchange(ref PhaseCaveDensityMs, 0);
        long r = System.Threading.Interlocked.Exchange(ref PhaseCaveRemeshMs, 0);
        long k = System.Threading.Interlocked.Exchange(ref PhaseCaveStripMs, 0);
        return $"water={w} shell={s} caveDensity={d} caveRemesh={r} caveStrip={k} memo[{ColumnSampleStats.Take()}]";
    }

    /// <summary>
    /// The cave voxel band reaches above the surface, so Transvoxel also emits a
    /// coarse copy of the ground skin. Drawn with the shell that copy z-fights
    /// (hatched stripes) and pokes through as black polygons. Keep only the
    /// geometry under the shell: tunnel walls, roofs and floors.
    /// </summary>
    void StripShellSkin(TransvoxelMeshData mesh, VoxelChunk? chunk = null)
    {
        if (mesh.IsEmpty || mesh.Indices.Count < 3 || _sampler == null)
            return;

        var pos = mesh.Positions;
        var idx = mesh.Indices;
        var kept = new List<int>(idx.Count);
        // Per-vertex grid-space gradients are only valid straight out of the mesher.
        List<SN.Vector3>? gradNormals = chunk != null && mesh.Normals.Count == pos.Count ? mesh.Normals : null;
        float invCell = 1f / MathF.Max(1e-3f, chunk?.CellSize ?? 1f);
        float invCellZ = 1f / MathF.Max(1e-3f, chunk?.CellSizeZ ?? 1f);
        for (int i = 0; i + 2 < idx.Count; i += 3)
        {
            int a = idx[i], b = idx[i + 1], c = idx[i + 2];
            var pa = pos[a]; var pb = pos[b]; var pc = pos[c];
            var mid = (pa + pb + pc) * (1f / 3f);
            float len = mid.Length();
            if (len < 1e-5f)
                continue;
            var dir = mid / len;
            float surface = _sampler.SampleMeshSurfaceRadius(dir);
            float below = surface - len;
            if (below < -0.1f)
                continue; // above the shell: skin only
            if (below < 1.6f)
            {
                // Just under the shell: the skin has air above it; a dug pocket roof
                // has its air below, a mouth wall has it to the side. Drop only the skin.
                // Transvoxel already stored the density gradient per vertex (grid space,
                // pointing into rock, before RecalculateNormals); its radial component
                // is the same test as six density samples per triangle, which was ~40%
                // of a chunk build.
                if (gradNormals != null)
                {
                    float radialIntoRock = (GridGradientRadial(gradNormals[a], invCell, invCellZ)
                        + GridGradientRadial(gradNormals[b], invCell, invCellZ)
                        + GridGradientRadial(gradNormals[c], invCell, invCellZ)) * (1f / 3f);
                    if (-radialIntoRock > 0.55f)
                        continue;
                }
                else
                {
                    var grad = _sampler.SampleDensityGradient(mid, 0.35f);
                    if (SN.Vector3.Dot(grad, dir) > 0.55f)
                        continue;
                }
            }
            kept.Add(a); kept.Add(b); kept.Add(c);
        }

        if (kept.Count == idx.Count)
            return;
        idx.Clear();
        idx.AddRange(kept);
        if (idx.Count == 0)
        {
            mesh.Positions.Clear();
            mesh.Normals.Clear();
            mesh.UVs.Clear();
            mesh.BlendIndices.Clear();
            mesh.BlendWeights.Clear();
        }
    }

    /// <summary>
    /// Radial (grid Z) component of a mesher vertex normal after undoing the grid's
    /// lateral/radial cell anisotropy. Negative means the rock is below (a skin).
    /// </summary>
    static float GridGradientRadial(SN.Vector3 gridNormal, float invCell, float invCellZ)
    {
        var g = new SN.Vector3(gridNormal.X * invCell, gridNormal.Y * invCell, gridNormal.Z * invCellZ);
        float len = g.Length();
        return len > 1e-8f ? g.Z / len : 0f;
    }

    // Shell punching for caves is retired. Cave verts under a cliff sit a few
    // metres inside the shell, so treating them as "mouths" deleted hillside
    // triangles and opened sky slits. Dig tools open small entrances instead.

    static void SnapWaterTerrainLod(
        SN.Vector3[] terrainPos, float[] terrainRAt,
        int n, int size, byte mask, int stridePacked)
    {
        if (mask == 0 || size < 2) return;

        void SnapCol(int ix, int stride)
        {
            if (stride < 2) stride = 2;
            for (int iy = 1; iy < size; iy++)
            {
                if (iy % stride == 0) continue;
                int y0 = (iy / stride) * stride;
                int y1 = Math.Min(size, y0 + stride);
                float t = (iy - y0) / (float)(y1 - y0);
                int i = iy * n + ix;
                var p = SN.Vector3.Lerp(terrainPos[y0 * n + ix], terrainPos[y1 * n + ix], t);
                terrainPos[i] = p;
                terrainRAt[i] = p.Length();
            }
        }

        void SnapRow(int iy, int stride)
        {
            if (stride < 2) stride = 2;
            for (int ix = 1; ix < size; ix++)
            {
                if (ix % stride == 0) continue;
                int x0 = (ix / stride) * stride;
                int x1 = Math.Min(size, x0 + stride);
                float t = (ix - x0) / (float)(x1 - x0);
                int i = iy * n + ix;
                var p = SN.Vector3.Lerp(terrainPos[iy * n + x0], terrainPos[iy * n + x1], t);
                terrainPos[i] = p;
                terrainRAt[i] = p.Length();
            }
        }

        if ((mask & 1) != 0) SnapCol(0, (stridePacked >> 0) & 0xFF);
        if ((mask & 2) != 0) SnapCol(size, (stridePacked >> 8) & 0xFF);
        if ((mask & 4) != 0) SnapRow(0, (stridePacked >> 16) & 0xFF);
        if ((mask & 8) != 0) SnapRow(size, (stridePacked >> 24) & 0xFF);
    }

    static bool TryTerrainEdgeSeaT(
        SN.Vector3 pW, SN.Vector3 pD, float wr, float trW, float trD, out float t)
    {
        var d = pD - pW;
        float a = SN.Vector3.Dot(d, d);
        if (a > 1e-10f)
        {
            float b = 2f * SN.Vector3.Dot(pW, d);
            float c = SN.Vector3.Dot(pW, pW) - wr * wr;
            float disc = b * b - 4f * a * c;
            if (disc >= 0f)
            {
                float s = MathF.Sqrt(disc);
                float inv = 0.5f / a;
                float t0 = (-b - s) * inv;
                float t1 = (-b + s) * inv;
                bool t0ok = t0 >= 0f && t0 <= 1f;
                bool t1ok = t1 >= 0f && t1 <= 1f;
                if (t0ok || t1ok)
                {
                    if (t0ok && t1ok)
                        t = trW <= trD ? MathF.Max(t0, t1) : MathF.Min(t0, t1);
                    else
                        t = t0ok ? t0 : t1;
                    t = Math.Clamp(t, 0.04f, 0.96f);
                    return true;
                }
            }
        }

        float denom = trD - trW;
        if (MathF.Abs(denom) < 1e-5f)
        {
            t = 0.7f;
            return trW < wr && trD > wr;
        }
        t = (wr - trW) / denom;
        if (t < 0f || t > 1f)
            return false;
        t = Math.Clamp(t, 0.04f, 0.96f);
        return true;
    }

    static SN.Vector3 ProjectToRadius(SN.Vector3 p, float radius)
    {
        float len = p.Length();
        if (len < 1e-8f)
            return SN.Vector3.UnitY * radius;
        return p * (radius / len);
    }

    float EstimateCell(int face, float u0, float v0, float u1, float v1, int resolution)
    {
        int size = Math.Max(1, resolution);
        var a = CubeSphereMath.FaceUVToDirection(face, u0, v0) * _config.Radius;
        var b = CubeSphereMath.FaceUVToDirection(face, u1, v0) * _config.Radius;
        var c = CubeSphereMath.FaceUVToDirection(face, u0, v1) * _config.Radius;
        float sizeU = SN.Vector3.Distance(a, b);
        float sizeV = SN.Vector3.Distance(a, c);
        return Math.Max(sizeU, sizeV) / size;
    }

    TransvoxelMeshData GenerateShell(int face, float u0, float v0, float u1, float v1, int resolution, byte transitionMask, int transitionStride)
    {
        var data = new TransvoxelMeshData();
        int n = resolution + 1;
        int size = Math.Max(1, resolution);
        float vertexSpacing = EstimateCell(face, u0, v0, u1, v1, resolution);

        for (int iy = 0; iy < n; iy++)
        {
            float vt = (float)iy / size;
            float v = v0 + vt * (v1 - v0);
            if (iy == 0) v = v0;
            else if (iy == size) v = v1;
            if (v0 <= 0f && iy == 0) v = 0f;
            if (v1 >= 1f && iy == size) v = 1f;
            for (int ix = 0; ix < n; ix++)
            {
                float ut = (float)ix / size;
                float u = u0 + ut * (u1 - u0);
                if (ix == 0) u = u0;
                else if (ix == size) u = u1;
                if (u0 <= 0f && ix == 0) u = 0f;
                if (u1 >= 1f && ix == size) u = 1f;

                var sphereDir = CubeSphereMath.FaceUVToDirection(face, u, v);
                // Cubemap + digs, no live river carve — matches the sculpt preview
                // so remesh cannot snap craters back to the biome-graph height.
                float surfaceR = _sampler.SampleMeshSurfaceRadius(sphereDir, vertexSpacing);
                float alt = _biomeMap.NormalizeAltitude(surfaceR - _config.Radius);
                var blends = _biomeMap.GetBiomes(sphereDir, alt);
                var pos = sphereDir * surfaceR;

                var blendIdx = new SN.Vector4(0, 0, 0, 0);
                var blendWt = new SN.Vector4(0, 0, 0, 0);
                for (int b = 0; b < blends.Length && b < 4; b++)
                {
                    float idx = blends[b].Biome.BiomeIndex;
                    float w = blends[b].Weight;
                    switch (b)
                    {
                        case 0: blendIdx.X = idx; blendWt.X = w; break;
                        case 1: blendIdx.Y = idx; blendWt.Y = w; break;
                        case 2: blendIdx.Z = idx; blendWt.Z = w; break;
                        case 3: blendIdx.W = idx; blendWt.W = w; break;
                    }
                }
                if (blendWt.X + blendWt.Y + blendWt.Z + blendWt.W < 1e-4f)
                {
                    blendIdx.X = 0;
                    blendWt.X = 1f;
                }
                ApplyShoreSand(sphereDir, surfaceR, ref blendIdx, ref blendWt);

                data.Positions.Add(pos);
                data.Normals.Add(sphereDir);
                data.UVs.Add(new SN.Vector2(u, v));
                data.BlendIndices.Add(blendIdx);
                data.BlendWeights.Add(blendWt);
            }
        }

        // Grid cross-product normals track steep ridges; fixed sphere eps was too radial
        // on coarse cells and made the terrain shader treat cliffs as flat (streaking).
        for (int iy = 0; iy < n; iy++)
        {
            int iyD = Math.Max(0, iy - 1);
            int iyU = Math.Min(size, iy + 1);
            for (int ix = 0; ix < n; ix++)
            {
                int ixL = Math.Max(0, ix - 1);
                int ixR = Math.Min(size, ix + 1);
                int i = iy * n + ix;
                var dU = data.Positions[iy * n + ixR] - data.Positions[iy * n + ixL];
                var dV = data.Positions[iyU * n + ix] - data.Positions[iyD * n + ix];
                var nn = SN.Vector3.Cross(dU, dV);
                float len = nn.Length();
                if (len < 1e-8f)
                    continue;
                nn /= len;
                var radial = data.Positions[i];
                if (radial.LengthSquared() > 1e-8f && SN.Vector3.Dot(nn, radial) < 0f)
                    nn = -nn;
                data.Normals[i] = nn;
            }
        }

        bool flip = false;
        if (n >= 2 && data.Positions.Count >= n + 1)
        {
            var pa = data.Positions[0];
            var pb = data.Positions[1];
            var pc = data.Positions[n];
            var nrm = SN.Vector3.Cross(pb - pa, pc - pa);
            var radial = pa.LengthSquared() > 1e-8f ? pa : SN.Vector3.UnitY;
            flip = SN.Vector3.Dot(nrm, radial) < 0f;
        }

        // Quads a little wider than the mouth (one LOD coarser) still open when the
        // mouth touches them, so a LOD swap behind the player cannot seal the tunnel.
        // Coarse orbit shells keep their quads: a 1.7 m mouth must not knock a
        // 20 m hole in the planet seen from far away.
        float shellCell = EstimateCell(face, u0, v0, u1, v1, resolution);
        float mouthPad = MathF.Min(shellCell * 0.45f, 2.5f);
        bool testMouths = _editStore != null && shellCell <= 6f;
        if (testMouths)
        {
            // One overlap test for the leaf; most leaves have no mouth and would
            // otherwise take the store lock once per quad.
            var mid = CubeSphereMath.FaceUVToDirection(face, (u0 + u1) * 0.5f, (v0 + v1) * 0.5f);
            float leafR = shellCell * size * 0.75f + mouthPad + 2f;
            testMouths = _editStore!.OverlapsShellMouth(mid * _config.Radius, leafR + MathF.Abs(_sampler.SampleMeshSurfaceRadius(mid) - _config.Radius));
        }
        for (int iy = 0; iy < size; iy++)
        {
            for (int ix = 0; ix < size; ix++)
            {
                int a = iy * n + ix;
                int b = a + 1;
                int c = a + n;
                int d = c + 1;
                if (testMouths)
                {
                    var mid = (data.Positions[a] + data.Positions[b] + data.Positions[c] + data.Positions[d]) * 0.25f;
                    if (_editStore!.BlocksShell(mid, mouthPad))
                        continue;
                }
                if (flip)
                {
                    data.Indices.Add(a);
                    data.Indices.Add(c);
                    data.Indices.Add(b);
                    data.Indices.Add(b);
                    data.Indices.Add(c);
                    data.Indices.Add(d);
                }
                else
                {
                    data.Indices.Add(a);
                    data.Indices.Add(b);
                    data.Indices.Add(c);
                    data.Indices.Add(b);
                    data.Indices.Add(d);
                    data.Indices.Add(c);
                }
            }
        }

        SnapLodTJunctions(data, n, size, transitionMask, transitionStride);
        // Skirts close the vertical slits between coarse and fine chunks.
        AddInwardSkirts(data, n, size, flip, EstimateCell(face, u0, v0, u1, v1, resolution));
        return data;
    }

    /// <summary>
    /// Coarse neighbors only have even edge verts. Move the extra (odd) verts onto
    /// that edge so T-junctions do not open a crack.
    /// </summary>
    static void SnapLodTJunctions(TransvoxelMeshData data, int n, int size, byte mask, int stridePacked)
    {
        if (mask == 0 || size < 2) return;

        void SnapCol(int ix, int stride)
        {
            if (stride < 2) stride = 2;
            for (int iy = 1; iy < size; iy++)
            {
                if (iy % stride == 0) continue;
                int y0 = (iy / stride) * stride;
                int y1 = Math.Min(size, y0 + stride);
                float t = (iy - y0) / (float)(y1 - y0);
                int i = iy * n + ix;
                int a = y0 * n + ix;
                int b = y1 * n + ix;
                data.Positions[i] = SN.Vector3.Lerp(data.Positions[a], data.Positions[b], t);
                var nn = SN.Vector3.Lerp(data.Normals[a], data.Normals[b], t);
                float len = nn.Length();
                data.Normals[i] = len > 1e-8f ? nn / len : data.Normals[i];
            }
        }

        void SnapRow(int iy, int stride)
        {
            if (stride < 2) stride = 2;
            for (int ix = 1; ix < size; ix++)
            {
                if (ix % stride == 0) continue;
                int x0 = (ix / stride) * stride;
                int x1 = Math.Min(size, x0 + stride);
                float t = (ix - x0) / (float)(x1 - x0);
                int i = iy * n + ix;
                int a = iy * n + x0;
                int b = iy * n + x1;
                data.Positions[i] = SN.Vector3.Lerp(data.Positions[a], data.Positions[b], t);
                var nn = SN.Vector3.Lerp(data.Normals[a], data.Normals[b], t);
                float len = nn.Length();
                data.Normals[i] = len > 1e-8f ? nn / len : data.Normals[i];
            }
        }

        if ((mask & 1) != 0) SnapCol(0, (stridePacked >> 0) & 0xFF);
        if ((mask & 2) != 0) SnapCol(size, (stridePacked >> 8) & 0xFF);
        if ((mask & 4) != 0) SnapRow(0, (stridePacked >> 16) & 0xFF);
        if ((mask & 8) != 0) SnapRow(size, (stridePacked >> 24) & 0xFF);
    }

    /// <summary>
    /// Degenerate walls tucked toward the planet center along each patch edge.
    /// They hide leftover cracks without standing up as world-space fins.
    /// </summary>
    void AddInwardSkirts(TransvoxelMeshData data, int n, int size, bool flip, float cell)
    {
        var left = new int[n];
        var right = new int[n];
        var bottom = new int[n];
        var top = new int[n];
        var leftIn = new int[n];
        var rightIn = new int[n];
        var bottomIn = new int[n];
        var topIn = new int[n];

        for (int i = 0; i < n; i++)
        {
            left[i] = i * n;
            right[i] = i * n + size;
            bottom[i] = i;
            top[i] = size * n + i;
            leftIn[i] = i * n + 1;
            rightIn[i] = i * n + Math.Max(0, size - 1);
            bottomIn[i] = Math.Min(size, 1) * n + i;
            topIn[i] = Math.Max(0, size - 1) * n + i;
        }

        // Measure actual boundary height gradients (both 1-cell and 2-cell steps) so steep
        // mountains, cliffs, and canyons never open cracks across coarse/fine LOD seams.
        float maxEdgeDelta = 0f;
        void MeasureEdge(int[] edge)
        {
            for (int i = 0; i < size; i++)
            {
                float r0 = data.Positions[edge[i]].Length();
                float r1 = data.Positions[edge[i + 1]].Length();
                float d1 = MathF.Abs(r1 - r0);
                if (d1 > maxEdgeDelta) maxEdgeDelta = d1;
                if (i + 2 <= size)
                {
                    float r2 = data.Positions[edge[i + 2]].Length();
                    float d2 = MathF.Abs(r2 - r0);
                    if (d2 > maxEdgeDelta) maxEdgeDelta = d2;
                }
            }
        }
        MeasureEdge(left);
        MeasureEdge(right);
        MeasureEdge(bottom);
        MeasureEdge(top);

        float minSkirt = MathF.Max(6f, cell * 2.25f);
        float adaptiveSkirt = MathF.Max(minSkirt, maxEdgeDelta * 1.85f + 6f);
        float maxSkirt = MathF.Max(48f, MathF.Max(_config.Radius * 0.06f, _config.MaxSurfaceRelief() * 0.35f));
        float skirtLen = Math.Clamp(adaptiveSkirt, 6f, maxSkirt);

        int AddSkirtVert(int src)
        {
            var p = data.Positions[src];
            float r = p.Length();
            var dir = r > 1e-8f ? p / r : SN.Vector3.UnitY;
            data.Positions.Add(dir * MathF.Max(r * 0.5f, r - skirtLen));
            data.Normals.Add(data.Normals[src]);
            data.UVs.Add(data.UVs[src]);
            data.BlendIndices.Add(data.BlendIndices[src]);
            data.BlendWeights.Add(data.BlendWeights[src]);
            return data.Positions.Count - 1;
        }

        // Orient each skirt strip outward away from the patch interior so none of the
        // 4 edges are ever backface-culled regardless of cube-face UV handedness.
        void AddStrip(int[] edge, int[] edgeIn, int[] skirt)
        {
            for (int i = 0; i < size; i++)
            {
                int e0 = edge[i], e1 = edge[i + 1], s0 = skirt[i], s1 = skirt[i + 1];
                var pE0 = data.Positions[e0];
                var pE1 = data.Positions[e1];
                var pS0 = data.Positions[s0];
                var outward = (pE0 - data.Positions[edgeIn[i]]) + (pE1 - data.Positions[edgeIn[i + 1]]);
                var nrm = SN.Vector3.Cross(pE1 - pE0, pS0 - pE0);
                bool reverse = nrm.LengthSquared() > 1e-10f
                    ? SN.Vector3.Dot(nrm, outward) < 0f
                    : flip;

                if (reverse)
                {
                    data.Indices.Add(e0); data.Indices.Add(s0); data.Indices.Add(e1);
                    data.Indices.Add(e1); data.Indices.Add(s0); data.Indices.Add(s1);
                }
                else
                {
                    data.Indices.Add(e0); data.Indices.Add(e1); data.Indices.Add(s0);
                    data.Indices.Add(e1); data.Indices.Add(s1); data.Indices.Add(s0);
                }
            }
        }

        var leftS = new int[n];
        var rightS = new int[n];
        var bottomS = new int[n];
        var topS = new int[n];
        for (int i = 0; i < n; i++)
        {
            leftS[i] = AddSkirtVert(left[i]);
            rightS[i] = AddSkirtVert(right[i]);
            bottomS[i] = AddSkirtVert(bottom[i]);
            topS[i] = AddSkirtVert(top[i]);
        }

        AddStrip(left, leftIn, leftS);
        AddStrip(right, rightIn, rightS);
        AddStrip(bottom, bottomIn, bottomS);
        AddStrip(top, topIn, topS);
    }

    SN.Vector3 EstimateShellNormal(SN.Vector3 sphereDir, float vertexSpacing = 0f)
    {
        const float eps = 0.0025f;
        var t = SN.Vector3.Normalize(SN.Vector3.Cross(sphereDir, MathF.Abs(sphereDir.Y) > 0.9f ? SN.Vector3.UnitX : SN.Vector3.UnitY));
        var b = SN.Vector3.Normalize(SN.Vector3.Cross(sphereDir, t));
        var d0 = SN.Vector3.Normalize(sphereDir);
        var dT = SN.Vector3.Normalize(sphereDir + t * eps);
        var dB = SN.Vector3.Normalize(sphereDir + b * eps);
        float r0 = _sampler.SampleMeshSurfaceRadius(d0);
        float rT = _sampler.SampleMeshSurfaceRadius(dT);
        float rB = _sampler.SampleMeshSurfaceRadius(dB);
        var p0 = d0 * r0;
        var pT = dT * rT;
        var pB = dB * rB;
        var n = SN.Vector3.Cross(pT - p0, pB - p0);
        float len = n.Length();
        if (len < 1e-8f)
            return sphereDir;
        n /= len;
        if (SN.Vector3.Dot(n, sphereDir) < 0f)
            n = -n;
        return n;
    }

    void ApplyShoreSand(SN.Vector3 sphereDir, float terrainRadius, ref SN.Vector4 blendIdx, ref SN.Vector4 blendWt)
    {
        // Paint volcanic basalt rock across stratovolcano cones and caldera walls so
        // grass/forest biomes never bleed up the volcano slopes or inside the crater.
        if (_config.Volcanoes is { Length: > 0 })
        {
            float volcRock = PlanetSurfaceUtility.SampleVolcanoRockMask(_config, sphereDir);
            if (volcRock > 0.05f)
            {
                int volcIdx = FindBiomeIndex("Volcanic");
                if (volcIdx < 0) volcIdx = FindBiomeIndex("Mountains");
                if (volcIdx >= 0)
                {
                    float rockW = Math.Clamp((volcRock - 0.05f) / 0.55f, 0f, 1f);
                    PlanetWaterSampler.ApplySandBlend(ref blendIdx, ref blendWt, volcIdx, rockW);
                }
            }
        }

        // Never stamp beach onto crust that sits below the local water table.
        var water = PlanetWaterSampler.SampleWaterSurface(
            sphereDir,
            _config,
            _biomeMap,
            terrainRadius,
            _noise.RiverPrimary,
            _noise.RiverMeander,
            FindBiomeIndex,
            groundHeight: d => _sampler.SampleUncarvedSurfaceRadius(d));
        if (water.Mask > 0.01f && terrainRadius < water.Radius - 0.25f)
            return;

        var sand = PlanetWaterSampler.SampleSandWeight(
            sphereDir,
            _config,
            _biomeMap,
            terrainRadius,
            _noise.RiverPrimary,
            _noise.RiverMeander,
            FindBiomeIndex);
        if (sand is not { weight: > 0.01f } s)
            return;
        // SampleSandWeight already applies ShoreClimateBias via BiomeMap moisture.
        PlanetWaterSampler.ApplySandBlend(ref blendIdx, ref blendWt, s.biomeIndex, s.weight);
    }

    int FindBiomeIndex(string name)
    {
        if (_config.Biomes == null || string.IsNullOrWhiteSpace(name))
            return -1;
        for (int i = 0; i < _config.Biomes.Length; i++)
        {
            if (string.Equals(_config.Biomes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }
}
