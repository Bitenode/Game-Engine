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
        var water = GenerateWaterPatch(face, u0, v0, u1, v1, resolution, transitionMask, transitionStride);
        var shell = GenerateShell(face, u0, v0, u1, v1, resolution, transitionMask, transitionStride);

        TransvoxelMeshData? cave = null;
        VoxelChunk? caveChunk = null;
#if XBOX_UWP
        // Surface chunks stay a solid shell. Cave voxels on the crust were the
        // blocky white patches, and punching the shell there is the walk-through.
        if (_config.CameraBelowCrust && ShouldGenerateCrustCaves(face, u0, v0, u1, v1, resolution))
#else
        if (ShouldGenerateCrustCaves(face, u0, v0, u1, v1, resolution))
#endif
        {
            var built = GenerateCrustCave(face, u0, v0, u1, v1, lodLevel, transitionMask);
            cave = built.Mesh;
            caveChunk = built.Chunk;
            if (cave != null && cave.Indices.Count >= 3)
                PunchShellMouths(shell, face, u0, v0, u1, v1, resolution);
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
        int size = Math.Max(1, resolution);
        int n = size + 1;
        float vertexSpacing = EstimateCell(face, u0, v0, u1, v1, resolution);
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
                float undugR = _sampler.SampleUndugSurfaceRadius(dir);
                var sample = PlanetWaterSampler.SampleWaterSurface(
                    dir,
                    _config,
                    _biomeMap,
                    undugR,
                    _noise.RiverPrimary,
                    _noise.RiverMeander,
                    ResolveBiomeIndex,
                    _climateAtlas);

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

                bool spawnWater = sample.Mask >= 0.01f && (
                    isLava
                        ? sample.Radius > terrainR + 0.06f
                        : sample.Radius > undugR + 0.05f && sample.Radius > terrainR + 0.05f);
                if (spawnWater)
                {
                    // Oceans share one sea-level sphere. Lakes/ponds keep the
                    // sampler radius so they stay in the hole instead of flooding
                    // the continent at sea level. Rivers follow the bed.
                    float radius = sample.Kind == PlanetWaterKind.Ocean
                        ? oceanFillR
                        : sample.Kind == PlanetWaterKind.Lava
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
        // the same stretched LOD edge the player sees.
        SnapWaterTerrainLod(terrainPos, terrainRAt, n, size, transitionMask, transitionStride);
        for (int i = 0; i < terrainPos.Length; i++)
        {
            if (!wet[i] || (int)(uvs[i].X / 8f) >= 7)
                continue;
            var dir = terrainPos[i].LengthSquared() > 1e-8f
                ? SN.Vector3.Normalize(terrainPos[i])
                : SN.Vector3.UnitY;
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

            var shorePos = ProjectToRadius(SN.Vector3.Lerp(pW, pD, t), wr);
            var uv = uvs[wetIdx];
            uv.Y = MathF.Max(0.35f, uv.Y * 0.75f);
            return AddVert(shorePos, uv);
        }

        // Wind every tri so its face points outward (seam was flipping "up" on mixed cells).
        void AddTriIds(int ia, int ib, int ic)
        {
            if (ia < 0 || ib < 0 || ic < 0) return;
            var pa = data.Positions[ia];
            var pb = data.Positions[ib];
            var pc = data.Positions[ic];
            float ra = pa.Length(), rb = pb.Length(), rc = pc.Length();
            float span = MathF.Max(ra, MathF.Max(rb, rc)) - MathF.Min(ra, MathF.Min(rb, rc));
            if (span > maxSpan) return;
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
                float wrSum = 0f;
                int wetCount = 0;
                SN.Vector2 wetUv = default;

                void InspectWetCorner(int idx)
                {
                    if (!wet[idx]) return;
                    int pid = (int)(uvs[idx].X / 8f);
                    if (pid == 7) hasRiver = true;
                    else if (pid == 6) hasLava = true;
                    wrSum += waterRAt[idx] > 1e-4f ? waterRAt[idx] : oceanFillR;
                    if (wetCount == 0) wetUv = uvs[idx];
                    wetCount++;
                }

                InspectWetCorner(a);
                InspectWetCorner(b);
                InspectWetCorner(c);
                InspectWetCorner(d);

                if (wetCount > 0)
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

    void ApplyBiomeBlends(TransvoxelMeshData data)
    {
        for (int i = 0; i < data.Positions.Count; i++)
        {
            var p = data.Positions[i];
            float len = p.Length();
            var dir = len > 1e-8f ? p / len : SN.Vector3.UnitY;
            float alt = _biomeMap.NormalizeAltitude(len - _config.Radius);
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
            ApplyShoreSand(dir, len, ref blendIdx, ref blendWt);
            if (i < data.BlendIndices.Count) data.BlendIndices[i] = blendIdx;
            else data.BlendIndices.Add(blendIdx);
            if (i < data.BlendWeights.Count) data.BlendWeights[i] = blendWt;
            else data.BlendWeights.Add(blendWt);
        }
    }

    bool ShouldGenerateCrustCaves(int face, float u0, float v0, float u1, float v1, int resolution)
    {
        if (!_config.EnableCaves)
            return false;
        float cell = EstimateCell(face, u0, v0, u1, v1, resolution);
        float maxCell = MathF.Max(8f, _config.VolumetricMaxCellSize);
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
        // Dig deltas are already folded into SampleDensity / CrustCaveSampler.
        var mesh = Remesh(chunk, transitionMask);
        return new PlanetChunkBuildResult(mesh, chunk);
    }

    /// <summary>
    /// Drop shell quads where a cave opens to sky so the crust-band mesh shows through.
    /// </summary>
    void PunchShellMouths(
        TransvoxelMeshData shell, int face, float u0, float v0, float u1, float v1, int resolution)
    {
        var caves = _sampler.CrustCaves;
        if (caves == null || shell.Indices.Count < 3)
            return;

        int n = resolution + 1;
        int size = Math.Max(1, resolution);
        var mouth = new bool[n * n];
        for (int iy = 0; iy < n; iy++)
        {
            float vt = (float)iy / size;
            float v = v0 + vt * (v1 - v0);
            for (int ix = 0; ix < n; ix++)
            {
                float ut = (float)ix / size;
                float u = u0 + ut * (u1 - u0);
                var dir = CubeSphereMath.FaceUVToDirection(face, u, v);
                mouth[iy * n + ix] = caves.IsSurfaceMouth(dir);
            }
        }

        var kept = new List<int>(shell.Indices.Count);
        for (int i = 0; i + 2 < shell.Indices.Count; i += 3)
        {
            int a = shell.Indices[i];
            int b = shell.Indices[i + 1];
            int c = shell.Indices[i + 2];
            // Skirt / extra verts are beyond the grid — keep them.
            if (a >= mouth.Length || b >= mouth.Length || c >= mouth.Length)
            {
                kept.Add(a); kept.Add(b); kept.Add(c);
                continue;
            }
            if (mouth[a] && mouth[b] && mouth[c])
                continue;
            kept.Add(a); kept.Add(b); kept.Add(c);
        }
        shell.Indices.Clear();
        shell.Indices.AddRange(kept);
    }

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
                float surfaceR = _sampler.SampleMeshSurfaceRadius(sphereDir);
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

        for (int iy = 0; iy < size; iy++)
        {
            for (int ix = 0; ix < size; ix++)
            {
                int a = iy * n + ix;
                int b = a + 1;
                int c = a + n;
                int d = c + 1;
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
        // Inward skirts pull edge verts toward the core along world radius. After voxel
        // edits that is often visible as upright white fins above trenches — skip them.
        if (_editStore == null || (_editStore.SphereEditCount == 0 && _editStore.BakedCellCount == 0))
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
        float maxSkirt = MathF.Max(48f, _config.Radius * 0.06f);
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
            FindBiomeIndex);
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
