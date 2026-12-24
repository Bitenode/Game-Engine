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
        depth = Math.Clamp(depth, 0, 8);
        return 6 * (1 << (depth * 2));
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
    [JsonIgnore] public Game_Engine.Core.Noise.SimplexNoise? GeologyNoise { get; set; }
    [JsonIgnore] public Game_Engine.Core.Noise.CellularNoise? GeologyCellular { get; set; }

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
