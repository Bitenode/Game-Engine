using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Game_Engine.Core;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Networking;
using Game_Engine.Core.Planet;
using Game_Engine.Core.Voxel;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// User-facing planet terrain component. Attach to a GameObject to create a
/// transvoxel cube-sphere planet with biome-driven terrain, caves, and ocean water.
/// </summary>
[ComponentCategory("Environment")]
public sealed class PlanetTerrain : Behavior
{
    public static readonly List<PlanetTerrain> ActivePlanets = new();

    /// <summary>Last fauna table compiled from the biome graph. Null until a graph has been applied.</summary>
    Biome.Graph.FaunaLayerRecipe[]? _compiledFaunaLayers;
    public Biome.Graph.FaunaLayerRecipe[]? CompiledFaunaLayers => _compiledFaunaLayers;

    static bool _registeredPlanetNetRpcs;

    /// <summary>Called when <see cref="NetworkManager.Stop"/> tears down networking so RPC registration can run again on the next host.</summary>
    public static void ResetPlanetNetworkStatics() => _registeredPlanetNetRpcs = false;

    [Persist] public float Radius { get; set; } = 1000f;
    [Persist] public float SeaLevelFraction { get; set; } = 0.55f;
    [Persist] public int MaxLodDepth { get; set; } = 6;
    [Persist] public int ChunkSize { get; set; } = 32;
    [Persist] public float LodDistanceMultiplier { get; set; } = 5.0f;
    [Persist] public int Seed { get; set; } = 42;
    [Persist] public bool EnableCaves { get; set; } = true;
    [Persist] public bool EnableWater { get; set; } = true;
    /// <summary>When true, builds 3D volumetric Transvoxel water chunks (can also be authored in the Biome Graph Output node).</summary>
    [Persist] public bool UseVoxelWater { get; set; } = false;
    [Persist, Range(8, 32)] public int VoxelWaterResolution { get; set; } = 16;
    [Persist] public bool VoxelWaterFloodCaves { get; set; } = true;

    // ── Customizable planet water surface rendering ──
    [Persist, Range(0f, 3f)] public float WaterWaveScale { get; set; } = 1.0f;
    [Persist, Range(0f, 3f)] public float WaterWaveSpeed { get; set; } = 1.0f;
    [Persist, Range(0f, 2f)] public float WaterRippleStrength { get; set; } = 1.0f;
    [Persist, Range(0.25f, 4f)] public float WaterRippleScale { get; set; } = 1.0f;
    [Persist, Range(0.02f, 0.8f)] public float WaterRoughness { get; set; } = 0.08f;
    [Persist, Range(1f, 8f)] public float WaterFresnelPower { get; set; } = 4.2f;
    [Persist, Range(0f, 1.5f)] public float WaterReflectivity { get; set; } = 0.72f;
    [Persist, Range(0.15f, 1f)] public float WaterTransparency { get; set; } = 0.78f;
    [Persist, Range(0f, 2f)] public float WaterScatterStrength { get; set; } = 0.55f;
    [Persist] public bool WaterFoamEnabled { get; set; } = true;
    [Persist, Range(0f, 2f)] public float WaterFoamIntensity { get; set; } = 0.55f;
    [Persist, Range(0.05f, 1f)] public float WaterFoamThreshold { get; set; } = 0.45f;
    [Persist] public SN.Vector3 WaterFoamColor { get; set; } = new(0.92f, 0.96f, 1.0f);

    // ── Customizable underwater post-processing ──
    /// <summary>When true, overrides the biome/water-body tint, fog density, caustic strength, and distortion below.</summary>
    [Persist] public bool CustomizeUnderwater { get; set; } = false;
    [Persist] public SN.Vector3 UnderwaterTint { get; set; } = new(0.06f, 0.22f, 0.34f);
    [Persist, Range(0f, 0.5f)] public float UnderwaterFogDensity { get; set; } = 0.065f;
    [Persist, Range(0f, 1.5f)] public float UnderwaterCausticStrength { get; set; } = 0.45f;
    [Persist, Range(0.3f, 4f)] public float UnderwaterCausticScale { get; set; } = 1.0f;
    [Persist, Range(0f, 3f)] public float UnderwaterCausticSpeed { get; set; } = 1.0f;
    [Persist, Range(0f, 0.02f)] public float UnderwaterDistortion { get; set; } = 0.0035f;
    [Persist, Range(0f, 2f)] public float UnderwaterAbsorption { get; set; } = 1.0f;
    [Persist, Range(0f, 1.5f)] public float UnderwaterGodRays { get; set; } = 0.45f;
    [Persist, Range(0f, 1.5f)] public float UnderwaterParticles { get; set; } = 0.35f;
    [Persist, Range(0f, 1f)] public float UnderwaterVignette { get; set; } = 0.38f;
    [Persist, Range(0f, 1f)] public float UnderwaterChromatic { get; set; } = 0.25f;
    [Persist] public int MaxActiveChunks { get; set; } = 120;
    [Persist] public float MacroFrequency { get; set; } = 0.0015f;
    [Persist] public float RidgeStrength { get; set; } = 0f;
    [Persist] public float BasinStrength { get; set; } = 0f;
    [Persist] public float TemperatureBias { get; set; } = 0f;
    [Persist] public float MoistureBias { get; set; } = 0f;
    [Persist] public bool EnableAdaptiveScheduling { get; set; } = true;
    [Persist] public int AdaptiveMinScheduleBudget { get; set; } = 12;
    [Persist] public int AdaptiveMaxScheduleBudget { get; set; } = 64;
    [Persist] public float AdaptiveMotionBoost { get; set; } = 1.0f;
    [Persist] public float AdaptiveAltitudeBoost { get; set; } = 0.6f;
    [Persist] public float AdaptiveActiveChunkBoost { get; set; } = 0.35f;
    [Persist] public float MergeDistanceScale { get; set; } = 1.35f;
    [Persist] public float VoxelIsoSearchRange { get; set; } = 96f;
    [Persist] public int VoxelIsoSearchSteps { get; set; } = 20;
    [Persist] public int MaxEditCommandsPerUpdate { get; set; } = 8;
    [Persist] public int MaxEditDirtyLeavesPerUpdate { get; set; } = 96;
    [Persist] public float DefaultManipulationStrength { get; set; } = 10f;
    [Persist] public float DefaultManipulationFalloff { get; set; } = 0.6f;
    [Persist] public int WeatherSeed { get; set; } = 1337;
    [Persist] public float SeasonLengthMinutes { get; set; } = 18f;
    [Persist] public float GlobalWeatherIntensity { get; set; } = 1f;
    [Persist] public float GlobalWindMultiplier { get; set; } = 1f;
    [Persist] public int MaxVegetationInstances { get; set; } = 50000;
    [Persist] public int MaxVegetationSpawnsPerUpdate { get; set; } = 256;

    /// <summary>
    /// Deferred renderer only: Deferred writes the crust (biomes, wetness, snow) to the G-buffer so SSAO, SSR and
    /// deferred lights apply; Forward keeps the planet lighting model. Auto = Deferred in the Linear color space.
    /// </summary>
    [Persist] public TerrainRenderPath RenderPath { get; set; } = TerrainRenderPath.Auto;

    /// <summary>
    /// When networking as a <see cref="NetworkManager.IsClient"/>, request planet meshes from the server instead of running local generation.
    /// </summary>
    [Persist] public bool StreamSurfaceFromServerWhenClient { get; set; } = true;

    [Persist] public string PlanetAssetPath { get; set; } = "";
    [Persist]
    [AssetPath(".biomegraph")]
    public string BiomeGraphPath { get; set; } = "";

    PlanetConfig? _config;
    BiomeMap? _biomeMap;
    PlanetChunkManager? _chunkManager;
    PlanetVoxelEditStore? _voxelEditStore;
    PlanetSurfaceCubemap? _surfaceCubemap;
    bool _pendingVoxelMeshRefresh;
    /// <summary>Height digs from .planetvox loaded before the cubemap exists.</summary>
    PlanetVoxelEditAsset? _pendingHeightDeltaAsset;
    PlanetWater? _planetWater;
    PlanetVegetationAssetData? _pendingVegetationAssetData;
    bool? _wiredStreamClient;

    /// <summary>
    /// When vegetation is read from disk but not yet applied to <see cref="PlanetVegetationSystem"/>
    /// (deferred scene load), <see cref="SavePlanetAsset"/> must not serialize an empty placement list
    /// or the .planet file would be overwritten and placements lost.
    /// </summary>
    PlanetVegetationAssetData? _deferredDiskVegetation;

    /// <summary>
    /// While true, <see cref="BuildVegetationAssetData"/> may substitute <see cref="_deferredDiskVegetation"/>
    /// when live export is empty. Cleared by <see cref="ReleaseVegetationDiskSnapshotAfterImport"/> after
    /// <see cref="PlanetVegetationSystem.ImportAssetData"/> — not tied to <see cref="AsyncVegetationHydrationPending"/>,
    /// which is cleared even when async hydrate aborts early.
    /// </summary>
    bool _useDiskVegetationSnapshotOnSave;

    /// <summary>
    /// When true, synchronous <see cref="TryLoadPlanetAsset"/> skips embedding vegetation so
    /// <c>PlanetVegetationSceneLoader</c> can apply it on the UI thread after a background read.
    /// </summary>
    internal bool AsyncVegetationHydrationPending;

    // Cached noise / sampler for runtime height queries (same cache shape as mesh generator)
    PlanetNoiseCache? _noiseCache;
    PlanetDensitySampler? _densitySampler;
    PlanetClimateAtlas? _climateAtlas;
    Noise.FractalNoise[]? _biomeNoises;
    Noise.FractalNoise? _erosionNoise;
    Noise.FractalNoise? _ridgeNoise;
    Noise.FractalNoise? _basinNoise;
    Noise.SimplexNoise? _riverNoisePrimary;
    Noise.SimplexNoise? _riverNoiseMeander;
    public GameObject? WaterGO { get; private set; }
    public float WaterAnimTime { get; private set; }

    public BiomeDefinition OceanBiome => _config?.Biomes?.FirstOrDefault(b => b.SpawnWater)
        ?? _config?.Biomes?.FirstOrDefault(b => string.Equals(b.Name, "Ocean", StringComparison.OrdinalIgnoreCase))
        ?? BiomeDefinition.Ocean;
    public PlanetAtmosphere? Atmosphere => gameObject?.Behaviors
        .OfType<PlanetAtmosphere>()
        .FirstOrDefault(a => a.IsActiveAndEnabled);

    public PlanetConfig? Config => _config;
    public BiomeMap? Map => _biomeMap;
    public BiomeMap? BiomeMap => _biomeMap;
    public PlanetClimateAtlas? ClimateAtlas => _climateAtlas;
    public PlanetSurfaceCubemap? SurfaceCubemap => _surfaceCubemap;
    public PlanetChunkManager? ChunkManager => _chunkManager;
    public int ActiveGenerationJobs => _chunkManager?.ActiveJobs ?? 0;
    public int PendingMeshJobs => _chunkManager?.PendingCompletedJobs ?? 0;
    public int PendingVoxelEditCommands => _chunkManager?.PendingEditCommands ?? 0;
    public int LastAppliedVoxelEditCommands => _chunkManager?.LastAppliedEditCommands ?? 0;
    public int LastVoxelDirtyLeaves => _chunkManager?.LastDirtyLeavesFromEdits ?? 0;
    public int ActiveChunkCount
    {
        get
        {
            if (_chunkManager == null) return 0;
            return _chunkManager.GetRenderableLeaves().Count;
        }
    }

    public SN.Vector3 LastCameraPosition { get; set; }
    const float ChunkUpdateIntervalSec = 0.05f; // 20 Hz chunk manager update
    const float ChunkUpdateMoveThreshold = 1.0f;
    const float FastApproachSpeed = 40f;
    float _chunkUpdateAccumSec;
    float _playEditLodCooldown;
    bool _playEditRefreshQueued;
    SN.Vector3 _lastChunkUpdateCamPos = new(float.NaN);
    bool _skipLodChunkUpdate;

    // Per-frame cache for expensive rendered-crust samples (grass batches call this thousands of times).
    int _vegCrustCacheFrame = -1;
    readonly Dictionary<long, SN.Vector3> _vegCrustCache = new(256);
    int _worldXformFrame = int.MinValue;
    SN.Vector3 _worldCenterCached;
    float _worldScaleCached = 1f;
    int _oceanFillCacheFrame = int.MinValue;
    float _oceanFillWorldCached;
    int _waterColFrame = int.MinValue;
    SN.Vector3 _waterColDir;
    float _waterColOccupant;
    bool _waterColHit;
    float _waterColWaterR;
    float _waterColCrustR;
    PlanetWaterSurfaceSample _waterColSample;

    /// <summary>
    /// Set before loading the planet scene. The next play-mode initialize uses this
    /// seed instead of the shared <c>.planet</c> template, drops that file's baked
    /// trees and digs, and will not write back over the template.
    /// </summary>
    public static int? LaunchSeed { get; set; }

    /// <summary>Optional weather seed paired with <see cref="LaunchSeed"/>. Cleared when consumed.</summary>
    public static int? LaunchWeatherSeed { get; set; }

    /// <summary>
    /// Project-relative <c>.planetvox</c> for this visit. Digs load and save here
    /// so a created world does not rewrite the template sidecar.
    /// </summary>
    public static string? LaunchVoxelSidecar { get; set; }

    /// <summary>True after a menu launch replaced the template seed for this instance.</summary>
    public bool FreshWorldLaunch { get; private set; }

    string? _launchVoxelPath;

    /// <summary>Drop a queued menu launch. Called when play mode stops before the planet loads.</summary>
    public static void ClearLaunchRequest()
    {
        LaunchSeed = null;
        LaunchWeatherSeed = null;
        LaunchVoxelSidecar = null;
    }

    /// <summary>True while a background height/splat cubemap bake is still running.</summary>
    public bool SurfaceBakePending { get; private set; }

    bool _deferredSurfaceBake;
    int _surfaceBakeGeneration;
    PlanetSurfaceBakeJob? _surfaceBake;
    ulong _surfaceBakeKey;

    public override void Awake()
    {
        if (!ActivePlanets.Contains(this))
            ActivePlanets.Add(this);
        EnsurePlanetNetworkRpcsRegistered();
        EnsurePlanetAssetPath();
        // Play calls Awake after editor load — do not rebuild/rebake an already-live planet.
        if (_chunkManager == null && !SceneService.DeferPlanetHeavyInit)
            Initialize();
    }

    public override void PostDeserialize()
    {
        EnsurePlanetAssetPath();
        if (SceneService.DeferPlanetHeavyInit)
            return;
        TryLoadPlanetAsset(importVegetation: !SceneService.DeferPlanetVegetationImport);
        Initialize();
    }

    /// <summary>Editor reveal: run the terrain setup skipped while the hierarchy was painting.</summary>
    internal void EnsureInitializedForEditor()
    {
        if (_chunkManager != null)
            return;
        // Scene load has already cleared DeferPlanetVegetationImport, which would otherwise
        // make Initialize bake or read the surface cache on the UI thread.
        bool prev = PreferAsyncSurfaceBake;
        PreferAsyncSurfaceBake = true;
        try { Initialize(); }
        finally { PreferAsyncSurfaceBake = prev; }
    }

    public override void OnEnable()
    {
        if (!ActivePlanets.Contains(this))
            ActivePlanets.Add(this);

        EnsurePlanetAssetPath();
        var abs = PlanetAssetIO.ToAbsolutePath(PlanetAssetPath);
        if (!File.Exists(abs) && !SceneService.DeferPlanetVegetationImport && !SceneService.DeferPlanetHeavyInit)
            SavePlanetAsset();

        if (_chunkManager == null && !SceneService.DeferPlanetHeavyInit)
            Initialize();
    }

    public override void OnDestroy()
    {
        ActivePlanets.Remove(this);
        // Stop reloads the scene: the terrain that replaces this one picks the bake up.
        ReleaseSurfaceBake(settingsChanged: false);
        _chunkManager?.Dispose();
        _chunkManager = null;

        ReleaseOrbitWater();
    }

    /// <summary>Drop the per-frame world transform cache after the planet was moved mid-frame.</summary>
    internal void InvalidateWorldTransformCache()
    {
        _worldXformFrame = int.MinValue;
        _oceanFillCacheFrame = int.MinValue;
        _waterColFrame = int.MinValue;
        _vegCrustCacheFrame = -1;
        _vegCrustCache.Clear();
    }

    /// <summary>The whole world shifted by <paramref name="delta"/>; move cached world positions with it.</summary>
    internal void OnOriginRebased(SN.Vector3 delta)
    {
        InvalidateWorldTransformCache();
        RefreshWorldXformCache();
        if (LastCameraPosition.LengthSquared() > 1e-6f)
            LastCameraPosition += delta;
        if (float.IsFinite(_lastChunkUpdateCamPos.X))
            _lastChunkUpdateCamPos += delta;
        if (float.IsFinite(_lastLodDensityCam.X))
            _lastLodDensityCam += delta;
    }

    void ConsumeLaunchSeed()
    {
        if (LaunchSeed is not int seed || !SceneService.PlayMode)
            return;

        LaunchSeed = null;
        int weather = LaunchWeatherSeed ?? unchecked(seed * 7919 + 1337);
        LaunchWeatherSeed = null;
        _launchVoxelPath = string.IsNullOrWhiteSpace(LaunchVoxelSidecar) ? null : LaunchVoxelSidecar.Trim();
        LaunchVoxelSidecar = null;

        Seed = seed;
        WeatherSeed = weather;
        if (_config != null)
        {
            _config.Seed = seed;
            _config.WeatherSeed = weather;
        }

        FreshWorldLaunch = true;
        AsyncVegetationHydrationPending = false;
        _pendingVegetationAssetData = null;
        _deferredDiskVegetation = null;
        _useDiskVegetationSnapshotOnSave = false;
        _pendingHeightDeltaAsset = null;
        _voxelEditStore = new PlanetVoxelEditStore();

        if (!string.IsNullOrWhiteSpace(_launchVoxelPath))
            LoadVoxelEdits(_launchVoxelPath);

        Log.Info($"[PlanetTerrain] Fresh world seed {seed}, weather {weather}.");
    }

    void Initialize() => Initialize(reloadPlanetAsset: true);

    void Initialize(bool reloadPlanetAsset)
    {
        EnsurePlanetAssetPath();
        _voxelEditStore ??= new PlanetVoxelEditStore();
        if (reloadPlanetAsset)
        {
            bool importVeg = !SceneService.DeferPlanetVegetationImport && !AsyncVegetationHydrationPending;
            TryLoadPlanetAsset(importVegetation: importVeg);
            ConsumeLaunchSeed();
        }

        var baseConfig = _config != null ? CloneConfig(_config) : new PlanetConfig();
        _config = baseConfig;
        _config.WorldRadiusScale = GetWorldRadiusScale();
        _config.Radius = Radius;
        _config.MaxLodDepth = MaxLodDepth;
        _config.ChunkSize = ChunkSize;
        _config.LodDistanceMultiplier = LodDistanceMultiplier;
        _config.Seed = Seed;
        _config.EnableCaves = EnableCaves;
        _config.UseVoxelWater = UseVoxelWater;
        _config.VoxelWaterResolution = Math.Clamp(VoxelWaterResolution, 8, 32);
        _config.VoxelWaterFloodCaves = VoxelWaterFloodCaves;
        _config.MaxActiveChunks = Math.Max(64, MaxActiveChunks);
        _config.MacroFrequency = MacroFrequency;
        _config.RidgeStrength = RidgeStrength;
        _config.BasinStrength = BasinStrength;
        _config.TemperatureBias = TemperatureBias;
        _config.MoistureBias = MoistureBias;
        _config.EnableAdaptiveScheduling = EnableAdaptiveScheduling;
        _config.AdaptiveMinScheduleBudget = AdaptiveMinScheduleBudget;
        _config.AdaptiveMaxScheduleBudget = AdaptiveMaxScheduleBudget;
        _config.AdaptiveMotionBoost = AdaptiveMotionBoost;
        _config.AdaptiveAltitudeBoost = AdaptiveAltitudeBoost;
        _config.AdaptiveActiveChunkBoost = AdaptiveActiveChunkBoost;
        _config.MergeDistanceScale = MergeDistanceScale;
        _config.VoxelIsoSearchRange = VoxelIsoSearchRange;
        _config.VoxelIsoSearchSteps = VoxelIsoSearchSteps;
        _config.MaxEditCommandsPerUpdate = MaxEditCommandsPerUpdate;
        _config.MaxEditDirtyLeavesPerUpdate = MaxEditDirtyLeavesPerUpdate;
        _config.WeatherSeed = WeatherSeed;
        _config.SeasonLengthMinutes = SeasonLengthMinutes;
        _config.GlobalWeatherIntensity = GlobalWeatherIntensity;
        _config.GlobalWindMultiplier = GlobalWindMultiplier;
        _config.MaxVegetationInstances = MaxVegetationInstances;
        _config.MaxVegetationSpawnsPerUpdate = MaxVegetationSpawnsPerUpdate;
        _config.Biomes = CloneBiomes(_config.Biomes);
        _config.RiverAllowedBiomes = _config.RiverAllowedBiomes?.ToArray() ?? Array.Empty<string>();
        _config.WaterBodies = CloneWaterBodies(_config.WaterBodies);
        _config.WaterPaths = CloneWaterPaths(_config.WaterPaths);
        _voxelEditStore ??= new PlanetVoxelEditStore();

        // If a graph path is present, apply it immediately so runtime/game view
        // doesn't fall back to default biome colors unless manually compiled.
        TryLoadBiomeGraph();

        // If graph load didn't build runtime state, create defaults.
        if (_chunkManager == null || _biomeMap == null)
        {
            RecalcSeaLevel();

            _biomeMap = CreateBiomeMap();
            _chunkManager = new PlanetChunkManager(_config, _biomeMap, _voxelEditStore);
            _wiredStreamClient = null;
            RebuildPhysicsNoise();
            _chunkManager.RequestFullShellRebuild(16);
        }
        else if (_riverNoisePrimary == null && _config.NeedsRiverNoise)
        {
            RebuildPhysicsNoise();
        }

        if (EnableWater)
            RebuildWater();

        ApplyPendingVegetationAssetData();
        WireSurfaceStreaming();
        FlushPendingVoxelMeshRefresh();
    }

    /// <summary>Directions of dug height texels (one per texel, capped) for priority remesh.</summary>
    static List<SN.Vector3> CollectDugDirections(PlanetSurfaceCubemap? cube, int cap)
    {
        var dirs = new List<SN.Vector3>();
        if (cube == null)
            return dirs;
        int res = cube.Resolution;
        float inv = 1f / MathF.Max(1, res - 1);
        for (int f = 0; f < 6 && dirs.Count < cap; f++)
        {
            var d = cube.HeightDelta[f];
            for (int i = 0; i < d.Length && dirs.Count < cap; i++)
            {
                if (MathF.Abs(d[i]) <= 1e-4f)
                    continue;
                int ix = i % res, iy = i / res;
                dirs.Add(CubeSphereMath.CubemapTexelDirection(f, ix * inv, iy * inv));
            }
        }
        return dirs;
    }

    void FlushPendingVoxelMeshRefresh()
    {
        if (!_pendingVoxelMeshRefresh || _chunkManager == null || _voxelEditStore == null)
            return;
        bool hasHeightDeltas = false;
        if (_surfaceCubemap != null)
        {
            for (int f = 0; f < 6 && !hasHeightDeltas; f++)
            {
                var d = _surfaceCubemap.HeightDelta[f];
                for (int i = 0; i < d.Length; i++)
                {
                    if (MathF.Abs(d[i]) > 1e-6f) { hasHeightDeltas = true; break; }
                }
            }
        }
        if (_voxelEditStore.SphereEditCount == 0 && _voxelEditStore.BakedCellCount == 0 && !hasHeightDeltas)
        {
            _pendingVoxelMeshRefresh = false;
            return;
        }

        _chunkManager.ResetAfterVoxelEditsLoaded();
        _pendingVoxelMeshRefresh = false;
    }

    void WireSurfaceStreaming()
    {
        if (_chunkManager == null) return;
        bool streamClient = NetworkManager.IsActive && NetworkManager.IsClient && StreamSurfaceFromServerWhenClient;
        if (_wiredStreamClient == streamClient) return;
        _wiredStreamClient = streamClient;
        _chunkManager.SetClientStreamingMode(streamClient, streamClient ? OnClientChunkMeshRequested : null);
    }

    void OnClientChunkMeshRequested(QuadNode node)
    {
        if (_chunkManager == null)
        {
            node.IsGenerating = false;
            return;
        }

        uint netId = GetPlanetNetworkId();
        var key = PlanetSurfaceChunkKey.Encode(netId, node.Face, node.LodLevel, node.U0, node.V0, node.U1, node.V1);
        NetworkManager.RequestSurfaceChunk(NetworkManager.SurfaceKindPlanetChunk, key, (_, _, payload) =>
        {
            if (_chunkManager == null)
            {
                node.IsGenerating = false;
                return;
            }

            var data = TransvoxelMeshData.DeserializeFromBytes(payload);
            if (data == null)
            {
                node.IsGenerating = false;
                node.NeedsMeshRebuild = true;
                return;
            }

            _chunkManager.ApplyNetworkMesh(node, data);
        });
    }

    uint GetPlanetNetworkId()
    {
        if (gameObject == null) return 0;
        foreach (var b in gameObject.Behaviors)
        {
            if (b is NetworkIdentity ni)
                return ni.NetworkId;
        }
        return 0;
    }

    /// <summary>Server: build payload for a planet chunk request (used by <see cref="NetworkSurfaceDispatch"/>).</summary>
    public static byte[]? HandlePlanetChunkRequestForServer(byte[] key)
    {
        if (!PlanetSurfaceChunkKey.TryDecode(key, out uint netId, out int face, out _, out float u0, out float v0, out float u1, out float v1))
            return null;

        foreach (var p in ActivePlanets)
        {
            if (!p.IsActiveAndEnabled) continue;
            var cm = p.ChunkManager;
            if (cm == null) continue;

            uint pid = p.GetPlanetNetworkId();
            if (netId != 0)
            {
                if (pid != netId) continue;
            }
            else
            {
                if (pid != 0) continue;
            }

            var data = cm.ServerGenerateMeshForBounds(face, u0, v0, u1, v1);
            if (data == null || data.IsEmpty) return null;
            return data.SerializeToBytes();
        }

        return null;
    }

    public void SavePlanetAsset()
    {
        // A created world shares the template for biomes only. Writing here would
        // stamp that world's seed and an empty forest back onto Earth.
        if (FreshWorldLaunch)
            return;

        EnsurePlanetAssetPath();
        var data = BuildPlanetAssetData();
        if (PlanetAssetIO.TrySave(PlanetAssetPath, data, out var error))
        {
            Log.Info($"[PlanetTerrain] Planet asset saved: {PlanetAssetPath}");
            SaveVoxelEdits();
            ProjectService.TouchModified();
        }
        else if (!string.IsNullOrWhiteSpace(error))
        {
            Log.Info($"[PlanetTerrain] {error}");
        }
    }

    /// <summary>When true, surface cubemap bakes run off-thread instead of blocking the UI thread (used by SolarSystemBuilder and interactive rebuilds).</summary>
    internal static bool PreferAsyncSurfaceBake;

    /// <summary>Push lightweight live tuning properties onto <see cref="Config"/> without a full surface rebake.</summary>
    public void SyncLiveConfig(bool updateWater = false)
    {
        if (_config == null) return;
        _config.MaxLodDepth = Math.Clamp(MaxLodDepth, 2, 12);
        _config.LodDistanceMultiplier = Math.Clamp(LodDistanceMultiplier, 0.5f, 16f);
        _config.MaxActiveChunks = Math.Max(16, MaxActiveChunks);
        _config.EnableAdaptiveScheduling = EnableAdaptiveScheduling;
        _config.EnableCaves = EnableCaves;
        _config.UseVoxelWater = UseVoxelWater;
        _config.VoxelWaterResolution = Math.Clamp(VoxelWaterResolution, 8, 32);
        _config.VoxelWaterFloodCaves = VoxelWaterFloodCaves;

        if (updateWater)
        {
            RecalcSeaLevel();
            if (EnableWater)
            {
                RebuildWater();
                if (WaterGO != null) WaterGO.Enabled = true;
            }
            else if (WaterGO != null)
            {
                WaterGO.Enabled = false;
            }
            _chunkManager?.RequestFullShellRebuild(8);
        }
        SceneService.RequestFrame();
    }

    /// <summary>Re-apply Inspector/Solar-System-Creator settings (Radius, Seed, LOD, BiomeGraph) and rebuild chunks asynchronously without reverting to stale .planet files.</summary>
    public void RebuildFromSettings()
    {
        _chunkManager?.Dispose();
        _chunkManager = null;
        _biomeMap = null;
        bool prev = PreferAsyncSurfaceBake;
        PreferAsyncSurfaceBake = true;
        try
        {
            Initialize(reloadPlanetAsset: false);
            if (!EnableWater && WaterGO != null)
                WaterGO.Enabled = false;
        }
        finally
        {
            PreferAsyncSurfaceBake = prev;
        }
        SceneRenderer.ResetBiomeTexDebug();
        SceneService.RequestFrame();
    }

    public void LoadPlanetAsset()
    {
        EnsurePlanetAssetPath();
        if (!TryLoadPlanetAsset())
            return;

        _chunkManager?.Dispose();
        _chunkManager = null;
        _biomeMap = null;
        RebuildWater();
        Initialize();
        SceneRenderer.ResetBiomeTexDebug();
        SceneService.NotifyChanged();
    }

    void RebuildPhysicsNoise()
    {
        if (_config == null) return;
        int seed = _config.Seed;

        if (_biomeMap != null)
        {
            _noiseCache = PlanetNoiseCache.Create(_config);
            _biomeNoises = _noiseCache.BiomeNoises;
            _erosionNoise = _noiseCache.ErosionNoise;
            _ridgeNoise = _noiseCache.RidgeNoise;
            _basinNoise = _noiseCache.BasinNoise;
            _riverNoisePrimary = _noiseCache.RiverPrimary;
            _riverNoiseMeander = _noiseCache.RiverMeander;
            // Bind climate coupling before atlas bake so lapse / water / rain-shadow land in the LUT.
            _biomeMap.BindClimateCoupling(_config, _riverNoisePrimary, _riverNoiseMeander, _ridgeNoise);
            _config.GeologyNoise = new Noise.SimplexNoise(seed + 11000);
            _config.GeologyCellular = _noiseCache.GeologyCellular;
            _config.ValueNoise = _noiseCache.Value;
            _config.PerlinNoise = _noiseCache.Perlin;
            _config.WhiteNoise = _noiseCache.White;
            _config.PeriodicNoise = _noiseCache.Periodic;
            _config.CurlNoise = _noiseCache.Curl;
            _densitySampler = new PlanetDensitySampler(_config, _biomeMap, _noiseCache, _voxelEditStore);
            // Keep live sculpt while a graph rebake is in flight.
            if (_surfaceCubemap != null)
            {
                _densitySampler.SetSurfaceCubemap(_surfaceCubemap);
                _chunkManager?.SetSurfaceCubemap(_surfaceCubemap);
            }

            CancelStaleSurfaceBake();
            _deferredSurfaceBake = false;

            // Scene load: bake off the UI thread so the project hub / editor stay responsive.
            // The editor starts every planet on load so the top-bar bake pill can show progress.
            // Play still defers huge 2048x2048 cubemap bakes on non-home planets until the player
            // approaches them (a saved bake still loads immediately).
            if (SceneService.DeferPlanetVegetationImport || PreferAsyncSurfaceBake)
            {
                bool deferRemote = SceneService.PlayMode
                    && ActivePlanets.Count > 1
                    && gameObject?.GetComponent<PlanetPlayerSpawner>() == null
                    && GetWorldCenter().LengthSquared() > MathF.Max(1f, Radius) * MathF.Max(1f, Radius) * 4f;
                if (deferRemote)
                {
                    if (!SurfaceBakePending)
                    {
                        // Without a saved bake it waits until the player gets close.
                        if (PlanetSurfaceBakeJob.IsAvailable(SurfaceBakeCachePath(CurrentSurfaceBakeKey())))
                            ScheduleSurfaceBakeAsync();
                        else
                            _deferredSurfaceBake = true;
                    }
                    else
                        _densitySampler.SetRunningBake(_surfaceBake?.Progress);
                    return;
                }
                ScheduleSurfaceBakeAsync();
                return;
            }

            BakeSurfaceCubemapSync();
        }
        else
        {
            _riverNoisePrimary = _config.NeedsRiverNoise ? new Noise.SimplexNoise(seed + 10000) : null;
            _riverNoiseMeander = _config.NeedsRiverNoise ? new Noise.SimplexNoise(seed + 11000) : null;
        }
    }

    ulong CurrentSurfaceBakeKey() => PlanetBakeCacheIO.ComputeKey(_config!, ResolveSurfaceBakeResolution());

    string SurfaceBakeCachePath(ulong key)
        => PlanetBakeCacheIO.GetCachePath(gameObject?.Name ?? "Planet", key);

    /// <summary>
    /// Stop a running or queued bake that no longer describes this planet. It used to run to the end
    /// (many minutes at 2048) while the bake that was needed waited behind it.
    /// </summary>
    void CancelStaleSurfaceBake()
    {
        if (SurfaceBakePending && _config != null && _surfaceBakeKey == CurrentSurfaceBakeKey())
            return;
        ReleaseSurfaceBake(settingsChanged: true);
    }

    void ReleaseSurfaceBake(bool settingsChanged)
    {
        Interlocked.Increment(ref _surfaceBakeGeneration);
        SurfaceBakePending = false;
        _surfaceBake?.Release(settingsChanged);
        _surfaceBake = null;
        _densitySampler?.SetRunningBake(null);
    }
    /// <summary>
    /// Use the on-disk bake for this recipe when there is one. A fresh bake of a big
    /// graph takes minutes, during which the player stands on live-graph shells and
    /// digs into a surface the coarse LOD does not show.
    /// </summary>
    bool TryApplyCachedSurfaceBake()
    {
        if (_config == null)
            return false;
        string path = SurfaceBakeCachePath(CurrentSurfaceBakeKey());
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!PlanetBakeCacheIO.TryLoad(path, _config, ResolveSurfaceBakeResolution(), out var cached, out var reason))
        {
            Log.Info($"[PlanetTerrain] Surface bake cache not used ({reason}): {path}");
            return false;
        }
        PlanetBakeCacheIO.Touch(path);
        // Scratch digs made before this point ride over via CopyHeightDeltasFrom in Apply.
        ApplySurfaceBakeResult(cached, remesh: true);
        Log.Info($"[PlanetTerrain] Surface cubemap loaded from cache in {sw.ElapsedMilliseconds} ms.");
        return true;
    }

    /// <param name="key">Key of the settings the bake was started with, not the current ones.</param>
    void SaveSurfaceBakeToCache(PlanetCubemapBaker.BakeResult baked, ulong key, int res)
    {
        string path = SurfaceBakeCachePath(key);
        // Writing up to ~310 MB is not for the UI thread; the arrays are not mutated after a bake
        // (digs go to HeightDelta, which is not written).
        _ = Task.Run(() =>
        {
            if (!PlanetBakeCacheIO.TrySave(path, key, res, baked, out var error))
                Log.Warning($"[PlanetTerrain] Surface bake cache write failed: {error}");
        });
    }

    void BakeSurfaceCubemapSync()
    {
        if (_config == null || _biomeMap == null || _noiseCache == null)
            return;
        // The bake for these settings is already running; it is applied when it lands.
        if (SurfaceBakePending)
            return;
        if (TryApplyCachedSurfaceBake())
            return;
        try
        {
            ulong key = CurrentSurfaceBakeKey();
            int res = ResolveSurfaceBakeResolution();
            // A bake must evaluate the live climate, not a previous bake of it.
            _biomeMap.ClimateAtlas = null;
            var baked = PlanetCubemapBaker.Bake(
                _config, _biomeMap, _noiseCache,
                res,
                _surfaceCubemap);
            ApplySurfaceBakeResult(baked, remesh: true);
            SaveSurfaceBakeToCache(baked, key, res);
        }
        catch (Exception ex)
        {
            Log.Warning($"[PlanetTerrain] Surface cubemap bake failed: {ex.Message}");
            _climateAtlas = null;
            _surfaceCubemap = null;
            SurfaceBakePending = false;
        }
    }

    /// <summary>
    /// Get the baked surface in the background: from memory, from disk, or by baking it. A bake
    /// that is already running for these settings is joined, not started again.
    /// </summary>
    void ScheduleSurfaceBakeAsync()
    {
        if (_config == null || _biomeMap == null || _noiseCache == null)
            return;
        CancelStaleSurfaceBake();
        if (SurfaceBakePending)
        {
            _densitySampler?.SetRunningBake(_surfaceBake?.Progress);
            return;
        }

        int generation = Interlocked.Increment(ref _surfaceBakeGeneration);
        SurfaceBakePending = true;
        ulong key = CurrentSurfaceBakeKey();
        _surfaceBakeKey = key;
        // A bake must evaluate the live climate, not a previous bake of it.
        _biomeMap.ClimateAtlas = null;
        // Chunks built before the map lands need the levelled building sites too, and the bake
        // that sets them may belong to a terrain that is gone.
        PlanetSurfaceUtility.EnsureLandmarkPadHeights(
            _config, _biomeMap,
            _noiseCache.BiomeNoises, _noiseCache.ErosionNoise, _noiseCache.RidgeNoise, _noiseCache.BasinNoise);

        var job = PlanetSurfaceBakeJob.Claim(
            gameObject?.Name ?? "Planet", SurfaceBakeCachePath(key), key, ResolveSurfaceBakeResolution(),
            _config, _biomeMap, _noiseCache);
        _surfaceBake = job;
        _densitySampler?.SetRunningBake(job.Progress);

        var self = new WeakReference<PlanetTerrain>(this);
        var waited = System.Diagnostics.Stopwatch.StartNew();

        void OnBakeDone(Task<PlanetCubemapBaker.BakeResult> t)
        {
            // Released meanwhile: the settings changed or this terrain is gone.
            if (!self.TryGetTarget(out var terrain)
                || generation != Volatile.Read(ref terrain._surfaceBakeGeneration))
                return;

            try
            {
                if (t.IsCompletedSuccessfully)
                {
                    // Remesh after bake so mountain height lands in the shell. Splat
                    // uploads are staggered on Xbox, so this no longer freezes Dev Mode.
                    terrain.ApplySurfaceBakeResult(t.Result, remesh: true);
                    Log.Info(job.FromCache
                        ? $"[PlanetTerrain] {job.PlanetName}: surface loaded in the background in {waited.ElapsedMilliseconds} ms."
                        : $"[PlanetTerrain] {job.PlanetName}: surface baked in {job.BakeTime.TotalSeconds:F0} s ({waited.Elapsed.TotalSeconds:F0} s after this terrain asked).");
                }
                else if (t.IsFaulted)
                    Log.Warning($"[PlanetTerrain] {job.PlanetName}: surface bake failed: {t.Exception?.GetBaseException().Message}");
            }
            catch (Exception ex)
            {
                Log.Warning($"[PlanetTerrain] Applying the surface bake failed: {ex.Message}");
                terrain._surfaceBakeAllowLiveMesh = true;
            }
            if (!t.IsCompletedSuccessfully)
                terrain._surfaceBakeAllowLiveMesh = true;
            terrain.ReleaseSurfaceBake(settingsChanged: false);
        }

        _ = job.GetResultAsync().ContinueWith(t =>
        {
#if !PLAYER
            Editor.EditorJobs.PostToUi(() => OnBakeDone(t), Editor.EditorUiPostPriority.Normal);
#else
            EngineDispatcher.Post(() => OnBakeDone(t));
#endif
        }, TaskContinuationOptions.ExecuteSynchronously);
    }
    void ApplySurfaceBakeResult(PlanetCubemapBaker.BakeResult baked, bool remesh)
    {
        // Bake may have copied deltas from a stale snapshot. Live digs during the
        // bake live on the current cubemap — keep those, then swap.
        if (_surfaceCubemap != null && !ReferenceEquals(_surfaceCubemap, baked.Surface))
            baked.Surface.CopyHeightDeltasFrom(_surfaceCubemap);

        // Until now the shells were built from the live graph (plus digs), sampled on the
        // texel grid of the map being swapped in (PlanetDensitySampler.SampleGraphAsBaked),
        // so the baked map gives the same heights the chunks on screen already have.
        bool firstBake = _surfaceCubemap == null || !_surfaceCubemap.HasBaseHeights;
        // Digs carried on a scratch map or waiting in the asset are re-applied below and
        // may be resampled, so chunks are rebuilt when there were any.
        bool digsCarried = _surfaceCubemap != null || _pendingHeightDeltaAsset != null;

        _surfaceCubemap = baked.Surface;
        _climateAtlas = baked.Climate;
        _densitySampler?.SetClimateAtlas(_climateAtlas);
        _densitySampler?.SetSurfaceCubemap(_surfaceCubemap);
        _chunkManager?.SetClimateAtlas(_climateAtlas);
        _chunkManager?.SetSurfaceCubemap(_surfaceCubemap);
        // Chunk builds classify biomes from the baked climate from here on.
        if (_biomeMap != null)
            _biomeMap.ClimateAtlas = _climateAtlas;

        // .planetvox height digs often load before the cubemap exists — apply now
        // so holes persist across restart (before remesh).
        if (_pendingHeightDeltaAsset != null)
        {
            var pending = _pendingHeightDeltaAsset;
            _pendingHeightDeltaAsset = null;
            ApplyHeightDeltasFromAsset(pending);
        }

        if (remesh)
        {
            if (!firstBake)
            {
                // A rebake over an older map can be a different recipe: nothing on screen is valid.
                _chunkManager?.ClearMeshCache();
                _chunkManager?.InvalidateOverlappingGenerations();
                _chunkManager?.RequestFullShellRebuild(16);
            }
            else if (digsCarried || BakeAddsFlowRivers())
            {
                // Same land, but water channels or digs may sit differently: rebuild the
                // shells in place, a few a frame. Throwing them all away here blanked the
                // planet and queued every chunk at once.
                _chunkManager?.RequestShellRefresh();
                // Dug chunks first: the slow refresh walks out from the camera and the
                // player is usually standing in yesterday's hole.
                if (digsCarried && _chunkManager != null)
                    _chunkManager.DirtyLeavesAtDirections(CollectDugDirections(_surfaceCubemap, 2048));
            }
            // Otherwise the chunks on screen are already what the baked map describes.
        }
        SurfaceBakePending = false;
        SceneService.NotifyChanged(markDirty: false);
    }

    /// <summary>
    /// Flow-accumulation river channels exist only in the baked climate map, so water
    /// patches built before the bake do not have them carved in yet.
    /// </summary>
    bool BakeAddsFlowRivers()
        => _config is { UseFlowAccumulationRivers: true } && _climateAtlas is { HasFlowRivers: true };

    // PlanetDensitySampler.BakeResolution has to be this same number: chunks meshed before
    // the bake lands are built on the texel grid the bake will fill.
    int ResolveSurfaceBakeResolution()
    {
        // Must stay in lockstep with PlanetDensitySampler bake resolution.
        float radius = _config?.Radius ?? Radius;
        return PlanetSurfaceCubemap.BakeResolutionForRadius(radius);
    }

    PlanetWaterCarveContext CreateWaterCarveContext() => new()
    {
        Config = _config!,
        RiverPrimary = _riverNoisePrimary,
        RiverMeander = _riverNoiseMeander,
        ClimateAtlas = _climateAtlas
    };

    float SampleCarvedHeight(SN.Vector3 sphereDir)
    {
        if (_config == null || _biomeMap == null || _biomeNoises == null)
            return 0f;

        float authored = PlanetSurfaceUtility.SampleHeight(
            _config, _biomeMap, _biomeNoises, _erosionNoise, _ridgeNoise, _basinNoise, sphereDir);
        if (_surfaceCubemap != null)
        {
            float h = _surfaceCubemap.SampleAuthoredHeight(sphereDir, authored);
            var carve = CreateWaterCarveContext();
            float carved = PlanetWaterSampler.ApplyWaterCarving(
                h, sphereDir, carve.Config, _biomeMap, carve.RiverPrimary, carve.RiverMeander, carve.ClimateAtlas,
                d => SampleUncarvedLocalRadius(d));
            return carved + PlanetSurfaceUtility.SampleMicroRelief(_config, sphereDir, 0f, carved);
        }

        if (_climateAtlas != null)
        {
            float macro = _climateAtlas.SampleMacroHeight(sphereDir);
            var carve = CreateWaterCarveContext();
            float carved = PlanetWaterSampler.ApplyWaterCarving(
                macro, sphereDir, carve.Config, _biomeMap, carve.RiverPrimary, carve.RiverMeander, carve.ClimateAtlas,
                d => SampleUncarvedLocalRadius(d));
            return carved + PlanetSurfaceUtility.SampleMicroRelief(_config, sphereDir, 0f, carved);
        }

        float live = PlanetSurfaceUtility.SampleHeight(
            _config,
            _biomeMap,
            _biomeNoises,
            _erosionNoise,
            _ridgeNoise,
            _basinNoise,
            sphereDir,
            CreateWaterCarveContext());
        return live + PlanetSurfaceUtility.SampleMicroRelief(_config, sphereDir, 0f, live);
    }

    /// <summary>
    /// Sample the terrain surface radius at a direction from planet center.
    /// Height cubemap (+ dig deltas + water carve) is the source of truth — no density iso march.
    /// </summary>
    public float SampleSurfaceRadius(SN.Vector3 sphereDir)
    {
        float worldScale = GetWorldRadiusScale();
        if (_config == null)
            return Radius * worldScale;

        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);

        var sampler = CreateDensitySampler();
        if (sampler != null)
            return sampler.SampleEditedSurfaceRadius(sphereDir) * worldScale;

        float height = SampleCarvedHeight(sphereDir);
        return (_config.Radius + height) * worldScale;
    }

    /// <summary>True when a compiled water path is authored above sea (highland stream).</summary>
    public bool HasHighlandStreams
    {
        get
        {
            var paths = _config?.WaterPaths;
            if (paths == null) return false;
            for (int i = 0; i < paths.Length; i++)
            {
                var p = paths[i];
                if (p.MinAltitude >= 0.18f && p.MaxAltitude > p.MinAltitude + 0.04f)
                    return true;
            }
            return false;
        }
    }

    /// <summary>River/stream mask at <paramref name="sphereDir"/>, including the altitude band.</summary>
    public float SampleStreamMask(SN.Vector3 sphereDir, float widthScale = 1f)
    {
        if (_config?.WaterPaths is not { Length: > 0 } paths || _biomeMap == null || _riverNoisePrimary == null)
            return 0f;
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);
        if (PlanetSurfaceUtility.InsideLandmarkPadZone(_config, sphereDir))
            return 0f;

        float alt = _biomeMap.NormalizeAltitude(SampleLocalCrustRadius(sphereDir) - _config.Radius);
        float scale = MathF.Max(1f, widthScale);
        float best = 0f;
        for (int i = 0; i < paths.Length && i < PlanetWaterSampler.MaxWaterPaths; i++)
        {
            var path = paths[i];
            // Waterfall feeder lookup only considers explicitly highland-authored paths,
            // never the coast-to-coast main river.
            if (path.MinAltitude < 0.18f)
                continue;
            if (alt < path.MinAltitude - 0.08f)
                continue;
            float width = MathF.Max(0.004f, path.Width * scale);
            float m = PlanetWaterSampler.SampleRiverMask(
                sphereDir, path, _riverNoisePrimary, _riverNoiseMeander, _biomeMap,
                width, alt, _config.Radius);
            if (m > 0f && !PlanetWaterSampler.ChannelFollowsDownhill(
                    sphereDir, path, _riverNoisePrimary, _riverNoiseMeander, _biomeMap,
                    _config.Radius, SampleUncarvedLocalRadius))
                m = 0f;
            if (m > best) best = m;
        }
        return best;
    }

    /// <summary>
    /// Shape of the highland stream band at <paramref name="sphereDir"/>, from the stream
    /// noise alone: 1 on a centre line, falling evenly to 0 at the band's edge. It says where
    /// a stream would run, not whether one does: the altitude range and biome weighting are
    /// left out, and <see cref="SampleStreamMask"/> answers that. A fraction of the cost,
    /// for callers that take many readings to follow a stream's course.
    /// </summary>
    public float SampleStreamBand(SN.Vector3 sphereDir, float widthScale = 1f)
    {
        if (_config?.WaterPaths is not { Length: > 0 } paths || _riverNoisePrimary == null)
            return 0f;
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);
        if (PlanetSurfaceUtility.InsideLandmarkPadZone(_config, sphereDir))
            return 0f;

        float scale = MathF.Max(1f, widthScale);
        float best = 0f;
        for (int i = 0; i < paths.Length && i < PlanetWaterSampler.MaxWaterPaths; i++)
        {
            var path = paths[i];
            if (path.MinAltitude < 0.18f)
                continue;
            float width = MathF.Max(0.004f, path.Width * scale);
            float m = PlanetWaterSampler.SampleRiverMask(
                sphereDir, path, _riverNoisePrimary, _riverNoiseMeander, null,
                width, -1f, _config.Radius);
            if (m > best) best = m;
        }
        return best;
    }

    public PlanetWaterSurfaceSample SampleWaterSurface(SN.Vector3 sphereDir)
    {
        if (_config == null || _biomeMap == null)
            return PlanetWaterSurfaceSample.Empty;

        if (sphereDir.LengthSquared() < 1e-8f)
            return PlanetWaterSurfaceSample.Empty;

        sphereDir = SN.Vector3.Normalize(sphereDir);
        // Classify with undug height so land digs below sea do not become ocean
        // (matches GenerateWaterPatch / dry dig pits).
        float undugR = SampleUndugLocalCrustRadius(sphereDir);
        var sample = PlanetWaterSampler.SampleWaterSurface(
            sphereDir,
            _config,
            _biomeMap,
            undugR,
            _riverNoisePrimary,
            _riverNoiseMeander,
            FindBiomeIndex,
            _climateAtlas,
            d => SampleUncarvedLocalRadius(d));
        // Rivers follow a dug bed, same as the drawn sheet.
        if (sample.Kind == PlanetWaterKind.River && CreateDensitySampler() is { } sampler)
            sample = PlanetWaterSampler.RestRiverOnDugBed(
                sample, undugR, sampler.SampleEditedSurfaceRadius(sphereDir), _config);
        return sample;
    }

    const int WaterCacheBits = 14;
    const int WaterCacheFlushFrames = 2048;
    long[]? _waterCacheKeys;
    PlanetWaterSurfaceSample[]? _waterCacheVals;
    int _waterCacheFrame;
    BiomeMap? _waterCacheMap;
    PlanetSurfaceCubemap? _waterCacheCube;
    int _waterCacheHeightVersion;
    bool _waterCacheBaked;
    object? _waterCacheBodies;
    object? _waterCachePaths;
    object? _waterCacheNoise;
    float _waterCacheSea;

    /// <summary>
    /// <see cref="SampleWaterSurface"/> for gameplay that asks the same spots every frame
    /// (a herd checking the shoreline). While playing, the answer is kept per metre-sized
    /// cell, and dropped when a dig changes the ground, since rivers follow the bed. Outside
    /// play mode this is the exact sample, since the graph can change under the editor.
    /// </summary>
    public PlanetWaterSurfaceSample SampleWaterSurfaceCached(SN.Vector3 sphereDir)
    {
        if (!SceneService.PlayMode || _config == null || _biomeMap == null)
            return SampleWaterSurface(sphereDir);
        if (sphereDir.LengthSquared() < 1e-8f)
            return PlanetWaterSurfaceSample.Empty;
        sphereDir = SN.Vector3.Normalize(sphereDir);

        int frame = Time.frameCount;
        var keys = _waterCacheKeys;
        var vals = _waterCacheVals;
        // Anything the water table is built from changed (graph applied, bake landed),
        // or the entries are old enough that a runtime tweak could have gone unseen.
        if (keys == null || vals == null
            || !ReferenceEquals(_waterCacheMap, _biomeMap)
            || !ReferenceEquals(_waterCacheCube, _surfaceCubemap)
            || _waterCacheHeightVersion != (_surfaceCubemap?.HeightVersion ?? 0)
            || _waterCacheBaked != HasBakedStandSurface
            || !ReferenceEquals(_waterCacheBodies, _config.WaterBodies)
            || !ReferenceEquals(_waterCachePaths, _config.WaterPaths)
            || !ReferenceEquals(_waterCacheNoise, _config.GeologyNoise)
            || _waterCacheSea != _config.SeaLevel
            || frame - _waterCacheFrame > WaterCacheFlushFrames
            || frame < _waterCacheFrame)
        {
            if (keys == null || vals == null)
            {
                _waterCacheKeys = keys = new long[1 << WaterCacheBits];
                _waterCacheVals = vals = new PlanetWaterSurfaceSample[1 << WaterCacheBits];
            }
            Array.Fill(keys, long.MinValue);
            _waterCacheFrame = frame;
            _waterCacheMap = _biomeMap;
            _waterCacheCube = _surfaceCubemap;
            _waterCacheHeightVersion = _surfaceCubemap?.HeightVersion ?? 0;
            _waterCacheBaked = HasBakedStandSurface;
            _waterCacheBodies = _config.WaterBodies;
            _waterCachePaths = _config.WaterPaths;
            _waterCacheNoise = _config.GeologyNoise;
            _waterCacheSea = _config.SeaLevel;
        }

        // One-metre lattice through the crust shell. Cheaper than a face/UV lookup
        // and the cells stay the same size everywhere on the sphere.
        float scale = MathF.Max(64f, _config.Radius);
        long ix = (long)MathF.Floor(sphereDir.X * scale);
        long iy = (long)MathF.Floor(sphereDir.Y * scale);
        long iz = (long)MathF.Floor(sphereDir.Z * scale);
        long key = ((ix & 0x1FFFFF) << 42) | ((iy & 0x1FFFFF) << 21) | (iz & 0x1FFFFF);
        int slot = (int)(((ulong)key * 0x9E3779B97F4A7C15UL) >> (64 - WaterCacheBits));
        if (keys[slot] == key)
            return vals[slot];

        var sample = SampleWaterSurface(sphereDir);
        keys[slot] = key;
        vals[slot] = sample;
        return sample;
    }

    /// <summary>Local crust radius before river carve, used to judge which way a stream runs.</summary>
    public float SampleUncarvedLocalRadius(SN.Vector3 sphereDir)
    {
        var sampler = CreateDensitySampler();
        if (sampler != null)
            return MathF.Max(1f, sampler.SampleUncarvedSurfaceRadius(sphereDir));
        return SampleLocalCrustRadius(sphereDir);
    }

    /// <summary>Local crust radius ignoring dig deltas (base cubemap + water carve).</summary>
    public float SampleUndugLocalCrustRadius(SN.Vector3 sphereDir)
    {
        var sampler = CreateDensitySampler();
        if (sampler != null)
            return MathF.Max(1f, sampler.SampleUndugSurfaceRadius(sphereDir));
        return SampleLocalCrustRadius(sphereDir);
    }

    /// <summary>
    /// Ocean fill radius in world meters. Cached per Update frame.
    /// </summary>
    public float GetOceanFillWorldRadius()
    {
        if (_config == null)
            return 0f;
        int frame = Time.frameCount;
        if (frame == _oceanFillCacheFrame && _oceanFillWorldCached > 0f)
            return _oceanFillWorldCached;
        _oceanFillCacheFrame = frame;
        _oceanFillWorldCached = PlanetWaterSampler.GetOceanFillRadius(_config) * GetWorldRadiusScale();
        return _oceanFillWorldCached;
    }

    /// <summary>
    /// Shared water-column test for swimming and underwater FX.
    /// Cubemap height vs the ocean sphere only — no live biome / river classify.
    /// Occupant can be the capsule or the camera. Lava bowls are not swim water.
    /// </summary>
    public bool TryGetWaterColumn(
        SN.Vector3 sphereDir,
        float occupantRadius,
        out float waterWorldR,
        out float crustWorldR,
        out PlanetWaterSurfaceSample sample)
    {
        waterWorldR = 0f;
        crustWorldR = 0f;
        sample = PlanetWaterSurfaceSample.Empty;
        if (_config == null || sphereDir.LengthSquared() < 1e-8f)
            return false;

        sphereDir = SN.Vector3.Normalize(sphereDir);
        int frame = Time.frameCount;
        float worldR = MathF.Max(1f, _config.EffectiveWorldRadius * GetWorldRadiusScale());
        // Meter-scaled ~0.35 m cache tolerance (old fixed dot > 0.9997 was 245 m on a 10x planet!).
        float arcDistSq = (sphereDir - _waterColDir).LengthSquared() * (worldR * worldR);
        if (frame == _waterColFrame
            && MathF.Abs(occupantRadius - _waterColOccupant) < 0.35f
            && arcDistSq < 0.12f)
        {
            waterWorldR = _waterColWaterR;
            crustWorldR = _waterColCrustR;
            sample = _waterColSample;
            return _waterColHit;
        }

        float scale = GetWorldRadiusScale();
        crustWorldR = SampleStandWorldRadius(sphereDir);
        float seaR = GetOceanFillWorldRadius();
        bool voxelFlood = _config.UseVoxelWater && _config.VoxelWaterFloodCaves;

        // Voxel water cave/canal flood: open cave air or dug pits below sea level become swimmable water.
        // Only flood underground air when the column is actually an ocean/coastal basin or dug below sea level.
        if (voxelFlood && occupantRadius <= seaR + 1.5f)
        {
            if (occupantRadius < crustWorldR - 0.75f)
            {
                bool coastalOrBasin = crustWorldR < seaR + 28f || PlanetSurfaceUtility.IsOceanBasinColumn(_config, sphereDir);
                var occWorld = GetWorldCenter() + sphereDir * occupantRadius;
                if (coastalOrBasin && TrySampleWorldDensity(occWorld, out float occDens) && occDens > 0.05f)
                {
                    var caveSample = new PlanetWaterSurfaceSample(
                        seaR / MathF.Max(1e-4f, scale), 1f, 0, PlanetWaterKind.Ocean, 0);
                    return CacheWaterColumn(sphereDir, occupantRadius, true, seaR, crustWorldR, caveSample,
                        out waterWorldR, out crustWorldR, out sample);
                }
                return CacheWaterColumn(sphereDir, occupantRadius, false, 0f, crustWorldR, PlanetWaterSurfaceSample.Empty,
                    out waterWorldR, out crustWorldR, out sample);
            }
            if (crustWorldR < seaR - 0.20f)
            {
                var canalSample = new PlanetWaterSurfaceSample(
                    seaR / MathF.Max(1e-4f, scale), 1f, 0, PlanetWaterKind.Ocean, 0);
                return CacheWaterColumn(sphereDir, occupantRadius, true, seaR, crustWorldR, canalSample,
                    out waterWorldR, out crustWorldR, out sample);
            }
        }

        // Below the floor is ground, not a water column. A dig that drops the body
        // under the shell must not start swimming inside the planet.
        if (occupantRadius < crustWorldR - 0.75f)
            return CacheWaterColumn(sphereDir, occupantRadius, false, 0f, crustWorldR, PlanetWaterSurfaceSample.Empty,
                out waterWorldR, out crustWorldR, out sample);

        // Continent / air well above the ocean sphere.
        if (occupantRadius > seaR + 2.4f && crustWorldR > seaR + 0.15f)
            return CacheWaterColumn(sphereDir, occupantRadius, false, 0f, crustWorldR, PlanetWaterSurfaceSample.Empty,
                out waterWorldR, out crustWorldR, out sample);

        // Undug cubemap only — live river carve / GetBiomes must not run on the player tick.
        float undugWorld = SampleUndugStandWorldRadius(sphereDir);
        // Land (including dug pits on land) stays dry. Only undug ocean basins swim.
        if (undugWorld >= seaR - 0.2f)
            return CacheWaterColumn(sphereDir, occupantRadius, false, 0f, crustWorldR, PlanetWaterSurfaceSample.Empty,
                out waterWorldR, out crustWorldR, out sample);

        // Excavated land still above the ocean fill on the undug surface — dry pit.
        if (crustWorldR + 1.25f < undugWorld && undugWorld > seaR - 1.5f)
            return CacheWaterColumn(sphereDir, occupantRadius, false, 0f, crustWorldR, PlanetWaterSurfaceSample.Empty,
                out waterWorldR, out crustWorldR, out sample);

        if (crustWorldR >= seaR - 0.05f)
            return CacheWaterColumn(sphereDir, occupantRadius, false, 0f, crustWorldR, PlanetWaterSurfaceSample.Empty,
                out waterWorldR, out crustWorldR, out sample);

        float waterR = seaR;
        if (waterR < crustWorldR + 0.05f || occupantRadius > waterR + 2.4f)
            return CacheWaterColumn(sphereDir, occupantRadius, false, 0f, crustWorldR, PlanetWaterSurfaceSample.Empty,
                out waterWorldR, out crustWorldR, out sample);

        var hit = new PlanetWaterSurfaceSample(
            waterR / MathF.Max(1e-4f, scale), 1f, 0, PlanetWaterKind.Ocean, 0);
        return CacheWaterColumn(sphereDir, occupantRadius, true, waterR, crustWorldR, hit,
            out waterWorldR, out crustWorldR, out sample);
    }

    bool CacheWaterColumn(
        SN.Vector3 sphereDir,
        float occupantRadius,
        bool hit,
        float waterWorldR,
        float crustWorldR,
        PlanetWaterSurfaceSample sample,
        out float outWater,
        out float outCrust,
        out PlanetWaterSurfaceSample outSample)
    {
        _waterColFrame = Time.frameCount;
        _waterColDir = sphereDir;
        _waterColOccupant = occupantRadius;
        _waterColHit = hit;
        _waterColWaterR = waterWorldR;
        _waterColCrustR = crustWorldR;
        _waterColSample = sample;
        outWater = waterWorldR;
        outCrust = crustWorldR;
        outSample = sample;
        return hit;
    }

    /// <summary>
    /// Visible crust radius (heightfield only). Matches the shell mesh.
    /// </summary>
    public float SampleHeightfieldRadius(SN.Vector3 sphereDir)
    {
        return SampleSurfaceRadius(sphereDir);
    }

    /// <summary>
    /// Player stand radius. Height cubemap (+ digs) is always authoritative.
    /// Stand grids lag remesh / preview and caused float + fall-through while digging.
    /// </summary>
    public float SampleCollisionRadius(SN.Vector3 sphereDir)
        => SampleStandWorldRadius(sphereDir);

    /// <summary>
    /// Cave mouths no longer punch the heightfield shell. Dig tools open entrances;
    /// until then the crust stand stays solid.
    /// </summary>
    public bool ColumnOpensIntoCave(SN.Vector3 sphereDir) => false;

    /// <summary>
    /// True when <see cref="SampleStandWorldRadius"/> is a cheap cubemap bilerp. While false
    /// (bake pending / scratch map) every stand sample runs the live biome-graph noise and
    /// water carve, so per-tick callers should skip dense probing.
    /// </summary>
    public bool HasBakedStandSurface => _surfaceCubemap != null && _surfaceCubemap.HasBaseHeights && _config != null;

    /// <summary>
    /// Fast crust stand: cubemap height + digs only. No live river/biome carve.
    /// Used by the player every physics tick.
    /// </summary>
    public float SampleStandWorldRadius(SN.Vector3 sphereDir)
    {
        float worldScale = GetWorldRadiusScale();
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);

        if (_surfaceCubemap != null && _surfaceCubemap.HasBaseHeights && _config != null)
        {
            float baseH = PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(_config, sphereDir, _surfaceCubemap.SampleBaseHeight(sphereDir));
            float local = MathF.Max(1f, _config.Radius + baseH + _surfaceCubemap.SampleHeightDelta(sphereDir));
            if (_chunkManager != null
                && _chunkManager.TrySampleFreshShellLocalRadius(sphereDir, out float shellLocal)
                && shellLocal > 1f)
            {
                // Stay on the visible shell. Dropping to a cubemap the mesh has not
                // opened yet puts the body through a hole smaller than the player.
                if (local < shellLocal - 0.3f)
                    local = shellLocal - 0.3f;
                else
                    local = shellLocal;
            }
            return CaveFloorLocal(sphereDir, local) * worldScale;
        }

        float crustLocal = _config != null ? SampleLocalCrustRadius(sphereDir) : Radius;
        if (crustLocal < 1f)
            crustLocal = Radius;
        return CaveFloorLocal(sphereDir, crustLocal) * worldScale;
    }

    /// <summary>
    /// One column of terrain state in world units: what the height cubemap says, what the
    /// player collider uses and what the drawn shell mesh currently shows. Diagnostic only;
    /// scripts and tests use it to prove a dig is visible/collidable without rendering.
    /// </summary>
    public readonly record struct SurfaceProbe(
        float CubemapWorldR,
        float StandWorldR,
        bool HasShell,
        float ShellWorldR,
        bool ShellDirty,
        bool ShellGenerating,
        bool ShellRefreshPending,
        bool ShellCellMissing,
        bool BakePending,
        bool HasBakedCubemap);

    /// <summary>Millisecond breakdown of the last play-mode surface dig. Diagnostic.</summary>
    public string LastDigTiming { get; private set; } = "";

    /// <summary>
    /// Snapshot the terrain column under <paramref name="worldPos"/>. False when the planet
    /// has no config. While the height cubemap is not baked yet
    /// (<see cref="SurfaceProbe.HasBakedCubemap"/> false) <see cref="SurfaceProbe.CubemapWorldR"/>
    /// is the live crust radius. <see cref="SurfaceProbe.HasShell"/> is false while no
    /// renderable mesh covers the column.
    /// </summary>
    public bool TryProbeSurface(SN.Vector3 worldPos, out SurfaceProbe probe)
    {
        probe = default;
        if (_config == null)
            return false;
        var dir = worldPos - GetWorldCenter();
        if (dir.LengthSquared() < 1e-12f)
            return false;
        dir = SN.Vector3.Normalize(dir);
        float scale = GetWorldRadiusScale();
        bool baked = _surfaceCubemap != null && _surfaceCubemap.HasBaseHeights;
        float cube = (baked
            ? _surfaceCubemap!.SampleEditedSurfaceRadius(_config.Radius, dir)
            : SampleLocalCrustRadius(dir)) * scale;
        float stand = SampleStandWorldRadius(dir);
        bool hasShell = false, dirty = false, generating = false, refresh = false, missing = false;
        float shellR = 0f;
        if (_chunkManager != null)
        {
            var node = _chunkManager.FindRenderableAtDirection(dir);
            if (node?.GeneratedMesh != null)
            {
                int gridN = Math.Max(2, _config.ChunkSize + 1);
                hasShell = node.TrySampleShellLocalRadius(dir, gridN, out float shellLocal);
                shellR = shellLocal * scale;
                dirty = node.NeedsMeshRebuild;
                generating = node.IsGenerating;
                refresh = node.RefreshPending;
                missing = node.ShellCellMissing(dir, gridN);
            }
        }
        probe = new SurfaceProbe(cube, stand, hasShell, shellR, dirty, generating, refresh, missing, SurfaceBakePending, baked);
        return true;
    }

    /// <summary>
    /// Stand radius for a column. Where the visible shell cell has been punched out
    /// (dig mouth over a cave) the stand drops to the first rock under the hole so the
    /// body falls into the cave instead of standing on a removed triangle.
    /// </summary>
    float CaveFloorLocal(SN.Vector3 dir, float shellLocal)
    {
        if (_chunkManager == null || _config == null || !_config.EnableCaves)
            return shellLocal;
        int gridN = Math.Max(2, _config.ChunkSize + 1);
        if (!_chunkManager.TrySampleShellMissing(dir, gridN))
            return shellLocal;
        var sampler = CreateDensitySampler();
        if (sampler == null)
            return shellLocal;

        // Must be air right under the shell, otherwise the cell is just a seam.
        float r = shellLocal - 0.4f;
        if (sampler.SampleDensity(dir * r) <= 0.02f)
            return shellLocal;
        float caveDepth = MathF.Max(8f, DensityGenerator.MaxCaveDepth(_config));
        float floor = MathF.Max(1f, shellLocal - caveDepth);
        for (r -= 0.4f; r > floor; r -= 0.4f)
        {
            if (sampler.SampleDensity(dir * r) <= 0f)
                return r;
        }
        return shellLocal;
    }

    /// <summary>
    /// Cubemap height plus digs, without the visible shell. Dig tests use this
    /// so a natural hill, where the shell sits off the cubemap, is not a pit.
    /// </summary>
    public float SampleEditedCubemapWorldRadius(SN.Vector3 sphereDir)
    {
        float worldScale = GetWorldRadiusScale();
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);

        if (_surfaceCubemap != null && _surfaceCubemap.HasBaseHeights && _config != null)
        {
            float baseH = PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(_config, sphereDir, _surfaceCubemap.SampleBaseHeight(sphereDir));
            float local = MathF.Max(1f, _config.Radius + baseH + _surfaceCubemap.SampleHeightDelta(sphereDir));
            return local * worldScale;
        }

        return SampleUndugStandWorldRadius(sphereDir);
    }

    /// <summary>
    /// Register a runtime flattened building pad and immediately mark overlapping terrain
    /// chunks for remesh so streamed buildings sit flat on leveled ground.
    /// </summary>
    public void RegisterRuntimeLandmarkPad(string key, SN.Vector3 sphereDir, float padHeight, float flatMeters, float outerMeters)
    {
        if (_config == null || sphereDir.LengthSquared() < 1e-12f) return;
        var dir = SN.Vector3.Normalize(sphereDir);
        float invR = 1f / MathF.Max(1f, _config.Radius);
        float flatAng = Math.Clamp(flatMeters * invR, 0.001f, 0.45f);
        float outerAng = Math.Clamp(MathF.Max(outerMeters, flatMeters * 1.25f) * invR, flatAng + 0.0005f, 0.55f);
        _config.SetRuntimeLandmarkPad(new PlanetConfig.RuntimeLandmarkPad(key, dir, padHeight, flatAng, outerAng));
        _vegCrustCacheFrame = -1;
        _vegCrustCache.Clear();
        if (_chunkManager != null)
        {
            var localCenter = dir * (_config.Radius + padHeight);
            float dirtyR = outerMeters + 48f;
            _chunkManager.DirtyLeavesNear(localCenter, dirtyR);
            _chunkManager.ScheduleRenderablesNearEdit(localCenter, dirtyR, maxNodes: 4);
        }
    }

    /// <summary>Remove a previously registered runtime building pad (e.g. when pruned far from camera).</summary>
    public void UnregisterRuntimeLandmarkPad(string key, SN.Vector3 sphereDir, float padHeight, float outerMeters)
    {
        if (_config == null) return;
        if (!_config.RemoveRuntimeLandmarkPad(key)) return;
        _vegCrustCacheFrame = -1;
        _vegCrustCache.Clear();
        if (_chunkManager != null && sphereDir.LengthSquared() > 1e-12f)
        {
            var dir = SN.Vector3.Normalize(sphereDir);
            _chunkManager.DirtyLeavesNear(dir * (_config.Radius + padHeight), outerMeters + 24f);
        }
    }

    /// <summary>Remove all runtime building flatten pads.</summary>
    public void ClearRuntimeLandmarkPads()
    {
        _config?.ClearRuntimeLandmarkPads();
        _vegCrustCacheFrame = -1;
        _vegCrustCache.Clear();
    }

    /// <summary>
    /// True when the visible chunk here has a water patch (or no mesh yet). Lets bulk
    /// placement skip the river/lake noise on dry chunks.
    /// </summary>
    public bool HasWaterChunkAt(SN.Vector3 sphereDir)
        => _chunkManager?.HasWaterMeshAt(sphereDir) ?? true;

    /// <summary>
    /// Biome indices/weights the visible chunk was shaded with at <paramref name="sphereDir"/>
    /// (indices are <see cref="BiomeDefinition.BiomeIndex"/>). False while that chunk has no mesh.
    /// </summary>
    public bool TrySampleSurfaceBiomeBlend(SN.Vector3 sphereDir, out SN.Vector4 indices, out SN.Vector4 weights)
    {
        if (_chunkManager != null)
            return _chunkManager.TrySampleBiomeBlend(sphereDir, out indices, out weights);
        indices = default;
        weights = default;
        return false;
    }

    /// <summary>
    /// The chunk on screen will not be replaced by a finer LOD. Grass planted earlier floats
    /// when that last refine lands.
    /// </summary>
    public bool IsTerrainFinalForVegetation(SN.Vector3 sphereDir)
        => _chunkManager?.IsFinalForVegetation(sphereDir) ?? false;

    /// <summary>
    /// Visible chunk mesh exists and is not mid-generate. Near the camera, finer LOD prefetch
    /// keeps <see cref="IsTerrainFinalForVegetation"/> false — use this for spawn gates that reseat.
    /// </summary>
    public bool IsTerrainSettledForVegetation(SN.Vector3 sphereDir)
        => _chunkManager?.IsSettledForVegetation(sphereDir, 0f) ?? false;

    /// <summary>
    /// Undug crust (base cubemap, no digs, no live water carve). Used to keep
    /// land pits dry while ocean basins still swim.
    /// </summary>
    public float SampleUndugStandWorldRadius(SN.Vector3 sphereDir)
    {
        float worldScale = GetWorldRadiusScale();
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);

        if (_surfaceCubemap != null && _surfaceCubemap.HasBaseHeights && _config != null)
        {
            float baseH = PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(_config, sphereDir, _surfaceCubemap.SampleBaseHeight(sphereDir));
            float local = _config.Radius + baseH;
            return MathF.Max(1f, local) * worldScale;
        }

        // Never fall back to dug SampleLocalCrustRadius — that made land dig pits swim.
        float undugLocal = SampleUndugLocalCrustRadius(sphereDir);
        if (undugLocal < 1f)
            undugLocal = _config != null ? _config.Radius : Radius;
        return MathF.Max(1f, undugLocal) * worldScale;
    }

    /// <summary>
    /// Local unscaled crust radius matching the visible shell mesh
    /// (<see cref="PlanetDensitySampler.SampleEditedSurfaceRadius"/>), not the
    /// volumetric isosurface which can sit far outside the heightfield.
    /// </summary>
    public float SampleLocalCrustRadius(SN.Vector3 sphereDir)
    {
        var sampler = CreateDensitySampler();
        if (sampler != null)
            return MathF.Max(1f, sampler.SampleEditedSurfaceRadius(sphereDir, 0f));
        return WorldToLocalLength(SampleHeightfieldRadius(sphereDir));
    }

    /// <summary>Planet-local crust point (same space as chunk mesh vertices).</summary>
    public SN.Vector3 SampleLocalCrustPoint(SN.Vector3 sphereDir)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        sphereDir = SN.Vector3.Normalize(sphereDir);
        return sphereDir * SampleLocalCrustRadius(sphereDir);
    }

    /// <summary>
    /// Visible crust point from live chunk stand grids, including LOD transition neighbors.
    /// Grass-only — do not use for tree anchors (trees use <see cref="SampleVegetationAnchorLocal"/>).
    /// </summary>
    public SN.Vector3 SampleRenderedCrustLocal(SN.Vector3 sphereDir)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);

        if (_chunkManager != null)
        {
            float r = _chunkManager.SampleVisibleLocalRadius(sphereDir);
            if (r > 1e-3f)
                return sphereDir * CaveFloorLocal(sphereDir, r);
        }

        var crust = SampleLocalCrustPoint(sphereDir);
        float crustR = crust.Length();
        if (crustR < 1f)
            return crust;
        return sphereDir * CaveFloorLocal(sphereDir, crustR);
    }

    /// <summary>
    /// Vegetation anchor in planet-local space: the crust point straight along
    /// <paramref name="sphereDir"/> (height map plus digs and water carve).
    /// </summary>
    /// <remarks>
    /// This used to prefer the highest vertex of the leaf mesh within about 7.5 m of the
    /// direction. The leaf was looked up with the wrong projection, so over most of the
    /// planet the lookup found nothing and the crust point was what plants got. Where it
    /// did hit, the anchor jumped to a vertex beside and above the spot (metres off on a
    /// slope) and the three anchors used for a surface normal could be one same vertex.
    /// With the leaf lookup corrected that path would run everywhere, so it is gone.
    /// </remarks>
    public SN.Vector3 SampleVegetationAnchorLocal(SN.Vector3 sphereDir)
    {
        int frame = Time.frameCount;
        if (frame != _vegCrustCacheFrame)
        {
            _vegCrustCache.Clear();
            _vegCrustCacheFrame = frame;
        }

        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        sphereDir = SN.Vector3.Normalize(sphereDir);
        long key = QuantizeSphereDir(sphereDir);
        if (_vegCrustCache.TryGetValue(key, out var cached))
            return cached;

        // The drawn chunk, not the cubemap. A refine moves the mesh off the heightfield;
        // plants that stay on the cubemap are the ones left floating.
        SN.Vector3 local = SampleRenderedCrustLocal(sphereDir);
        if (local.LengthSquared() < 1f)
            local = SampleLocalCrustPoint(sphereDir);
        _vegCrustCache[key] = local;
        return local;
    }

    long QuantizeSphereDir(SN.Vector3 d)
    {
        // About 2.6 m per step at any size. A fixed angle was 26 m on a 10 km planet, where
        // neighbouring trees read each other's position and stood on one spot.
        float scale = 384f * Math.Clamp((_config?.EffectiveWorldRadius ?? Radius) / 1000f, 1f, 1000f);
        int x = (int)MathF.Round(d.X * scale);
        int y = (int)MathF.Round(d.Y * scale);
        int z = (int)MathF.Round(d.Z * scale);
        return ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);
    }

    /// <summary>
    /// Outermost visible crust point along a cube-sphere direction from live chunk meshes.
    /// </summary>
    public bool TrySampleRenderedCrustPoint(SN.Vector3 sphereDir, out SN.Vector3 localPoint, QuadNode? preferLeaf = null)
    {
        localPoint = SampleLocalCrustPoint(sphereDir);
        if (_chunkManager == null)
            return false;

        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        sphereDir = SN.Vector3.Normalize(sphereDir);

        float bestR = 0f;
        var leaf = preferLeaf ?? _chunkManager.FindLeafAtDirection(sphereDir);
        if (leaf == null)
            return false;
        return TrySampleRenderedCrustPointFromLeaf(sphereDir, leaf, ref localPoint, ref bestR);
    }

    static bool TrySampleRenderedCrustPointFromLeaf(
        SN.Vector3 sphereDir,
        QuadNode leaf,
        ref SN.Vector3 localPoint,
        ref float bestR)
    {
        var verts = leaf.GeneratedMesh?.Vertices;
        if (verts == null || verts.Length == 0)
            return false;

        bool found = false;
        for (int i = 0; i < verts.Length; i++)
        {
            var v = verts[i];
            float axial = SN.Vector3.Dot(v, sphereDir);
            if (axial <= 0f)
                continue;

            var onAxis = sphereDir * axial;
            float perp = SN.Vector3.Distance(v, onAxis);
            float tol = MathF.Max(1.25f, axial * 0.0075f);
            if (perp > tol)
                continue;

            if (axial <= bestR)
                continue;

            bestR = axial;
            localPoint = v;
            found = true;
        }

        return found;
    }

    static bool TrySampleRenderedCrustPointFromLeaf(SN.Vector3 sphereDir, QuadNode leaf, ref SN.Vector3 localPoint)
    {
        float bestR = 0f;
        return TrySampleRenderedCrustPointFromLeaf(sphereDir, leaf, ref localPoint, ref bestR);
    }

    PlanetDensitySampler? CreateDensitySampler()
    {
        if (_densitySampler != null)
        {
            _densitySampler.SetClimateAtlas(_climateAtlas);
            _densitySampler.SetSurfaceCubemap(_surfaceCubemap);
            return _densitySampler;
        }
        if (_config == null || _biomeMap == null || _noiseCache == null)
            return null;

        _densitySampler = new PlanetDensitySampler(_config, _biomeMap, _noiseCache, _voxelEditStore);
        _densitySampler.SetClimateAtlas(_climateAtlas);
        _densitySampler.SetSurfaceCubemap(_surfaceCubemap);
        return _densitySampler;
    }

    float FindSurfaceRadiusOnRay(SN.Vector3 sphereDir, float baseSurfaceR, PlanetDensitySampler sampler)
    {
        float searchRange = Math.Max(1f, _config?.VoxelIsoSearchRange ?? 96f);
        int steps = Math.Max(8, _config?.VoxelIsoSearchSteps ?? 20);
        float innerR = Math.Max(1f, baseSurfaceR - searchRange);
        float outerR = baseSurfaceR + searchRange;

        float prevR = outerR;
        float prevD = sampler.SampleDensity(sphereDir * prevR);
        float step = (outerR - innerR) / steps;

        for (int i = 1; i <= steps; i++)
        {
            float currR = outerR - i * step;
            float currD = sampler.SampleDensity(sphereDir * currR);
            if (prevD >= 0f && currD <= 0f)
                return RefineSurfaceCrossing(sphereDir, sampler, prevR, currR);
            prevR = currR;
            prevD = currD;
        }

        return baseSurfaceR;
    }

    static float RefineSurfaceCrossing(SN.Vector3 sphereDir, PlanetDensitySampler sampler, float outerR, float innerR)
    {
        float hi = outerR;
        float lo = innerR;
        for (int i = 0; i < 6; i++)
        {
            float mid = (lo + hi) * 0.5f;
            float d = sampler.SampleDensity(sphereDir * mid);
            if (d <= 0f) lo = mid;
            else hi = mid;
        }
        return (lo + hi) * 0.5f;
    }

    public float SampleWaterMask(SN.Vector3 sphereDir)
    {
        return SampleWaterSurface(sphereDir).Mask;
    }

    public float SampleShoreBiomeIndex(SN.Vector3 sphereDir)
    {
        if (_config == null || _biomeMap == null)
            return 0f;

        if (sphereDir.LengthSquared() < 1e-8f)
            return 0f;

        sphereDir = SN.Vector3.Normalize(sphereDir);
        float terrainR = _config.Radius + SampleCarvedHeight(sphereDir);
        var sand = PlanetWaterSampler.SampleSandWeight(
            sphereDir, _config, _biomeMap, terrainR, _riverNoisePrimary, _riverNoiseMeander, FindBiomeIndex);
        if (sand is { weight: > 0.25f } s)
            return s.biomeIndex;

        var sample = SampleWaterSurface(sphereDir);
        if (sample.Mask > 0.01f)
            return sample.ShoreBiomeIndex;

        float alt = _biomeMap.NormalizeAltitude(SampleCarvedHeight(sphereDir));
        var blends = _biomeMap.GetBiomes(sphereDir, alt);
        if (blends == null || blends.Length == 0)
            return 0f;

        int bestIndex = 0;
        float bestScore = float.MinValue;
        for (int i = 0; i < blends.Length; i++)
        {
            var biome = blends[i].Biome;
            int idx = FindBiomeIndex(biome.Name);
            if (idx < 0) continue;
            float score = blends[i].Weight + (biome.SpawnWater ? 0f : 0.25f);
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = idx;
            }
        }

        return bestIndex;
    }

    int FindBiomeIndex(string name)
    {
        if (_config?.Biomes == null || string.IsNullOrWhiteSpace(name))
            return -1;
        for (int i = 0; i < _config.Biomes.Length; i++)
        {
            if (string.Equals(_config.Biomes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    void RecalcSeaLevel()
    {
        if (_config == null) return;
        float prevSea = _config.SeaLevel;
        float maxAmp = 0f;
        foreach (var b in _config.Biomes)
            maxAmp = MathF.Max(maxAmp, b.HeightAmplitude);

        float terrainMin = Radius - maxAmp;
        float terrainMax = Radius + maxAmp;
        _config.SeaLevel = PlanetWaterSampler.ResolveSeaLevel(_config, SeaLevelFraction);
        Log.Info($"[PlanetTerrain] SeaLevel={_config.SeaLevel:F1} (Radius={Radius}, maxAmp={maxAmp:F1}, frac={SeaLevelFraction}, range={terrainMin:F1}-{terrainMax:F1})");

        if (_chunkManager != null && MathF.Abs(_config.SeaLevel - prevSea) > 0.05f)
        {
            RebuildWater();
            _chunkManager.RequestFullShellRebuild(16);
        }
    }

    void SetupWater()
    {
        if (WaterGO != null || gameObject == null || _config == null) return;

        float waterR = PlanetWaterSampler.GetOceanFillRadius(_config);
        _planetWater = new PlanetWater(waterR, 56);
        if (_planetWater.WaterMesh == null) return;

        WaterGO = new GameObject("PlanetWater") { IsRuntimeGenerated = true };

        var mf = new MeshFilter();
        WaterGO.AddBehavior(mf);
        mf.Mesh = _planetWater.WaterMesh;

        var mr = new MeshRenderer();
        mr.Enabled = false;
        WaterGO.AddBehavior(mr);

        gameObject.AddChild(WaterGO);
        Log.Info($"[PlanetTerrain] Water mesh created at radius {_config.SeaLevel:F1}");
    }

    void RebuildWater()
    {
        if (gameObject == null || _config == null) return;

        ReleaseOrbitWater();
        if (!EnableWater)
            return;

        SetupWater();
        _chunkManager?.RequestFullShellRebuild(16);
    }

    void ReleaseOrbitWater()
    {
        if (_planetWater?.WaterMesh != null)
            Game_Engine.Core.Rendering.GPU.GpuMeshReleaseQueue.Enqueue(_planetWater.WaterMesh);
        if (WaterGO != null)
        {
            WaterGO.RemoveFromParent();
            WaterGO = null;
        }
        _planetWater = null;
    }

    public override void Update()
    {
        WireSurfaceStreaming();
        ApplyPendingVegetationAssetData();
        if (_chunkManager == null || gameObject == null) return;

        float dt = Math.Max(0f, (float)Time.deltaTime);
        WaterAnimTime += dt;
        if (SceneService.PlayMode)
        {
            _playEditLodCooldown -= dt;
            bool pendingEdits = _chunkManager.PendingEditCommands > 0;
            bool pendingApplies = _chunkManager.PendingCompletedJobs > 0;
            if ((_playEditRefreshQueued || pendingEdits)
                && LastCameraPosition.LengthSquared() > 1e-6f
                && (_playEditLodCooldown <= 0f || _playEditRefreshQueued))
            {
                RefreshLodAroundCamera(LastCameraPosition);
                _playEditRefreshQueued = false;
                _playEditLodCooldown = pendingEdits ? 0.12f : 0.20f;
            }
            else if (pendingApplies)
            {
                _chunkManager.ApplyCompletedMeshJobs();
            }
            return;
        }

        _chunkUpdateAccumSec += dt;
        bool shouldUpdateChunks = _chunkUpdateAccumSec >= ChunkUpdateIntervalSec;
        if (dt <= 1e-6f && !SceneService.PlayMode && _chunkManager.PendingEditCommands > 0)
            shouldUpdateChunks = true;

        if (!float.IsNaN(_lastChunkUpdateCamPos.X))
        {
            var d = LastCameraPosition - _lastChunkUpdateCamPos;
            float dist = d.Length();
            if (dist >= ChunkUpdateMoveThreshold)
                shouldUpdateChunks = true;
            float elapsed = Math.Max(1e-3f, _chunkUpdateAccumSec);
            if (dist / elapsed >= FastApproachSpeed)
                shouldUpdateChunks = true;
        }
        else
        {
            shouldUpdateChunks = true;
        }

        // Edit-mode Time.deltaTime can be 0, so pending strokes would never leave the queue.
        if (_chunkManager.PendingEditCommands > 0)
            shouldUpdateChunks = true;

        if (_skipLodChunkUpdate)
        {
            _skipLodChunkUpdate = false;
        }
        else if (shouldUpdateChunks)
        {
            _chunkUpdateAccumSec = 0f;
            _lastChunkUpdateCamPos = LastCameraPosition;
            SyncLodCameraState(LastCameraPosition);
            // Live-graph lod0 meshes froze the first scene frame for tens of seconds.
            // The water sphere can draw while the saved surface is still loading.
            EnsureEditorSurfaceBakeStarted();
            if (!HoldChunkMeshesForSurfaceBake())
                _chunkManager.Update(LastCameraPosition, GetWorldCenter());
        }
    }

    public void UpdateLOD(SN.Vector3 cameraPos)
    {
        LastCameraPosition = cameraPos;
    }

    /// <summary>
    /// Scene View: run the real quadtree LOD every editor frame (do not collapse
    /// to one mesh per cube face — that is what made the planet look flat).
    /// </summary>
    public void UpdateSceneViewLod(SN.Vector3 cameraPos)
    {
        LastCameraPosition = cameraPos;
        RefreshLodAroundCamera(cameraPos);
        _skipLodChunkUpdate = true;

        float dt = Math.Max(0f, (float)Time.deltaTime);
        WaterAnimTime += dt;
    }

    /// <summary>Queue mesh refresh after edits; throttled LOD runs from GameView.</summary>
    public void NotifyEdited(SN.Vector3 cameraPos)
    {
        LastCameraPosition = cameraPos;
        _playEditLodCooldown = 0f;
        // Digs change crust/undug classification — don't reuse a wet/dry water-column hit.
        _waterColFrame = int.MinValue;
    }

    /// <summary>Refine chunks around a world-space camera (editor or play).</summary>
    public void RefreshLodAroundCamera(SN.Vector3 cameraPos, bool allowLodChanges = true)
    {
        LastCameraPosition = cameraPos;
        if (_chunkManager == null || gameObject == null) return;

        SyncLodCameraState(cameraPos);
        if (SceneService.EditorRevealPending)
        {
            _skipLodChunkUpdate = true;
            return;
        }
        // Start the saved-surface load before the hold check. A planet whose bake had not
        // been marked pending yet used to live-mesh lod0 on the first scene frame.
        EnsureEditorSurfaceBakeStarted();
        if (!HoldChunkMeshesForSurfaceBake())
            _chunkManager.Update(cameraPos, GetWorldCenter(), allowLodChanges);
        _skipLodChunkUpdate = true;
    }

    bool _surfaceBakeAllowLiveMesh;

    void EnsureEditorSurfaceBakeStarted()
    {
        if (SceneService.PlayMode || _biomeMap == null || _noiseCache == null)
            return;
        if (_surfaceCubemap != null && _surfaceCubemap.HasBaseHeights)
            return;
        if (SurfaceBakePending || _deferredSurfaceBake || _surfaceBakeAllowLiveMesh)
            return;
        ScheduleSurfaceBakeAsync();
    }

    bool HoldChunkMeshesForSurfaceBake()
    {
        if (_surfaceCubemap != null && _surfaceCubemap.HasBaseHeights)
            return false;
        if (SceneService.EditorRevealPending || SurfaceBakePending || _deferredSurfaceBake)
            return true;
        // Editor: wait for the saved surface instead of building live-graph lod0 shells.
        if (!SceneService.PlayMode && !_surfaceBakeAllowLiveMesh && _biomeMap != null && _noiseCache != null)
            return true;
        return false;
    }

    bool _cameraBelowCrustLatch;
    float _lodCaveCheckAccum;
    SN.Vector3 _lastLodDensityCam = new(float.NaN);

    void SyncLodCameraState(SN.Vector3 cameraPos)
    {
        if (_config == null) return;
        _config.WorldRadiusScale = GetWorldRadiusScale();
        bool belowCrust = _cameraBelowCrustLatch;
        if (_config.EnableCaves && ShouldRecheckCaveLod(cameraPos))
        {
            // Density sign is wrong for this latch: cave air is positive, so flying
            // through a chamber cleared CameraBelowCrust and dropped cave LOD/budgets.
            // Use radial depth under the local crust instead (hysteresis keeps the latch).
            float worldScale = MathF.Max(1e-4f, GetWorldRadiusScale());
            float radial = (cameraPos - GetWorldCenter()).Length();
            float surfaceWorld = _config.Radius * worldScale;
            if (TryGetSphereDirectionAtWorldPos(cameraPos, out var dir))
                surfaceWorld = SampleLocalCrustRadius(dir) * worldScale;

            // Enter a few metres under the crust. Leave as soon as the eye is near
            // the surface again — requiring "above + 8 m" kept the latch stuck while
            // walking on the ground, so digs stayed on the density/tunnel path.
            float enterMargin = MathF.Max(2.5f, 3f * worldScale);
            float depthUnder = surfaceWorld - radial;
            if (depthUnder > enterMargin)
                belowCrust = true;
            else if (depthUnder < 1.0f)
                belowCrust = false;
        }
        else if (!_config.EnableCaves)
        {
            belowCrust = false;
        }
        _cameraBelowCrustLatch = belowCrust;
        _config.CameraBelowCrust = belowCrust;
        float camCenterDist = (cameraPos - GetWorldCenter()).Length();
        // The bake does the ground around the camera first, so chunks there get their heights from it.
        if (_surfaceBake != null && TryGetSphereDirectionAtWorldPos(cameraPos, out var bakeFocus))
            _surfaceBake.Progress.Focus = bakeFocus;
        float farThreshold = MathF.Max(1f, _config.EffectiveWorldRadius) * 2.2f;
        _config.CameraIsFarFromPlanet = !belowCrust && camCenterDist > farThreshold;
        if (_deferredSurfaceBake && !_config.CameraIsFarFromPlanet && !SurfaceBakePending)
        {
            _deferredSurfaceBake = false;
            ScheduleSurfaceBakeAsync();
        }
        ApplyChunkBudgets(SceneService.PlayMode, belowCrust);
    }

    bool ShouldRecheckCaveLod(SN.Vector3 cameraPos)
    {
        _lodCaveCheckAccum += Math.Max(0f, (float)Time.deltaTime);
        if (float.IsNaN(_lastLodDensityCam.X) || _lodCaveCheckAccum >= 0.25f)
        {
            _lodCaveCheckAccum = 0f;
            _lastLodDensityCam = cameraPos;
            return true;
        }
        if (SN.Vector3.DistanceSquared(cameraPos, _lastLodDensityCam) > 36f)
        {
            _lastLodDensityCam = cameraPos;
            return true;
        }
        return false;
    }

    void ApplyChunkBudgets(bool play, bool cameraInside = false)
    {
        if (_config == null) return;
        // Play streams around the camera. The editor keeps the whole globe meshed,
        // while distant orbital planets (> 2.2x radius away) stay at crisp orbital LOD (24 leaves)
        // instead of subdividing 200+ leaves across the far side of the solar system.
        bool farPlanet = _config.CameraIsFarFromPlanet && !cameraInside;
        if (farPlanet)
        {
            _config.EditorCoverWholePlanet = !play;
            _config.EditorMinLodDepth = 1; // 24 crisp orbital leaves
            _config.MaxLodDepth = 1;
            _config.MaxActiveChunks = 24;
            _config.MaxLeafNodes = 24;
            _config.LodDistanceMultiplier = 1.5f;
            _config.SplitDistanceScale = 0.5f;
            _config.MaxGenerationSchedulesPerUpdate = 2;
            _config.MaxMeshAppliesPerUpdate = 4;
            _config.VolumetricMaxCellSize = 0f;
            return;
        }

        _config.EditorCoverWholePlanet = !play;
        _config.EditorMinLodDepth = play ? 0 : PlanetConfig.EditorCoverDepth(_config.EffectiveWorldRadius, ChunkSize);

        if (play)
        {
            _config.LodDistanceMultiplier = Math.Min(LodDistanceMultiplier, 1.85f);
            _config.SplitDistanceScale = 0.55f;
            _config.MergeDistanceScale = Math.Max(MergeDistanceScale, 1.8f);
            _config.MaxMeshAppliesPerUpdate = 12;
            int playVegSpawnCap = Math.Clamp(Math.Max(MaxVegetationSpawnsPerUpdate, 32), 32, 128);
            _config.MaxVegetationSpawnsPerUpdate = playVegSpawnCap;

            if (cameraInside)
            {
                _config.MaxLodDepth = Math.Clamp(MaxLodDepth, 4, 6);
                int cap = Math.Clamp(MaxActiveChunks, 80, 96);
                _config.MaxActiveChunks = cap;
                _config.MaxLeafNodes = cap;
                _config.MaxGenerationSchedulesPerUpdate = 12;
            }
            else
            {
                float worldR = _config.EffectiveWorldRadius;
                int radiusDepth = PlanetConfig.LodDepthForWorldRadius(worldR, ChunkSize);
#if XBOX_UWP
                // Enough leaves for biome-merge cliffs; recycle still keeps jobs bounded.
                int xboxDepth = Math.Max(6, radiusDepth);
                _config.MaxLodDepth = Math.Clamp(Math.Max(MaxLodDepth, radiusDepth), 5, xboxDepth);
                int cap = PlanetConfig.PlaySurfaceLeafCap(worldR, MaxActiveChunks, xbox: true);
                _config.MaxActiveChunks = cap;
                _config.MaxLeafNodes = cap;
                _config.MaxGenerationSchedulesPerUpdate = 5;
                _config.MaxMeshAppliesPerUpdate = 5;
                // Reach the next slope chunks while standing mid-hill. 0.60 only
                // refined the patch underfoot; the rest popped in at the edge.
                _config.LodDistanceMultiplier = Math.Max(1.8f, Math.Min(LodDistanceMultiplier, 2.4f));
                _config.SplitDistanceScale = 1.05f;
#else
                int desktopDepth = Math.Max(5, radiusDepth);
                _config.MaxLodDepth = Math.Clamp(Math.Max(MaxLodDepth, radiusDepth), 4, desktopDepth);
                int cap = PlanetConfig.PlaySurfaceLeafCap(worldR, MaxActiveChunks, xbox: false);
                _config.MaxActiveChunks = cap;
                _config.MaxLeafNodes = cap;
                _config.MaxGenerationSchedulesPerUpdate = 6;
                if (worldR > PlanetConfig.ReferenceRadius * 1.5f)
                    _config.LodDistanceMultiplier = Math.Max(_config.LodDistanceMultiplier, 2.25f);
#endif
            }
        }
        else
        {
            int editorDepth = Math.Max(6, PlanetConfig.LodDepthForWorldRadius(_config.EffectiveWorldRadius, ChunkSize));
            _config.MaxLodDepth = Math.Clamp(Math.Max(MaxLodDepth, editorDepth), 4, editorDepth);
            // Cover depth rises with planet size. Keep the authored cap, but never
            // below that whole-globe cover plus room to refine near the camera.
            int cover = PlanetConfig.LeafCountAtUniformDepth(_config.EditorMinLodDepth);
            int cap = Math.Max(Math.Clamp(MaxActiveChunks, 48, 160), cover + 64);
            if (_config.EffectiveWorldRadius > PlanetConfig.ReferenceRadius * 1.5f)
                cap = Math.Max(cap, PlanetConfig.PlaySurfaceLeafCap(_config.EffectiveWorldRadius, MaxActiveChunks, xbox: false));
            _config.MaxActiveChunks = cap;
            _config.MaxLeafNodes = cap;
            _config.LodDistanceMultiplier = Math.Min(LodDistanceMultiplier, 2.8f);
            _config.SplitDistanceScale = 0.70f;
            _config.MaxGenerationSchedulesPerUpdate = 16;
            _config.MaxMeshAppliesPerUpdate = 12;
        }

        // 3.5 m only meshed caves on the finest leaves under the camera, so a
        // normal Scene view (and most of the crust) stayed a solid shell.
        _config.VolumetricMaxCellSize = _config.EnableCaves ? 48f : 3.5f;
        if (cameraInside && play && _config.EnableCaves)
            _config.VolumetricMaxCellSize = 48f;
        if (cameraInside && !play)
        {
            if (_config.EnableCaves)
                _config.VolumetricMaxCellSize = 64f;
            _config.MaxLodDepth = Math.Max(_config.MaxLodDepth, 6);
            _config.MaxActiveChunks = Math.Max(_config.MaxActiveChunks, 200);
            _config.MaxLeafNodes = Math.Max(_config.MaxLeafNodes, 200);
            _config.MaxGenerationSchedulesPerUpdate = Math.Max(_config.MaxGenerationSchedulesPerUpdate, 18);
            _config.MaxMeshAppliesPerUpdate = Math.Max(_config.MaxMeshAppliesPerUpdate, 14);
        }
    }

    /// <summary>
    /// Load and apply a .biomegraph file if BiomeGraphPath is set.
    /// </summary>
    static string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (System.IO.Path.IsPathRooted(path)) return path;
        var proj = ProjectService.Current;
        return proj != null ? System.IO.Path.Combine(proj.RootPath, path) : path;
    }

    void RefreshWorldXformCache()
    {
        int f = Time.frameCount;
        if (SceneService.PlayMode && f == _worldXformFrame && f != 0)
            return;
        _worldXformFrame = f;
        if (gameObject == null)
        {
            _worldCenterCached = SN.Vector3.Zero;
            _worldScaleCached = 1f;
            return;
        }
        var world = SceneGraphUtil.AccumulateWorld(gameObject);
        _worldCenterCached = new SN.Vector3(world.M41, world.M42, world.M43);
        float sx = new SN.Vector3(world.M11, world.M12, world.M13).Length();
        float sy = new SN.Vector3(world.M21, world.M22, world.M23).Length();
        float sz = new SN.Vector3(world.M31, world.M32, world.M33).Length();
        _worldScaleCached = MathF.Max(0.0001f, (sx + sy + sz) / 3f);
    }

    public SN.Vector3 GetWorldCenter()
    {
        RefreshWorldXformCache();
        return _worldCenterCached;
    }

    public float GetWorldRadiusScale()
    {
        RefreshWorldXformCache();
        return _worldScaleCached;
    }

    /// <summary>
    /// Orientation of planet space. Always identity: physics, chunk streaming, water, atmosphere and
    /// vegetation all treat planet space as axis-aligned. Day/night from an orbiting body is driven
    /// through <see cref="PlanetAtmosphere"/> instead of rotating the planet.
    /// </summary>
    public SN.Quaternion GetWorldRotation() => SN.Quaternion.Identity;

    /// <summary>
    /// World point → planet-local unscaled space (subtract center, then unscale).
    /// Density, edits, and generated meshes all use this space.
    /// </summary>
    public SN.Vector3 WorldToLocal(SN.Vector3 worldPos)
        => PlanetSpace.WorldToLocal(worldPos, GetWorldCenter(), GetWorldRadiusScale());

    /// <summary>Planet-local unscaled point → world space.</summary>
    public SN.Vector3 LocalToWorld(SN.Vector3 localPos)
        => PlanetSpace.LocalToWorld(localPos, GetWorldCenter(), GetWorldRadiusScale());

    /// <summary>World length (brush radius) → planet-local unscaled length.</summary>
    public float WorldToLocalLength(float worldLength)
        => PlanetSpace.WorldToLocalLength(worldLength, GetWorldRadiusScale());

    /// <summary>Planet-local unscaled length → world length.</summary>
    public float LocalToWorldLength(float localLength)
        => PlanetSpace.LocalToWorldLength(localLength, GetWorldRadiusScale());

    /// <summary>
    /// Ray-march the volumetric density field (crust + caves + edits). Hits cave
    /// floors, walls, and ceilings on any hemisphere. For editor picking, prefer this
    /// over <see cref="SampleSurfaceRadius"/>.
    /// </summary>
    public bool RaycastDensity(
        SN.Vector3 worldOrigin,
        SN.Vector3 worldDirection,
        float maxDistance,
        out PlanetDensityHit hit,
        PlanetDensityProbeQuality quality = default)
    {
        hit = default;
        var sampler = CreateDensitySampler();
        if (sampler == null || _config == null)
            return false;
        return PlanetDensityRaycast.Raycast(
            sampler, GetWorldCenter(), GetWorldRadiusScale(),
            worldOrigin, worldDirection, maxDistance, out hit, quality);
    }

    /// <summary>Player/gameplay ray: 32 steps / 4 refine (editor picking stays 96/10).</summary>
    public bool RaycastDensityGameplay(SN.Vector3 worldOrigin, SN.Vector3 worldDirection, float maxDistance, out PlanetDensityHit hit)
        => RaycastDensity(worldOrigin, worldDirection, maxDistance, out hit, PlanetDensityProbeQuality.Gameplay);

    /// <summary>Same as heightfield pick, then density for caves.</summary>
    public bool Raycast(SN.Vector3 worldOrigin, SN.Vector3 worldDirection, float maxDistance, out PlanetDensityHit hit)
    {
        if (RaycastHeightfield(worldOrigin, worldDirection, maxDistance, out hit)
            && !ShellHitIsTunnelled(hit, worldDirection))
            return true;
        return RaycastDensity(worldOrigin, worldDirection, maxDistance, out hit);
    }

    /// <summary>
    /// True when a height-cubemap hit lands on shell that a tunnel stroke has opened:
    /// the point just behind the hit is dig air. The heightfield never carries tunnels,
    /// so without this a pick looking into a bore would keep hitting the mouth.
    /// </summary>
    bool ShellHitIsTunnelled(in PlanetDensityHit hit, SN.Vector3 worldDirection)
    {
        if (_voxelEditStore == null)
            return false;
        float lenSq = worldDirection.LengthSquared();
        if (lenSq < 1e-12f)
            return false;
        var behind = WorldToLocal(hit.Point + worldDirection / MathF.Sqrt(lenSq) * 0.6f);
        if (!_voxelEditStore.OverlapsSphere(behind, 0.1f))
            return false;
        var sampler = CreateDensitySampler();
        return sampler != null && sampler.SampleDensity(behind) > 0.05f;
    }

    /// <summary>
    /// Play-mode and editor pick against the visible height cubemap.
    /// </summary>
    public bool RaycastPaintSurface(SN.Vector3 worldOrigin, SN.Vector3 worldDirection, float maxDistance, out PlanetDensityHit hit)
        => RaycastDigTarget(worldOrigin, worldDirection, maxDistance, out hit);

    /// <summary>
    /// Dig pick. Inside pits / under crust prefers density hits so wall digs land on
    /// the rock face — crust projection would snap sideways looks onto the pit floor.
    /// </summary>
    public bool RaycastDigTarget(
        SN.Vector3 worldOrigin,
        SN.Vector3 worldDirection,
        float maxDistance,
        out PlanetDensityHit hit)
    {
        hit = default;
        bool inPit = false;
        if (TryGetSphereDirectionAtWorldPos(worldOrigin, out var eyeDir))
        {
            float undug = SampleUndugLocalCrustRadius(eyeDir);
            float eyeLocalR = WorldToLocal(worldOrigin).Length();
            // Radial depth only — CameraBelowCrust lag must not force density picks
            // while standing on the open crust (that made digs look like grass-only).
            inPit = undug - eyeLocalR > 1.25f;
        }

        if (inPit)
        {
            if (RaycastDensityGameplay(worldOrigin, worldDirection, maxDistance, out hit))
                return true;
            if (SpherecastGameplay(worldOrigin, worldDirection, 0.2f, maxDistance, out hit))
                return true;
        }

        if (RaycastHeightfield(worldOrigin, worldDirection, maxDistance, out hit))
        {
            // Looking into a tunnel mouth: the shell there is gone, dig the bore end.
            if (ShellHitIsTunnelled(hit, worldDirection))
                return RaycastDensityGameplay(worldOrigin, worldDirection, maxDistance, out hit);
            return true;
        }

        // Open surface only: projection helps grazing angles. Inside pits it forces dig-down.
        if (!inPit && TryRaycastCrustProjection(worldOrigin, worldDirection, maxDistance, out hit))
            return true;

        if (inPit)
            return RaycastDensityGameplay(worldOrigin, worldDirection, maxDistance, out hit);

        return false;
    }

    /// <summary>
    /// Short-range dig pick: project samples along the look ray onto the edited crust.
    /// Handles walls and shallow grazing angles the radial heightfield march misses.
    /// </summary>
    public bool TryRaycastCrustProjection(
        SN.Vector3 worldOrigin,
        SN.Vector3 worldDirection,
        float maxDistance,
        out PlanetDensityHit hit)
    {
        hit = default;
        float dirLenSq = worldDirection.LengthSquared();
        if (dirLenSq < 1e-12f || _config == null)
            return false;

        var look = worldDirection / MathF.Sqrt(dirLenSq);
        float maxDist = MathF.Max(0.5f, maxDistance);
        var center = GetWorldCenter();
        float bestScore = float.PositiveInfinity;
        PlanetDensityHit best = default;

        for (float t = 0.2f; t <= maxDist; t += 0.2f)
        {
            var probe = worldOrigin + look * t;
            var off = probe - center;
            float len = off.Length();
            if (len < 1e-4f) continue;
            var dir = off / len;
            float crustLocal = SampleLocalCrustRadius(dir);
            var crustPt = LocalToWorld(dir * crustLocal);
            var toHit = crustPt - worldOrigin;
            float dist = toHit.Length();
            if (dist < 0.15f || dist > maxDist + 1.25f) continue;
            var toDir = toHit / dist;
            float aim = SN.Vector3.Dot(toDir, look);
            if (aim < 0.2f) continue;
            float lateral = (crustPt - probe).Length();
            if (lateral > MathF.Max(3.5f, t * 0.85f)) continue;
            // Prefer hits close to the look ray and near the player.
            float score = dist * 0.65f + lateral * 1.1f + (1f - aim) * 3f;
            if (score >= bestScore) continue;
            bestScore = score;
            best = new PlanetDensityHit
            {
                Point = crustPt,
                Normal = dir,
                Distance = dist,
                StartedInside = false
            };
        }

        if (bestScore >= float.PositiveInfinity)
            return false;
        hit = best;
        return true;
    }

    /// <summary>
    /// First air→crust hit along a ray using cubemap height (matches the shell mesh).
    /// </summary>
    public bool RaycastHeightfield(
        SN.Vector3 worldOrigin,
        SN.Vector3 worldDirection,
        float maxDistance,
        out PlanetDensityHit hit)
    {
        hit = default;
        float dirLenSq = worldDirection.LengthSquared();
        if (dirLenSq < 1e-12f || _config == null)
            return false;

        var localOrigin = WorldToLocal(worldOrigin);
        var localDir = worldDirection / MathF.Sqrt(dirLenSq);
        float maxLocal = WorldToLocalLength(MathF.Max(0.5f, maxDistance));
        if (maxLocal < 0.05f)
            return false;

        float SampleLocalCrust(SN.Vector3 sphereDir)
        {
            return MathF.Max(1f, SampleLocalCrustRadius(sphereDir));
        }

        float maxAmp = DensityGenerator.MaxAmplitude(_config);
        float outerR = _config.Radius + maxAmp + 16f;

        static bool RaySphereHit(SN.Vector3 o, SN.Vector3 d, float radius, out float tEnter)
        {
            tEnter = 0f;
            float b = SN.Vector3.Dot(o, d);
            float c = o.LengthSquared() - radius * radius;
            float disc = b * b - c;
            if (disc < 0f)
                return c <= 0f;
            float s = MathF.Sqrt(disc);
            float t0 = -b - s;
            float t1 = -b + s;
            if (t1 < 0f)
                return false;
            tEnter = t0 >= 0f ? t0 : 0f;
            return true;
        }

        if (!RaySphereHit(localOrigin, localDir, outerR, out float t))
            return false;
        if (t > maxLocal)
            return false;

        float RadialDiff(SN.Vector3 localPos, out SN.Vector3 sphereDir, out float crustR)
        {
            float r = localPos.Length();
            if (r < 1e-5f)
            {
                sphereDir = SN.Vector3.UnitY;
                crustR = SampleLocalCrust(sphereDir);
                return r - crustR;
            }
            sphereDir = localPos / r;
            crustR = SampleLocalCrust(sphereDir);
            return r - crustR;
        }

        var p0 = localOrigin + localDir * t;
        float prevD = RadialDiff(p0, out _, out _);
        float prevT = t;
        // Started in rock: step forward until air, then the next solid is the hit.
        bool seenAir = prevD > 0.02f;
        const int maxSteps = 160;

        for (int i = 0; i < maxSteps && t < maxLocal; i++)
        {
            float step = Math.Clamp(MathF.Abs(prevD) * 0.65f + 0.05f, 0.08f, 12f);
            float nextT = MathF.Min(maxLocal, t + step);
            var p1 = localOrigin + localDir * nextT;
            float d1 = RadialDiff(p1, out var sph, out var crustR);
            if (d1 > 0.02f)
                seenAir = true;

            bool crossed = seenAir && prevD > 0f && d1 <= 0f;
            bool startedInAndNearby = !seenAir && d1 <= 0f && nextT <= 3f && MathF.Abs(d1) < 8f;
            if (crossed || startedInAndNearby)
            {
                float lo = prevT;
                float hi = nextT;
                SN.Vector3 hitDir = sph;
                float hitCrust = crustR;
                for (int r = 0; r < 7; r++)
                {
                    float mid = (lo + hi) * 0.5f;
                    var pm = localOrigin + localDir * mid;
                    float dm = RadialDiff(pm, out hitDir, out hitCrust);
                    if (dm <= 0f) hi = mid;
                    else lo = mid;
                }
                float hitT = (lo + hi) * 0.5f;
                var localHit = hitDir * hitCrust;
                hit = new PlanetDensityHit
                {
                    Point = LocalToWorld(localHit),
                    Normal = hitDir,
                    Distance = PlanetSpace.LocalToWorldLength(hitT, GetWorldRadiusScale()),
                    StartedInside = prevD <= 0f && t <= 1e-4f
                };
                return hit.Distance <= maxDistance + 1f;
            }

            prevD = d1;
            prevT = nextT;
            t = nextT;
        }

        return false;
    }

    /// <summary>
    /// Sphere-march the density field. <paramref name="worldRadius"/> is the query sphere
    /// in world units. Use for capsule/rigidbody contact.
    /// </summary>
    public bool Spherecast(
        SN.Vector3 worldOrigin,
        SN.Vector3 worldDirection,
        float worldRadius,
        float maxDistance,
        out PlanetDensityHit hit,
        PlanetDensityProbeQuality quality = default)
    {
        hit = default;
        var sampler = CreateDensitySampler();
        if (sampler == null || _config == null)
            return false;
        return PlanetDensityRaycast.Spherecast(
            sampler, GetWorldCenter(), GetWorldRadiusScale(),
            worldOrigin, worldDirection, worldRadius, maxDistance, out hit, quality);
    }

    /// <summary>Player/gameplay spherecast: 32 steps / 4 refine (editor picking stays 96/10).</summary>
    public bool SpherecastGameplay(
        SN.Vector3 worldOrigin,
        SN.Vector3 worldDirection,
        float worldRadius,
        float maxDistance,
        out PlanetDensityHit hit)
        => Spherecast(worldOrigin, worldDirection, worldRadius, maxDistance, out hit, PlanetDensityProbeQuality.Gameplay);

    /// <summary>
    /// Local isosurface along a cube-sphere direction (painted pits, cave mouths).
    /// Not the water/orbit outermost radius from <see cref="SampleSurfaceRadius"/>.
    /// </summary>
    public bool TrySampleLocalIsosurface(SN.Vector3 sphereDir, out SN.Vector3 localPoint, out SN.Vector3 localNormal)
    {
        localPoint = SN.Vector3.Zero;
        localNormal = SN.Vector3.UnitY;
        var sampler = CreateDensitySampler();
        if (sampler == null || _config == null)
            return false;
        return PlanetDensityRaycast.TrySampleLocalIsosurface(
            sampler, _config, sphereDir, out localPoint, out localNormal);
    }

    /// <summary>Push <paramref name="worldPos"/> out of solid density by at least <paramref name="worldClearance"/>.</summary>
    public bool ResolveDensityPenetration(ref SN.Vector3 worldPos, float worldClearance, int maxIters = 10)
    {
        var sampler = CreateDensitySampler();
        if (sampler == null)
            return false;
        return PlanetDensityRaycast.ResolvePenetration(
            sampler, GetWorldCenter(), GetWorldRadiusScale(), ref worldPos, worldClearance, maxIters);
    }

    /// <summary>
    /// Density at a world point (same field as meshing). Negative = solid, positive = air.
    /// </summary>
    public bool TrySampleWorldDensity(SN.Vector3 worldPos, out float density)
    {
        density = 1f;
        var sampler = CreateDensitySampler();
        if (sampler == null)
            return false;
        density = sampler.SampleDensity(WorldToLocal(worldPos));
        return true;
    }

    public bool TryGetSphereDirectionAtWorldPos(SN.Vector3 worldPos, out SN.Vector3 sphereDir)
    {
        sphereDir = SN.Vector3.UnitY;
        var center = GetWorldCenter();
        var toPos = worldPos - center;
        float lenSq = toPos.LengthSquared();
        if (lenSq <= 1e-10f)
            return false;
        sphereDir = toPos / MathF.Sqrt(lenSq);
        return true;
    }

    public bool TryGetBiomeBlendsAtWorldPos(SN.Vector3 worldPos, out BiomeBlend[] blends)
    {
        blends = Array.Empty<BiomeBlend>();
        if (_biomeMap == null || _config == null)
            return false;
        if (!TryGetSphereDirectionAtWorldPos(worldPos, out var sphereDir))
            return false;

        float worldScale = GetWorldRadiusScale();
        float worldRadius = Math.Max(0.001f, _config.Radius * worldScale);
        float worldSea = _config.SeaLevel * worldScale;
        float dist = (worldPos - GetWorldCenter()).Length();
        float altitudeNorm = Math.Clamp((dist - worldSea) / Math.Max(worldRadius * 0.25f, 1f), 0f, 1f);
        blends = _biomeMap.GetBiomes(sphereDir, altitudeNorm);
        return blends.Length > 0;
    }

    public bool TryGetDominantBiomeAtWorldPos(SN.Vector3 worldPos, out BiomeDefinition biome)
    {
        biome = OceanBiome;
        if (!TryGetBiomeBlendsAtWorldPos(worldPos, out var blends) || blends.Length == 0)
            return false;
        biome = blends[0].Biome;
        return true;
    }

    void EnsurePlanetAssetPath()
    {
        if (!string.IsNullOrWhiteSpace(PlanetAssetPath))
        {
            PlanetAssetPath = PlanetAssetIO.NormalizeProjectRelative(PlanetAssetPath);
            return;
        }

        string goName = gameObject?.Name ?? "Planet";
        string relPath = Path.Combine("Assets", "Planets", MakeSafeFileName(goName) + ".planet");
        PlanetAssetPath = PlanetAssetIO.NormalizeProjectRelative(relPath);
    }

    static string MakeSafeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Planet";
        var chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char ch = chars[i];
            if (!(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == ' '))
                chars[i] = '_';
        }
        var s = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(s) ? "Planet" : s;
    }

    bool TryLoadPlanetAsset(bool importVegetation = true)
    {
        if (string.IsNullOrWhiteSpace(PlanetAssetPath))
            return false;

        if (!PlanetAssetIO.TryLoad(PlanetAssetPath, out var data, out var error) || data == null)
        {
            if (!string.IsNullOrWhiteSpace(error) && !error.Contains("not found", StringComparison.OrdinalIgnoreCase))
                Log.Info($"[PlanetTerrain] {error}");
            return false;
        }

        ApplyPlanetAssetData(data, importVegetation);
        LoadVoxelEdits(data.VoxelEditsPath);
        return true;
    }

    /// <summary>
    /// Writes the <c>.planetvox</c> sidecar. Safe for editor stroke-end auto-save.
    /// Clients skip persist; the server writes when it owns the asset.
    /// </summary>
    public bool SaveVoxelEdits()
    {
        if (!OwnsPlanetAssetForPersist())
            return false;

        EnsurePlanetAssetPath();
        // Editor digs may still be sitting in the chunk-manager queue — flush before export.
        _chunkManager?.FlushPendingEditCommands();
        EnsureSurfaceCubemap();
        _voxelEditStore ??= new PlanetVoxelEditStore();
        string sidecarRel;
        if (FreshWorldLaunch)
        {
            if (string.IsNullOrWhiteSpace(_launchVoxelPath))
                return false;
            sidecarRel = PlanetAssetIO.NormalizeProjectRelative(_launchVoxelPath);
        }
        else
            sidecarRel = PlanetAssetIO.GetVoxelEditsSidecarProjectRelative(PlanetAssetPath);
        var asset = _voxelEditStore.ExportAsset(bakeIfOverThreshold: true);
        if (_surfaceCubemap != null)
        {
            asset.HeightDeltaResolution = _surfaceCubemap.Resolution;
            asset.HeightDeltaSparse = _surfaceCubemap.ExportSparseHeightDeltas();
            asset.HeightDeltaFaces = Array.Empty<float[]>();
            if (asset.HeightDeltaSparse.Length > 0)
                asset.MaxRadius = MathF.Max(asset.MaxRadius, _surfaceCubemap.TexelMeters(_config?.Radius ?? Radius) * 3f);
        }
        if (SceneService.PlayMode)
        {
            // Mining saves at the end of every stroke; the file write (50–90 ms) was a
            // visible hitch. The asset is already a snapshot, so write it off-thread,
            // one at a time, latest wins.
            string path = PlanetAssetPath;
            string rel = sidecarRel;
            _ = Task.Run(() =>
            {
                lock (s_voxelSaveGate)
                {
                    if (!PlanetAssetIO.TrySaveVoxelEdits(path, asset, out var err, rel)
                        && !string.IsNullOrWhiteSpace(err))
                        Log.Info($"[PlanetTerrain] {err}");
                }
            });
            return true;
        }

        if (!PlanetAssetIO.TrySaveVoxelEdits(PlanetAssetPath, asset, out var error, sidecarRel))
        {
            if (!string.IsNullOrWhiteSpace(error))
                Log.Info($"[PlanetTerrain] {error}");
            return false;
        }

        return true;
    }

    static readonly object s_voxelSaveGate = new();

    /// <summary>Replaces the live edit store from the sidecar next to the <c>.planet</c> (or <paramref name="voxelEditsPath"/>).</summary>
    public bool LoadVoxelEdits(string? voxelEditsPath = null)
    {
        EnsurePlanetAssetPath();
        _voxelEditStore ??= new PlanetVoxelEditStore();
        if (!PlanetAssetIO.TryLoadVoxelEdits(PlanetAssetPath, voxelEditsPath, out var asset, out var error))
        {
            if (!string.IsNullOrWhiteSpace(error))
                Log.Info($"[PlanetTerrain] {error}");
            return false;
        }

        if (asset == null)
            return true;

        try
        {
            _voxelEditStore.LoadFromAsset(asset);
            ApplyHeightDeltasFromAsset(asset);
            if (_chunkManager != null)
                _chunkManager.ResetAfterVoxelEditsLoaded();
            else
                _pendingVoxelMeshRefresh = true;
            return true;
        }
        catch (Exception ex)
        {
            Log.Info($"[PlanetTerrain] Voxel edit load failed: {ex.Message}");
            return false;
        }
    }

    void ApplyHeightDeltasFromAsset(PlanetVoxelEditAsset asset)
    {
        bool hasSparse = asset.HeightDeltaSparse is { Length: > 0 };
        bool hasFaces = asset.HeightDeltaFaces is { Length: 6 };
        bool hasLegacyStrokes = asset.Strokes is { Length: > 0 };
        if (!hasSparse && !hasFaces && !hasLegacyStrokes)
            return;

        // Load runs during Initialize before RebuildPhysicsNoise bakes the cubemap.
        // Keep the asset and apply in ApplySurfaceBakeResult; also park deltas on a
        // scratch cubemap so live digs / async bake preserve them via CopyHeightDeltasFrom.
        if (_surfaceCubemap == null)
        {
            _pendingHeightDeltaAsset = asset;
            if (_config != null)
            {
                int res = asset.HeightDeltaResolution > 0
                    ? asset.HeightDeltaResolution
                    : PlanetSurfaceCubemap.DefaultResolution;
                _surfaceCubemap = new PlanetSurfaceCubemap(res, _config.RecipeHash);
                ApplyHeightDeltasOntoCubemap(asset, _surfaceCubemap);
                // The collider reads this scratch through CreateDensitySampler at once;
                // the mesh generator must see the same digs or the first shells are
                // undug while the body already stands in the hole.
                _densitySampler?.SetSurfaceCubemap(_surfaceCubemap);
                _chunkManager?.SetSurfaceCubemap(_surfaceCubemap);
            }
            return;
        }

        ApplyHeightDeltasOntoCubemap(asset, _surfaceCubemap);
        _pendingHeightDeltaAsset = null;
    }

    void ApplyHeightDeltasOntoCubemap(PlanetVoxelEditAsset asset, PlanetSurfaceCubemap cubemap)
    {
        if (asset.HeightDeltaSparse is { Length: > 0 } sparse
            && asset.HeightDeltaResolution == cubemap.Resolution)
        {
            // v2 stored dig as +height (bumps). v3+ stores dig as -height (holes).
            if (asset.Version < 3)
            {
                for (int i = 0; i < sparse.Length; i++)
                    sparse[i].Value = -sparse[i].Value;
            }
            cubemap.ImportSparseHeightDeltas(sparse, asset.HeightDeltaResolution);
            return;
        }

        if (asset.HeightDeltaFaces is { Length: 6 } faces
            && asset.HeightDeltaResolution == cubemap.Resolution)
        {
            for (int f = 0; f < 6; f++)
            {
                if (faces[f] == null || faces[f].Length != cubemap.HeightDelta[f].Length)
                    continue;
                Array.Copy(faces[f], cubemap.HeightDelta[f], faces[f].Length);
                if (asset.Version < 3)
                {
                    var d = cubemap.HeightDelta[f];
                    for (int i = 0; i < d.Length; i++)
                        d[i] = -d[i];
                }
            }
            cubemap.BumpHeightVersion();
            return;
        }

        // Resolution mismatch: keep pending so a later bake at the right res can retry.
        if ((asset.HeightDeltaSparse is { Length: > 0 } || asset.HeightDeltaFaces is { Length: 6 })
            && asset.HeightDeltaResolution > 0
            && asset.HeightDeltaResolution != cubemap.Resolution)
        {
            _pendingHeightDeltaAsset = asset;
            return;
        }

        // Legacy v1: project near-surface strokes onto height deltas; keep crust-band strokes.
        if (asset.Strokes == null || asset.Strokes.Length == 0)
            return;

        float planetR = _config?.Radius ?? Radius;
        float caveDepth = MathF.Max(8f, _config != null ? DensityGenerator.MaxCaveDepth(_config) : 280f);
        _voxelEditStore?.Clear();
        for (int i = 0; i < asset.Strokes.Length; i++)
        {
            var s = asset.Strokes[i];
            var center = new SN.Vector3(s.X, s.Y, s.Z);
            float len = center.Length();
            if (len < 1e-5f) continue;
            var dir = center / len;
            float surfaceR = planetR + cubemap.SampleBaseHeight(dir);
            if (len >= surfaceR - MathF.Max(4f, s.Radius * 1.5f))
                cubemap.ApplyHeightBrush(center, s.Radius, s.DensityDelta, s.Falloff);
            else if (len >= surfaceR - caveDepth)
                _voxelEditStore?.AddSphere(center, s.Radius, s.DensityDelta, s.Falloff);
        }
    }

    /// <summary>True when this process may write the .planet / .planetvox files (offline or server host).</summary>
    public static bool OwnsPlanetAssetForPersist()
    {
        if (!NetworkManager.IsActive)
            return true;
        return NetworkManager.IsServer;
    }

    PlanetAssetData BuildPlanetAssetData()
    {
        var cfg = _config ?? new PlanetConfig
        {
            Radius = Radius,
            MaxLodDepth = MaxLodDepth,
            ChunkSize = ChunkSize,
            LodDistanceMultiplier = LodDistanceMultiplier,
            Seed = Seed,
            EnableCaves = EnableCaves,
            MaxActiveChunks = Math.Max(64, MaxActiveChunks),
            MacroFrequency = MacroFrequency,
            RidgeStrength = RidgeStrength,
            BasinStrength = BasinStrength,
            TemperatureBias = TemperatureBias,
            MoistureBias = MoistureBias,
            EnableAdaptiveScheduling = EnableAdaptiveScheduling,
            AdaptiveMinScheduleBudget = AdaptiveMinScheduleBudget,
            AdaptiveMaxScheduleBudget = AdaptiveMaxScheduleBudget,
            AdaptiveMotionBoost = AdaptiveMotionBoost,
            AdaptiveAltitudeBoost = AdaptiveAltitudeBoost,
            AdaptiveActiveChunkBoost = AdaptiveActiveChunkBoost,
            MergeDistanceScale = MergeDistanceScale,
            VoxelIsoSearchRange = VoxelIsoSearchRange,
            VoxelIsoSearchSteps = VoxelIsoSearchSteps,
            MaxEditCommandsPerUpdate = MaxEditCommandsPerUpdate,
            MaxEditDirtyLeavesPerUpdate = MaxEditDirtyLeavesPerUpdate,
            WeatherSeed = WeatherSeed,
            SeasonLengthMinutes = SeasonLengthMinutes,
            GlobalWeatherIntensity = GlobalWeatherIntensity,
            GlobalWindMultiplier = GlobalWindMultiplier,
            MaxVegetationInstances = MaxVegetationInstances,
            MaxVegetationSpawnsPerUpdate = MaxVegetationSpawnsPerUpdate,
            Biomes = CloneBiomes(BiomeDefinition.AllPresets),
            RiverAllowedBiomes = Array.Empty<string>(),
        };

        return new PlanetAssetData
        {
            Version = PlanetAssetData.CurrentVersion,
            BiomeGraphPath = PlanetAssetIO.NormalizeProjectRelative(BiomeGraphPath),
            SeaLevelFraction = SeaLevelFraction,
            EnableWater = EnableWater,
            Config = CloneConfig(cfg),
            Vegetation = BuildVegetationAssetData(),
            VoxelEditsPath = PlanetAssetIO.GetVoxelEditsSidecarProjectRelative(PlanetAssetPath),
        };
    }

    void ApplyPlanetAssetData(PlanetAssetData data, bool importVegetation = true)
    {
        if (data.Config == null)
            return;

        var c = data.Config;
        Radius = c.Radius;
        MaxLodDepth = c.MaxLodDepth;
        ChunkSize = c.ChunkSize;
        LodDistanceMultiplier = c.LodDistanceMultiplier;
        Seed = c.Seed;
        EnableCaves = c.EnableCaves;
        MaxActiveChunks = c.MaxActiveChunks;
        MacroFrequency = c.MacroFrequency;
        RidgeStrength = c.RidgeStrength;
        BasinStrength = c.BasinStrength;
        TemperatureBias = c.TemperatureBias;
        MoistureBias = c.MoistureBias;
        EnableAdaptiveScheduling = c.EnableAdaptiveScheduling;
        AdaptiveMinScheduleBudget = c.AdaptiveMinScheduleBudget;
        AdaptiveMaxScheduleBudget = c.AdaptiveMaxScheduleBudget;
        AdaptiveMotionBoost = c.AdaptiveMotionBoost;
        AdaptiveAltitudeBoost = c.AdaptiveAltitudeBoost;
        AdaptiveActiveChunkBoost = c.AdaptiveActiveChunkBoost;
        MergeDistanceScale = c.MergeDistanceScale;
        VoxelIsoSearchRange = c.VoxelIsoSearchRange;
        VoxelIsoSearchSteps = c.VoxelIsoSearchSteps;
        MaxEditCommandsPerUpdate = c.MaxEditCommandsPerUpdate;
        MaxEditDirtyLeavesPerUpdate = c.MaxEditDirtyLeavesPerUpdate;
        WeatherSeed = c.WeatherSeed;
        SeasonLengthMinutes = c.SeasonLengthMinutes;
        GlobalWeatherIntensity = c.GlobalWeatherIntensity;
        GlobalWindMultiplier = c.GlobalWindMultiplier;
        MaxVegetationInstances = c.MaxVegetationInstances;
        MaxVegetationSpawnsPerUpdate = c.MaxVegetationSpawnsPerUpdate;

        SeaLevelFraction = data.SeaLevelFraction;
        EnableWater = data.EnableWater;
        if (!string.IsNullOrWhiteSpace(data.BiomeGraphPath))
            BiomeGraphPath = PlanetAssetIO.NormalizeProjectRelative(data.BiomeGraphPath);

        _config = CloneConfig(c);
        if (importVegetation)
        {
            _pendingVegetationAssetData = data.Vegetation ?? new PlanetVegetationAssetData();
            _deferredDiskVegetation = null;
            _useDiskVegetationSnapshotOnSave = false;
        }
        else
        {
            _pendingVegetationAssetData = null;
            var diskVeg = data.Vegetation;
            if (diskVeg?.Placements != null && diskVeg.Placements.Length > 0)
            {
                _deferredDiskVegetation = diskVeg.Clone();
                _useDiskVegetationSnapshotOnSave = true;
            }
            else
            {
                _deferredDiskVegetation = null;
                _useDiskVegetationSnapshotOnSave = false;
            }
        }
    }

    PlanetVegetationAssetData BuildVegetationAssetData()
    {
        var veg = gameObject?.Behaviors?.OfType<PlanetVegetationSystem>().FirstOrDefault(v => v != null);
        PlanetVegetationAssetData live = veg == null ? new PlanetVegetationAssetData() : veg.ExportAssetData();
        int liveN = live.Placements?.Length ?? 0;
        int diskN = _deferredDiskVegetation?.Placements?.Length ?? 0;

        // Memory has no exportable rows yet but we stashed disk vegetation (deferred import or hydrate not run).
        // Do NOT require AsyncVegetationHydrationPending — it is cleared when background load aborts, which would
        // leave saves unprotected and wipe the .planet file.
        if (_useDiskVegetationSnapshotOnSave && _deferredDiskVegetation != null && diskN > 0 && liveN == 0)
            return _deferredDiskVegetation.Clone();

        return live;
    }

    /// <summary>
    /// Call after <see cref="PlanetVegetationSystem.ImportAssetData"/> has applied authoritative vegetation
    /// from disk (or an explicit empty block).
    /// </summary>
    internal void ReleaseVegetationDiskSnapshotAfterImport()
    {
        _useDiskVegetationSnapshotOnSave = false;
        _deferredDiskVegetation = null;
    }

    void ApplyPendingVegetationAssetData()
    {
        if (_pendingVegetationAssetData == null)
            return;
        var veg = gameObject?.Behaviors?.OfType<PlanetVegetationSystem>().FirstOrDefault(v => v != null);
        if (veg == null)
            return;
        veg.ImportAssetData(_pendingVegetationAssetData);
        _pendingVegetationAssetData = null;
        // Same warmup as deferred hydrate: small MaxAssetSpawnsPerUpdate can starve grass vs trees.
        veg.WarmSpawnAfterDeferredImport();
    }

    /// <summary>
    /// Apply vegetation that is already in memory but not yet on
    /// <see cref="PlanetVegetationSystem"/> (sync pending block, or disk snapshot
    /// after async hydrate aborted). Does not wipe the disk snapshot until import
    /// actually loads rows.
    /// </summary>
    internal bool TryApplyPendingOrDeferredVegetation(PlanetVegetationSystem veg)
    {
        if (veg == null)
            return false;
        if (_pendingVegetationAssetData != null)
        {
            var data = _pendingVegetationAssetData;
            _pendingVegetationAssetData = null;
            veg.ImportAssetData(data);
            return veg.StoredPlacementCount > 0;
        }
        if (AsyncVegetationHydrationPending)
            return false;
        if (veg.StoredPlacementCount > 0)
            return true;
        if (_deferredDiskVegetation?.Placements == null || _deferredDiskVegetation.Placements.Length == 0)
            return false;
        veg.ImportAssetData(_deferredDiskVegetation.Clone());
        return veg.StoredPlacementCount > 0;
    }

    static PlanetConfig CloneConfig(PlanetConfig src)
    {
        return new PlanetConfig
        {
            Radius = src.Radius,
            WorldRadiusScale = src.WorldRadiusScale,
            SeaLevel = src.SeaLevel,
            MaxLodDepth = src.MaxLodDepth,
            ChunkSize = src.ChunkSize,
            LodDistanceMultiplier = src.LodDistanceMultiplier,
            SplitDistanceScale = src.SplitDistanceScale,
            Seed = src.Seed,
            EnableCaves = src.EnableCaves,
            Biomes = CloneBiomes(src.Biomes),
            MaxLeafNodes = src.MaxLeafNodes,
            MaxActiveChunks = src.MaxActiveChunks,
            MaxMeshAppliesPerUpdate = src.MaxMeshAppliesPerUpdate,
            MaxGenerationSchedulesPerUpdate = src.MaxGenerationSchedulesPerUpdate,
            CaveFrequency = src.CaveFrequency,
            CaveThreshold = src.CaveThreshold,
            CaveDepth = src.CaveDepth,
            TemperatureLatWeight = src.TemperatureLatWeight,
            TemperatureNoiseWeight = src.TemperatureNoiseWeight,
            MoistureNoiseScale = src.MoistureNoiseScale,
            UseSelectClassifier = src.UseSelectClassifier,
            AltitudeSeaLevel = src.AltitudeSeaLevel,
            AltitudeMaxHeight = src.AltitudeMaxHeight,
            MacroFrequency = src.MacroFrequency,
            RidgeStrength = src.RidgeStrength,
            BasinStrength = src.BasinStrength,
            TemperatureBias = src.TemperatureBias,
            MoistureBias = src.MoistureBias,
            AltitudeWeight = src.AltitudeWeight,
            EdgeDistortionFreq = src.EdgeDistortionFreq,
            EdgeDistortionAmp = src.EdgeDistortionAmp,
            EnableAdaptiveScheduling = src.EnableAdaptiveScheduling,
            AdaptiveMinScheduleBudget = src.AdaptiveMinScheduleBudget,
            AdaptiveMaxScheduleBudget = src.AdaptiveMaxScheduleBudget,
            AdaptiveMotionBoost = src.AdaptiveMotionBoost,
            AdaptiveAltitudeBoost = src.AdaptiveAltitudeBoost,
            AdaptiveActiveChunkBoost = src.AdaptiveActiveChunkBoost,
            MergeDistanceScale = src.MergeDistanceScale,
            HasRiver = src.HasRiver,
            UseFlowAccumulationRivers = src.UseFlowAccumulationRivers,
            FlowRiverDepth = src.FlowRiverDepth,
            FlowRiverThreshold = src.FlowRiverThreshold,
            RiverWidth = src.RiverWidth,
            RiverDepth = src.RiverDepth,
            RiverFrequency = src.RiverFrequency,
            RiverMeander = src.RiverMeander,
            RiverAllowedBiomes = src.RiverAllowedBiomes?.ToArray() ?? Array.Empty<string>(),
            WaterBodies = CloneWaterBodies(src.WaterBodies),
            WaterPaths = CloneWaterPaths(src.WaterPaths),
            UseVoxelWater = src.UseVoxelWater,
            VoxelWaterResolution = src.VoxelWaterResolution,
            VoxelWaterFloodCaves = src.VoxelWaterFloodCaves,
            VoxelIsoSearchRange = src.VoxelIsoSearchRange,
            VoxelIsoSearchSteps = src.VoxelIsoSearchSteps,
            MaxEditCommandsPerUpdate = src.MaxEditCommandsPerUpdate,
            MaxEditDirtyLeavesPerUpdate = src.MaxEditDirtyLeavesPerUpdate,
            WeatherSeed = src.WeatherSeed,
            SeasonLengthMinutes = src.SeasonLengthMinutes,
            GlobalWeatherIntensity = src.GlobalWeatherIntensity,
            GlobalWindMultiplier = src.GlobalWindMultiplier,
            MaxVegetationInstances = src.MaxVegetationInstances,
            MaxVegetationSpawnsPerUpdate = src.MaxVegetationSpawnsPerUpdate,
        };
    }

    static BiomeDefinition[] CloneBiomes(BiomeDefinition[]? src)
    {
        src ??= BiomeDefinition.AllPresets;
        var json = System.Text.Json.JsonSerializer.Serialize(src);
        return System.Text.Json.JsonSerializer.Deserialize<BiomeDefinition[]>(json) ?? BiomeDefinition.AllPresets;
    }

    static PlanetWaterBody[] CloneWaterBodies(PlanetWaterBody[]? src)
    {
        if (src == null || src.Length == 0)
            return Array.Empty<PlanetWaterBody>();
        var json = System.Text.Json.JsonSerializer.Serialize(src);
        return System.Text.Json.JsonSerializer.Deserialize<PlanetWaterBody[]>(json) ?? Array.Empty<PlanetWaterBody>();
    }

    static PlanetWaterPath[] CloneWaterPaths(PlanetWaterPath[]? src)
    {
        if (src == null || src.Length == 0)
            return Array.Empty<PlanetWaterPath>();
        var json = System.Text.Json.JsonSerializer.Serialize(src);
        return System.Text.Json.JsonSerializer.Deserialize<PlanetWaterPath[]>(json) ?? Array.Empty<PlanetWaterPath>();
    }

    public void TryLoadBiomeGraph()
    {
        if (string.IsNullOrWhiteSpace(BiomeGraphPath) || _config == null) return;

        string absPath = ResolvePath(BiomeGraphPath);
        Log.Info($"[PlanetTerrain] TryLoadBiomeGraph: stored='{BiomeGraphPath}' resolved='{absPath}' exists={System.IO.File.Exists(absPath)}");

        if (!System.IO.File.Exists(absPath)) return;

        try
        {
            var graph = Biome.Graph.BiomeGraph.LoadFromFile(absPath);
            var result = graph.Compile();
            ApplyGraphResultInternal(result);
            Log.Info($"[PlanetTerrain] Loaded biome graph OK. Layers={result.Layers.Length}, Amp={result.HeightAmplitude}, Freq={result.NoiseFrequency}");
        }
        catch (Exception ex)
        {
            Log.Info($"[PlanetTerrain] Failed to load biome graph: {ex.Message}");
        }
    }

    /// <summary>
    /// Apply compiled biome graph results (from the BiomeGraphPanel node editor).
    /// Updates the planet's biome definitions and triggers a full rebuild.
    /// </summary>
    public void ApplyGraphResult(Biome.Graph.BiomeGraphResult result, string? graphPath)
    {
        if (!string.IsNullOrEmpty(graphPath))
            BiomeGraphPath = graphPath;

        ApplyGraphResultInternal(result);
    }

    void ApplyGraphResultInternal(Biome.Graph.BiomeGraphResult result)
    {
        if (_config == null) return;

        _config.EnableCaves = result.EnableCaves;
        _config.CaveFrequency = result.CaveFrequency;
        _config.CaveThreshold = result.CaveThreshold;

        _config.TemperatureLatWeight = result.TemperatureLatWeight;
        _config.TemperatureNoiseWeight = result.TemperatureNoiseWeight;
        _config.MoistureNoiseScale = result.MoistureNoiseScale;
        _config.HasRiver = result.HasRiver;
        _config.UseFlowAccumulationRivers = result.UseFlowAccumulationRivers;
        _config.FlowRiverDepth = result.FlowRiverDepth;
        _config.FlowRiverThreshold = result.FlowRiverThreshold;
        _config.RiverWidth = result.RiverWidth;
        _config.RiverDepth = result.RiverDepth;
        _config.RiverFrequency = result.RiverFrequency;
        _config.RiverMeander = result.RiverMeander;
        _config.RiverAllowedBiomes = result.RiverAllowedBiomes ?? Array.Empty<string>();
        _config.WaterBodies = CloneWaterBodies(result.WaterBodies);
        _config.WaterPaths = CloneWaterPaths(result.WaterPaths);
        _config.UseVoxelWater = result.UseVoxelWater;
        _config.VoxelWaterResolution = Math.Clamp(result.VoxelWaterResolution, 8, 32);
        _config.VoxelWaterFloodCaves = result.VoxelWaterFloodCaves;
        UseVoxelWater = result.UseVoxelWater;
        VoxelWaterResolution = _config.VoxelWaterResolution;
        VoxelWaterFloodCaves = result.VoxelWaterFloodCaves;
        _config.RecipeHash = result.RecipeHash;
        _config.ScalarGraph = result.Recipe?.ScalarGraph;
        _config.HeightProgramSlot = result.Recipe?.HeightProgramSlot ?? -1;
        _config.NodeMaskSlots = result.Recipe?.NodeMaskSlots ?? new Dictionary<string, int>(StringComparer.Ordinal);
        _config.Continents = result.Continents ?? Array.Empty<Biome.Graph.ContinentRecipe>();
        _config.Craters = result.Craters ?? Array.Empty<Biome.Graph.CraterRecipe>();
        _config.Volcanoes = result.Volcanoes ?? Array.Empty<Biome.Graph.VolcanoRecipe>();
        _config.Cliffs = result.Cliffs ?? Array.Empty<Biome.Graph.CliffRecipe>();
        _config.DomainWarps = result.DomainWarps ?? Array.Empty<Biome.Graph.DomainWarpRecipe>();
        _config.MountainRanges = result.MountainRanges ?? Array.Empty<Biome.Graph.MountainRangeRecipe>();
        _config.Canyons = result.Canyons ?? Array.Empty<Biome.Graph.CanyonRecipe>();
        _config.Plateaus = result.Plateaus ?? Array.Empty<Biome.Graph.PlateauRecipe>();
        _config.Terraces = result.Terraces ?? Array.Empty<Biome.Graph.TerraceRecipe>();
        _config.Archipelagos = result.Archipelagos ?? Array.Empty<Biome.Graph.ArchipelagoRecipe>();
        _config.SandDunes = result.SandDunes ?? Array.Empty<Biome.Graph.SandDunesRecipe>();
        _config.Glaciers = result.Glaciers ?? Array.Empty<Biome.Graph.GlacierRecipe>();
        _config.TectonicPlates = result.TectonicPlates ?? Array.Empty<Biome.Graph.TectonicPlatesRecipe>();
        _config.LatitudeBands = result.LatitudeBands ?? Array.Empty<Biome.Graph.LatitudeBandRecipe>();
        _config.IceSheets = result.IceSheets ?? Array.Empty<Biome.Graph.IceSheetRecipe>();
        _config.Wetlands = result.Wetlands ?? Array.Empty<Biome.Graph.WetlandRecipe>();
        _config.WaterfallSprings = result.WaterfallSprings ?? Array.Empty<Biome.Graph.WaterfallSpringRecipe>();
        _config.Geysers = result.Geysers ?? Array.Empty<Biome.Graph.GeyserRecipe>();
        _config.LavaRivers = result.LavaRivers ?? Array.Empty<Biome.Graph.LavaRiverRecipe>();
        _config.CoralReefs = result.CoralReefs ?? Array.Empty<Biome.Graph.CoralReefRecipe>();
        _config.CaveBiomes = result.CaveBiomes ?? Array.Empty<Biome.Graph.CaveBiomeRecipe>();
        _config.Ecotones = result.Ecotones ?? Array.Empty<Biome.Graph.EcotoneRecipe>();
        _config.LandmarkPois = result.LandmarkPois ?? Array.Empty<Biome.Graph.LandmarkPoiRecipe>();
        _config.Clearings = result.Clearings ?? Array.Empty<Biome.Graph.ClearingRecipe>();
        _config.SnowDrifts = result.SnowDrifts ?? Array.Empty<Biome.Graph.SnowDriftRecipe>();
        _config.PlanetaryRings = result.PlanetaryRings ?? Array.Empty<Biome.Graph.PlanetaryRingsRecipe>();
        _config.Auroras = result.Auroras ?? Array.Empty<Biome.Graph.AuroraRecipe>();
        _config.PlanetPhysics = result.PlanetPhysics ?? Array.Empty<Biome.Graph.PlanetPhysicsRecipe>();
        _config.AmbientSoundscapes = result.AmbientSoundscapes ?? Array.Empty<Biome.Graph.AmbientSoundscapeRecipe>();

        ApplyCoralReefOverrides(result);

        // Climate coupling from compiled recipe / Climate+RainShadow nodes.
        var climate = result.Recipe?.Climate;
        if (climate != null)
        {
            if (climate.AltitudeLapseRate > 0f)
                _config.AltitudeLapseRate = climate.AltitudeLapseRate;
            if (climate.RainShadowStrength > 0f)
                _config.RainShadowStrength = climate.RainShadowStrength;
            if (climate.WaterMoistureBoost > 0f)
                _config.WaterMoistureBoost = climate.WaterMoistureBoost;
        }

        if (result.RainShadows is { Length: > 0 })
        {
            float width = 0f;
            for (int i = 0; i < result.RainShadows.Length; i++)
                width += result.RainShadows[i].Width;
            _config.RainShadowWidth = Math.Clamp(width / result.RainShadows.Length, 0.02f, 0.5f);
        }

        if (result.Seasons is { Length: > 0 })
        {
            _config.SnowLineAltitude = Math.Clamp(result.Seasons[0].SnowLineAltitude, 0.05f, 1f);
            _config.SeasonPhase = result.Seasons[0].SeasonPhase;
        }

        // Output-port scales (compile-time float hints). Disconnected ports leave 1.
        _config.LifeScale = result.HasLifePort
            ? Math.Clamp(result.LifeHint, 0f, 2f)
            : 1f;
        _config.ScatterScale = result.HasScatterPort
            ? Math.Clamp(result.ScatterHint, 0f, 2f)
            : 1f;
        _config.AtmosphereScale = result.HasAtmospherePort
            ? Math.Clamp(result.AtmosphereHint, 0f, 2f)
            : 1f;

        ApplyGraphAtmosphere(result);

        if (result.WaterBodies is { Length: > 0 })
        {
            var ocean = result.WaterBodies.FirstOrDefault(b => b.Kind == PlanetWaterBodyKind.Ocean);
            if (ocean != null)
                SeaLevelFraction = ocean.FillFraction;
        }

        _config.UseSelectClassifier = result.UseBiomeSelect;
        _config.AltitudeSeaLevel = result.AltitudeSeaLevel;
        _config.AltitudeMaxHeight = result.AltitudeMaxHeight > 0f ? result.AltitudeMaxHeight : 1f;
        if (result.UseBiomeSelect)
            _config.AltitudeWeight = MathF.Max(_config.AltitudeWeight, result.SelectAltitudeWeight);

        int layerCount = result.Layers.Length;
        if (layerCount > 0)
        {
            var next = new BiomeDefinition[layerCount];
            var presets = BiomeDefinition.AllPresets;
            for (int i = 0; i < layerCount; i++)
            {
                var layer = result.Layers[i];
                var preset = MatchPreset(layer.BiomeName, i);
                var biome = CloneBiomeDefinition(preset);
                biome.BiomeIndex = (byte)Math.Min(i, 255);

                if (!string.IsNullOrEmpty(layer.BiomeName))
                    biome.Name = layer.BiomeName;

                biome.BaseColorR = layer.BaseColorR;
                biome.BaseColorG = layer.BaseColorG;
                biome.BaseColorB = layer.BaseColorB;
                biome.TopTexturePath = layer.AlbedoPath;
                biome.TopNormalMapPath = layer.NormalPath;
                biome.TopTiling = layer.Tiling;

                if (!string.IsNullOrEmpty(layer.UnderTexturePath))
                    biome.UnderTexturePath = layer.UnderTexturePath;
                if (!string.IsNullOrEmpty(layer.UnderNormalPath))
                    biome.UnderNormalMapPath = layer.UnderNormalPath;
                if (layer.UnderTiling > 0f)
                    biome.UnderTiling = layer.UnderTiling;

                if (!string.IsNullOrEmpty(layer.NoiseMode))
                    biome.NoiseMode = layer.NoiseMode;
                if (layer.NoiseOctaves > 0)
                    biome.NoiseOctaves = layer.NoiseOctaves;
                if (layer.HasErosionInput || layer.ErosionStrength >= 0f)
                    biome.ErosionStrength = layer.ErosionStrength;
                if (layer.HasErosionInput || layer.ErosionFrequency > 0f)
                    biome.ErosionFrequency = layer.ErosionFrequency;
                biome.SpawnWater = layer.SpawnWater;
                if (layer.SpawnWater)
                    biome.MaxAltitude = MathF.Min(biome.MaxAltitude, 0.10f);

                if (layer.SpawnWater)
                {
                    biome.WaterShallowColorR = layer.WaterShallowR;
                    biome.WaterShallowColorG = layer.WaterShallowG;
                    biome.WaterShallowColorB = layer.WaterShallowB;
                    biome.WaterDeepColorR = layer.WaterDeepR;
                    biome.WaterDeepColorG = layer.WaterDeepG;
                    biome.WaterDeepColorB = layer.WaterDeepB;
                }

                float lifeScale = Math.Clamp(_config.LifeScale, 0f, 2f);
                biome.VegetationDensity = Math.Max(0f, layer.VegetationDensity * lifeScale);
                biome.TreeDensity = Math.Max(0f, layer.TreeDensity * lifeScale);
                biome.BushDensity = Math.Max(0f, layer.BushDensity * lifeScale);
                biome.VegetationProfileId = string.IsNullOrWhiteSpace(layer.VegetationProfileId) ? "Default" : layer.VegetationProfileId;
                biome.VegetationPatchiness = Math.Clamp(layer.VegetationPatchiness, 0f, 1f);
                if (layer.GrassMinScale > 0f)
                    biome.GrassMinScale = Math.Clamp(layer.GrassMinScale, 0.05f, 8f);
                if (layer.GrassMaxScale > 0f)
                    biome.GrassMaxScale = Math.Clamp(layer.GrassMaxScale, biome.GrassMinScale, 8f);
                biome.WeatherProfileId = string.IsNullOrWhiteSpace(layer.WeatherProfileId) ? "Temperate" : layer.WeatherProfileId;
                biome.RainChance = Math.Clamp(layer.RainChance, 0f, 1f);
                biome.SnowChance = Math.Clamp(layer.SnowChance, 0f, 1f);
                biome.StormChance = Math.Clamp(layer.StormChance, 0f, 1f);
                biome.WindBias = Math.Max(0f, layer.WindBias);
                biome.CloudCoverageBias = Math.Max(0f, layer.CloudCoverageBias);
                biome.FogDensityBias = Math.Max(0f, layer.FogDensityBias);
                biome.SeasonalGrowthMultiplier = Math.Max(0f, layer.SeasonalGrowthMultiplier);
                biome.GrowthTemperatureMin = layer.GrowthTemperatureMin;
                biome.GrowthTemperatureMax = layer.GrowthTemperatureMax;
                biome.GrowthMoistureMin = layer.GrowthMoistureMin;
                biome.GrowthMoistureMax = layer.GrowthMoistureMax;
                biome.TreeMinSlope = layer.TreeMinSlope;
                biome.TreeMaxSlope = layer.TreeMaxSlope;
                biome.TreeMinAltitude = layer.TreeMinAltitude;
                biome.TreeMaxAltitude = layer.TreeMaxAltitude;

                // Graph height/noise win only when that layer has a height/noise input.
                // Presets stay as-is otherwise — no global amp/freq scale overwrite.
                if (layer.HasHeightInput && layer.HeightAmplitude > 0f)
                    biome.HeightAmplitude = layer.HeightAmplitude;
                if (layer.HasNoiseInput && layer.NoiseFrequency > 0f)
                    biome.NoiseFrequency = MathF.Max(0.0001f, layer.NoiseFrequency);

                bool useClimate = layer.OverrideClimate
                    || layer.MinTemperature >= 0f || layer.MaxTemperature >= 0f
                    || layer.MinMoisture >= 0f || layer.MaxMoisture >= 0f
                    || layer.MinAltitude >= 0f || layer.MaxAltitude >= 0f;
                if (useClimate)
                {
                    if (layer.MinTemperature >= 0f) biome.MinTemperature = layer.MinTemperature;
                    if (layer.MaxTemperature >= 0f) biome.MaxTemperature = layer.MaxTemperature;
                    if (layer.MinMoisture >= 0f) biome.MinMoisture = layer.MinMoisture;
                    if (layer.MaxMoisture >= 0f) biome.MaxMoisture = layer.MaxMoisture;
                    if (layer.MinAltitude >= 0f) biome.MinAltitude = layer.MinAltitude;
                    if (layer.MaxAltitude >= 0f) biome.MaxAltitude = layer.MaxAltitude;
                    if (biome.MaxTemperature < biome.MinTemperature)
                        (biome.MinTemperature, biome.MaxTemperature) = (biome.MaxTemperature, biome.MinTemperature);
                    if (biome.MaxMoisture < biome.MinMoisture)
                        (biome.MinMoisture, biome.MaxMoisture) = (biome.MaxMoisture, biome.MinMoisture);
                    if (biome.MaxAltitude < biome.MinAltitude)
                        (biome.MinAltitude, biome.MaxAltitude) = (biome.MaxAltitude, biome.MinAltitude);
                }

                next[i] = biome;
            }
            _config.Biomes = next;
            SceneRenderer.PrefetchBiomeLayerTextures(next);
            if (layerCount > 8)
                Log.Info($"[PlanetTerrain] Graph has {layerCount} layers; shader binds 8 albedo slots (index >= 7 uses uBiomeTex7).");

            if (result.Recipe.Geology.MacroFrequency > 0f)
            {
                MacroFrequency = result.Recipe.Geology.MacroFrequency;
                _config.MacroFrequency = MacroFrequency;
            }
        }

        // Wetlands widen their biome's moisture range, which changes where every biome is
        // classified and with it the terrain height. It has to be in place before the
        // biome map is built and the height bake starts: applied afterwards (as it was),
        // the bake held the land from before the change, or half of each when it ran on
        // a worker while this thread was still editing the biomes.
        ApplyWetlandFloraBoost(result);

        RecalcSeaLevel();

        _chunkManager?.Dispose();
        _chunkManager = null;

        _biomeMap = CreateBiomeMap();
        _chunkManager = new PlanetChunkManager(_config, _biomeMap, _voxelEditStore);
        _wiredStreamClient = null;
        RebuildPhysicsNoise();
        RebuildWater();
        _chunkManager.RequestFullShellRebuild(16);

        // Bind compiled life/scatter/fauna tables onto companion components.
        // Create companions when the graph authored those tables so vegetation can read them.
        EnsureLifeCompanions(result);
        var flora = GetComponent<PlanetFloraSpawner>();
        flora?.ApplyRecipes(result.FloraLayers);
        var scatter = GetComponent<PlanetScatterRenderer>();
        scatter?.ApplyRecipes(ScaleScatterRecipes(result.ScatterLayers, _config.ScatterScale));
        _compiledFaunaLayers = ScaleFaunaLayers(result.FaunaLayers, _config.LifeScale);
        BindAttachedFauna();
        var life = GetComponent<PlanetLifeStreaming>();
        life?.BindRecipe(result.Recipe);
        var ambientAudio = GetComponent<PlanetAmbientAudio>();
        ambientAudio?.ApplyRecipes(result.AmbientSoundscapes);

        SceneRenderer.ResetBiomeTexDebug();
        // Never rewrite .planet during scene deserialize — that stalls the UI for no benefit.
        // Saving also asks for a surface cubemap, which used to bake a missing cache on the UI thread.
        if (!SceneService.DeferPlanetVegetationImport && !SceneService.EditorRevealPending)
            SavePlanetAsset();
        SceneService.NotifyChanged();
    }

    void EnsureLifeCompanions(Biome.Graph.BiomeGraphResult result)
    {
        if (gameObject == null) return;
        // Graph apply used to add a second copy before the saved component was restored.
        DropExtraCompanions<PlanetFloraSpawner>();
        DropExtraCompanions<PlanetScatterRenderer>();
        DropExtraCompanions<PlanetLifeStreaming>();
        DropExtraCompanions<PlanetFaunaTableBehavior>();
        DropExtraCompanions<PlanetAmbientAudio>();
        bool needFlora = result.FloraLayers is { Length: > 0 };
        bool needScatter = result.ScatterLayers is { Length: > 0 };
        bool needLife = result.UnderwaterLife is { Length: > 0 }
            || result.ResourceVeins is { Length: > 0 }
            || result.FaunaLayers is { Length: > 0 }
            || result.Geysers is { Length: > 0 }
            || result.WaterfallSprings is { Length: > 0 }
            || result.LandmarkPois is { Length: > 0 };
        bool needAudio = result.AmbientSoundscapes is { Length: > 0 };
        if (needFlora && GetComponent<PlanetFloraSpawner>() == null)
            gameObject.AddBehavior(new PlanetFloraSpawner());
        if (needScatter && GetComponent<PlanetScatterRenderer>() == null)
            gameObject.AddBehavior(new PlanetScatterRenderer());
        if (needLife && GetComponent<PlanetLifeStreaming>() == null)
            gameObject.AddBehavior(new PlanetLifeStreaming());
        if (needAudio && GetComponent<PlanetAmbientAudio>() == null)
            gameObject.AddBehavior(new PlanetAmbientAudio());
    }

    void DropExtraCompanions<T>() where T : Behavior
    {
        if (gameObject == null) return;
        var behaviors = gameObject.Behaviors;
        T? kept = null;
        var extras = new List<T>();
        for (int i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] is not T found) continue;
            if (kept == null) kept = found;
            else extras.Add(found);
        }
        for (int i = 0; i < extras.Count; i++)
            gameObject.RemoveBehavior(extras[i]);
    }

    static Biome.Graph.FaunaLayerRecipe[] ScaleFaunaLayers(Biome.Graph.FaunaLayerRecipe[]? src, float lifeScale)
    {
        if (src == null || src.Length == 0)
            return Array.Empty<Biome.Graph.FaunaLayerRecipe>();
        float s = Math.Clamp(lifeScale, 0f, 2f);
        if (Math.Abs(s - 1f) < 1e-4f)
            return src;
        var copy = new Biome.Graph.FaunaLayerRecipe[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            var a = src[i];
            copy[i] = new Biome.Graph.FaunaLayerRecipe
            {
                NodeId = a.NodeId,
                SpeciesId = a.SpeciesId,
                TargetBiome = a.TargetBiome,
                HerdSpacing = a.HerdSpacing,
                Density = Math.Max(0f, a.Density * s),
                Scale = a.Scale > 0f ? a.Scale : 1f,
                Diurnal = a.Diurnal,
                BiomeMask = a.BiomeMask,
                Habitat = a.Habitat,
                Archetype = a.Archetype,
                ModelPath = a.ModelPath,
            };
        }
        return copy;
    }

    static Biome.Graph.ScatterLayerRecipe[] ScaleScatterRecipes(Biome.Graph.ScatterLayerRecipe[]? src, float scatterScale)
    {
        if (src == null || src.Length == 0)
            return Array.Empty<Biome.Graph.ScatterLayerRecipe>();
        float s = Math.Clamp(scatterScale, 0f, 2f);
        if (Math.Abs(s - 1f) < 1e-4f)
            return src;
        var copy = new Biome.Graph.ScatterLayerRecipe[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            var a = src[i];
            copy[i] = new Biome.Graph.ScatterLayerRecipe
            {
                NodeId = a.NodeId,
                ProfileId = a.ProfileId,
                TargetBiome = a.TargetBiome,
                RockDensity = Math.Max(0f, a.RockDensity * s),
                DebrisDensity = Math.Max(0f, a.DebrisDensity * s),
                MinSlope = a.MinSlope,
                MaxSlope = a.MaxSlope,
                MinAltitude = a.MinAltitude,
                MaxAltitude = a.MaxAltitude,
                ScatterType = a.ScatterType,
            };
        }
        return copy;
    }

    /// <summary>
    /// Push the compiled fauna table onto the behavior already on this planet.
    /// Extra copies are removed. A missing behavior is left missing so scene load
    /// can restore the saved one and have it pull <see cref="CompiledFaunaLayers"/>.
    /// </summary>
    void BindAttachedFauna()
    {
        if (gameObject == null) return;
        var behaviors = gameObject.Behaviors;
        PlanetFaunaTableBehavior? kept = null;
        var extras = new List<PlanetFaunaTableBehavior>();
        for (int i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] is not PlanetFaunaTableBehavior fauna) continue;
            if (kept == null) kept = fauna;
            else extras.Add(fauna);
        }
        for (int i = 0; i < extras.Count; i++)
            gameObject.RemoveBehavior(extras[i]);
        kept?.Bind(_compiledFaunaLayers);
    }

    static BiomeDefinition CloneBiomeDefinition(BiomeDefinition src) => new()
    {
        Name = src.Name,
        BiomeIndex = src.BiomeIndex,
        BaseColorR = src.BaseColorR,
        BaseColorG = src.BaseColorG,
        BaseColorB = src.BaseColorB,
        HeightAmplitude = src.HeightAmplitude,
        NoiseFrequency = src.NoiseFrequency,
        NoiseLacunarity = src.NoiseLacunarity,
        NoiseOctaves = src.NoiseOctaves,
        NoiseMode = src.NoiseMode,
        ErosionStrength = src.ErosionStrength,
        ErosionFrequency = src.ErosionFrequency,
        MinAltitude = src.MinAltitude,
        MaxAltitude = src.MaxAltitude,
        MinTemperature = src.MinTemperature,
        MaxTemperature = src.MaxTemperature,
        MinMoisture = src.MinMoisture,
        MaxMoisture = src.MaxMoisture,
        TopTexturePath = src.TopTexturePath,
        TopNormalMapPath = src.TopNormalMapPath,
        TopTiling = src.TopTiling,
        UnderTexturePath = src.UnderTexturePath,
        UnderNormalMapPath = src.UnderNormalMapPath,
        UnderTiling = src.UnderTiling,
        CavesEnabled = src.CavesEnabled,
        VegetationDensity = src.VegetationDensity,
        TreeDensity = src.TreeDensity,
        BushDensity = src.BushDensity,
        VegetationProfileId = src.VegetationProfileId,
        VegetationPatchiness = src.VegetationPatchiness,
        GrassMinScale = src.GrassMinScale,
        GrassMaxScale = src.GrassMaxScale,
        WeatherProfileId = src.WeatherProfileId,
        GrowthTemperatureMin = src.GrowthTemperatureMin,
        GrowthTemperatureMax = src.GrowthTemperatureMax,
        GrowthMoistureMin = src.GrowthMoistureMin,
        GrowthMoistureMax = src.GrowthMoistureMax,
        SeasonalGrowthMultiplier = src.SeasonalGrowthMultiplier,
        TreeMinSlope = src.TreeMinSlope,
        TreeMaxSlope = src.TreeMaxSlope,
        TreeMinAltitude = src.TreeMinAltitude,
        TreeMaxAltitude = src.TreeMaxAltitude,
    };

    public void ApplyRuntimeTuning()
    {
        if (_config == null) return;

        _config.MaxActiveChunks = Math.Max(64, MaxActiveChunks);
        _config.MacroFrequency = Math.Max(0.0001f, MacroFrequency);
        _config.RidgeStrength = Math.Max(0f, RidgeStrength);
        _config.BasinStrength = Math.Max(0f, BasinStrength);
        _config.TemperatureBias = Math.Clamp(TemperatureBias, -0.5f, 0.5f);
        _config.MoistureBias = Math.Clamp(MoistureBias, -0.5f, 0.5f);
        _config.EnableAdaptiveScheduling = EnableAdaptiveScheduling;
        _config.AdaptiveMinScheduleBudget = Math.Max(1, AdaptiveMinScheduleBudget);
        _config.AdaptiveMaxScheduleBudget = Math.Max(_config.AdaptiveMinScheduleBudget, AdaptiveMaxScheduleBudget);
        _config.AdaptiveMotionBoost = Math.Max(0f, AdaptiveMotionBoost);
        _config.AdaptiveAltitudeBoost = Math.Max(0f, AdaptiveAltitudeBoost);
        _config.AdaptiveActiveChunkBoost = Math.Max(0f, AdaptiveActiveChunkBoost);
        _config.MergeDistanceScale = Math.Max(1.0f, MergeDistanceScale);
        _config.VoxelIsoSearchRange = Math.Max(8f, VoxelIsoSearchRange);
        _config.VoxelIsoSearchSteps = Math.Max(8, VoxelIsoSearchSteps);
        _config.MaxEditCommandsPerUpdate = Math.Max(1, MaxEditCommandsPerUpdate);
        _config.MaxEditDirtyLeavesPerUpdate = Math.Max(1, MaxEditDirtyLeavesPerUpdate);
        _config.WeatherSeed = WeatherSeed;
        _config.SeasonLengthMinutes = Math.Max(1f, SeasonLengthMinutes);
        _config.GlobalWeatherIntensity = Math.Max(0f, GlobalWeatherIntensity);
        _config.GlobalWindMultiplier = Math.Max(0f, GlobalWindMultiplier);
        _config.MaxVegetationInstances = Math.Max(1024, MaxVegetationInstances);
        _config.MaxVegetationSpawnsPerUpdate = Math.Max(8, MaxVegetationSpawnsPerUpdate);

        _biomeMap = CreateBiomeMap();

        _chunkManager?.Dispose();
        _chunkManager = new PlanetChunkManager(_config, _biomeMap, _voxelEditStore);
        _wiredStreamClient = null;
        RebuildPhysicsNoise();

        SceneRenderer.ResetBiomeTexDebug();
        SavePlanetAsset();
        SceneService.NotifyChanged();
    }

    BiomeMap CreateBiomeMap()
    {
        float refAmp = _config!.BiomeAltitudeRelief();
        var map = new BiomeMap(
            _config!.Seed,
            _config.Biomes,
            noiseScale: 2f,
            tempLatWeight: _config.TemperatureLatWeight,
            tempNoiseWeight: _config.TemperatureNoiseWeight,
            moistureNoiseScale: _config.MoistureNoiseScale,
            altitudeWeight: _config.AltitudeWeight,
            edgeDistortionFreq: _config.EdgeDistortionFreq,
            edgeDistortionAmp: _config.EdgeDistortionAmp,
            altitudeSeaLevel: _config.AltitudeSeaLevel,
            altitudeMaxHeight: _config.AltitudeMaxHeight,
            heightAmplitudeRef: refAmp);
        map.UseSelectClassifier = _config.UseSelectClassifier;
        map.BindClimateCoupling(_config, _riverNoisePrimary, _riverNoiseMeander, _ridgeNoise);
        return map;
    }

    static BiomeDefinition MatchPreset(string name, int index)
    {
        var presets = BiomeDefinition.AllPresets;
        if (!string.IsNullOrWhiteSpace(name))
        {
            foreach (var p in presets)
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                    return p;
            }
        }
        return presets[Math.Min(index, presets.Length - 1)];
    }

    void ApplyGraphAtmosphere(Biome.Graph.BiomeGraphResult result)
    {
        var atmo = Atmosphere ?? GetComponent<PlanetAtmosphere>();
        if (atmo == null)
            return;

        if (result.AtmosphereNodes is { Length: > 0 })
        {
            var a = result.AtmosphereNodes[0];
            if (!string.IsNullOrWhiteSpace(a.Preset)
                && Enum.TryParse<PlanetAtmospherePreset>(a.Preset, ignoreCase: true, out var preset)
                && preset != PlanetAtmospherePreset.Custom)
            {
                atmo.Preset = preset;
            }
            else
            {
                atmo.Preset = PlanetAtmospherePreset.Custom;
            }
            atmo.RayleighStrength = Math.Clamp(a.RayleighStrength, 0.05f, 4f);
            atmo.MieStrength = Math.Clamp(a.MieStrength, 0f, 4f);
            if (a.DayLengthMinutes > 0.5f)
                atmo.DayLengthMinutes = a.DayLengthMinutes;
            if (a.AtmosphereHeight > 10f)
                atmo.AtmosphereHeight = a.AtmosphereHeight;
        }

        if (result.CloudLayers is { Length: > 0 })
        {
            var c = result.CloudLayers[0];
            atmo.EnableClouds = true;
            atmo.CloudCoverage = Math.Clamp(c.Coverage, 0f, 1f);
            atmo.CloudDensity = Math.Clamp(c.Density, 0.05f, 3f);
            if (c.BaseHeight > 1f) atmo.CloudBaseHeight = c.BaseHeight;
            if (c.TopHeight > c.BaseHeight) atmo.CloudTopHeight = c.TopHeight;
            ApplyCloudType(atmo, c.CloudType);
        }

        float atmoScale = Math.Clamp(_config?.AtmosphereScale ?? 1f, 0f, 2f);
        if (Math.Abs(atmoScale - 1f) > 1e-4f)
        {
            atmo.RayleighStrength = Math.Clamp(atmo.RayleighStrength * atmoScale, 0.05f, 4f);
            atmo.MieStrength = Math.Clamp(atmo.MieStrength * atmoScale, 0f, 4f);
            atmo.CloudCoverage = Math.Clamp(atmo.CloudCoverage * atmoScale, 0f, 1f);
        }

        //  Aurora
        if (result.Auroras is { Length: > 0 })
        {
            var au = result.Auroras[0];
            atmo.EnableAurora = true;
            atmo.AuroraMinLatitude = Math.Clamp(au.MinLatitude, 0f, 0.98f);
            atmo.AuroraIntensity = Math.Clamp(au.Intensity, 0f, 2f);
            atmo.AuroraAltitude = MathF.Max(10f, au.Altitude);
            atmo.AuroraSpeed = MathF.Max(0.01f, au.Speed);
            atmo.AuroraCurtainScale = MathF.Max(0.5f, au.CurtainScale);
            atmo.AuroraColorAR = au.ColorAR;
            atmo.AuroraColorAG = au.ColorAG;
            atmo.AuroraColorAB = au.ColorAB;
            atmo.AuroraColorBR = au.ColorBR;
            atmo.AuroraColorBG = au.ColorBG;
            atmo.AuroraColorBB = au.ColorBB;
        }

        //  Planetary Rings
        if (result.PlanetaryRings is { Length: > 0 })
        {
            var pr = result.PlanetaryRings[0];
            atmo.EnableRings = true;
            atmo.RingInnerRadiusMul = MathF.Max(1.02f, pr.InnerRadiusMul);
            atmo.RingOuterRadiusMul = MathF.Max(atmo.RingInnerRadiusMul + 0.08f, pr.OuterRadiusMul);
            atmo.RingTiltDeg = pr.TiltDeg;
            atmo.RingRollDeg = pr.RollDeg;
            atmo.RingBandFrequency = MathF.Max(1f, pr.BandFrequency);
            atmo.RingOpacity = Math.Clamp(pr.Opacity, 0f, 1f);
            atmo.RingColorR = pr.ColorR;
            atmo.RingColorG = pr.ColorG;
            atmo.RingColorB = pr.ColorB;
        }
    }

    /// <summary>
    /// Apply CoralReef shallow-tint onto Ocean water body and boost matching
    /// UnderwaterLife coral/fish density on compile.
    /// </summary>
    void ApplyCoralReefOverrides(Biome.Graph.BiomeGraphResult result)
    {
        if (result.CoralReefs is not { Length: > 0 }) return;
        var reef = result.CoralReefs[0];

        if (_config?.WaterBodies is { Length: > 0 })
        {
            for (int i = 0; i < _config.WaterBodies.Length; i++)
            {
                var wb = _config.WaterBodies[i];
                if (wb.Kind != PlanetWaterBodyKind.Ocean) continue;
                wb.ShallowR = reef.ShallowTintR;
                wb.ShallowG = reef.ShallowTintG;
                wb.ShallowB = reef.ShallowTintB;
            }
        }

        if (result.UnderwaterLife is { Length: > 0 })
        {
            for (int i = 0; i < result.UnderwaterLife.Length; i++)
            {
                var u = result.UnderwaterLife[i];
                if (!string.IsNullOrWhiteSpace(reef.ProfileId)
                    && !string.IsNullOrWhiteSpace(u.ProfileId)
                    && !string.Equals(u.ProfileId, reef.ProfileId, StringComparison.OrdinalIgnoreCase))
                    continue;
                u.CoralDensity = Math.Clamp(MathF.Max(u.CoralDensity, reef.CoralDensity), 0f, 1f);
                u.FishDensity = Math.Clamp(u.FishDensity * MathF.Max(1f, reef.FishBoost), 0f, 1f);
            }
        }
    }

    /// <summary>
    /// Map CloudType string onto existing atmosphere knobs. Unknown strings stay Cumulus defaults.
    /// </summary>
    static void ApplyCloudType(PlanetAtmosphere atmo, string? cloudType)
    {
        string t = (cloudType ?? "Cumulus").Trim();
        if (t.Equals("Stratus", StringComparison.OrdinalIgnoreCase))
        {
            atmo.CloudScale = 2.6f;
            atmo.CloudDetail = 1.2f;
            atmo.CloudSoftness = 0.48f;
            atmo.CloudSpeed = 0.015f;
        }
        else if (t.Equals("Cirrus", StringComparison.OrdinalIgnoreCase))
        {
            atmo.CloudScale = 5.0f;
            atmo.CloudDetail = 3.2f;
            atmo.CloudSoftness = 0.22f;
            atmo.CloudSpeed = 0.045f;
            atmo.CloudDensity = Math.Clamp(atmo.CloudDensity * 0.55f, 0.05f, 3f);
        }
        // Cumulus / default: leave scale/detail/softness/speed as currently set (preset or inspector).
    }

    void ApplyWetlandFloraBoost(Biome.Graph.BiomeGraphResult result)
    {
        if (_config?.Biomes == null || result.Wetlands is not { Length: > 0 })
            return;

        for (int w = 0; w < result.Wetlands.Length; w++)
        {
            var wet = result.Wetlands[w];
            string target = wet.TargetBiome ?? "";
            bool hasTarget = !string.IsNullOrWhiteSpace(target);
            for (int i = 0; i < _config.Biomes.Length; i++)
            {
                var b = _config.Biomes[i];
                bool matches = hasTarget
                    ? string.Equals(b.Name, target, StringComparison.OrdinalIgnoreCase)
                    : (!b.SpawnWater && b.MaxMoisture >= 0.7f);
                if (!matches)
                    continue;

                float reed = Math.Clamp(wet.ReedDensity, 0f, 2f);
                b.VegetationDensity = Math.Clamp(b.VegetationDensity + reed * 0.35f, 0f, 2f);
                b.VegetationPatchiness = Math.Clamp(b.VegetationPatchiness * 0.85f, 0.15f, 1f);
                b.MinMoisture = Math.Min(b.MinMoisture, Math.Max(0.55f, 1f - wet.MoistureBoost));
                b.MaxMoisture = 1f;
            }
        }
    }

    public void DigSphere(SN.Vector3 worldCenter, float radius, float strength = 0f, float falloff = -1f)
        => DigSphere(worldCenter, radius, strength, falloff, digDirection: default, surfaceNormal: default);

    /// <param name="digDirection">
    /// World-space dig look direction. Sideways digs (nearly tangent to the crust)
    /// carve occupancy instead of lowering height columns — height digs only go "down"
    /// and taper shafts.
    /// </param>
    public void DigSphere(
        SN.Vector3 worldCenter,
        float radius,
        float strength,
        float falloff,
        SN.Vector3 digDirection)
        => DigSphere(worldCenter, radius, strength, falloff, digDirection, surfaceNormal: default);

    /// <param name="surfaceNormal">
    /// Hit normal in planet-local space (<see cref="PlanetDensityHit.Normal"/>).
    /// Wall faces (normal not radial) dig occupancy tunnels even when the look ray
    /// still aims somewhat into the planet.
    /// </param>
    public void DigSphere(
        SN.Vector3 worldCenter,
        float radius,
        float strength,
        float falloff,
        SN.Vector3 digDirection,
        SN.Vector3 surfaceNormal)
    {
        float delta = HeightStep(strength);
        if (SceneService.PlayMode)
            ApplyRoutedSphereEdit(worldCenter, radius, delta, ResolveFalloff(falloff), playMode: true, digDirection, surfaceNormal);
        else
            ApplyRoutedSphereEdit(worldCenter, radius, delta, ResolveFalloff(falloff), playMode: false, digDirection, surfaceNormal);
    }

    public void BuildSphere(SN.Vector3 worldCenter, float radius, float strength = 0f, float falloff = -1f)
    {
        if (SceneService.PlayMode)
            ApplyRoutedSphereEdit(worldCenter, radius, -HeightStep(strength), ResolveFalloff(falloff), playMode: true, default, default);
        else
            ApplyRoutedSphereEdit(worldCenter, radius, -HeightStep(strength), ResolveFalloff(falloff), playMode: false, default, default);
    }

    /// <summary>
    /// Play/editor sculpt. Near-surface digs always lower the height cubemap (what the
    /// player sees). Only clear sideways wall strokes inside a pit go occupancy-only.
    /// </summary>
    void ApplyRoutedSphereEdit(
        SN.Vector3 worldCenter,
        float radius,
        float densityDelta,
        float falloff,
        bool playMode,
        SN.Vector3 digDirection,
        SN.Vector3 surfaceNormal = default)
    {
        if (_chunkManager == null)
            return;

        EnsureSurfaceCubemap();

        float r = playMode ? Math.Clamp(radius, 0.5f, 6f) : Math.Max(0.05f, radius);
        if (NetworkManager.IsActive && NetworkManager.IsClient && StreamSurfaceFromServerWhenClient)
        {
            SendPlanetVoxelEditToServer(worldCenter, r, densityDelta, falloff);
            return;
        }

        var localCenter = WorldToLocal(worldCenter);
        float localRadius = WorldToLocalLength(r);
        float cap = playMode
            ? MathF.Min(2.75f, MathF.Max(1.1f, localRadius * 1.6f))
            : MathF.Min(10f, MathF.Max(2.5f, localRadius * 0.45f));
        densityDelta = Math.Clamp(densityDelta, -cap, cap);
        falloff = ResolveFalloff(falloff);

        float len = localCenter.Length();
        var radial = len > 1e-5f ? localCenter / len : SN.Vector3.UnitY;
        var sampler = CreateDensitySampler();
        float surfaceR = sampler?.SampleEditedSurfaceRadius(radial) ?? (_config?.Radius ?? Radius);
        float digDirLenSq = digDirection.LengthSquared();
        float radialAim = 1f;
        SN.Vector3 localLook = default;
        if (digDirLenSq > 1e-8f)
        {
            var digDirN = digDirection / MathF.Sqrt(digDirLenSq);
            localLook = WorldToLocal(worldCenter + digDirN) - localCenter;
            float ld = localLook.Length();
            if (ld > 1e-6f)
            {
                localLook /= ld;
                radialAim = MathF.Abs(SN.Vector3.Dot(localLook, radial));
            }
        }

        float normalRadial = 1f;
        float normalLenSq = surfaceNormal.LengthSquared();
        if (normalLenSq > 1e-8f)
        {
            var localN = surfaceNormal / MathF.Sqrt(normalLenSq);
            normalRadial = MathF.Abs(SN.Vector3.Dot(localN, radial));
        }

        // The visible shell often sits a few metres under the cubemap radius.
        // A hit on flat ground is still the top layer, not an underground tunnel.
        bool nearTop = len >= surfaceR - 8f;
        bool aimingDown = radialAim >= 0.48f;
        bool wallNormal = normalLenSq > 1e-8f && normalRadial < 0.7f;
        bool wallGrad = false;
        if (!aimingDown && nearTop && sampler != null && digDirLenSq > 1e-8f)
        {
            var probe = localCenter + localLook * 0.55f;
            var grad = sampler.SampleDensityGradient(probe);
            if (grad.LengthSquared() > 1e-8f && MathF.Abs(SN.Vector3.Dot(grad, radial)) < 0.7f)
                wallGrad = true;
        }
        // Looking down on the ground lowers the surface. A real wall normal, or a
        // sideways look, still carves into the face.
        bool wallDig = densityDelta > 0f && !aimingDown && (wallNormal || wallGrad || !nearTop);
        if (wallNormal && radialAim < 0.8f && densityDelta > 0f)
            wallDig = true;
        bool heightDig = !wallDig && nearTop && _surfaceCubemap != null;

        if (_surfaceCubemap == null && _config != null)
        {
            _surfaceCubemap = new PlanetSurfaceCubemap(
                PlanetSurfaceCubemap.DefaultResolution, _config.RecipeHash);
            _densitySampler?.SetSurfaceCubemap(_surfaceCubemap);
            _chunkManager.SetSurfaceCubemap(_surfaceCubemap);
            heightDig = !wallDig && nearTop;
        }

        _voxelEditStore ??= new PlanetVoxelEditStore();

        if (heightDig && _surfaceCubemap != null)
        {
            // Working dig-down / surface path — always lower the heightfield.
            float texel = _surfaceCubemap.TexelMeters(surfaceR);
            // Wide enough that the player fits in the bowl before the floor drops.
            float brushR = MathF.Max(localRadius, texel * (playMode ? 1.5f : 5.5f));
            if (playMode)
                brushR = MathF.Max(brushR, 3.6f);
            float minVisible = playMode
                ? 1.15f
                : MathF.Max(5f, texel * 1.5f);
            float stepMag = MathF.Max(MathF.Abs(densityDelta), minVisible);
            if (playMode)
                stepMag = MathF.Min(1.6f, stepMag);
            float step = stepMag * MathF.Sign(densityDelta == 0f ? 1f : densityDelta);

            // Edit the top of the column. A hit that landed under the shell was
            // carving a pocket and leaving the surface in place.
            var topCenter = radial * surfaceR;
            // Looking sideways at a slope: only lower the ground in front of the
            // pick, so the pit grows toward the crosshair and the floor behind
            // the player stays put.
            var aheadTangent = SN.Vector3.Zero;
            if (playMode && !aimingDown && localLook.LengthSquared() > 0.5f)
            {
                var t = localLook - radial * SN.Vector3.Dot(localLook, radial);
                float tl = t.Length();
                if (tl > 1e-4f)
                    aheadTangent = t / tl;
            }
            long tDig0 = System.Diagnostics.Stopwatch.GetTimestamp();
            _surfaceCubemap.ApplyHeightBrush(topCenter, brushR, step, falloff, aheadTangent);
            _chunkManager.SetSurfaceCubemap(_surfaceCubemap);
            double tBrush = System.Diagnostics.Stopwatch.GetElapsedTime(tDig0).TotalMilliseconds;

            // Height digs stay on the cubemap. An air sphere here sat under the new
            // floor and dropped the body into the tunnel/swim path.
            // Cover the whole texel footprint: a preview narrower than the brush left
            // the rim verts up while the collider dropped (head through the ground).
            float invalidateR = _surfaceCubemap.EffectiveBrushRadius(brushR, surfaceR) + MathF.Max(2f, MathF.Abs(step));
            if (playMode)
                _chunkManager.ApplyPlayDigPreview(topCenter, invalidateR);
            else
                _chunkManager.DirtyLeavesNear(topCenter, invalidateR);
            double tPreview = System.Diagnostics.Stopwatch.GetElapsedTime(tDig0).TotalMilliseconds;
            NotifyVegetationSurfaceEdit(worldCenter, LocalToWorldLength(invalidateR));
            double tVeg = System.Diagnostics.Stopwatch.GetElapsedTime(tDig0).TotalMilliseconds;
            LastDigTiming = $"brush={tBrush:F1} preview={tPreview - tBrush:F1} [{_chunkManager.LastPreviewTiming}] veg={tVeg - tPreview:F1}";

            // Digging down onto a natural cave: once the new floor sits on cave air,
            // open the shell there so the body drops into the cave instead of
            // standing on a thin heightfield skin over a void.
            if (step > 0f && sampler != null && _config != null && _config.EnableCaves)
            {
                float floorR = sampler.SampleEditedSurfaceRadius(radial);
                var probe = radial * (floorR - 1.6f);
                // Natural cave air only. Counting dig air here let every stroke
                // near an earlier tunnel add another pocket under the floor, so
                // digging down turned into hollowing out the ground.
                float natural = sampler.SampleDensity(probe) - _voxelEditStore.SampleDensityDelta(probe);
                var mouth = radial * (floorR - 0.6f);
                if (natural > 0.15f && !_voxelEditStore.OverlapsShellMouth(mouth, 0.5f))
                {
                    float holeR = MathF.Max(1.8f, MathF.Min(localRadius, 2.6f));
                    _voxelEditStore.AddSphere(mouth, holeR, cap, falloff, opensShell: true);
                    float holeInvalidate = holeR * 2f + 1.5f;
                    if (playMode)
                        _chunkManager.ApplyPlayWallDig(mouth, 1.65f, mouth, holeInvalidate);
                    else
                        _chunkManager.DirtyLeavesNear(mouth, holeInvalidate);
                }
                LastDigTiming += $" cave={System.Diagnostics.Stopwatch.GetElapsedTime(tDig0).TotalMilliseconds - tVeg:F1}";
            }
        }
        else if (densityDelta > 0f)
        {
            // Wall / underground: air along the look direction. Do not lower height
            // (that trenches the column open to the sky).
            float deepR = playMode
                ? MathF.Max(MathF.Max(localRadius * 1.35f, 2.2f), MathF.Abs(densityDelta) + 1.2f)
                : MathF.Max(localRadius, MathF.Abs(densityDelta) + 0.5f);
            var look = SN.Vector3.Zero;
            if (digDirLenSq > 1e-8f)
            {
                var digDirN = digDirection / MathF.Sqrt(digDirLenSq);
                var localDig = WorldToLocal(worldCenter + digDirN) - localCenter;
                float ld = localDig.Length();
                if (ld > 1e-6f)
                    look = localDig / ld;
            }

            // A shallow wall (pit side, hill slope) is pushed back by lowering the
            // columns in front of the pick down to the pick height. Carving air
            // behind it left the wall standing with a hidden pocket inside. Only a
            // tall rock face, where the roof would survive, becomes a tunnel.
            if (_surfaceCubemap != null && sampler != null && look.LengthSquared() > 0.5f)
            {
                var ahead = look - radial * SN.Vector3.Dot(look, radial);
                float al = ahead.Length();
                if (al > 1e-4f)
                {
                    ahead /= al;
                    float texel = _surfaceCubemap.TexelMeters(surfaceR);
                    float pushR = MathF.Max(localRadius, texel * 3f);
                    // Rock above the pick a couple of metres into the wall. A pit side
                    // or hillside is terraced back at the crosshair; only a face with
                    // a real roof's worth of rock above it becomes a tunnel.
                    var aheadDir = SN.Vector3.Normalize(localCenter + ahead * 2.5f);
                    float aheadSurface = sampler.SampleEditedSurfaceRadius(aheadDir);
                    float roofAbove = aheadSurface - len;
                    float tallWall = playMode ? 9f : MathF.Max(6f, texel * 2f);
                    // Ground ahead lower than the pick (aiming at your own pit's near
                    // slope from the rim) is not a wall either — still a surface dig.
                    if (roofAbove < tallWall)
                    {
                        // Cut the wall ahead down to the floor behind the pick (where the
                        // player stands). A fixed 2 m skim moved a steep pit side back by
                        // only ~0.3 m per stroke, so sideways digging barely did anything.
                        var behindDir = SN.Vector3.Normalize(localCenter - ahead * 2.5f);
                        float floorR = sampler.SampleEditedSurfaceRadius(behindDir);
                        float wallAboveFloor = aheadSurface - floorR;
                        float stepMag = Math.Clamp(MathF.Max(roofAbove + 0.4f, wallAboveFloor), 1f, playMode ? 8f : cap);
                        // Centred on the pick column, applied only in front of it.
                        var pushCenter = radial * surfaceR;
                        _surfaceCubemap.ApplyHeightBrush(pushCenter, pushR, stepMag, falloff, ahead);
                        _chunkManager.SetSurfaceCubemap(_surfaceCubemap);
                        float pushInvalidate = _surfaceCubemap.EffectiveBrushRadius(pushR, surfaceR) + MathF.Max(2f, stepMag);
                        if (playMode)
                            _chunkManager.ApplyPlayDigPreview(pushCenter, pushInvalidate);
                        else
                            _chunkManager.DirtyLeavesNear(pushCenter, pushInvalidate);
                        NotifyVegetationSurfaceEdit(worldCenter, LocalToWorldLength(pushInvalidate));
                        LastDigTiming = $"wall=terrace roofAbove={roofAbove:F1} wallAboveFloor={wallAboveFloor:F1} step={stepMag:F1} pushR={pushR:F1}";
                        goto Broadcast;
                    }
                }
            }

            // Two bites into the face. Only the one on the wall opens the shell,
            // so the roof of the tunnel stays closed and you don't fall through.
            var carveCenter = localCenter;
            var probeIn = look.LengthSquared() > 0.5f ? localCenter + look * 1.5f : localCenter;
            float densBefore = sampler?.SampleDensity(probeIn) ?? float.NaN;
            int stamps = playMode ? 2 : 1;
            // Occupancy density is metres below the local surface, and edits add to it.
            // A stroke-sized delta (~2) cannot open rock that sits 5–10 m under the
            // roof, so each bore stamp is sized from the rock depth at its centre and
            // uses a flat weight: everything inside the bore becomes air, the roof
            // (outside the bore) stays solid.
            float boreR = deepR;
            var boreCenter = localCenter;
            float boreDelta = densityDelta;
            float boreFalloff = falloff;
            for (int s = 0; s < stamps; s++)
            {
                var stamp = look.LengthSquared() > 0.5f
                    ? boreCenter + look * (boreR * (0.3f + s * 0.75f))
                    : boreCenter;
                float stampDelta = densityDelta;
                float stampFalloff = falloff;
                if (sampler != null)
                {
                    float stampLen = stamp.Length();
                    float localSurface = sampler.SampleEditedSurfaceRadius(stamp / MathF.Max(1e-5f, stampLen));
                    float rockDepth = MathF.Max(0f, localSurface - stampLen);
                    stampDelta = MathF.Max(densityDelta, rockDepth + boreR + 1.5f);
                    stampFalloff = 0f;
                }
                _voxelEditStore.AddSphere(stamp, boreR, stampDelta, stampFalloff, opensShell: s == 0);
                carveCenter = stamp;
                boreDelta = stampDelta;
                boreFalloff = stampFalloff;
            }
            float invalidateR = boreR * 2f + 1.5f;
            if (playMode)
                _chunkManager.ApplyPlayWallDig(localCenter, MathF.Max(1.6f, boreR * 0.8f), carveCenter, invalidateR);
            else
                _chunkManager.DirtyLeavesNear(carveCenter, invalidateR);
            NotifyVegetationSurfaceEdit(worldCenter, LocalToWorldLength(invalidateR));
            float densAfter = sampler?.SampleDensity(probeIn) ?? float.NaN;
            LastDigTiming = $"wall=tunnel boreR={boreR:F2} delta={boreDelta:F2} falloff={boreFalloff:F2} stamps={stamps} density@1.5m {densBefore:F2}->{densAfter:F2}";
        }
        else
        {
            _voxelEditStore.AddSphere(localCenter, localRadius, densityDelta, falloff);
            float invalidateR = localRadius + MathF.Max(0.75f, MathF.Abs(densityDelta));
            if (playMode)
                _chunkManager.ApplyPlayModeEditVisual(localCenter, invalidateR);
            else
                _chunkManager.DirtyLeavesNear(localCenter, invalidateR);
            NotifyVegetationSurfaceEdit(worldCenter, LocalToWorldLength(invalidateR));
        }

    Broadcast:
        if (NetworkManager.IsActive && NetworkManager.IsServer)
        {
            float netInvalidateR = r + MathF.Max(0.5f, MathF.Abs(densityDelta));
            BroadcastPlanetInvalidateClients(GetPlanetNetworkId(), worldCenter, netInvalidateR);
        }
    }

    /// <summary>Tunnel mouth overlaps this planet-local sphere. Used to draw cave meshes at the entrance.</summary>
    public bool ShellMouthOverlapsLocal(SN.Vector3 localCenter, float localRadius)
        => _voxelEditStore != null && _voxelEditStore.OverlapsShellMouth(localCenter, localRadius);

    /// <summary>True when <paramref name="worldPos"/> is inside a dug tunnel mouth, under the roof.</summary>
    public bool ContainsTunnelAir(SN.Vector3 worldPos)
    {
        if (_voxelEditStore == null)
            return false;
        var local = WorldToLocal(worldPos);
        float len = local.Length();
        if (len < 1f)
            return false;
        var sampler = CreateDensitySampler();
        if (sampler == null)
            return false;
        var dir = local / len;
        float surface = sampler.SampleEditedSurfaceRadius(dir);
        // At a tunnel mouth the body is just under the roof. Away from any mouth it
        // must be clearly under the shell (fell into a cave); a body standing on
        // the shell over a cave is never "in" it. Open pits are height digs and sit
        // above this surface, so they never count.
        bool nearMouth = _voxelEditStore.OverlapsShellMouth(local, 0.45f);
        float margin = nearMouth ? 0.35f : 2f;
        if (len > surface - margin)
            return false;
        return sampler.SampleDensity(local) > 0.08f;
    }

    /// <summary>True when <paramref name="worldPos"/> is at least <paramref name="margin"/> under the edited shell.</summary>
    public bool IsUnderShell(SN.Vector3 worldPos, float margin)
    {
        var local = WorldToLocal(worldPos);
        float len = local.Length();
        if (len < 1f)
            return false;
        var sampler = CreateDensitySampler();
        if (sampler == null)
            return false;
        float surface = sampler.SampleEditedSurfaceRadius(local / len);
        return len < surface - MathF.Max(0f, margin);
    }

    /// <summary>A walk step that would enter dug air under the roof.</summary>
    public bool StepEntersTunnel(SN.Vector3 fromWorld, SN.Vector3 toWorld)
    {
        bool toTunnel = ContainsTunnelAir(toWorld);
        var mid = (fromWorld + toWorld) * 0.5f;
        bool midTunnel = !toTunnel && ContainsTunnelAir(mid);
        if (!toTunnel && !midTunnel)
            return false;

        // Sprinting at a cliff can step into a cave behind solid rock.
        // Only enter a tunnel when the step stays in open air instead of crossing crust.
        var sampler = CreateDensitySampler();
        if (sampler != null)
        {
            var end = toTunnel ? toWorld : mid;
            for (int i = 1; i <= 3; i++)
            {
                var p = SN.Vector3.Lerp(fromWorld, end, i * 0.25f);
                if (sampler.SampleDensity(WorldToLocal(p)) <= 0.02f)
                    return false;
            }
        }
        return true;
    }

    void NotifyVegetationSurfaceEdit(SN.Vector3 worldCenter, float worldRadius)
    {
        if (gameObject?.Behaviors == null) return;
        foreach (var b in gameObject.Behaviors)
        {
            if (b is PlanetVegetationSystem veg && veg.IsActiveAndEnabled)
                veg.NotifySurfaceEdit(worldCenter, worldRadius);
        }
    }

    /// <summary>Bake height+splat cubemap on demand so digs never no-op when bake was skipped.</summary>
    void EnsureSurfaceCubemap()
    {
        if (_config == null || _biomeMap == null)
            return;
        if (_surfaceCubemap != null)
            return;

        // Bake still running — keep a scratch for HeightDelta only. HasBaseHeights
        // stays false so remesh/GPU keep using live graph heights + these deltas.
        if (SurfaceBakePending)
        {
            BindScratchSurfaceCubemap();
            return;
        }

        if (_noiseCache == null)
            RebuildPhysicsNoise();
        if (_surfaceCubemap != null || SurfaceBakePending)
            return;
        if (_noiseCache == null)
        {
            BindScratchSurfaceCubemap();
            return;
        }
        // Editor digs and .planet saves must not bake a 2048 cubemap on the UI thread.
        // Play may still leave a far planet deferred; give callers a scratch map.
        if (!SceneService.PlayMode)
        {
            if (!_deferredSurfaceBake)
                ScheduleSurfaceBakeAsync();
            if (_surfaceCubemap == null)
                BindScratchSurfaceCubemap();
            return;
        }
        BakeSurfaceCubemapSync();
    }

    void BindScratchSurfaceCubemap()
    {
        if (_config == null)
            return;
        _surfaceCubemap = new PlanetSurfaceCubemap(
            PlanetSurfaceCubemap.DefaultResolution, _config.RecipeHash);
        _densitySampler?.SetSurfaceCubemap(_surfaceCubemap);
        _chunkManager?.SetSurfaceCubemap(_surfaceCubemap);
    }

    /// <summary>
    /// Play-mode sculpting: store stroke and queue async remesh (never block the UI thread).
    /// </summary>
    void ApplyPlayModeSphereEdit(SN.Vector3 worldCenter, float radius, float densityDelta, float falloff)
        => ApplyRoutedSphereEdit(worldCenter, radius, densityDelta, falloff, playMode: true, default);

    /// <summary>Pull the crust toward the average nearby surface radius.</summary>
    public void SmoothSphere(SN.Vector3 worldCenter, float radius, float strength = 0f, float falloff = -1f)
    {
        var sampler = CreateDensitySampler();
        if (sampler == null) return;

        var local = WorldToLocal(worldCenter);
        float currentR = sampler.SampleEditedSurfaceRadius(local);
        float avg = SampleNeighborhoodRadius(sampler, local, WorldToLocalLength(Math.Max(0.05f, radius)));
        float error = currentR - avg;
        float step = HeightStep(strength) * 0.65f;
        float delta = Math.Sign(error) * Math.Min(MathF.Abs(error), step);
        if (MathF.Abs(delta) <= 1e-4f) return;
        QueueSphereEdit(worldCenter, radius, delta, ResolveFalloff(falloff));
    }

    /// <summary>
    /// Flatten toward a target crust radius (planet-local meters). Pass the radius
    /// sampled on mouse-down. <paramref name="targetRadius"/> &lt;= 0 uses the hit radius.
    /// </summary>
    public void FlattenSphere(SN.Vector3 worldCenter, float radius, float strength = 0f, float falloff = -1f, float targetRadius = 0f)
    {
        var sampler = CreateDensitySampler();
        if (sampler == null) return;

        var local = WorldToLocal(worldCenter);
        float currentR = sampler.SampleEditedSurfaceRadius(local);
        float target = targetRadius > 1f ? targetRadius : currentR;
        float error = currentR - target;
        float step = HeightStep(strength);
        float delta = Math.Sign(error) * Math.Min(MathF.Abs(error), step);
        if (MathF.Abs(delta) <= 1e-4f) return;
        QueueSphereEdit(worldCenter, radius, delta, ResolveFalloff(falloff));
    }

    float HeightStep(float strength)
    {
        float s = strength <= 0f ? DefaultManipulationStrength : MathF.Abs(strength);
        return Math.Clamp(s, 0.5f, 10f);
    }

    static float SampleNeighborhoodRadius(PlanetDensitySampler sampler, SN.Vector3 localCenter, float localRadius)
    {
        float len = localCenter.Length();
        if (len < 1e-4f)
            return sampler.SampleEditedSurfaceRadius(SN.Vector3.UnitY);
        var dir = localCenter / len;
        var tangent = MathF.Abs(dir.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        var u = SN.Vector3.Normalize(SN.Vector3.Cross(dir, tangent));
        var v = SN.Vector3.Cross(dir, u);
        float o = Math.Clamp(localRadius / MathF.Max(len, 1f), 0.002f, 0.12f);
        float sum = sampler.SampleEditedSurfaceRadius(dir);
        int n = 1;
        void Acc(SN.Vector3 d)
        {
            float l = d.Length();
            if (l < 1e-5f) return;
            sum += sampler.SampleEditedSurfaceRadius(d / l);
            n++;
        }
        Acc(dir + u * o);
        Acc(dir - u * o);
        Acc(dir + v * o);
        Acc(dir - v * o);
        Acc(dir + (u + v) * (o * 0.7f));
        Acc(dir + (u - v) * (o * 0.7f));
        Acc(dir + (-u + v) * (o * 0.7f));
        Acc(dir + (-u - v) * (o * 0.7f));
        return sum / n;
    }

    public void SetVoxelDensity(SN.Vector3 worldPos, float targetDensity)
    {
        var sampler = CreateDensitySampler();
        if (sampler == null) return;

        float current = sampler.SampleDensity(WorldToLocal(worldPos));
        float delta = targetDensity - current;
        if (MathF.Abs(delta) <= 1e-6f) return;

        float pointRadius = Math.Max(0.5f, Radius * 0.0025f);
        QueueSphereEdit(worldPos, pointRadius, delta, 0f);
    }

    public void ClearVoxelEdits(bool rebuildNow = true)
    {
        _voxelEditStore?.Clear();
        _surfaceCubemap?.ClearHeightDeltas();
        _pendingHeightDeltaAsset = null;
        if (!rebuildNow || gameObject == null) return;
        _chunkManager?.ResetAfterVoxelEditsLoaded();
        _pendingVoxelMeshRefresh = false;
    }

    void MarkAllLeavesDirty()
    {
        if (_chunkManager == null) return;
        for (int f = 0; f < _chunkManager.Faces.Length; f++)
        {
            var leaves = _chunkManager.Faces[f].GetLeafNodes();
            for (int l = 0; l < leaves.Count; l++)
                leaves[l].NeedsMeshRebuild = true;
        }
    }

    void QueueSphereEdit(SN.Vector3 worldCenter, float radius, float densityDelta, float falloff)
        => ApplyRoutedSphereEdit(worldCenter, radius, densityDelta, falloff, playMode: false, default);

    void SendPlanetVoxelEditToServer(SN.Vector3 worldCenter, float radius, float densityDelta, float falloff)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8);
        bw.Write(GetPlanetNetworkId());
        bw.Write(worldCenter.X);
        bw.Write(worldCenter.Y);
        bw.Write(worldCenter.Z);
        bw.Write(radius);
        bw.Write(densityDelta);
        bw.Write(falloff);
        NetworkManager.SendRPC(0, "PlanetVoxelEdit", ms.ToArray());
    }

    /// <summary>Registers planet RPC handlers. Called from <see cref="PlanetTerrain.Awake"/> and <see cref="NetworkManager.StartServer"/>.</summary>
    public static void EnsurePlanetNetworkRpcsRegistered()
    {
        if (_registeredPlanetNetRpcs) return;
        NetworkManager.RegisterRPC("PlanetVoxelEdit", OnPlanetVoxelEditRpc);
        NetworkManager.RegisterRPC("PlanetVoxelInvalidate", OnPlanetVoxelInvalidateRpc);
        _registeredPlanetNetRpcs = true;
    }

    static void BroadcastPlanetInvalidateClients(uint netId, SN.Vector3 worldCenter, float invalidateRadius)
    {
        if (!NetworkManager.IsActive || !NetworkManager.IsServer) return;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8);
        bw.Write(netId);
        bw.Write(worldCenter.X);
        bw.Write(worldCenter.Y);
        bw.Write(worldCenter.Z);
        bw.Write(invalidateRadius);
        NetworkManager.SendRPCAll("PlanetVoxelInvalidate", ms.ToArray());
    }

    static void OnPlanetVoxelInvalidateRpc(int peerId, byte[] data)
    {
        _ = peerId;
        if (NetworkManager.IsServer) return;
        try
        {
            using var ms = new MemoryStream(data);
            using var br = new BinaryReader(ms, Encoding.UTF8);
            uint netId = br.ReadUInt32();
            float x = br.ReadSingle(), y = br.ReadSingle(), z = br.ReadSingle();
            float invalidateR = br.ReadSingle();
            var center = new SN.Vector3(x, y, z);

            foreach (var p in ActivePlanets)
            {
                var cm = p.ChunkManager;
                if (!p.IsActiveAndEnabled || cm == null) continue;
                uint pid = p.GetPlanetNetworkId();
                if (netId != 0)
                {
                    if (pid != netId) continue;
                }
                else if (pid != 0)
                    continue;

                cm.MarkLeavesDirtyNearWorldEdit(center, p.GetWorldCenter(), invalidateR);
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[PlanetTerrain] PlanetVoxelInvalidate error: {ex.Message}");
        }
    }

    static void OnPlanetVoxelEditRpc(int peerId, byte[] data)
    {
        _ = peerId;
        try
        {
            using var ms = new MemoryStream(data);
            using var br = new BinaryReader(ms, Encoding.UTF8);
            uint netId = br.ReadUInt32();
            float x = br.ReadSingle(), y = br.ReadSingle(), z = br.ReadSingle();
            float radius = br.ReadSingle();
            float densityDelta = br.ReadSingle();
            float falloff = br.ReadSingle();
            var center = new SN.Vector3(x, y, z);

            foreach (var p in ActivePlanets)
            {
                var cm = p.ChunkManager;
                if (!p.IsActiveAndEnabled || cm == null) continue;
                uint pid = p.GetPlanetNetworkId();
                if (netId != 0)
                {
                    if (pid != netId) continue;
                }
                else if (pid != 0)
                    continue;

                cm.EnqueueSphereEdit(p.WorldToLocal(center), p.WorldToLocalLength(radius), densityDelta, falloff);
                float invalidateR = radius + Math.Max(2f, MathF.Abs(densityDelta));
                BroadcastPlanetInvalidateClients(netId, center, invalidateR);
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[PlanetTerrain] PlanetVoxelEdit RPC error: {ex.Message}");
        }
    }

    float ResolveFalloff(float value) => value < 0f ? DefaultManipulationFalloff : Math.Clamp(value, 0f, 1f);
}
