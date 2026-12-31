#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Voxel;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Generates true 3D volumetric Transvoxel water meshes for planet chunks when
/// <see cref="PlanetConfig.UseVoxelWater"/> is enabled in the Biome Graph.
/// Supports oceans, lakes, ponds, rivers, lava pools, player-dug flooded trenches/canals,
/// and subterranean flooded caves while outputting the exact <c>PlanetWater</c> vertex/UV
/// packing so waves, ripples, GGX sun glint, foam, and pahoehoe lava shaders work seamlessly.
/// </summary>
public sealed class PlanetVoxelWaterGenerator
{
    readonly PlanetConfig _config;
    readonly BiomeMap _biomeMap;
    readonly PlanetNoiseCache _noise;
    readonly PlanetDensitySampler _sampler;

    public PlanetVoxelWaterGenerator(
        PlanetConfig config,
        BiomeMap biomeMap,
        PlanetNoiseCache noise,
        PlanetDensitySampler sampler)
    {
        _config = config;
        _biomeMap = biomeMap;
        _noise = noise;
        _sampler = sampler;
    }

    int ResolveBiomeIndex(string name)
    {
        var biomes = _config.Biomes;
        if (biomes == null || string.IsNullOrWhiteSpace(name))
            return 0;
        for (int i = 0; i < biomes.Length; i++)
            if (string.Equals(biomes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        return 0;
    }

    int ResolveOceanBodyIndex()
    {
        var bodies = _config.WaterBodies;
        if (bodies != null)
        {
            for (int i = 0; i < bodies.Length; i++)
                if (bodies[i].Kind == PlanetWaterBodyKind.Ocean)
                    return Math.Clamp(i, 0, 5);
        }
        return 0;
    }

    /// <summary>
    /// Build a 3D Transvoxel water mesh for one cube-sphere quadtree leaf.
    /// Returns null when the leaf contains no water volume.
    /// </summary>
    public TransvoxelMeshData? Generate(
        int face,
        float u0,
        float v0,
        float u1,
        float v1,
        float cellStep,
        PlanetClimateAtlas? climateAtlas)
    {
        int res = Math.Clamp(_config.VoxelWaterResolution, 8, 32);
        int n = res + 1;
        int colCount = n * n;

        var dirs = new SN.Vector3[colCount];
        var terrainRAt = new float[colCount];
        var waterRAt = new float[colCount];
        var maskAt = new float[colCount];
        var packedUvX = new float[colCount];
        var isLavaAt = new bool[colCount];
        var wet = new bool[colCount];

        float oceanFillR = PlanetWaterSampler.GetOceanFillRadius(_config);
        int oceanBodyIdx = ResolveOceanBodyIndex();
        bool floodCaves = _config.VoxelWaterFloodCaves;

        float minBedR = float.PositiveInfinity;
        float maxWaterR = float.NegativeInfinity;
        int wetCols = 0;

        for (int iy = 0; iy < n; iy++)
        {
            float v = iy == 0 ? v0 : (iy == res ? v1 : v0 + (iy / (float)res) * (v1 - v0));
            for (int ix = 0; ix < n; ix++)
            {
                float u = ix == 0 ? u0 : (ix == res ? u1 : u0 + (ix / (float)res) * (u1 - u0));
                int idx = iy * n + ix;

                var dir = CubeSphereMath.FaceUVToDirection(face, u, v);
                dirs[idx] = dir;

                float terrainR = _sampler.SampleEditedSurfaceRadius(dir, cellStep);
                float undugR = _sampler.SampleUndugSurfaceRadius(dir, cellStep);
                terrainRAt[idx] = terrainR;

                var w = PlanetWaterSampler.SampleWaterSurface(
                    dir, _config, _biomeMap, undugR,
                    _noise.RiverPrimary, _noise.RiverMeander, ResolveBiomeIndex, climateAtlas);
                w = PlanetWaterSampler.RestRiverOnDugBed(w, undugR, terrainR, _config);

                bool colWet = w.Mask >= 0.04f && w.Radius > terrainR - 0.15f;
                float wr = w.Radius;
                float mask = w.Mask;
                int shoreIdx = Math.Clamp(w.ShoreBiomeIndex, 0, 7);
                int packedId = w.Kind == PlanetWaterKind.Lava
                    ? 6
                    : (w.Kind == PlanetWaterKind.River ? 7 : Math.Clamp(w.BodyIndex, 0, 5));
                bool isLava = w.Kind == PlanetWaterKind.Lava;

                // Dig-flooding: player-dug canals/trenches below sea level fill with 3D voxel water.
                if (!colWet && floodCaves && terrainR < oceanFillR - 0.15f
                    && (terrainR < undugR - 0.40f || PlanetSurfaceUtility.IsOceanBasinColumn(_config, dir)))
                {
                    colWet = true;
                    wr = oceanFillR;
                    mask = 1f;
                    packedId = oceanBodyIdx;
                    isLava = false;
                }

                // Subterranean cave flooding check: if caves are enabled below sea level on coastal/lowland columns.
                if (!colWet && floodCaves && _config.EnableCaves && terrainR < oceanFillR + 28f && terrainR > oceanFillR - 0.15f)
                {
                    float probeR = oceanFillR - 2.5f;
                    if (probeR > 16f && _sampler.SampleDensity(dir * probeR) > 0.15f)
                    {
                        colWet = true;
                        wr = oceanFillR;
                        mask = 1f;
                        packedId = oceanBodyIdx;
                        isLava = false;
                        // Keep bed below the flooded cave pocket
                        if (probeR - 8f < minBedR) minBedR = probeR - 8f;
                    }
                }

                if (!colWet)
                    continue;

                wet[idx] = true;
                wetCols++;
                waterRAt[idx] = wr;
                maskAt[idx] = Math.Clamp(mask, 0.05f, 1f);
                packedUvX[idx] = shoreIdx + packedId * 8f;
                isLavaAt[idx] = isLava;

                if (terrainR < minBedR) minBedR = terrainR;
                if (wr > maxWaterR) maxWaterR = wr;
            }
        }

        if (wetCols == 0 || !float.IsFinite(maxWaterR) || !float.IsFinite(minBedR))
            return null;

        // Build a tight radial voxel band wrapping only the chunk's water volume so vertical
        // cells stay crisp (~0.6–3 m) even on large planets.
        float maxBandDepth = floodCaves ? 42f : 22f;
        float clampedBed = MathF.Max(minBedR, maxWaterR - maxBandDepth);
        float rawSpan = MathF.Max(4f, maxWaterR - clampedBed);
        float padR = Math.Clamp(rawSpan * 0.22f, 1.8f, 6.0f);
        float radialMin = MathF.Max(16f, clampedBed - padR);
        float radialMax = maxWaterR + padR;
        float radialSpan = MathF.Max(4f, radialMax - radialMin);
        float radialStep = radialSpan / res;

        // Fill 3D VoxelChunk in unit grid space [0..res]^3 so Transvoxel emits exact (gx, gy, gz) coordinates.
        var chunk = new VoxelChunk(res)
        {
            WorldOrigin = SN.Vector3.Zero,
            CellSize = 1f,
            CellSizeZ = 1f,
            BasisX = SN.Vector3.UnitX,
            BasisY = SN.Vector3.UnitY,
            BasisZ = SN.Vector3.UnitZ,
            LodLevel = 0
        };

        float dryVal = radialStep * 2.5f;
        for (int iz = 0; iz < n; iz++)
        {
            float r = radialMin + (iz / (float)res) * radialSpan;
            for (int iy = 0; iy < n; iy++)
            {
                for (int ix = 0; ix < n; ix++)
                {
                    int col = iy * n + ix;
                    if (!wet[col])
                    {
                        chunk.Set(ix, iy, iz, dryVal);
                        continue;
                    }

                    float wr = waterRAt[col];
                    float bedR = terrainRAt[col];
                    float dTop = r - wr; // < 0 inside water, > 0 in air above

                    float dRock;
                    if (floodCaves && !isLavaAt[col] && _config.EnableCaves && r < bedR - 0.5f)
                    {
                        // True 3D cave flood: SampleDensity > 0 is open cave air -> flooded water (< 0).
                        float caveD = _sampler.SampleDensity(dirs[col] * r);
                        dRock = -caveD;
                    }
                    else
                    {
                        // Tuck 0.35 m into the shore/bed to close shoreline hairline gaps.
                        dRock = (bedR - 0.35f) - r;
                    }

                    chunk.Set(ix, iy, iz, MathF.Max(dTop, dRock));
                }
            }
        }

        // Mesh the 3D water volume with Transvoxel (transition cells off for uniform water grid).
        bool prevTrans = TransvoxelMesher.EnableTransitionCells;
        TransvoxelMesher.EnableTransitionCells = false;
        TransvoxelMeshData raw;
        try
        {
            raw = TransvoxelMesher.GenerateMesh(chunk, transitionMask: 0);
        }
        finally
        {
            TransvoxelMesher.EnableTransitionCells = prevTrans;
        }

        if (raw.IsEmpty || raw.Indices.Count < 3)
            return null;

        int rawVerts = raw.Positions.Count;
        var worldPos = new SN.Vector3[rawVerts];
        var vertDirs = new SN.Vector3[rawVerts];
        var vertUvs = new SN.Vector2[rawVerts];
        var vertWaterR = new float[rawVerts];
        var vertBedR = new float[rawVerts];
        var vertIsLava = new bool[rawVerts];

        float invRes = 1f / res;
        float du = u1 - u0;
        float dv = v1 - v0;

        for (int i = 0; i < rawVerts; i++)
        {
            var g = raw.Positions[i];
            float gx = Math.Clamp(g.X, 0f, res);
            float gy = Math.Clamp(g.Y, 0f, res);
            float gz = Math.Clamp(g.Z, 0f, res);

            float u = u0 + gx * invRes * du;
            float v = v0 + gy * invRes * dv;
            float r = radialMin + gz * invRes * radialSpan;

            var dir = CubeSphereMath.FaceUVToDirection(face, u, v);
            worldPos[i] = dir * r;
            vertDirs[i] = dir;

            // Resolve nearest wet column for discrete body/biome packing (never interpolate body IDs!).
            int cx = Math.Clamp((int)MathF.Round(gx), 0, res);
            int cy = Math.Clamp((int)MathF.Round(gy), 0, res);
            int col = FindNearestWetColumn(cx, cy, n, wet);
            vertUvs[i] = new SN.Vector2(packedUvX[col], maskAt[col]);
            vertWaterR[i] = waterRAt[col];
            vertBedR[i] = terrainRAt[col];
            vertIsLava[i] = isLavaAt[col];
        }

        // Filter out hidden underside/seabed-buried triangles so alpha-blended water
        // renders only exposed water-to-air surfaces (ocean/lake/river top + cave pools + banks).
        var outMesh = new TransvoxelMeshData();
        var remap = new int[rawVerts];
        Array.Fill(remap, -1);

        int GetOutVert(int srcIdx)
        {
            int dst = remap[srcIdx];
            if (dst >= 0) return dst;
            dst = outMesh.Positions.Count;
            remap[srcIdx] = dst;
            outMesh.Positions.Add(worldPos[srcIdx]);
            outMesh.Normals.Add(vertDirs[srcIdx]);
            outMesh.UVs.Add(vertUvs[srcIdx]);
            return dst;
        }

        var srcIdxList = raw.Indices;
        for (int t = 0; t + 2 < srcIdxList.Count; t += 3)
        {
            int i0 = srcIdxList[t];
            int i1 = srcIdxList[t + 1];
            int i2 = srcIdxList[t + 2];
            if ((uint)i0 >= (uint)rawVerts || (uint)i1 >= (uint)rawVerts || (uint)i2 >= (uint)rawVerts)
                continue;

            var p0 = worldPos[i0];
            var p1 = worldPos[i1];
            var p2 = worldPos[i2];
            var cross = SN.Vector3.Cross(p1 - p0, p2 - p0);
            float areaSq = cross.LengthSquared();
            if (areaSq < 1e-8f) continue;

            var triN = cross / MathF.Sqrt(areaSq);
            var centroid = (p0 + p1 + p2) * (1f / 3f);
            float cR = centroid.Length();
            var cDir = cR > 1e-5f ? centroid / cR : SN.Vector3.UnitY;

            // Drop triangles along the buried seabed underside (unless inside an open flooded cave).
            float avgBed = (vertBedR[i0] + vertBedR[i1] + vertBedR[i2]) * (1f / 3f);
            float avgWr = (vertWaterR[i0] + vertWaterR[i1] + vertWaterR[i2]) * (1f / 3f);
            if (cR < avgBed + 0.05f && cR < avgWr - radialStep * 0.85f)
            {
                if (!floodCaves || !_config.EnableCaves || _sampler.SampleDensity(centroid) <= 0.05f)
                    continue;
            }

            // Ensure consistent outward-facing winding across all 6 cube-sphere faces
            // (CubeSphereMath face UV basis flips handedness on half the faces).
            int o0 = GetOutVert(i0);
            int o1 = GetOutVert(i1);
            int o2 = GetOutVert(i2);
            if (SN.Vector3.Dot(triN, cDir) < 0f)
                (o1, o2) = (o2, o1);
            outMesh.Indices.Add(o0);
            outMesh.Indices.Add(o1);
            outMesh.Indices.Add(o2);
        }

        if (outMesh.IsEmpty)
            return null;

        outMesh.RecalculateNormals();
        // Smooth top-surface normals toward radial up so specular reflections and Gerstner waves stay glassy.
        for (int i = 0; i < outMesh.Positions.Count; i++)
        {
            var p = outMesh.Positions[i];
            var up = p.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(p) : SN.Vector3.UnitY;
            var nrm = outMesh.Normals[i];
            if (SN.Vector3.Dot(nrm, up) > 0.55f)
                outMesh.Normals[i] = SN.Vector3.Normalize(SN.Vector3.Lerp(nrm, up, 0.72f));
        }

        return outMesh;
    }

    static int FindNearestWetColumn(int cx, int cy, int n, bool[] wet)
    {
        int direct = cy * n + cx;
        if (wet[direct]) return direct;

        int best = direct;
        int bestD2 = int.MaxValue;
        for (int rad = 1; rad <= 3; rad++)
        {
            int y0 = Math.Max(0, cy - rad), y1 = Math.Min(n - 1, cy + rad);
            int x0 = Math.Max(0, cx - rad), x1 = Math.Min(n - 1, cx + rad);
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    int idx = y * n + x;
                    if (!wet[idx]) continue;
                    int d2 = (x - cx) * (x - cx) + (y - cy) * (y - cy);
                    if (d2 < bestD2) { bestD2 = d2; best = idx; }
                }
            }
            if (bestD2 < int.MaxValue) return best;
        }
        return best;
    }
}
