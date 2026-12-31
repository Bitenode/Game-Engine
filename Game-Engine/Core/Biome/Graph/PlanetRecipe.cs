#nullable enable
using System;
using System.Collections.Generic;

namespace Game_Engine.Core.Biome.Graph;

/// <summary>
/// Compile-time planet recipe produced by <see cref="BiomeGraph.Compile"/>.
/// Climate, geology, classifier, cave, and output-port payloads, plus
/// life/scatter/atmosphere/geology feature tables and compiled scalar subgraphs.
/// </summary>
public sealed class PlanetRecipe
{
    public ClimateRecipe Climate { get; set; } = new();
    public GeologyRecipe Geology { get; set; } = new();
    public BiomeClassifierRecipe Classifier { get; set; } = new();
    public CaveRecipe Cave { get; set; } = new();
    public GraphPortRecipe Life { get; set; } = new();
    public GraphPortRecipe Scatter { get; set; } = new();
    public GraphPortRecipe Atmosphere { get; set; } = new();

    /// <summary>Compiled scalar subgraph program for runtime mask and height evaluation.</summary>
    public CompiledScalarGraph? ScalarGraph { get; set; }
    public int HeightProgramSlot { get; set; } = -1;
    public Dictionary<string, int> NodeMaskSlots { get; set; } = new(StringComparer.Ordinal);

    // Feature tables
    public ContinentRecipe[] Continents { get; set; } = Array.Empty<ContinentRecipe>();
    public CraterRecipe[] Craters { get; set; } = Array.Empty<CraterRecipe>();
    public VolcanoRecipe[] Volcanoes { get; set; } = Array.Empty<VolcanoRecipe>();
    public CliffRecipe[] Cliffs { get; set; } = Array.Empty<CliffRecipe>();
    public DomainWarpRecipe[] DomainWarps { get; set; } = Array.Empty<DomainWarpRecipe>();
    public MountainRangeRecipe[] MountainRanges { get; set; } = Array.Empty<MountainRangeRecipe>();
    public CanyonRecipe[] Canyons { get; set; } = Array.Empty<CanyonRecipe>();
    public PlateauRecipe[] Plateaus { get; set; } = Array.Empty<PlateauRecipe>();
    public TerraceRecipe[] Terraces { get; set; } = Array.Empty<TerraceRecipe>();
    public ArchipelagoRecipe[] Archipelagos { get; set; } = Array.Empty<ArchipelagoRecipe>();
    public SandDunesRecipe[] SandDunes { get; set; } = Array.Empty<SandDunesRecipe>();
    public GlacierRecipe[] Glaciers { get; set; } = Array.Empty<GlacierRecipe>();
    public TectonicPlatesRecipe[] TectonicPlates { get; set; } = Array.Empty<TectonicPlatesRecipe>();
    public ClimateNodeRecipe[] ClimateNodes { get; set; } = Array.Empty<ClimateNodeRecipe>();
    public RainShadowRecipe[] RainShadows { get; set; } = Array.Empty<RainShadowRecipe>();
    public SeasonRecipe[] Seasons { get; set; } = Array.Empty<SeasonRecipe>();
    public LatitudeBandRecipe[] LatitudeBands { get; set; } = Array.Empty<LatitudeBandRecipe>();
    public FloraLayerRecipe[] FloraLayers { get; set; } = Array.Empty<FloraLayerRecipe>();
    public ScatterLayerRecipe[] ScatterLayers { get; set; } = Array.Empty<ScatterLayerRecipe>();
    public FaunaLayerRecipe[] FaunaLayers { get; set; } = Array.Empty<FaunaLayerRecipe>();
    public UnderwaterLifeRecipe[] UnderwaterLife { get; set; } = Array.Empty<UnderwaterLifeRecipe>();
    public ResourceVeinRecipe[] ResourceVeins { get; set; } = Array.Empty<ResourceVeinRecipe>();
    public AtmosphereNodeRecipe[] AtmosphereNodes { get; set; } = Array.Empty<AtmosphereNodeRecipe>();
    public WeatherProfileRecipe[] WeatherProfiles { get; set; } = Array.Empty<WeatherProfileRecipe>();
    public CloudLayerRecipe[] CloudLayers { get; set; } = Array.Empty<CloudLayerRecipe>();
    public IceSheetRecipe[] IceSheets { get; set; } = Array.Empty<IceSheetRecipe>();
    public WetlandRecipe[] Wetlands { get; set; } = Array.Empty<WetlandRecipe>();
    //  Hydrology, Caves & Hazards
    public WaterfallSpringRecipe[] WaterfallSprings { get; set; } = Array.Empty<WaterfallSpringRecipe>();
    public GeyserRecipe[] Geysers { get; set; } = Array.Empty<GeyserRecipe>();
    public LavaRiverRecipe[] LavaRivers { get; set; } = Array.Empty<LavaRiverRecipe>();
    public CoralReefRecipe[] CoralReefs { get; set; } = Array.Empty<CoralReefRecipe>();
    public CaveBiomeRecipe[] CaveBiomes { get; set; } = Array.Empty<CaveBiomeRecipe>();
    //  Ecosystem, POI, Visual, Physics & Audio
    public EcotoneRecipe[] Ecotones { get; set; } = Array.Empty<EcotoneRecipe>();
    public LandmarkPoiRecipe[] LandmarkPois { get; set; } = Array.Empty<LandmarkPoiRecipe>();
    public ClearingRecipe[] Clearings { get; set; } = Array.Empty<ClearingRecipe>();
    public SnowDriftRecipe[] SnowDrifts { get; set; } = Array.Empty<SnowDriftRecipe>();
    public PlanetaryRingsRecipe[] PlanetaryRings { get; set; } = Array.Empty<PlanetaryRingsRecipe>();
    public AuroraRecipe[] Auroras { get; set; } = Array.Empty<AuroraRecipe>();
    public PlanetPhysicsRecipe[] PlanetPhysics { get; set; } = Array.Empty<PlanetPhysicsRecipe>();
    public AmbientSoundscapeRecipe[] AmbientSoundscapes { get; set; } = Array.Empty<AmbientSoundscapeRecipe>();
    //  Voxel Water
    public bool UseVoxelWater { get; set; } = false;
    public int VoxelWaterResolution { get; set; } = 16;
    public bool VoxelWaterFloodCaves { get; set; } = true;
}

public sealed class ClimateRecipe
{
    public float TemperatureLatWeight { get; set; } = 1f;
    public float TemperatureNoiseWeight { get; set; } = 0.15f;
    public float MoistureNoiseScale { get; set; } = 3f;
    public float AltitudeSeaLevel { get; set; }
    public float AltitudeMaxHeight { get; set; } = 1f;
    public float AltitudeWeight { get; set; } = 0.3f;
    /// <summary>Temperature drop over normalized altitude.</summary>
    public float AltitudeLapseRate { get; set; } = 0.35f;
    public float RainShadowStrength { get; set; } = 0.45f;
    public float WaterMoistureBoost { get; set; } = 0.35f;
    public bool HasAltitudeFromGraph { get; set; }
}

public sealed class GeologyRecipe
{
    public float HeightAmplitude { get; set; } = 50f;
    public float NoiseFrequency { get; set; } = 0.005f;
    public int NoiseOctaves { get; set; } = 6;
    public string NoiseMode { get; set; } = "FBM";
    public float NoiseLacunarity { get; set; } = 2f;
    public float NoisePersistence { get; set; } = 0.5f;
    public float ErosionStrength { get; set; }
    public float ErosionFrequency { get; set; } = 0.01f;
    public int ErosionOctaves { get; set; } = 4;
    public float MacroFrequency { get; set; } = 0.0015f;
}

/// <summary>One compiled BiomeSelect climate box, usually copied from a named preset.</summary>
public sealed class BiomeSelectRule
{
    public string BiomeName { get; set; } = "";
    public int LayerIndex { get; set; }
    public float MinTemperature { get; set; }
    public float MaxTemperature { get; set; } = 1f;
    public float MinMoisture { get; set; }
    public float MaxMoisture { get; set; } = 1f;
    public float MinAltitude { get; set; }
    public float MaxAltitude { get; set; } = 1f;
}

public sealed class BiomeClassifierRecipe
{
    public bool UseSelectClassifier { get; set; }
    public BiomeSelectRule[] Rules { get; set; } = Array.Empty<BiomeSelectRule>();
}

public sealed class CaveRecipe
{
    public bool Enable { get; set; } = true;
    public float Frequency { get; set; } = 0.02f;
    public float Threshold { get; set; } = 0.18f;
}

/// <summary>Compiled Output.Life / Scatter / Atmosphere payload for later phases.</summary>
public sealed class GraphPortRecipe
{
    public bool Connected { get; set; }
    public string NodeId { get; set; } = "";
    public string NodeType { get; set; } = "";
    public string NodeName { get; set; } = "";
    public string PortName { get; set; } = "";
    public float EvaluatedValue { get; set; }
}

// ── Geology ──

public sealed class ContinentRecipe
{
    public string NodeId { get; set; } = "";
    public float Frequency { get; set; } = 0.0015f;
    public float Threshold { get; set; } = 0.45f;
    public float Strength { get; set; } = 1f;
    public int Seed { get; set; }
}

public sealed class CraterRecipe
{
    public string NodeId { get; set; } = "";
    public float Radius { get; set; } = 0.08f;
    public float Depth { get; set; } = 25f;
    public float RimHeight { get; set; } = 8f;
    public float Density { get; set; } = 0.35f;
    public int Seed { get; set; }
}

public sealed class VolcanoRecipe
{
    public string NodeId { get; set; } = "";
    public float Radius { get; set; } = 0.08f;
    public float Height { get; set; } = 85f;
    public float CalderaRadius { get; set; } = 0.028f;
    public string LavaBiomeName { get; set; } = "Volcanic";
    public float Density { get; set; } = 0.18f;
    public int Seed { get; set; }
}

public sealed class CliffRecipe
{
    public string NodeId { get; set; } = "";
    public float Strength { get; set; } = 1.35f;
    public float Frequency { get; set; } = 0.0065f;
    public float SlopeBias { get; set; } = 0.55f;
}

public sealed class DomainWarpRecipe
{
    public string NodeId { get; set; } = "";
    public float Strength { get; set; } = 0.15f;
    public float Frequency { get; set; } = 0.004f;
    public int Octaves { get; set; } = 3;
    public int Seed { get; set; }
}

public sealed class MountainRangeRecipe
{
    public string NodeId { get; set; } = "";
    public float Height { get; set; } = 110f;
    public float Frequency { get; set; } = 0.0022f;
    public float Sharpness { get; set; } = 2.2f;
    public float WarpStrength { get; set; } = 0.35f;
    public int RidgeCount { get; set; } = 3;
    public int Seed { get; set; }
}

public sealed class CanyonRecipe
{
    public string NodeId { get; set; } = "";
    public float Depth { get; set; } = 45f;
    public float Width { get; set; } = 0.045f;
    public float WallSteepness { get; set; } = 3.0f;
    public float Frequency { get; set; } = 0.003f;
    public float Meander { get; set; } = 0.6f;
    public int TerraceSteps { get; set; } = 3;
    public int Seed { get; set; }
}

public sealed class PlateauRecipe
{
    public string NodeId { get; set; } = "";
    public float Height { get; set; } = 55f;
    public float TopFlatness { get; set; } = 0.85f;
    public float RimSteepness { get; set; } = 4.0f;
    public float Frequency { get; set; } = 0.0028f;
    public float Threshold { get; set; } = 0.58f;
    public int Seed { get; set; }
}

public sealed class TerraceRecipe
{
    public string NodeId { get; set; } = "";
    public int StepCount { get; set; } = 6;
    public float Sharpness { get; set; } = 0.75f;
    public float MinAltitude { get; set; } = 0.15f;
    public float MaxAltitude { get; set; } = 0.85f;
    public float Strength { get; set; } = 1f;
}

public sealed class ArchipelagoRecipe
{
    public string NodeId { get; set; } = "";
    public float IslandScale { get; set; } = 0.012f;
    public float Density { get; set; } = 0.45f;
    public float MaxHeight { get; set; } = 38f;
    public float AtollRingBias { get; set; } = 0.35f;
    public bool OceanOnly { get; set; } = true;
    public int Seed { get; set; }
}

public sealed class SandDunesRecipe
{
    public string NodeId { get; set; } = "";
    public float Amplitude { get; set; } = 7.5f;
    public float Wavelength { get; set; } = 0.035f;
    public float WindDirectionDeg { get; set; } = 35f;
    public float Asymmetry { get; set; } = 0.65f;
    public string TargetBiome { get; set; } = "Desert";
    public int Seed { get; set; }
}

public sealed class GlacierRecipe
{
    public string NodeId { get; set; } = "";
    public float Depth { get; set; } = 36f;
    public float Width { get; set; } = 0.04f;
    public float Frequency { get; set; } = 0.004f;
    public float MinLatitude { get; set; } = 0.55f;
    public float FjordCarveDepth { get; set; } = 22f;
    public float IceBias { get; set; } = 0.8f;
    public int Seed { get; set; }
}

public sealed class TectonicPlatesRecipe
{
    public string NodeId { get; set; } = "";
    public int PlateCount { get; set; } = 12;
    public float BoundaryWidth { get; set; } = 0.09f;
    public float UpliftHeight { get; set; } = 65f;
    public float TrenchDepth { get; set; } = 45f;
    public float Jitter { get; set; } = 0.85f;
    public int Seed { get; set; }
}

// ── Climate ──

public sealed class ClimateNodeRecipe
{
    public string NodeId { get; set; } = "";
    public float LatitudeWeight { get; set; } = 1f;
    public float AltitudeLapse { get; set; } = 0.45f;
    public float MoistureWeight { get; set; } = 1f;
    public float NoiseWeight { get; set; } = 0.12f;
}

public sealed class RainShadowRecipe
{
    public string NodeId { get; set; } = "";
    public float Strength { get; set; } = 0.55f;
    public float Width { get; set; } = 0.12f;
    public float RidgeFrequency { get; set; } = 0.008f;
}

public sealed class SeasonRecipe
{
    public string NodeId { get; set; } = "";
    public float GrowthMultiplier { get; set; } = 1f;
    public float SnowLineAltitude { get; set; } = 0.72f;
    public float SeasonPhase { get; set; }
}

public sealed class LatitudeBandRecipe
{
    public string NodeId { get; set; } = "";
    public float MinLatitude { get; set; } = -0.35f;
    public float MaxLatitude { get; set; } = 0.35f;
    public float TemperatureBias { get; set; }
    public float MoistureBias { get; set; }
    public string BandName { get; set; } = "Temperate";
}

// ── Life / scatter ──

public sealed class FloraLayerRecipe
{
    public string NodeId { get; set; } = "";
    public string ProfileId { get; set; } = "Forest";
    public string TargetBiome { get; set; } = "";
    public float GrassDensity { get; set; } = 0.8f;
    public float BushDensity { get; set; } = 0.25f;
    public float TreeDensity { get; set; } = 0.6f;
    public float Patchiness { get; set; } = 0.45f;
    public float MinSlope { get; set; }
    public float MaxSlope { get; set; } = 35f;
    public float MinAltitude { get; set; }
    public float MaxAltitude { get; set; } = 0.85f;
    public float GrowthTemperatureMin { get; set; } = 0.2f;
    public float GrowthTemperatureMax { get; set; } = 0.8f;
    public float GrowthMoistureMin { get; set; } = 0.2f;
    public float GrowthMoistureMax { get; set; } = 0.9f;
}

public sealed class ScatterLayerRecipe
{
    public string NodeId { get; set; } = "";
    public string ProfileId { get; set; } = "Default";
    public string TargetBiome { get; set; } = "";
    public float RockDensity { get; set; } = 0.4f;
    public float DebrisDensity { get; set; } = 0.2f;
    public float MinSlope { get; set; }
    public float MaxSlope { get; set; } = 55f;
    public float MinAltitude { get; set; }
    public float MaxAltitude { get; set; } = 1f;
    public string ScatterType { get; set; } = "Rock"; // Rock / Debris / Prop
}

public sealed class FaunaLayerRecipe
{
    public string NodeId { get; set; } = "";
    public string SpeciesId { get; set; } = "Deer";
    public string TargetBiome { get; set; } = "";
    public float HerdSpacing { get; set; } = 18f;
    public float Density { get; set; } = 0.15f;
    /// <summary>Uniform rig scale from the biome graph. 1 leaves the imported model untouched.</summary>
    public float Scale { get; set; } = 1f;
    public bool Diurnal { get; set; } = true;
    public string BiomeMask { get; set; } = "";
    /// <summary>Optional habitat override: "" / "Auto" (inferred from biome SpawnWater), "Land", or "Aquatic".</summary>
    public string Habitat { get; set; } = "";
    /// <summary>AI archetype: "" / "Auto" (from attack clips, habitat and Diurnal), "HerbivoreHerd", "Predator", "Aquatic" or "Nocturnal".</summary>
    public string Archetype { get; set; } = "";
    /// <summary>Optional explicit model or prefab path. When empty, resolves dynamically by SpeciesId.</summary>
    public string ModelPath { get; set; } = "";
}

public sealed class UnderwaterLifeRecipe
{
    public string NodeId { get; set; } = "";
    public string ProfileId { get; set; } = "Ocean";
    public float KelpDensity { get; set; } = 0.4f;
    public float CoralDensity { get; set; } = 0.2f;
    public float FishDensity { get; set; } = 0.25f;
    public float MinDepth { get; set; } = 2f;
    public float MaxDepth { get; set; } = 80f;
    public bool RequireWaterPlanet { get; set; }
}

public sealed class ResourceVeinRecipe
{
    public string NodeId { get; set; } = "";
    public string ResourceId { get; set; } = "Ore";
    public float Density { get; set; } = 0.35f;
    public float Frequency { get; set; } = 0.025f;
    public float CaveOnlyBias { get; set; } = 1f;
    public int Seed { get; set; }
}

// ── Atmosphere / water extras ──

public sealed class AtmosphereNodeRecipe
{
    public string NodeId { get; set; } = "";
    public string Preset { get; set; } = "EarthLike";
    public float RayleighStrength { get; set; } = 1f;
    public float MieStrength { get; set; } = 0.3f;
    public float DayLengthMinutes { get; set; } = 20f;
    public float AtmosphereHeight { get; set; } = 220f;
}

public sealed class WeatherProfileRecipe
{
    public string NodeId { get; set; } = "";
    public string ProfileId { get; set; } = "Temperate";
    public float RainChance { get; set; } = 0.15f;
    public float SnowChance { get; set; } = 0.04f;
    public float StormChance { get; set; } = 0.01f;
    public float WindBias { get; set; } = 1f;
    public float CloudCoverageBias { get; set; } = 1f;
    public float FogDensityBias { get; set; } = 1f;
}

public sealed class CloudLayerRecipe
{
    public string NodeId { get; set; } = "";
    public float Coverage { get; set; } = 0.46f;
    public float Density { get; set; } = 1f;
    public float BaseHeight { get; set; } = 120f;
    public float TopHeight { get; set; } = 220f;
    public string CloudType { get; set; } = "Cumulus";
}

public sealed class IceSheetRecipe
{
    public string NodeId { get; set; } = "";
    public float MaxTemperature { get; set; } = 0.28f;
    public float Thickness { get; set; } = 12f;
    public float Coverage { get; set; } = 0.7f;
    public string TargetWaterKind { get; set; } = "Ocean";
}

public sealed class WetlandRecipe
{
    public string NodeId { get; set; } = "";
    public float FloodDepth { get; set; } = 1.5f;
    public float ReedDensity { get; set; } = 0.55f;
    public float MoistureBoost { get; set; } = 0.35f;
    public string TargetBiome { get; set; } = "Grassland";
}

// ──  Hydrology, Subterranean Caves & Hazards ──

public sealed class WaterfallSpringRecipe
{
    public string NodeId { get; set; } = "";
    public float MinAltitude { get; set; } = 0.55f;
    public float SpringDensity { get; set; } = 0.25f;
    public float ChannelWidth { get; set; } = 0.015f;
    public float PlungePoolDepth { get; set; } = 9f;
    public float MistIntensity { get; set; } = 0.8f;
    public int Seed { get; set; }
}

public sealed class GeyserRecipe
{
    public string NodeId { get; set; } = "";
    public float Density { get; set; } = 0.2f;
    public float BasinRadius { get; set; } = 0.012f;
    public float PoolDepth { get; set; } = 3.5f;
    public float EruptionIntervalSec { get; set; } = 12f;
    public float PlumeHeight { get; set; } = 18f;
    public string TargetBiome { get; set; } = "Volcanic";
    public int Seed { get; set; }
}

public sealed class LavaRiverRecipe
{
    public string NodeId { get; set; } = "";
    public float Width { get; set; } = 0.018f;
    public float Depth { get; set; } = 6f;
    public float Frequency { get; set; } = 0.004f;
    public float Meander { get; set; } = 0.55f;
    public string TargetBiome { get; set; } = "Volcanic";
    public float BankCharWidth { get; set; } = 0.03f;
    public int Seed { get; set; }
}

public sealed class CoralReefRecipe
{
    public string NodeId { get; set; } = "";
    public float MinDepth { get; set; } = 2f;
    public float MaxDepth { get; set; } = 18f;
    public float ShelfRaise { get; set; } = 4.5f;
    public float CoralDensity { get; set; } = 0.65f;
    public float FishBoost { get; set; } = 1.5f;
    public float ShallowTintR { get; set; } = 0.06f;
    public float ShallowTintG { get; set; } = 0.58f;
    public float ShallowTintB { get; set; } = 0.56f;
    public string ProfileId { get; set; } = "Ocean";
    public int Seed { get; set; }
}

public sealed class CaveBiomeRecipe
{
    public string NodeId { get; set; } = "";
    public string CaveBiomeName { get; set; } = "CrystalCavern";
    public float MinDepth { get; set; } = 25f;
    public float MaxDepth { get; set; } = 180f;
    public float CavernScale { get; set; } = 1.35f;
    public float TunnelFrequency { get; set; } = 0.003f;
    public float Openness { get; set; } = 0.65f;
    public string TargetSurfaceBiome { get; set; } = "";
    public float ResourceVeinBoost { get; set; } = 1.5f;
    public int Seed { get; set; }
}

// ──  Ecosystem, POI, Visual, Physics & Audio ──

public sealed class EcotoneRecipe
{
    public string NodeId { get; set; } = "";
    public string BiomeA { get; set; } = "Forest";
    public string BiomeB { get; set; } = "Grassland";
    public float TransitionWidth { get; set; } = 0.25f;
    public float EdgeNoiseAmp { get; set; } = 0.12f;
    public float BlendSharpness { get; set; } = 1.5f;
}

public sealed class LandmarkPoiRecipe
{
    public string NodeId { get; set; } = "";
    public string PoiId { get; set; } = "Ruins";
    public string PrefabPath { get; set; } = "";
    public string TargetBiome { get; set; } = "";
    public float MinSpacing { get; set; } = 180f;
    public int MaxCount { get; set; } = 12;
    public float FlattenRadius { get; set; } = 18f;
    public float Scale { get; set; } = 1f;
    public bool AlignToNormal { get; set; }
    public float MinSlope { get; set; }
    public float MaxSlope { get; set; } = 22f;
    public int Seed { get; set; }
}

public sealed class ClearingRecipe
{
    public string NodeId { get; set; } = "";
    public string TargetBiome { get; set; } = "Forest";
    public float Frequency { get; set; } = 0.015f;
    public float ClearingSize { get; set; } = 0.35f;
    public float EdgeSoftness { get; set; } = 0.15f;
    public bool KeepGrass { get; set; } = true;
    public int Seed { get; set; }
}

public sealed class SnowDriftRecipe
{
    public string NodeId { get; set; } = "";
    public float SnowLineAltitude { get; set; } = 0.68f;
    public float MaxSlopeDeg { get; set; } = 32f;
    public float DriftDepth { get; set; } = 2.8f;
    public float WindDirectionDeg { get; set; } = 25f;
    public float Frequency { get; set; } = 0.025f;
    public int Seed { get; set; }
}

public sealed class PlanetaryRingsRecipe
{
    public string NodeId { get; set; } = "";
    public float InnerRadiusMul { get; set; } = 1.35f;
    public float OuterRadiusMul { get; set; } = 2.35f;
    public float TiltDeg { get; set; } = 24f;
    public float RollDeg { get; set; } = 12f;
    public float BandFrequency { get; set; } = 18f;
    public float Opacity { get; set; } = 0.72f;
    public float ColorR { get; set; } = 0.86f;
    public float ColorG { get; set; } = 0.80f;
    public float ColorB { get; set; } = 0.70f;
}

public sealed class AuroraRecipe
{
    public string NodeId { get; set; } = "";
    public float MinLatitude { get; set; } = 0.68f;
    public float Intensity { get; set; } = 0.85f;
    public float Altitude { get; set; } = 140f;
    public float Speed { get; set; } = 0.35f;
    public float CurtainScale { get; set; } = 4.5f;
    public float ColorAR { get; set; } = 0.15f;
    public float ColorAG { get; set; } = 0.95f;
    public float ColorAB { get; set; } = 0.55f;
    public float ColorBR { get; set; } = 0.45f;
    public float ColorBG { get; set; } = 0.25f;
    public float ColorBB { get; set; } = 0.95f;
}

public sealed class PlanetPhysicsRecipe
{
    public string NodeId { get; set; } = "";
    public float SurfaceGravity { get; set; } = 9.81f;
    public float AirDragMultiplier { get; set; } = 1f;
    public float JumpHeightScale { get; set; } = 1f;
    public float ZoneMinAltitude { get; set; }
    public float ZoneMaxAltitude { get; set; } = 1f;
    public string TargetBiome { get; set; } = "";
}

public sealed class AmbientSoundscapeRecipe
{
    public string NodeId { get; set; } = "";
    public string TargetBiome { get; set; } = "Forest";
    public string DayClipPath { get; set; } = "";
    public string NightClipPath { get; set; } = "";
    public string UnderwaterClipPath { get; set; } = "";
    public float Volume { get; set; } = 0.5f;
    public float CrossfadeSeconds { get; set; } = 2.5f;
}
