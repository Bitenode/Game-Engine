using System;
using Game_Engine.Core;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Noise;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Composes height-cubemap crust + crust-band caves with runtime edits.
/// All positions are planet-local unscaled (see <see cref="PlanetSpace"/>).
/// Density convention: negative = solid, positive = air. Isosurface is density == 0.
/// </summary>
public sealed class PlanetDensitySampler
{
    readonly PlanetConfig _config;
    readonly BiomeMap _biomeMap;
    readonly FractalNoise[] _biomeNoises;
    readonly FractalNoise? _erosionNoise;
    readonly FractalNoise? _ridgeNoise;
    readonly FractalNoise? _basinNoise;
    readonly PlanetVoxelEditStore? _editStore;
    readonly PlanetNoiseCache? _noise;
    readonly Noise.SimplexNoise? _riverPrimary;
    readonly Noise.SimplexNoise? _riverMeander;
    PlanetSurfaceCubemap? _surfaceCubemap;
    CrustCaveSampler? _crustCaves;

    public PlanetDensitySampler(
        PlanetConfig config,
        BiomeMap biomeMap,
        PlanetNoiseCache noise,
        PlanetVoxelEditStore? editStore)
        : this(
            config,
            biomeMap,
            noise.BiomeNoises,
            noise.ErosionNoise,
            noise.RidgeNoise,
            noise.BasinNoise,
            editStore,
            noise)
    {
    }

    public PlanetDensitySampler(
        PlanetConfig config,
        BiomeMap biomeMap,
        FractalNoise[] biomeNoises,
        FractalNoise? erosionNoise,
        FractalNoise? ridgeNoise,
        FractalNoise? basinNoise,
        PlanetVoxelEditStore? editStore)
        : this(config, biomeMap, biomeNoises, erosionNoise, ridgeNoise, basinNoise, editStore, null)
    {
    }

    PlanetDensitySampler(
        PlanetConfig config,
        BiomeMap biomeMap,
        FractalNoise[] biomeNoises,
        FractalNoise? erosionNoise,
        FractalNoise? ridgeNoise,
        FractalNoise? basinNoise,
        PlanetVoxelEditStore? editStore,
        PlanetNoiseCache? noise)
    {
        _config = config;
        _biomeMap = biomeMap;
        _biomeNoises = biomeNoises;
        _erosionNoise = erosionNoise;
        _ridgeNoise = ridgeNoise;
        _basinNoise = basinNoise;
        _editStore = editStore;
        _noise = noise;
        if (noise != null)
        {
            _riverPrimary = noise.RiverPrimary;
            _riverMeander = noise.RiverMeander;
        }
        else if (config.NeedsRiverNoise)
        {
            int seed = config.Seed;
            _riverPrimary = new Noise.SimplexNoise(seed + 10000);
            _riverMeander = new Noise.SimplexNoise(seed + 11000);
        }
    }

    PlanetWaterCarveContext CreateCarveContext() => new()
    {
        Config = _config,
        RiverPrimary = _riverPrimary,
        RiverMeander = _riverMeander,
        ClimateAtlas = _climateAtlas
    };

    PlanetClimateAtlas? _climateAtlas;
    // Carved heights, per thread, keyed on the exact direction and input height. An older
    // version was one slot shared by all mesh jobs and reused for anything within about
    // 20 m, so a fine chunk's water patch read one ground height for whole blocks of its
    // grid: water and lava were placed against ground that was not there.
    [ThreadStatic] static ColumnSampleMemo<float>? t_carveMemo;

    public void SetClimateAtlas(PlanetClimateAtlas? atlas) => _climateAtlas = atlas;

    public void SetSurfaceCubemap(PlanetSurfaceCubemap? surface)
    {
        _surfaceCubemap = surface;
        EnsureCrustCaves();
        _crustCaves?.SetSurfaceCubemap(surface);
    }

    PlanetBakeProgress? _runningBake;

    /// <summary>The bake under way for this planet; texels it has finished are read instead of worked out again.</summary>
    public void SetRunningBake(PlanetBakeProgress? bake) => _runningBake = bake;

    public PlanetSurfaceCubemap? SurfaceCubemap => _surfaceCubemap;
    public CrustCaveSampler? CrustCaves
    {
        get
        {
            EnsureCrustCaves();
            return _crustCaves;
        }
    }

    void EnsureCrustCaves()
    {
        if (_crustCaves != null || _noise == null)
            return;
        _crustCaves = new CrustCaveSampler(_config, _biomeMap, _noise, _editStore);
        _crustCaves.SetSurfaceCubemap(_surfaceCubemap);
        // One surface for the shell and the cave band, before and after the bake.
        _crustCaves.AuthoredHeight = SampleAuthoredHeight;
    }

    float SampleLiveGraphHeight(SN.Vector3 sphereDir)
        => PlanetSurfaceUtility.SampleHeight(
            _config,
            _biomeMap,
            _biomeNoises,
            _erosionNoise,
            _ridgeNoise,
            _basinNoise,
            sphereDir);

    /// <summary>Resolution the height bake will have. Texels worked out ahead of it use the same grid.</summary>
    int BakeResolution => PlanetSurfaceCubemap.BakeResolutionForRadius(_config.Radius);

    const int TexelCacheBits = 14;
    [ThreadStatic] static PlanetDensitySampler? t_texelOwner;
    [ThreadStatic] static int t_texelEpoch;
    [ThreadStatic] static long[]? t_texelKeys;
    [ThreadStatic] static float[]? t_texelVals;

    /// <summary>
    /// Graph height of one texel of the height map that is still being baked: the same
    /// number the bake will write there. Kept per thread, since neighbouring samples of a
    /// chunk share texels, and dropped every few hundred frames in case the recipe was
    /// edited under a sampler that is still alive.
    /// </summary>
    float GraphTexel(int face, int x, int y)
    {
        var keys = t_texelKeys;
        var vals = t_texelVals;
        int epoch = Time.frameCount >> 9;
        if (keys == null || vals == null)
        {
            t_texelKeys = keys = new long[1 << TexelCacheBits];
            t_texelVals = vals = new float[1 << TexelCacheBits];
            Array.Fill(keys, -1L);
            t_texelOwner = this;
            t_texelEpoch = epoch;
        }
        else if (!ReferenceEquals(t_texelOwner, this) || t_texelEpoch != epoch)
        {
            Array.Fill(keys, -1L);
            t_texelOwner = this;
            t_texelEpoch = epoch;
        }

        long key = ((long)face << 40) | ((long)y << 20) | (uint)x;
        int slot = (int)(((ulong)key * 0x9E3779B97F4A7C15UL) >> (64 - TexelCacheBits));
        if (keys[slot] == key)
            return vals[slot];

        if (_runningBake?.TryGetHeight(BakeResolution, face, x, y, out float height) != true)
            height = SampleLiveGraphHeight(PlanetSurfaceCubemap.TexelDirection(BakeResolution, face, x, y));
        keys[slot] = key;
        vals[slot] = height;
        return height;
    }

    /// <summary>
    /// Graph height at a direction the way the baked map will return it: a bilinear blend
    /// of the four texels around it. Chunks meshed before the bake is ready used the exact
    /// graph height at each vertex instead. The baked map cannot hold that (a sheer cliff
    /// becomes a ramp one texel wide), so those chunks changed shape along every cliff
    /// when the bake landed and they were rebuilt. Built this way they do not change.
    /// </summary>
    float SampleGraphAsBaked(SN.Vector3 sphereDir)
    {
        PlanetSurfaceCubemap.ResolveBilerp(
            BakeResolution, sphereDir,
            out int face, out int x0, out int y0, out int x1, out int y1, out float tx, out float ty);
        return PlanetSurfaceCubemap.Bilerp(
            GraphTexel(face, x0, y0), GraphTexel(face, x1, y0),
            GraphTexel(face, x0, y1), GraphTexel(face, x1, y1),
            tx, ty);
    }

    // Live graph noise is the expensive path (all biome FBMs + erosion/ridge/basin).
    // Only pay for it when no baked base height exists.
    float SampleAuthoredHeight(SN.Vector3 sphereDir)
    {
        var cube = _surfaceCubemap;
        if (cube != null && cube.HasBaseHeights)
            return cube.SampleAuthoredHeight(sphereDir, 0f);
        float live = SampleGraphAsBaked(sphereDir);
        return cube != null ? cube.SampleAuthoredHeight(sphereDir, live) : live;
    }

    static float DampenMicroReliefInChannel(float micro, float authoredHeight, float carvedHeight)
    {
        float channelCarve = authoredHeight - carvedHeight;
        if (channelCarve <= 0.02f)
            return micro;
        // Fade micro-relief / alpine rock roughness to 0 inside carved water/lava channels
        // so terrain bumps do not poke jagged spikes through stream beds and water ribbons.
        float t = Math.Clamp((channelCarve - 0.02f) / 0.63f, 0f, 1f);
        return micro * (1f - t * t * (3f - 2f * t));
    }

    float SampleCarvedHeight(SN.Vector3 sphereDir, float vertexSpacing = 0f)
    {
        float authored = SampleAuthoredHeight(sphereDir);
        float carved = CarveHeight(sphereDir, authored);
        float micro = DampenMicroReliefInChannel(
            PlanetSurfaceUtility.SampleMicroRelief(_config, sphereDir, vertexSpacing, carved),
            authored, carved);
        float h = carved + micro;
        if (_config.RuntimeLandmarkPads.Length > 0)
        {
            // Flatten the undug terrain to the building pad while keeping any player digs on top.
            float digDelta = _surfaceCubemap != null ? _surfaceCubemap.SampleHeightDelta(sphereDir) : 0f;
            float flatBase = PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(_config, sphereDir, h - digDelta);
            h = flatBase + digDelta;
        }
        return h;
    }

    /// <summary>
    /// River / lava / pool carve applied to <paramref name="height"/> along <paramref name="sphereDir"/>.
    /// The carve is a pure function of (direction, input height, recipe), so the answer is
    /// memoised per thread: the shell, water patch, undug classification and cave columns all
    /// ask for the same vertex, and an undug column with no dig delta is the very same question.
    /// </summary>
    float CarveHeight(SN.Vector3 sphereDir, float height)
    {
        var memo = t_carveMemo ??= new ColumnSampleMemo<float>(2048);
        var atlas = _climateAtlas;
        long tag = unchecked((long)_config.RecipeHash
                             ^ ((long)_biomeMap.CacheVersion << 40)
                             ^ ((long)_config.RuntimeLandmarkPadVersion << 50)
                             ^ (atlas != null ? (long)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(atlas) << 8 : 0L));
        ColumnSampleStats.Mine.CarveCalls++;
        if (memo.TryGet(this, tag, sphereDir, height, out float carved))
            return carved;
        ColumnSampleStats.Mine.CarveEvals++;

        carved = PlanetWaterSampler.ApplyWaterCarving(
            height,
            sphereDir,
            _config,
            _biomeMap,
            _riverPrimary,
            _riverMeander,
            atlas,
            SampleAuthoredHeight);
        memo.Set(this, tag, sphereDir, height, carved);
        return carved;
    }

    /// <summary>Procedural crust density only (no caves). Uses height cubemap when available.</summary>
    public float SampleProceduralDensity(SN.Vector3 localPos)
    {
        float len = localPos.Length();
        if (len < 1e-5f)
            return 1f;

        var dir = localPos / len;
        float baseHeight = SampleCarvedHeight(dir);
        return len - (_config.Radius + baseHeight);
    }

    /// <summary>
    /// Density field for physics / cave contact: heightfield crust + crust-band caves + cave digs.
    /// Outer samples near the surface skip cave cost (walking on the shell).
    /// </summary>
    public float SampleDensity(SN.Vector3 localPos)
    {
        float len = localPos.Length();
        if (len < 1e-5f)
            return 1f;

        var dir = localPos / len;
        return SampleDensity(localPos, SampleEditedSurfaceRadius(dir));
    }

    /// <summary>
    /// <see cref="SampleDensity(SN.Vector3)"/> for a caller that already has the surface
    /// radius of this column. A voxel chunk asks for every radial step of each column,
    /// and the surface under a column is the same for all of them.
    /// </summary>
    public float SampleDensity(SN.Vector3 localPos, float surfaceRadius)
        => SampleDensity(localPos, surfaceRadius, hasColumn: false, default, 0f, 0f);

    /// <summary>
    /// What a voxel chunk needs once per column instead of once per voxel: the crust
    /// surface, the roof of the cave band and the cave density of the biomes there.
    /// </summary>
    public readonly struct DensityColumn
    {
        public DensityColumn(SN.Vector3 dir, float surfaceRadius, float caveSurfaceRadius, float caveDensity,
            float[]? caveBiomeWeights = null)
        {
            Dir = dir;
            SurfaceRadius = surfaceRadius;
            CaveSurfaceRadius = caveSurfaceRadius;
            CaveDensity = caveDensity;
            CaveBiomeWeights = caveBiomeWeights;
        }

        public SN.Vector3 Dir { get; }
        public float SurfaceRadius { get; }
        public float CaveSurfaceRadius { get; }
        public float CaveDensity { get; }
        /// <summary>Per cave biome direction-only weight (see <see cref="CrustCaveSampler.SampleCaveBiomeColumnWeights"/>).</summary>
        public float[]? CaveBiomeWeights { get; }
    }

    /// <summary>Column data for <see cref="SampleDensity(SN.Vector3, in DensityColumn)"/>. <paramref name="sphereDir"/> must be unit length.</summary>
    public DensityColumn SampleColumn(SN.Vector3 sphereDir)
    {
        float surface = SampleEditedSurfaceRadius(sphereDir);
        if (!_config.EnableCaves)
            return new DensityColumn(sphereDir, surface, surface, 0f);
        EnsureCrustCaves();
        var caves = _crustCaves;
        if (caves == null)
            return new DensityColumn(sphereDir, surface, surface, 0f);
        float caveDensity = caves.SampleColumnCaveDensity(sphereDir);
        // Columns without caves never reach the biome modifiers; skip their masks.
        var caveBiomeWeights = caveDensity > 0.01f ? caves.SampleCaveBiomeColumnWeights(sphereDir) : null;
        return new DensityColumn(
            sphereDir, surface, caves.SampleSurfaceRadius(sphereDir), caveDensity, caveBiomeWeights);
    }

    /// <summary><see cref="SampleDensity(SN.Vector3)"/> for one point of a column sampled with <see cref="SampleColumn"/>.</summary>
    public float SampleDensity(SN.Vector3 localPos, in DensityColumn column)
        => SampleDensity(localPos, column.SurfaceRadius, hasColumn: true, column.Dir, column.CaveSurfaceRadius, column.CaveDensity,
            column.CaveBiomeWeights);

    /// <summary>
    /// <see cref="SampleDensity(SN.Vector3, in DensityColumn)"/> with the chunk's dig strokes
    /// already snapshotted (<see cref="SnapshotCaveEdits"/>), so the voxel loop never locks the edit store.
    /// </summary>
    public float SampleDensity(SN.Vector3 localPos, in DensityColumn column, PlanetVoxelEditStore.RegionSnapshot? edits)
        => SampleDensity(localPos, column.SurfaceRadius, hasColumn: true, column.Dir, column.CaveSurfaceRadius, column.CaveDensity,
            column.CaveBiomeWeights, edits);

    /// <summary>As above, with the carve's low-frequency terms interpolated by the caller.</summary>
    public float SampleDensity(SN.Vector3 localPos, in DensityColumn column, PlanetVoxelEditStore.RegionSnapshot? edits,
        in CrustCaveSampler.LowFrequencyField lowFreq)
        => SampleDensity(localPos, column.SurfaceRadius, hasColumn: true, column.Dir, column.CaveSurfaceRadius, column.CaveDensity,
            column.CaveBiomeWeights, edits, lowFreq);

    /// <summary>Low-frequency carve terms for one point of a column; default when the column has no caves.</summary>
    public CrustCaveSampler.LowFrequencyField SampleCaveLowFrequency(SN.Vector3 localPos, in DensityColumn column)
    {
        EnsureCrustCaves();
        if (_crustCaves == null || column.CaveDensity <= 0.01f)
            return default;
        return _crustCaves.SampleLowFrequency(localPos, column.Dir, column.CaveSurfaceRadius, column.CaveBiomeWeights);
    }

    /// <summary>Strokes that can touch a planet-local sphere, copied once for a chunk build.</summary>
    public PlanetVoxelEditStore.RegionSnapshot? SnapshotCaveEdits(SN.Vector3 localCenter, float radius)
    {
        EnsureCrustCaves();
        return _crustCaves?.SnapshotEdits(localCenter, radius);
    }

    float SampleDensity(
        SN.Vector3 localPos, float surfaceRadius,
        bool hasColumn, SN.Vector3 columnDir, float caveSurfaceRadius, float caveDensity,
        float[]? caveBiomeWeights = null, PlanetVoxelEditStore.RegionSnapshot? edits = null,
        CrustCaveSampler.LowFrequencyField lowFreq = default)
    {
        float len = localPos.Length();
        if (len < 1e-5f)
            return 1f;
        float density = len - surfaceRadius;

        // Above the shell — air. Do NOT skip the top few metres under the surface:
        // IsSurfaceMouth punches the shell where occupancy is air ~4 m down, and the
        // cave Transvoxel must carve that same band or mouths open onto empty space
        // (tall inward skirts / no cave walls).
        if (len >= surfaceRadius)
        {
            // Dig air continues through the shell skin at tunnel mouths (see
            // CrustCaveSampler.SampleOccupancy); otherwise the old wall reads as 0.
            if (density < 2f)
            {
                if (edits != null)
                    density += MathF.Max(0f, edits.Sample(localPos));
                else if (_editStore != null)
                    density += MathF.Max(0f, _editStore.SampleDensityDelta(localPos));
            }
            return density;
        }

        float caveDepth = MathF.Max(8f, DensityGenerator.MaxCaveDepth(_config));
        if (!_config.EnableCaves || len < surfaceRadius - caveDepth)
        {
            // Below crust band: solid (no deep interior).
            if (len < surfaceRadius - caveDepth)
                return MathF.Min(density, surfaceRadius - caveDepth - len);
            return density;
        }

        EnsureCrustCaves();
        if (_crustCaves != null)
        {
            return hasColumn
                ? _crustCaves.SampleOccupancy(localPos, columnDir, caveSurfaceRadius, caveDensity, caveBiomeWeights, edits, lowFreq)
                : _crustCaves.SampleOccupancy(localPos);
        }

        density = ApplyCaveCarve(localPos, density);
        if (_editStore != null)
            density += _editStore.SampleDensityDelta(localPos);
        return density;
    }

    public (int biomeIndex, float weight)? SampleShoreSandBias(SN.Vector3 sphereDir)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            return null;
        sphereDir = SN.Vector3.Normalize(sphereDir);
        float terrainR = _config.Radius + SampleCarvedHeight(sphereDir);
        return PlanetWaterSampler.SampleSandWeight(
            sphereDir,
            _config,
            _biomeMap,
            terrainR,
            _riverPrimary,
            _riverMeander,
            ResolveBiomeIndex);
    }

    int ResolveBiomeIndex(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return -1;
        for (int i = 0; i < _config.Biomes.Length; i++)
        {
            if (string.Equals(_config.Biomes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Outer crust radius along <paramref name="sphereDir"/> from the height cubemap
    /// (+ dig deltas + water carve). Worm caves never affect this value.
    /// </summary>
    public float SampleEditedSurfaceRadius(SN.Vector3 sphereDir, float vertexSpacing = 0f)
    {
        float lenSq = sphereDir.LengthSquared();
        if (lenSq < 1e-12f)
            return _config.Radius;
        var dir = sphereDir / MathF.Sqrt(lenSq);
        return MathF.Max(_config.Radius * 0.5f, _config.Radius + SampleCarvedHeight(dir, vertexSpacing));
    }

    /// <summary>
    /// Crust radius before river carve, without dig deltas and without micro-relief.
    /// Used alongside <see cref="SampleUndugSurfaceRadius"/> to measure how deep a
    /// stream channel was actually carved before any player digging.
    /// </summary>
    public float SampleUndugUncarvedSurfaceRadius(SN.Vector3 sphereDir)
    {
        float lenSq = sphereDir.LengthSquared();
        if (lenSq < 1e-12f)
            return _config.Radius;
        var dir = sphereDir / MathF.Sqrt(lenSq);
        var cube = _surfaceCubemap;
        float height = cube != null && cube.HasBaseHeights
            ? cube.SampleAuthoredBaseHeight(dir, 0f)
            : SampleGraphAsBaked(dir);
        height = PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(_config, dir, height);
        return MathF.Max(_config.Radius * 0.5f, _config.Radius + height);
    }

    /// <summary>
    /// Crust radius before river carve and without micro-relief. Slope tests
    /// (<see cref="PlanetWaterSampler.ChannelFollowsDownhill"/>) use this so water
    /// placement makes the exact same downhill decision as <see cref="CarveHeight"/>.
    /// </summary>
    public float SampleUncarvedSurfaceRadius(SN.Vector3 sphereDir, float vertexSpacing = 0f)
    {
        _ = vertexSpacing;
        float lenSq = sphereDir.LengthSquared();
        if (lenSq < 1e-12f)
            return _config.Radius;
        var dir = sphereDir / MathF.Sqrt(lenSq);
        float height = SampleAuthoredHeight(dir);
        if (_config.RuntimeLandmarkPads.Length > 0)
        {
            float digDelta = _surfaceCubemap != null ? _surfaceCubemap.SampleHeightDelta(dir) : 0f;
            height = PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(_config, dir, height - digDelta) + digDelta;
        }
        return MathF.Max(_config.Radius * 0.5f, _config.Radius + height);
    }

    /// <summary>
    /// Visible shell radius (cubemap + digs + river carve). Matches meshing.
    /// </summary>
    public float SampleMeshSurfaceRadius(SN.Vector3 sphereDir, float vertexSpacing = 0f)
    {
        float lenSq = sphereDir.LengthSquared();
        if (lenSq < 1e-12f)
            return _config.Radius;
        var dir = sphereDir / MathF.Sqrt(lenSq);
        // Same carve as the water bed, so a stream sits in its channel instead of under the shell.
        float height = SampleCarvedHeight(dir, vertexSpacing);
        return MathF.Max(_config.Radius * 0.5f, _config.Radius + height);
    }

    /// <summary>
    /// Surface radius without dig deltas (base cubemap + water carve only).
    /// Used so land digs below sea level do not spawn ocean water in the pit.
    /// </summary>
    public float SampleUndugSurfaceRadius(SN.Vector3 sphereDir, float vertexSpacing = 0f)
    {
        float lenSq = sphereDir.LengthSquared();
        if (lenSq < 1e-12f)
            return _config.Radius;
        var dir = sphereDir / MathF.Sqrt(lenSq);
        var cube = _surfaceCubemap;
        float authored = cube != null && cube.HasBaseHeights
            ? cube.SampleAuthoredBaseHeight(dir, 0f)
            : SampleGraphAsBaked(dir);

        float height = CarveHeight(dir, authored);
        height += DampenMicroReliefInChannel(
            PlanetSurfaceUtility.SampleMicroRelief(_config, dir, vertexSpacing, height),
            authored, height);
        height = PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(_config, dir, height);
        return MathF.Max(_config.Radius * 0.5f, _config.Radius + height);
    }

    /// <summary>Finite-difference gradient. Points toward air (increasing density).</summary>
    public SN.Vector3 SampleDensityGradient(SN.Vector3 localPos, float epsilon = 0.45f)
    {
        float e = MathF.Max(0.05f, epsilon);
        var ex = new SN.Vector3(e, 0f, 0f);
        var ey = new SN.Vector3(0f, e, 0f);
        var ez = new SN.Vector3(0f, 0f, e);
        var g = new SN.Vector3(
            SampleDensity(localPos + ex) - SampleDensity(localPos - ex),
            SampleDensity(localPos + ey) - SampleDensity(localPos - ey),
            SampleDensity(localPos + ez) - SampleDensity(localPos - ez));
        float len = g.Length();
        if (len < 1e-8f)
        {
            float r = localPos.Length();
            return r > 1e-6f ? localPos / r : SN.Vector3.UnitY;
        }
        return g / len;
    }

    /// <summary>3D worm-cave carve matching <see cref="DensityGenerator"/>.</summary>
    public float ApplyCaveCarve(SN.Vector3 localPos, float density)
    {
        if (_noise == null || !_config.EnableCaves)
            return density;

        float len = localPos.Length();
        if (len < 1e-5f)
            return density;

        float surfaceRadiusEarly = len - density;
        if (len >= surfaceRadiusEarly)
            return density;

        var sphereDir = localPos / len;
        var blends = _biomeMap.GetBiomes(sphereDir);

        float blendedCaveDensity = 0f;
        bool anyCaves = false;

        for (int b = 0; b < blends.Length; b++)
        {
            var biome = blends[b].Biome;
            float w = blends[b].Weight;
            if (biome.CavesEnabled && biome.CaveDensity > 0.01f)
            {
                blendedCaveDensity += biome.CaveDensity * w;
                anyCaves = true;
            }
        }

        if (!anyCaves || blendedCaveDensity <= 0.01f)
            return density;

        float surfaceRadius = len - density;
        float below = surfaceRadius - len;
        // Leave a tiny solid core so cube-sphere samples never collapse at r=0.
        if (len < MathF.Max(16f, _config.Radius * 0.035f))
            return density;
        // Solid lid — match CrustCaveSampler so crowns stay under the shell.
        if (below < 6f)
            return density;

        float mouth = Smooth01(8f, 22f, below);
        float depthFrac = Math.Clamp(below / MathF.Max(1f, surfaceRadius - 24f), 0f, 1f);

        CrustCaveSampler.SampleCaveBiomeModifiers(_config, _biomeMap, sphereDir, below,
            out float tunnelFreqScale, out float cavernScale, out float opennessScale);

        var warp = new SN.Vector3(
            _noise.CaveDetailNoise.Sample3D(localPos.X * 0.0014f + 11f, localPos.Y * 0.0014f, localPos.Z * 0.0014f),
            _noise.CaveDetailNoise.Sample3D(localPos.X * 0.0014f, localPos.Y * 0.0014f + 19f, localPos.Z * 0.0014f),
            _noise.CaveDetailNoise.Sample3D(localPos.X * 0.0014f, localPos.Y * 0.0014f, localPos.Z * 0.0014f + 7f));
        var p = localPos + warp * 28f;

        // Small tunnels — higher frequency, present at every depth.
        float smallFreq = 0.0052f * tunnelFreqScale;
        float smallN = _noise.CaveWormNoise.Sample3D(p.X * smallFreq, p.Y * smallFreq, p.Z * smallFreq);
        float small = Smooth01(0.50f, 0.74f, smallN);

        // Medium passages — same scale as the old near-surface worms.
        float medFreq = 0.0028f * tunnelFreqScale;
        float medN = _noise.CaveWormNoise.Sample3D(p.X * medFreq + 17f, p.Y * medFreq, p.Z * medFreq);
        float medium = Smooth01(0.48f, 0.70f, medN);

        // Large caverns — throughout, a bit more open toward the core.
        float cavFreq = 0.0009f / MathF.Max(0.25f, cavernScale);
        float cavernN = _noise.CaveCavernNoise.Sample3D(p.X * cavFreq, p.Y * cavFreq, p.Z * cavFreq);
        cavernN = Math.Clamp(cavernN * 0.5f + 0.5f, 0f, 1f);
        float caverns = Smooth01(0.50f, 0.66f, cavernN);
        caverns *= 0.72f + 0.45f * depthFrac;

        // Sparse huge chambers, mostly in the inner half.
        float hugeFreq = 0.00042f / MathF.Max(0.25f, cavernScale);
        float hugeN = _noise.CaveCavernNoise.Sample3D(p.X * hugeFreq + 63f, p.Y * hugeFreq, p.Z * hugeFreq);
        hugeN = Math.Clamp(hugeN * 0.5f + 0.5f, 0f, 1f);
        float huge = Smooth01(0.60f, 0.76f, hugeN) * Smooth01(0.28f, 0.62f, depthFrac);

        float open = MathF.Max(small * 0.82f, MathF.Max(medium * 0.75f, MathF.Max(caverns, huge)));
        open *= Math.Clamp(0.65f + blendedCaveDensity * 0.45f, 0.65f, 1.1f) * opennessScale;
        float detail = _noise.CaveDetailNoise.Sample3D(p.X * 0.018f, p.Y * 0.018f, p.Z * 0.018f);
        open = Math.Clamp(open + detail * 0.06f * open, 0f, 1.35f);
        open *= mouth;

        if (open > 0.16f)
            density = Math.Max(density, open * 1.15f - 0.05f);

        return density;
    }

    static float Smooth01(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
