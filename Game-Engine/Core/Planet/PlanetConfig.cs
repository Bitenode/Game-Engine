#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Biome.Graph;

namespace Game_Engine.Core.Planet;

public sealed class PlanetConfig
{
    public float Radius { get; set; } = 1000f;
    /// <summary>World-space uniform scale multiplier from the planet transform.</summary>
    public float WorldRadiusScale { get; set; } = 1f;
    public float EffectiveWorldRadius => Radius * MathF.Max(0.0001f, WorldRadiusScale);
    public float SeaLevel { get; set; } = 0.35f;
    public int MaxLodDepth { get; set; } = 8;

    /// <summary>Highest quadtree depth a large planet may use so near-camera spacing stays under a meter.</summary>
    public const int MaxLodDepthCap = 11;

    /// <summary>Reference radius the original play LOD depth and ~1.5 m vertex spacing were tuned for.</summary>
    public const float ReferenceRadius = 1000f;

    /// <summary>
    /// Continent and island layout was authored at <see cref="ReferenceRadius"/>.
    /// Planets larger than that keep the same spherical land layout, so a 10×
    /// planet grows its continents instead of shattering them into meter-scale islands.
    /// </summary>
    public float LayoutNoiseRadius => MathF.Min(MathF.Max(1f, Radius), ReferenceRadius);

    /// <summary>
    /// Authored mountain heights were hill-sized. Ranges are lifted by this factor
    /// so peaks read as mountains on the reference planet.
    /// </summary>
    public const float MountainHeightBoost = 3.5f;

    /// <summary>
    /// Meter scale for landforms authored at <see cref="ReferenceRadius"/>.
    /// A 10× planet grows those heights with its continents.
    /// </summary>
    public static float ReliefScale(float radius)
        => MathF.Max(1f, MathF.Max(1f, radius) / ReferenceRadius);

    /// <summary>Mountain height multiplier, including planet size and the range boost.</summary>
    public static float MountainReliefScale(float radius)
        => ReliefScale(radius) * MountainHeightBoost;

    /// <summary>
    /// Rim height of a volcano in meters. A radius given as an angle widens the cone with the
    /// planet, so the height grows with it and the slope stays as authored. A radius in meters
    /// (above 1.5) is the same cone at any size.
    /// </summary>
    public static float VolcanoHeightMeters(VolcanoRecipe volcano, float radius)
        => volcano.Radius > 1.5f ? volcano.Height : volcano.Height * ReliefScale(radius);

    /// <summary>True when this planet has volcanoes whose height depends on its size.</summary>
    public bool ScalesVolcanoes()
    {
        if (Volcanoes is not { Length: > 0 } || ReliefScale(Radius) <= 1f)
            return false;
        foreach (var v in Volcanoes)
            if (v.Radius <= 1.5f)
                return true;
        return false;
    }

    /// <summary>
    /// Soft ceiling for stacked plate, range, and plateau uplift.
    /// Planets with authored ranges get headroom for the boosted peaks.
    /// </summary>
    public float UpliftCapMeters()
    {
        float radius = MathF.Max(1f, Radius);
        float boost = MountainRanges is { Length: > 0 } ? MountainHeightBoost : 1f;
        float scale = ReliefScale(radius) * boost;
        return MathF.Max(95f * scale, radius * 0.115f * boost);
    }

    /// <summary>
    /// Highest crust above <see cref="Radius"/>, including boosted mountain ranges and scaled volcanoes.
    /// Collision and density bounds use this so peaks are not clipped.
    /// </summary>
    public float MaxSurfaceRelief()
    {
        float relief = BiomeAltitudeRelief();
        if (ScalesVolcanoes())
        {
            // The cone stands on inland ground, which grows with the planet too.
            float ground = 12f + 34f * ReliefScale(Radius);
            foreach (var v in Volcanoes)
                relief = MathF.Max(relief, VolcanoHeightMeters(v, Radius) + ground + 28f);
        }
        return relief;
    }

    /// <summary>
    /// Height that counts as altitude 1 for biome selection. Volcanoes are left out: a planet
    /// with one tall cone and no ranges would otherwise turn all its other land into lowland.
    /// </summary>
    public float BiomeAltitudeRelief()
    {
        float relief = 48f;
        if (Biomes != null)
        {
            foreach (var b in Biomes)
                relief = MathF.Max(relief, b.HeightAmplitude);
        }

        if (MountainRanges is { Length: > 0 })
        {
            float scale = MountainReliefScale(Radius);
            foreach (var range in MountainRanges)
                relief = MathF.Max(relief, range.Height * scale);
            relief = MathF.Max(relief, UpliftCapMeters());
        }

        return relief + 28f;
    }

    /// <summary>
    /// Conservative shell above the reference radius that still covers boosted peaks.
    /// Used where only the world radius is known, such as LOD ranking.
    /// </summary>
    public static float SurfaceShellMeters(float worldRadius)
    {
        float radius = MathF.Max(1f, worldRadius);
        float scale = MountainReliefScale(radius);
        return MathF.Max(140f * scale, radius * 0.115f * MountainHeightBoost) + 36f;
    }

    /// <summary>
    /// Whole-planet editor cover. Radius 1000 stays at depth 2. Larger planets
    /// split further so tall ranges are not coarse radial walls.
    /// </summary>
    public static int EditorCoverDepth(float worldRadius, int chunkSize)
    {
        float radius = MathF.Max(1f, worldRadius);
        if (radius <= ReferenceRadius * 1.5f)
            return 2;

        int chunk = Math.Max(1, chunkSize);
        float faceArc = MathF.PI * 0.5f * radius;
        int depth = 2;
        const float overviewSpacing = 36f;
        while (depth < 4)
        {
            float spacing = faceArc / ((1 << depth) * chunk);
            if (spacing <= overviewSpacing)
                break;
            depth++;
        }
        return depth;
    }

    /// <summary>
    /// Atmosphere thickness that still clears the highest crust, so a peak stays
    /// inside the planet sky instead of punching into the space skybox.
    /// </summary>
    public float SkyShellHeight(float authoredAtmosphereHeight)
        => MathF.Max(1f, authoredAtmosphereHeight) + MaxSurfaceRelief();

    /// <summary>Target crust vertex spacing in meters near the camera.</summary>
    public const float TargetVertexSpacingMeters = 0.85f;
    public int ChunkSize { get; set; } = 32;
    public float LodDistanceMultiplier { get; set; } = 5.0f;
    /// <summary>
    /// Multiplier applied to split distance checks. Lower values split less aggressively.
    /// </summary>
    public float SplitDistanceScale { get; set; } = 0.75f;
    public int Seed { get; set; } = 42;
    public bool EnableCaves { get; set; } = true;

    /// <summary>
    /// Runtime: camera is under the outer crust (caves). Surface walking stays false
    /// so LOD does not remesh the neighborhood into coarse volumetric chunks.
    /// </summary>
    [JsonIgnore]
    public bool CameraBelowCrust { get; set; }

    /// <summary>
    /// Runtime: camera is far from this planet (&gt; 2.2× world radius, e.g. on another planet
    /// in a multi-planet solar system). Distant planets keep coarse orbital LOD and skip
    /// underground cave &amp; 3D voxel-water generation until approached.
    /// </summary>
    [JsonIgnore]
    public bool CameraIsFarFromPlanet { get; set; }

    /// <summary>
    /// Editor only: keep every cube face split to at least <see cref="EditorMinLodDepth"/>,
    /// so the whole planet is meshed while the scene is open and Play has not started.
    /// </summary>
    [JsonIgnore]
    public bool EditorCoverWholePlanet { get; set; }

    /// <summary>Minimum LOD depth for <see cref="EditorCoverWholePlanet"/>. Depth 2 is 96 leaves.</summary>
    [JsonIgnore]
    public int EditorMinLodDepth { get; set; }

    /// <summary>Leaf count when every face is split to the same depth. Depth 0 is the 6 face roots.</summary>
    public static int LeafCountAtUniformDepth(int depth)
    {
        depth = Math.Clamp(depth, 0, MaxLodDepthCap);
        return 6 * (1 << (depth * 2));
    }

    /// <summary>
    /// LOD depth that keeps crust vertex spacing near <see cref="TargetVertexSpacingMeters"/>
    /// as radius grows. Radius 1000 and chunk 32 resolve to depth 6.
    /// </summary>
    public static int LodDepthForWorldRadius(float worldRadius, int chunkSize)
    {
        float radius = MathF.Max(1f, worldRadius);
        int chunk = Math.Max(1, chunkSize);
        float faceArc = MathF.PI * 0.5f * radius;
        int depth = 4;
        while (depth < MaxLodDepthCap)
        {
            float spacing = faceArc / ((1 << depth) * chunk);
            if (spacing <= TargetVertexSpacingMeters)
                break;
            depth++;
        }
        return Math.Clamp(depth, 4, MaxLodDepthCap);
    }

    /// <summary>
    /// Play leaf cap. Radius 1000 keeps 96 desktop leaves so the finer mesh still
    /// covers the ground around the camera. Xbox stays in the 64–88 range.
    /// Larger planets get extra leaves so the farther horizon can stay refined.
    /// </summary>
    public static int PlaySurfaceLeafCap(float worldRadius, int authored, bool xbox)
    {
        float radius = MathF.Max(1f, worldRadius);
        if (radius <= ReferenceRadius * 1.5f)
        {
            return xbox
                ? Math.Clamp(Math.Max(authored, 64), 64, 88)
                : Math.Clamp(Math.Max(authored, 96), 96, 96);
        }

        int extra = Math.Max(0, LodDepthForWorldRadius(radius, 32) - 5);
        int cap = xbox ? 88 + extra * 8 : 96 + extra * 36;
        return Math.Clamp(Math.Max(authored, cap), 96, xbox ? 128 : 288);
    }

    public BiomeDefinition[] Biomes { get; set; } = BiomeDefinition.AllPresets;

    /// <summary>
    /// Global cap for total quadtree leaves across all 6 faces.
    /// Reduces worst-case chunk explosion near the camera.
    /// </summary>
    public int MaxLeafNodes { get; set; } = 128;

    /// <summary>
    /// Hard cap for active chunk GameObjects kept around the player.
    /// Farther chunks are unloaded and regenerated when needed.
    /// </summary>
    public int MaxActiveChunks { get; set; } = 120;

    /// <summary>Cap completed mesh apply operations per update tick.</summary>
    public int MaxMeshAppliesPerUpdate { get; set; } = 32;

    /// <summary>Cap new mesh generation jobs scheduled per update tick.</summary>
    public int MaxGenerationSchedulesPerUpdate { get; set; } = 32;

    public float CaveFrequency { get; set; } = 0.02f;
    public float CaveThreshold { get; set; } = 0.18f;
    public float CaveDepth { get; set; } = 280f;

    public float TemperatureLatWeight { get; set; } = 1f;
    public float TemperatureNoiseWeight { get; set; } = 0.15f;
    public float MoistureNoiseScale { get; set; } = 3f;
    public float MacroFrequency { get; set; } = 0.0015f;
    public float RidgeStrength { get; set; } = 0f;
    public float BasinStrength { get; set; } = 0f;
    public float TemperatureBias { get; set; } = 0f;
    public float MoistureBias { get; set; } = 0f;
    /// <summary>Temperature drop over normalized altitude [0,1]. Peaks cool toward tundra/snow.</summary>
    public float AltitudeLapseRate { get; set; } = 0.35f;
    /// <summary>Extra moisture near compiled ocean / river / lake (0–1 boost scale).</summary>
    public float WaterMoistureBoost { get; set; } = 0.35f;
    /// <summary>Moisture drop on the lee side of ridges (scales with <see cref="RidgeStrength"/>).</summary>
    public float RainShadowStrength { get; set; } = 0.45f;
    /// <summary>Angular width of rain-shadow falloff from RainShadow graph nodes.</summary>
    public float RainShadowWidth { get; set; } = 0.12f;
    /// <summary>Scales shore sand blend weight by local climate moisture (0 = geometric only).</summary>
    public float ShoreClimateBias { get; set; } = 0.35f;
    /// <summary>Normalized altitude above which climate snow appears (from Season node).</summary>
    public float SnowLineAltitude { get; set; } = 0.72f;
    /// <summary>Phase offset for the season sine wave (from Season node, 0–1).</summary>
    public float SeasonPhase { get; set; }
    /// <summary>Global Life output-port scale (fauna + flora densities). 1 = unchanged.</summary>
    [JsonIgnore] public float LifeScale { get; set; } = 1f;
    /// <summary>Global Scatter output-port scale (rock/debris density). 1 = unchanged.</summary>
    [JsonIgnore] public float ScatterScale { get; set; } = 1f;
    /// <summary>Global Atmosphere output-port scale (Rayleigh/Mie + cloud coverage). 1 = unchanged.</summary>
    [JsonIgnore] public float AtmosphereScale { get; set; } = 1f;
    public float AltitudeWeight { get; set; } = 0.3f;
    public bool UseSelectClassifier { get; set; }
    public float AltitudeSeaLevel { get; set; }
    public float AltitudeMaxHeight { get; set; } = 1f;
    public float EdgeDistortionFreq { get; set; } = 0.01f;
    public float EdgeDistortionAmp { get; set; } = 0.1f;

    /// <summary>
    /// When true, bake D8 flow-accumulation river channels once from the height LUT.
    /// Noise rivers remain the default (this flag stays false).
    /// </summary>
    public bool UseFlowAccumulationRivers { get; set; } = false;
    /// <summary>Carve depth for flow-accumulation channels (planet-local units).</summary>
    public float FlowRiverDepth { get; set; } = 4f;
    /// <summary>Normalized flow threshold (0–1) before a cell becomes a river channel.</summary>
    public float FlowRiverThreshold { get; set; } = 0.72f;

    public bool EnableAdaptiveScheduling { get; set; } = true;
    public int AdaptiveMinScheduleBudget { get; set; } = 12;
    public int AdaptiveMaxScheduleBudget { get; set; } = 64;
    public float AdaptiveMotionBoost { get; set; } = 1.0f;
    public float AdaptiveAltitudeBoost { get; set; } = 0.6f;
    public float AdaptiveActiveChunkBoost { get; set; } = 0.35f;
    public float MergeDistanceScale { get; set; } = 1.35f;

    public bool HasRiver { get; set; } = false;
    public float RiverWidth { get; set; } = 0.02f;
    public float RiverDepth { get; set; } = 5f;
    public float RiverFrequency { get; set; } = 0.003f;
    public float RiverMeander { get; set; } = 0.5f;
    public string[] RiverAllowedBiomes { get; set; } = System.Array.Empty<string>();

    /// <summary>Graph-authored water bodies (ocean / lake / pond). Empty = legacy sea-level shell.</summary>
    public PlanetWaterBody[] WaterBodies { get; set; } = Array.Empty<PlanetWaterBody>();
    /// <summary>Graph-authored rivers and streams.</summary>
    public PlanetWaterPath[] WaterPaths { get; set; } = Array.Empty<PlanetWaterPath>();

    public const int MaxWaterBodies = 8;
    public bool HasCompiledWaterBodies => WaterBodies != null && WaterBodies.Length > 0;
    public bool NeedsRiverNoise =>
        HasRiver
        || UseFlowAccumulationRivers
        || (WaterPaths != null && WaterPaths.Length > 0);

    /// <summary>
    /// Deprecated as a surface-mesh trigger. Kept for cave-band leaf refinement only
    /// (fine leaves near the camera may generate crust cave meshes).
    /// </summary>
    public float VolumetricMaxCellSize { get; set; } = 3.5f;

    /// <summary>
    /// Generate Lengyel transition cells on volumetric LOD seams. Default on (full 512-entry table).
    /// Set false, or <c>TransvoxelMesher.EnableTransitionCells = false</c>, if a case still fans.
    /// </summary>
    public bool EnableTransvoxelTransitions { get; set; } = true;

    /// <summary>Signed-density iso-surface search range around the procedural surface radius.</summary>
    public float VoxelIsoSearchRange { get; set; } = 96f;

    /// <summary>Number of radial samples used to detect an iso-surface crossing.</summary>
    public int VoxelIsoSearchSteps { get; set; } = 20;

    /// <summary>Max voxel edit commands consumed per chunk update.</summary>
    public int MaxEditCommandsPerUpdate { get; set; } = 8;

    /// <summary>Max leaves marked dirty by manipulation edits per chunk update.</summary>
    public int MaxEditDirtyLeavesPerUpdate { get; set; } = 96;

    // Biome ecosystem/weather defaults
    public int WeatherSeed { get; set; } = 1337;
    public float SeasonLengthMinutes { get; set; } = 18f;
    public float GlobalWeatherIntensity { get; set; } = 1f;
    public float GlobalWindMultiplier { get; set; } = 1f;
    public int MaxVegetationInstances { get; set; } = 50000;
    public int MaxVegetationSpawnsPerUpdate { get; set; } = 256;

    /// <summary>Hash of last compiled biome graph recipe (chunk cache key).</summary>
    [JsonIgnore]
    public ulong RecipeHash { get; set; }

    /// <summary>Compiled scalar subgraph program and per-node mask slots from the biome graph.</summary>
    [JsonIgnore] public CompiledScalarGraph? ScalarGraph { get; set; }
    [JsonIgnore] public int HeightProgramSlot { get; set; } = -1;
    [JsonIgnore] public Dictionary<string, int> NodeMaskSlots { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Compiled continent / crater / volcano / cliff / landform tables from the biome graph.</summary>
    [JsonIgnore] public ContinentRecipe[] Continents { get; set; } = Array.Empty<ContinentRecipe>();
    [JsonIgnore] public CraterRecipe[] Craters { get; set; } = Array.Empty<CraterRecipe>();
    [JsonIgnore] public VolcanoRecipe[] Volcanoes { get; set; } = Array.Empty<VolcanoRecipe>();
    [JsonIgnore] public CliffRecipe[] Cliffs { get; set; } = Array.Empty<CliffRecipe>();
    [JsonIgnore] public DomainWarpRecipe[] DomainWarps { get; set; } = Array.Empty<DomainWarpRecipe>();
    [JsonIgnore] public MountainRangeRecipe[] MountainRanges { get; set; } = Array.Empty<MountainRangeRecipe>();
    [JsonIgnore] public CanyonRecipe[] Canyons { get; set; } = Array.Empty<CanyonRecipe>();
    [JsonIgnore] public PlateauRecipe[] Plateaus { get; set; } = Array.Empty<PlateauRecipe>();
    [JsonIgnore] public TerraceRecipe[] Terraces { get; set; } = Array.Empty<TerraceRecipe>();
    [JsonIgnore] public ArchipelagoRecipe[] Archipelagos { get; set; } = Array.Empty<ArchipelagoRecipe>();
    [JsonIgnore] public SandDunesRecipe[] SandDunes { get; set; } = Array.Empty<SandDunesRecipe>();
    [JsonIgnore] public GlacierRecipe[] Glaciers { get; set; } = Array.Empty<GlacierRecipe>();
    [JsonIgnore] public TectonicPlatesRecipe[] TectonicPlates { get; set; } = Array.Empty<TectonicPlatesRecipe>();
    [JsonIgnore] public LatitudeBandRecipe[] LatitudeBands { get; set; } = Array.Empty<LatitudeBandRecipe>();
    [JsonIgnore] public IceSheetRecipe[] IceSheets { get; set; } = Array.Empty<IceSheetRecipe>();
    [JsonIgnore] public WetlandRecipe[] Wetlands { get; set; } = Array.Empty<WetlandRecipe>();
    [JsonIgnore] public WaterfallSpringRecipe[] WaterfallSprings { get; set; } = Array.Empty<WaterfallSpringRecipe>();
    [JsonIgnore] public GeyserRecipe[] Geysers { get; set; } = Array.Empty<GeyserRecipe>();
    [JsonIgnore] public LavaRiverRecipe[] LavaRivers { get; set; } = Array.Empty<LavaRiverRecipe>();
    [JsonIgnore] public CoralReefRecipe[] CoralReefs { get; set; } = Array.Empty<CoralReefRecipe>();
    [JsonIgnore] public CaveBiomeRecipe[] CaveBiomes { get; set; } = Array.Empty<CaveBiomeRecipe>();
    [JsonIgnore] public EcotoneRecipe[] Ecotones { get; set; } = Array.Empty<EcotoneRecipe>();
    [JsonIgnore] public LandmarkPoiRecipe[] LandmarkPois { get; set; } = Array.Empty<LandmarkPoiRecipe>();
    /// <summary>
    /// Active runtime flattened building pad for streamed landmark POIs (cell POIs on large
    /// planets and micro-relief leveling on primary pads) without mutating baked cubemaps or digs.
    /// </summary>
    public readonly struct RuntimeLandmarkPad
    {
        public readonly string Key;
        public readonly System.Numerics.Vector3 Dir;
        public readonly float PadHeight;
        public readonly float FlatAng;
        public readonly float OuterAng;
        public readonly float CosOuter;

        public RuntimeLandmarkPad(string key, System.Numerics.Vector3 dir, float padHeight, float flatAng, float outerAng)
        {
            Key = key ?? "";
            Dir = dir.LengthSquared() > 1e-12f ? System.Numerics.Vector3.Normalize(dir) : System.Numerics.Vector3.UnitY;
            PadHeight = padHeight;
            FlatAng = MathF.Max(1e-5f, flatAng);
            OuterAng = MathF.Max(FlatAng + 1e-5f, outerAng);
            CosOuter = MathF.Cos(OuterAng);
        }
    }

    readonly object _runtimePadsLock = new();
    RuntimeLandmarkPad[] _runtimeLandmarkPads = Array.Empty<RuntimeLandmarkPad>();
    int _runtimeLandmarkPadVersion;

    /// <summary>Lock-free snapshot of active runtime building flatten pads.</summary>
    [JsonIgnore] public RuntimeLandmarkPad[] RuntimeLandmarkPads => System.Threading.Volatile.Read(ref _runtimeLandmarkPads);
    /// <summary>Incremented whenever <see cref="RuntimeLandmarkPads"/> changes (used by chunk mesh cache keys).</summary>
    [JsonIgnore] public int RuntimeLandmarkPadVersion => System.Threading.Volatile.Read(ref _runtimeLandmarkPadVersion);

    public void SetRuntimeLandmarkPad(RuntimeLandmarkPad pad)
    {
        lock (_runtimePadsLock)
        {
            var cur = _runtimeLandmarkPads;
            for (int i = 0; i < cur.Length; i++)
            {
                if (string.Equals(cur[i].Key, pad.Key, StringComparison.Ordinal))
                {
                    var repl = (RuntimeLandmarkPad[])cur.Clone();
                    repl[i] = pad;
                    System.Threading.Volatile.Write(ref _runtimeLandmarkPads, repl);
                    System.Threading.Interlocked.Increment(ref _runtimeLandmarkPadVersion);
                    return;
                }
            }
            var next = new RuntimeLandmarkPad[cur.Length + 1];
            Array.Copy(cur, next, cur.Length);
            next[cur.Length] = pad;
            System.Threading.Volatile.Write(ref _runtimeLandmarkPads, next);
            System.Threading.Interlocked.Increment(ref _runtimeLandmarkPadVersion);
        }
    }

    public bool RemoveRuntimeLandmarkPad(string key)
    {
        lock (_runtimePadsLock)
        {
            var cur = _runtimeLandmarkPads;
            int idx = -1;
            for (int i = 0; i < cur.Length; i++)
            {
                if (string.Equals(cur[i].Key, key, StringComparison.Ordinal)) { idx = i; break; }
            }
            if (idx < 0) return false;
            var next = cur.Length == 1 ? Array.Empty<RuntimeLandmarkPad>() : new RuntimeLandmarkPad[cur.Length - 1];
            if (idx > 0) Array.Copy(cur, 0, next, 0, idx);
            if (idx + 1 < cur.Length) Array.Copy(cur, idx + 1, next, idx, cur.Length - idx - 1);
            System.Threading.Volatile.Write(ref _runtimeLandmarkPads, next);
            System.Threading.Interlocked.Increment(ref _runtimeLandmarkPadVersion);
            return true;
        }
    }

    public void ClearRuntimeLandmarkPads()
    {
        lock (_runtimePadsLock)
        {
            if (_runtimeLandmarkPads.Length == 0) return;
            System.Threading.Volatile.Write(ref _runtimeLandmarkPads, Array.Empty<RuntimeLandmarkPad>());
            System.Threading.Interlocked.Increment(ref _runtimeLandmarkPadVersion);
        }
    }

    /// <summary>
    /// Precomputed pad elevations for each LandmarkPOI anchor (same order as
    /// <see cref="PlanetSurfaceUtility.GetLandmarkPoiAnchors"/>). Built during cubemap bake
    /// so flatten can level every sample toward the building foundation height.
    /// </summary>
    [JsonIgnore] public float[][]? LandmarkPadHeights { get; set; }
    [JsonIgnore] public ClearingRecipe[] Clearings { get; set; } = Array.Empty<ClearingRecipe>();
    [JsonIgnore] public SnowDriftRecipe[] SnowDrifts { get; set; } = Array.Empty<SnowDriftRecipe>();
    [JsonIgnore] public PlanetaryRingsRecipe[] PlanetaryRings { get; set; } = Array.Empty<PlanetaryRingsRecipe>();
    [JsonIgnore] public AuroraRecipe[] Auroras { get; set; } = Array.Empty<AuroraRecipe>();
    [JsonIgnore] public PlanetPhysicsRecipe[] PlanetPhysics { get; set; } = Array.Empty<PlanetPhysicsRecipe>();
    [JsonIgnore] public AmbientSoundscapeRecipe[] AmbientSoundscapes { get; set; } = Array.Empty<AmbientSoundscapeRecipe>();
    /// <summary>When true, chunks build 3D volumetric Transvoxel water meshes instead of 2D surface patches.</summary>
    public bool UseVoxelWater { get; set; } = false;
    /// <summary>3D voxel resolution per chunk for volumetric voxel water (8..32).</summary>
    public int VoxelWaterResolution { get; set; } = 16;
    /// <summary>When true, caves and player-dug trenches below the local water table fill with voxel water.</summary>
    public bool VoxelWaterFloodCaves { get; set; } = true;
    [JsonIgnore] public Game_Engine.Core.Noise.SimplexNoise? GeologyNoise { get; set; }
    [JsonIgnore] public Game_Engine.Core.Noise.CellularNoise? GeologyCellular { get; set; }
    [JsonIgnore] public Game_Engine.Core.Noise.ValueNoise? ValueNoise { get; set; }
    [JsonIgnore] public Game_Engine.Core.Noise.PerlinNoise? PerlinNoise { get; set; }
    [JsonIgnore] public Game_Engine.Core.Noise.WhiteNoise? WhiteNoise { get; set; }
    [JsonIgnore] public Game_Engine.Core.Noise.PeriodicNoise? PeriodicNoise { get; set; }
    [JsonIgnore] public Game_Engine.Core.Noise.CurlNoise? CurlNoise { get; set; }

    /// <summary>
    /// Samples effective surface gravity (m/s^2) at the given unit sphere direction and normalized altitude [0..1].
    /// Returns 9.81 when no <see cref="PlanetPhysics"/> nodes are compiled.
    /// </summary>
    public float SampleSurfaceGravity(System.Numerics.Vector3 sphereDir, float normalizedAlt = 0.5f, BiomeMap? biomeMap = null)
    {
        var list = PlanetPhysics;
        if (list == null || list.Length == 0) return 9.81f;
        float wSum = 0f;
        float gSum = 0f;
        for (int i = 0; i < list.Length; i++)
        {
            float w = EvalPhysicsZoneWeight(list[i], sphereDir, normalizedAlt, biomeMap);
            if (w <= 1e-4f) continue;
            wSum += w;
            gSum += MathF.Max(0.05f, list[i].SurfaceGravity) * w;
        }
        return wSum > 1e-4f ? gSum / wSum : 9.81f;
    }

    /// <summary>
    /// Samples effective air drag multiplier at the given unit sphere direction and normalized altitude [0..1].
    /// Returns 1.0 when no <see cref="PlanetPhysics"/> nodes are compiled.
    /// </summary>
    public float SampleAirDragMultiplier(System.Numerics.Vector3 sphereDir, float normalizedAlt = 0.5f, BiomeMap? biomeMap = null)
    {
        var list = PlanetPhysics;
        if (list == null || list.Length == 0) return 1f;
        float wSum = 0f;
        float dSum = 0f;
        for (int i = 0; i < list.Length; i++)
        {
            float w = EvalPhysicsZoneWeight(list[i], sphereDir, normalizedAlt, biomeMap);
            if (w <= 1e-4f) continue;
            wSum += w;
            dSum += MathF.Max(0f, list[i].AirDragMultiplier) * w;
        }
        return wSum > 1e-4f ? dSum / wSum : 1f;
    }

    /// <summary>
    /// Samples effective jump height scale at the given unit sphere direction and normalized altitude [0..1].
    /// Returns 1.0 when no <see cref="PlanetPhysics"/> nodes are compiled.
    /// </summary>
    public float SampleJumpHeightScale(System.Numerics.Vector3 sphereDir, float normalizedAlt = 0.5f, BiomeMap? biomeMap = null)
    {
        var list = PlanetPhysics;
        if (list == null || list.Length == 0) return 1f;
        float wSum = 0f;
        float jSum = 0f;
        for (int i = 0; i < list.Length; i++)
        {
            float w = EvalPhysicsZoneWeight(list[i], sphereDir, normalizedAlt, biomeMap);
            if (w <= 1e-4f) continue;
            wSum += w;
            jSum += MathF.Max(0.1f, list[i].JumpHeightScale) * w;
        }
        return wSum > 1e-4f ? jSum / wSum : 1f;
    }

    float EvalPhysicsZoneWeight(PlanetPhysicsRecipe p, System.Numerics.Vector3 sphereDir, float normalizedAlt, BiomeMap? biomeMap)
    {
        float minA = MathF.Min(p.ZoneMinAltitude, p.ZoneMaxAltitude);
        float maxA = MathF.Max(p.ZoneMinAltitude, p.ZoneMaxAltitude);
        if (normalizedAlt < minA - 0.05f || normalizedAlt > maxA + 0.05f)
            return 0f;
        float altW = 1f;
        if (normalizedAlt < minA)
            altW = Math.Clamp((normalizedAlt - (minA - 0.05f)) / 0.05f, 0f, 1f);
        else if (normalizedAlt > maxA)
            altW = Math.Clamp(((maxA + 0.05f) - normalizedAlt) / 0.05f, 0f, 1f);

        float mask = PlanetSurfaceUtility.SampleNodeMask(this, p.NodeId, sphereDir, normalizedAlt);
        float w = altW * mask;
        if (w <= 1e-4f) return 0f;

        if (!string.IsNullOrWhiteSpace(p.TargetBiome) && biomeMap != null)
        {
            var blends = biomeMap.GetBiomes(sphereDir, normalizedAlt);
            float bw = 0f;
            for (int b = 0; b < blends.Length; b++)
            {
                if (string.Equals(blends[b].Biome.Name, p.TargetBiome, StringComparison.OrdinalIgnoreCase))
                    bw += blends[b].Weight;
            }
            w *= Math.Clamp(bw * 1.5f, 0f, 1f);
        }
        return w;
    }
}
