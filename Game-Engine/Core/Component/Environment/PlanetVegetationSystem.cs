#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Game_Engine.Core;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

[ComponentCategory("Environment")]
[Require(typeof(PlanetTerrain))]
public sealed class PlanetVegetationSystem : Behavior
{
    public const string RuntimeRootName = "PlanetVegetation_Runtime";

    static PlanetVegetationSystem()
    {
        ProjectService.ProjectClosed += ResetStaticTemplateCaches;
    }

    static readonly List<PlanetVegetationSystem> s_activeSystems = new(4);
    public static IReadOnlyList<PlanetVegetationSystem> ActiveSystems => s_activeSystems;
    public static bool AnyUseDedicatedRenderPass
    {
        get
        {
            for (int i = 0; i < s_activeSystems.Count; i++)
            {
                var sys = s_activeSystems[i];
                if (sys != null && sys.IsActiveAndEnabled && sys.UseDedicatedRenderPass)
                    return true;
            }
            return false;
        }
    }

    [Persist] public bool AutoSpawn { get; set; } = false;
    [Persist] public int MaxTrackedLeaves { get; set; } = 64;
    [Persist] public float UpdateIntervalSeconds { get; set; } = 0.2f;
    [Persist] public float ActiveDistanceMultiplier { get; set; } = 2.6f;
    [Persist] public int MaxTreesPerLeaf { get; set; } = 4;
    [Persist] public int MaxGrassClumpsPerLeaf { get; set; } = 48;
    [Persist] public float TreeBaseHeight { get; set; } = 7f;
    /// <summary>World height (m) of a scale-1 GPU grass clump. Placement scale multiplies it.</summary>
    [Persist] public float GrassBaseHeight { get; set; } = 1.05f;
    /// <summary>Card width relative to its height. Above 1 keeps short grass covering the ground.</summary>
    [Persist] public float GrassWidthScale { get; set; } = 1f;
    [Persist] public bool FullBiomePopulate { get; set; } = true;
    [Persist] public bool UsePlanetAssetPlacements { get; set; } = false;

    /// <summary>
    /// When true (default), loading a .planet file that contains placement entries enables
    /// <see cref="UsePlanetAssetPlacements"/> even if older assets omitted <c>useStoredPlacements</c>.
    /// </summary>
    [Persist] public bool AutoUseSavedPlacementsWhenPresent { get; set; } = true;

    /// <summary>
    /// When true (default), turns on <see cref="AutoSpawn"/> after saved placements are imported so trees/grass stream in over subsequent frames.
    /// </summary>
    [Persist] public bool AutoSpawnWhenUsingSavedPlacements { get; set; } = true;
    [Persist] public int MaxRuntimeGrassPatches { get; set; } = 50000;
    [Persist] public int MaxAssetSpawnsPerUpdate { get; set; } = 128;
    [Persist] public int GrassBladesPerPatch { get; set; } = 24;
    [Persist] public int MaxActiveAssetGrassPatches { get; set; } = 4096;
    [Persist] public int MaxActiveAssetTrees { get; set; } = 512;
    [Persist] public float AssetPlacementActivationDistanceMultiplier { get; set; } = 2.5f;
    [Persist] public int MaxStoredPlacements { get; set; } = 50000;

    /// <summary>0 = trunks use planet radial only (most stable on spheres). 1 = full sampled slope normal (can tilt badly on noisy height).</summary>
    [Persist] public float TreeSurfaceNormalBlend { get; set; } = 0.26f;

    /// <summary>
    /// After blending radial with the slope normal, limits how far trunk "up" can tilt away from planet radial.
    /// Keeps trees upright on cliffs where the sampled normal is nearly tangent to the sphere (avoids sideways / -90 deg roll artifacts).
    /// </summary>
    [Persist] public float TreeMaxTiltFromRadialDegrees { get; set; } = 28f;

    /// <summary>
    /// Extra distance along the planet radial beyond <see cref="PlanetTerrain.SampleSurfaceRadius"/> when placing trees.
    /// Keep this small (centimeters). Large values plus radius-scaled auto padding make trees hover above the crust.
    /// </summary>
    [Persist] public float TreeRadialSurfaceBias { get; set; } = 0.06f;

    /// <summary>
    /// Added to <see cref="Transform.Rotation"/> after planet alignment when spawning <strong>imported</strong> tree meshes
    /// (biome/asset .fbx/.obj paths). Example: <c>(180,0,0)</c> if the asset's trunk grows along <c>-Y</c> in file space.
    /// Prefab instances are unchanged - bake corrections into the prefab if needed.
    /// </summary>
    [Persist] public Vector3 ImportedTreeMeshEulerCorrection { get; set; } = new Vector3(0, 0, 0);

    /// <summary>
    /// When true, vegetation groups are removed if their quad-leaf key is not in the current
    /// streaming set. Needed so LOD splits do not leak high-poly trees forever.
    /// </summary>
    [Persist] public bool CullVegetationWhenLeafNotActive { get; set; } = true;

    /// <summary>
    /// When true, instances are removed after ecosystem vitality drops to zero (weather/decay).
    /// When false (default), vitality still affects scale/wind but plants are not deleted.
    /// </summary>
    [Persist] public bool RemoveVegetationWhenVitalityExhausted { get; set; } = false;

    /// <summary>
    /// Keeps spawned trees/grass out of the Hierarchy panel so thousands of instances
    /// do not stall the editor UI.
    /// </summary>
    [Persist] public bool HideInstancesInHierarchy { get; set; } = true;

    /// <summary>
    /// Draw vegetation from a compact runtime root instead of walking the full scene graph.
    /// </summary>
    [Persist] public bool UseDedicatedRenderPass { get; set; } = true;

    /// <summary>
    /// Render near-ring local trees via GPU instancing (<see cref="PlanetGpuTrees"/>) with a small
    /// pooled trunk-collider ring around the player in Play Mode. Dramatically reduces draw calls
    /// and GameObject overhead compared to spawning one GameObject per tree.
    /// </summary>
    [Persist] public bool UseGpuInstancedTrees { get; set; } = true;

    /// <summary>
    /// Merge all grass in a terrain leaf into one mesh (one draw call per leaf).
    /// </summary>
    [Persist] public bool BatchGrassPerLeaf { get; set; } = true;

    /// <summary>
    /// Stress-test mode: uses editor-like vegetation density/caps while playing (for perf testing).
    /// </summary>
    [Persist] public bool VegetationStressTest { get; set; }

    /// <summary>
    /// When true, all land biomes share <see cref="UniversalVegetationProfileId"/> plant images.
    /// </summary>
    [Persist] public bool UseUniversalLandVegetation { get; set; } = false;

    /// <summary>Shared grass/tree catalog for every land biome when <see cref="UseUniversalLandVegetation"/> is on.</summary>
    [Persist] public string UniversalVegetationProfileId { get; set; } = "Universal";

    /// <summary>Planets with sea level above this fraction are treated as water worlds (underwater plants allowed).</summary>
    [Persist] public float WaterPlanetSeaLevelFraction { get; set; } = 0.88f;

    public GameObject? RuntimeDrawRoot => _runtimeRoot;
    public GameObject? TerrainGameObject => _terrain?.gameObject;

    /// <summary>
    /// GPU grass is first-person / low-altitude scale. Orbit / universe cameras must not draw it
    /// or unit cards without a valid instance buffer fill the skybox.
    /// </summary>
    public bool ShouldDrawGpuGrass(SN.Vector3 worldCam)
    {
        if (_terrain?.Config == null) return false;
        float r = Math.Max(1f, _terrain.Config.EffectiveWorldRadius) * Math.Max(0.0001f, _terrain.GetWorldRadiusScale());
        float dist = (worldCam - _terrain.GetWorldCenter()).Length();
        return dist <= r + 550f;
    }

    /// <summary>
    /// Smooth altitude fade (1 at/below 300 m above mean surface, 0 at 550 m) so swooping down
    /// in Scene View transitions smoothly from terrain splat into GPU grass.
    /// </summary>
    public float GetGpuGrassAltitudeFade(SN.Vector3 worldCam)
    {
        if (_terrain?.Config == null) return 0f;
        float r = Math.Max(1f, _terrain.Config.EffectiveWorldRadius) * Math.Max(0.0001f, _terrain.GetWorldRadiusScale());
        float alt = (worldCam - _terrain.GetWorldCenter()).Length() - r;
        if (alt <= 300f) return 1f;
        if (alt >= 550f) return 0f;
        float t = 1f - (alt - 300f) / 250f;
        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// <summary>
    /// Compute the planet-local anchor and inner/outer crossfade radii for Tier 2 whole-planet
    /// canopies so they are completely hidden inside the Tier 1 near-ring 3D tree radius and
    /// fade in smoothly at the far edge, returning <c>outerLocal = 0</c> in orbit so 100% of
    /// the planet has canopies with zero bald spot.
    /// </summary>
    public void GetNearForestCrossfade(
        SN.Vector3 worldCam,
        out SN.Vector3 nearAnchorLocal,
        out float innerLocal,
        out float outerLocal)
    {
        nearAnchorLocal = SN.Vector3.Zero;
        innerLocal = 0f;
        outerLocal = 0f;
        if (_terrain?.Config == null) return;
        if (_carpetTreeDirs.Count == 0 && PlanetGpuTrees.TreeCount(this) == 0)
            return;

        float tier1RadiusLocal = GetTier1TreeRenderRadiusLocal(worldCam);
        if (tier1RadiusLocal <= 0f)
            return;

        // Use the exact same planet-local camera position that PlanetGpuTrees uses for Tier 1
        // distance culling so Tier 1 and Tier 2 share an identical coordinate space and origin.
        nearAnchorLocal = _terrain.WorldToLocal(worldCam);
        float minInnerLocal = _terrain.WorldToLocalLength(ConsoleTight ? 160f : 195f);
        float minBandLocal = _terrain.WorldToLocalLength(45f);
        innerLocal = Math.Max(tier1RadiusLocal * 0.92f, minInnerLocal);
        outerLocal = Math.Max(tier1RadiusLocal * 1.22f, innerLocal + minBandLocal);
    }

    /// <summary>
    /// Maximum planet-local distance from the camera to draw pre-built Tier 1 GPU-instanced trees.
    /// Returns a negative value when the camera is in orbit (Tier 2 canopies cover 100% of the planet).
    /// </summary>
    public float GetTier1TreeRenderRadiusLocal(SN.Vector3 worldCam)
    {
        if (_terrain?.Config == null) return -1f;
        var camLocal = _terrain.WorldToLocal(worldCam);
        float camLen = camLocal.Length();
        if (camLen < 1e-5f) return -1f;
        // Height above the ground, not above the base radius: highlands on a large planet
        // stand hundreds of meters over it and lost their trees with the camera on foot.
        float groundLocal = Math.Max(Math.Max(1f, _terrain.Config.Radius), CarpetCrust(camLocal / camLen));
        float altLocal = camLen - groundLocal;
        if (altLocal > _terrain.WorldToLocalLength(550f))
            return -1f;

        return _terrain.WorldToLocalLength(Tier1TreeRangeMeters(_terrain.Config.EffectiveWorldRadius));
    }

    /// <summary>How far from the camera the detailed trees are drawn, in world meters.</summary>
    float Tier1TreeRangeMeters(float worldRadius) => ConsoleTight
        ? Math.Clamp(worldRadius * 0.18f, 165f, 210f)
        : Math.Clamp(worldRadius * 0.24f, 210f, 280f);

    /// <summary>
    /// The whole-planet tree build has a fixed number of cells per cube face. Past this size one cell
    /// is so wide (245 m on a 10 km planet) that hardly any tree lands inside the draw range, so trees
    /// are planted around the camera instead. Both ways use planet-fixed cells.
    /// </summary>
    internal static bool PlantsTreesAroundCamera(float worldRadius, bool console)
    {
        float cellMeters = worldRadius * (MathF.PI * 0.5f) / (console ? 34f : 64f);
        return cellMeters > (console ? 54f : 33f);
    }

    bool TreesFollowCamera => UseGpuInstancedTrees && _terrain?.Config != null
        && PlantsTreesAroundCamera(_terrain.Config.EffectiveWorldRadius, ConsoleTight);

    public int ActiveLeafGroups => _leafEntries.Count;
    public int ActiveVegetationInstances
    {
        get
        {
            int n = Math.Max(_assetActive.Count, PlanetGpuGrass.PatchCount(this));
            if (n > 0)
                return n;
            foreach (var group in _leafEntries.Values)
                n += group.Count;
            return n;
        }
    }
    /// <summary>Count of entries deserialized from the .planet asset (before proximity spawn).</summary>
    public int StoredPlacementCount => _assetPlacements.Count;
    public int LastSpawnedThisUpdate { get; private set; }
    public int LastDespawnedThisUpdate { get; private set; }

    const int MaxDespawnsPerRefresh = 32;
    const int PlayMaxDespawnsPerRefresh = 4;
    const float VegRefreshMoveThresholdSq = 100f; // 10 m
    /// <summary>Fixed grid per cube face - vegetation keys ignore LOD splits so plants do not pop when chunks refine.</summary>
    [Persist] public int VegetationCellsPerFaceEdge { get; set; } = 72;
    static int s_vegetationCellsPerFaceEdge = 72;

    int ResolveVegetationCellsPerFaceEdge()
    {
        int cells = Math.Clamp(VegetationCellsPerFaceEdge, 8, 128);
        float radius = _terrain?.Config?.Radius ?? 0f;
        if (radius > 1500f)
        {
            float grow = MathF.Min(radius / 1000f, 3f);
            cells = Math.Clamp((int)MathF.Round(VegetationCellsPerFaceEdge * grow), 8, 320);
        }
        return cells;
    }
    /// <summary>Despawn farther out than spawn so nearby grass/trees do not flicker at the stream boundary.</summary>
    const float VegetationCullDistanceHysteresis = 1.45f;

    readonly Dictionary<string, List<Entry>> _leafEntries = new();
    Dictionary<string, VegetationProfile> _vegProfiles = new(StringComparer.OrdinalIgnoreCase);
    PlanetTerrain? _terrain;
    bool _honoredFreshWorld;
    float _updateAccum;
    float _wetness;
    float _snow;
    float _rain;
    float _cloudiness;
    float _windMultiplier = 1f;
    bool _manualSpawnPass;
    bool _prunedWetPlacements;
    SN.Vector3 _lastVegCamPos = new(float.NaN);
    internal void ShiftCachedWorld(SN.Vector3 delta) => _lastVegCamPos += delta;
    readonly List<PlanetVegetationPlacement> _assetPlacements = new();
    readonly Dictionary<int, Entry> _assetActive = new();
    readonly HashSet<int> _wantedAssetSet = new();
    readonly List<int> _staleAssetIndices = new();
    readonly List<int> _assetSpawnOrder = new();
    readonly List<SN.Vector3> _assetDirs = new();
    readonly List<int> _grassPlacementIdx = new();
    readonly List<int> _treePlacementIdx = new();
    readonly List<int> _nearestGrass = new();
    readonly List<int> _nearestTrees = new();
    readonly List<string> _staleLeafKeys = new();
    readonly Dictionary<int, List<int>> _grassBuckets = new();
    readonly Dictionary<int, List<int>> _treeBuckets = new();
    int[] _nearestIdxScratch = Array.Empty<int>();
    float[] _nearestDistScratch = Array.Empty<float>();
    GameObject? _runtimeRoot;
    GameObject? _gpuGrassMarker;
    bool _queuedProfileTemplates;
    bool _localTreeScanDone;
    long _localTreeScanAt;
    bool _carpetUsedFallbackTrees;
    readonly HashSet<int> _carpetProceduralTreeTokens = new();
    float _treeImportWaitSec;
    int _nextGpuGrassToken = -1;
    int _nextGpuRockToken = 1;
    int _lastStreamFrame = int.MinValue;
    int _streamTick;
    long _lastStreamWallTicks;
    float _lastStreamDt = 1f / 60f;
    SN.Vector3 _cachedNearestCamDir = new(float.NaN);
    int _cachedNearestGrassCap;
    int _cachedNearestTreeCap;
    readonly Dictionary<int, SN.Vector3> _carpetDirs = new();
    readonly Dictionary<int, GameObject> _carpetTrees = new();
    readonly Dictionary<int, SN.Vector3> _carpetTreeDirs = new();

    readonly record struct GpuTreeRecord(
        SN.Vector3 Dir,
        SN.Vector3 LocalPos,
        SN.Vector3 LocalUp,
        float Scale,
        float YawRad,
        float BaseScale,
        string? ModelPath,
        float TrunkPad);
    readonly Dictionary<int, GpuTreeRecord> _gpuCarpetTrees = new();
    readonly Dictionary<int, GameObject> _pooledTreeColliders = new();
    readonly Dictionary<GameObject, int> _colliderTokenByGo = new();
    int _colliderPoolTick;
    static readonly Dictionary<string, (List<PlanetGpuTrees.SubmeshPart> Parts, float MeshExtent, Mesh? TrunkMesh)> s_gpuTreeTemplateParts = new(StringComparer.OrdinalIgnoreCase);
    static List<PlanetGpuTrees.SubmeshPart>? s_proceduralGpuTreeParts;
    readonly List<string> _localTreeModels = new();
    readonly List<string> _coralModels = new();
    readonly Dictionary<int, GameObject> _coralPatches = new();
    float _coralTick;
    readonly List<string> _readyTreeScratch = new();
    int _readyTreeVersion = -1;
    int _readyTreeModelCount = -1;
    readonly List<int> _carpetStale = new();
    readonly record struct CarpetSeat(float R, float Yaw, float PatchR, int Blades);
    /// <summary>Planted seat per carpet token; re-validated against the live mesh so LOD swaps do not leave grass floating.</summary>
    readonly Dictionary<int, CarpetSeat> _carpetSeatR = new();
    readonly List<int> _carpetDrifted = new();
    /// <summary>Grid cells that failed the dry-land/slope test. Skipped without re-sampling until cleared.</summary>
    readonly HashSet<int> _carpetRejected = new();
    /// <summary>Chopped asset placements and carpet cells. A full vegetation clear puts them back.</summary>
    readonly HashSet<int> _felledAssets = new();
    readonly HashSet<int> _felledCarpet = new();
    readonly List<SN.Vector3> _felledDirs = new();
    const int MaxCarpetRejected = 60000;
    int _carpetSeq;
    SN.Vector3 _carpetCamDir = new(float.NaN);
    SN.Vector3 _treeCamDir = new(float.NaN);
    /// <summary>
    /// One distance band of the grass carpet. Cells are fixed to the planet (face-UV grid), so
    /// walking never re-plants a patch beside an existing one, and a band's ring walk resumes
    /// across frames instead of restarting at the player's feet every frame.
    /// </summary>
    sealed class CarpetBand
    {
        public int Id;
        public float Spacing;
        public float RMin;
        public float RMax;
        public float PatchScale;
        public int Blades;
        public bool SingleCard;
        /// <summary>Restart the walk around the player once they are this far from its centre.</summary>
        public float RestartM;
        /// <summary>A settled band stays idle until the player moves this far.</summary>
        public float SettleM;
        public SN.Vector3 Center = new(float.NaN);
        public SN.Vector3 T;
        public SN.Vector3 B;
        public int Ring;
        public int K;
        public int Rings;
        public int Added;
        public bool Cut;
        public bool Settled;
        public SN.Vector3 SettledDir;
        /// <summary>
        /// Centre and range (metres on the centre's tangent plane) of the last pass that left
        /// every cell it covers planted or ruled out. Later passes skip probes inside it, so a
        /// pass only walks the strip the player has moved into instead of the whole band.
        /// NaN when there is none on record. A patch removed inside it clears it.
        /// </summary>
        public SN.Vector3 DoneCenter = new(float.NaN);
        public float DoneLo;
        public float DoneHi;
        /// <summary>This pass skips the region on record. Fixed when the pass begins.</summary>
        public bool SkipDone;
        /// <summary>Passes in a row that skipped. Every so often one walks everything again.</summary>
        public int SkipPasses;
        /// <summary>
        /// Whole-range walks still owed before skipping starts. The probes of one walk miss
        /// about one cell in a hundred (the lattice is not the cell grid); a second walk from
        /// another centre reaches those, as every re-walk used to.
        /// </summary>
        public int FullPassesOwed = CarpetFullPassesAfterReset;
        /// <summary>Centre of the last whole-range walk counted against <see cref="FullPassesOwed"/>.</summary>
        public SN.Vector3 FullCenter = new(float.NaN);
        /// <summary>This pass met a cell it could not decide: no chunk mesh yet, or its card still decoding.</summary>
        public bool Undecided;
        /// <summary>A patch this pass covers was removed while the pass was running.</summary>
        public bool Tainted;
        /// <summary>Farthest the camera got from the pass centre while the pass ran, in metres.</summary>
        public float CamDrift;
    }

    // Sparser, wider patches further out; the far band draws one card per blade.
    readonly CarpetBand[] _carpetBands =
    {
        new() { Id = 0, Spacing = 3.2f, RMin = 0f, RMax = 95f, Blades = 12, PatchScale = 1f, RestartM = 4f, SettleM = 1.5f },
        new() { Id = 1, Spacing = 4.2f, RMin = 92f, RMax = 200f, Blades = 9, PatchScale = 1.45f, RestartM = 24f, SettleM = 6f },
        new() { Id = 2, Spacing = 6f, RMin = 196f, RMax = 400f, Blades = 6, PatchScale = 2f, SingleCard = true, RestartM = 48f, SettleM = 12f },
    };
    const int TreeCellBand = 3;
    readonly float[] _bandKeepLo2 = new float[4];
    readonly float[] _bandKeepHi2 = new float[4];
    int _carpetTexStamp = -1;
    /// <summary>Last walking direction (planet-local), so recycling frees grass behind the player first.</summary>
    SN.Vector3 _carpetMoveDir = new(float.NaN);
        bool _treeSettled;
        SN.Vector3 _treeSettledDir = new(float.NaN);
        float _highCamSeconds;
        int _highCamTick = -1;
    int _carpetReseatCursor;
    /// <summary>How far <see cref="DropCarpetOnChangedGround"/> got through the carpet. Zero when idle.</summary>
    int _groundDropCursor;
    /// <summary>Last <see cref="QuadNode.VisibleEpoch"/> this system looked at.</summary>
    int _vegSurfaceEpoch = -1;
    /// <summary>Anchor height each local tree / saved-placement tree was planted at.</summary>
    readonly Dictionary<int, float> _treeShellR = new();
    readonly Dictionary<int, float> _assetTreeShellR = new();
    /// <summary>Terrain samples (dry-land tests) still allowed this frame. Rejections are cached, so a walk converges over frames.</summary>
    int _carpetSamplesLeft;
    /// <summary>Stopwatch tick after which the carpet stops seating new patches this frame.</summary>
    long _carpetDeadline;
    const double CarpetFrameBudgetSec = 0.002;
    /// <summary>Where far grass / trees were last released, so standing still never churns the cap.</summary>
    SN.Vector3 _carpetRecycleDir = new(float.NaN);
    /// <summary>Where and when patches outside their band were last swept out.</summary>
    SN.Vector3 _carpetDropDir = new(float.NaN);
    int _carpetDropTick;
    Camera? _playCam;
    bool _playCamIsMain;
    float _playCamFoundAt = float.NegativeInfinity;
    SN.Vector3 _treeRecycleDir = new(float.NaN);
    static readonly float[] s_treeRecycleTiersM = { 200f, 150f, 120f, 90f };
    /// <summary>Planet-local centre direction and cos(angular radius) of each <see cref="VegetationClearZone"/>.</summary>
    readonly List<(SN.Vector3 Dir, float MinDot)> _clearZones = new();
    int _clearZoneVersion = -1;
    float _clearZoneRefreshSec;
    float[] _grassDensityByBiome = Array.Empty<float>();
    BiomeDefinition[]? _grassDensitySource;
    ulong _grassDensityHash;
    float[] _treeDensityByBiome = Array.Empty<float>();
    BiomeDefinition[]? _treeDensitySource;
    ulong _treeDensityHash;
    int _prebuiltTreeHeightVer = -1;
    int _prebuiltTreeSplatVer = -1;
    ulong _prebuiltTreeRecipeHash;
    ulong _prebuiltTreeDensityHash;
    bool _prebuiltTreesReady;

    enum VegKind
    {
        Grass,
        Tree,
        Bush,
        Rock,
        Underwater,
        Vein
    }

    sealed class Entry
    {
        public GameObject GameObject = null!;
        public BiomeDefinition Biome = null!;
        public bool IsGrass;
        public VegKind Kind = VegKind.Tree;
        public float BaseScale = 1f;
        public float Vitality = 1f;
        public SN.Vector3 SurfaceDir;
        public float YawDeg;
        public string BiomeName = "";
        public string PrefabPath = "";
        public string ModelPath = "";
        public string TexturePath = "";
        public int GpuGrassToken;
        public int GpuRockToken;
        public float SeatRadius;
    }

    sealed class ImportedTreeTemplate
    {
        /// <summary>Live baked import (keeps UVs). JSON clones drop UV channels and kill alpha foliage.</summary>
        public GameObject? Source;
        public Mesh? Mesh;
        public Material? Material;
        public float MeshExtent;
    }

    static readonly Dictionary<string, ImportedTreeTemplate> s_treeTemplateCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly object s_treeTemplateLock = new();
    /// <summary>Models that imported with nothing to draw, by cache key, with the file time they had. Not retried until the file changes.</summary>
    static readonly ConcurrentDictionary<string, long> s_failedTreeTemplates = new(StringComparer.OrdinalIgnoreCase);
    const int MaxTreeTemplateCacheEntries = 128;
    /// <summary>Suffix so template cache invalidates when import/spawn pipeline changes.</summary>
    const string TreeTemplateCacheKeySuffix = "|hier_v30_pine002";
    const string DefaultPlanetGrassTexturePath = "Assets/Standard Assets/Planet Vegetation/Simple Grass_01.psd";
    const string DefaultPlanetGrassModelPath = "Assets/Standard Assets/Planet Vegetation/Grass/Meadow_Grass_01_Var4.FBX";
    const int MaxImportedTreeTriangles = 48000;
    const long MaxImportedTreeSourceBytes = 1_800_000;
    static readonly ConcurrentQueue<string> s_pendingTemplateLoads = new();
    static readonly HashSet<string> s_queuedTemplateLoads = new(StringComparer.OrdinalIgnoreCase);
    static int s_templateLoaderRunning;
    bool _deferSpawnForTemplate;

    /// <summary>Bumped whenever a tree template is added or dropped, so "which models are ready" is rebuilt only then.</summary>
    static int s_treeTemplateVersion;

    static void ResetStaticTemplateCaches()
    {
        lock (s_treeTemplateLock)
        {
            s_treeTemplateCache.Clear();
            s_queuedTemplateLoads.Clear();
            Interlocked.Increment(ref s_treeTemplateVersion);
        }
        while (s_pendingTemplateLoads.TryDequeue(out _)) { }
        s_treeFileSeen.Clear();
        s_failedTreeTemplates.Clear();
        s_treeTemplateKeys.Clear();
        lock (s_gpuTreeTemplateParts)
            s_gpuTreeTemplateParts.Clear();
        PlanetGrassTextureCache.Clear();
    }

    bool PlayPerfLimited => SceneService.PlayMode && !VegetationStressTest;
#if XBOX_UWP
    // Dev Mode reboots when the first planet frames decode 8×2k biomes + warm 50k placements + fauna FBX.
    bool ConsoleTight => true;
#else
    bool ConsoleTight => false;
#endif

    public override void Awake() => EnsureInitialized();

    public override void PostDeserialize() => EnsureInitialized();

    public override void OnEnable()
    {
        EnsureInitialized();
        HonorFreshWorld();
        if (AutoUseSavedPlacementsWhenPresent && _assetPlacements.Count > 0)
            UsePlanetAssetPlacements = true;
        if (AutoSpawn && UsePlanetAssetPlacements && _assetPlacements.Count > 0)
            WarmSpawnAfterDeferredImport();
        PlanetWholePlanetForest.EnsureBaked(_terrain, this);
        EnsurePrebuiltWholePlanetTrees();
    }

    public override void Start()
    {
        EnsureInitialized();
        HonorFreshWorld();
        if (AutoUseSavedPlacementsWhenPresent && _assetPlacements.Count > 0)
            UsePlanetAssetPlacements = true;
        PruneSubmergedAssetPlacements();
        if (UsePlanetAssetPlacements && _assetPlacements.Count > 0 && AutoSpawn)
            WarmSpawnAfterDeferredImport();
        PlanetWholePlanetForest.EnsureBaked(_terrain, this);
        EnsurePrebuiltWholePlanetTrees();
    }

    /// <summary>
    /// A menu-created world must not reuse the template's baked forest.
    /// Procedural streaming then follows the new seed.
    /// </summary>
    void HonorFreshWorld()
    {
        if (_honoredFreshWorld) return;
        var terrain = _terrain ?? GetComponent<PlanetTerrain>();
        if (terrain == null || !terrain.FreshWorldLaunch) return;
        _terrain = terrain;
        _honoredFreshWorld = true;
        _assetPlacements.Clear();
        UsePlanetAssetPlacements = false;
        AutoSpawn = true;
        RebuildAssetPlacementAccel();
    }

    void EnsureInitialized()
    {
        _terrain ??= GetComponent<PlanetTerrain>();
        if (_vegProfiles.Count == 0)
        {
            try { _vegProfiles = VegetationProfileLibrary.LoadAll(); }
            catch (Exception ex)
            {
                // Creating the profiles folder throws in a read-only package. Without this
                // catch, every frame retries, logs, and never reaches the texture upload.
                Log.Warning("[PlanetVegetation] Profiles unavailable: " + ex.Message);
                _vegProfiles = new Dictionary<string, VegetationProfile>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Default"] = new VegetationProfile { Id = "Default" }
                };
            }
        }
        s_vegetationCellsPerFaceEdge = ResolveVegetationCellsPerFaceEdge();
        if (!s_activeSystems.Contains(this))
            s_activeSystems.Add(this);
        EnsureRuntimeRoot();
        if (!_queuedProfileTemplates)
        {
#if XBOX_UWP
            // FBX imports during the ground-texture decode are what froze the first seconds.
            if (!SceneRenderer.BiomeTexturesStreaming)
#endif
            {
                QueueProfileTemplateLoads();
                _queuedProfileTemplates = true;
            }
        }
        PlanetGrassTextureCache.EnsureCatalog();
    }

    /// <summary>
    /// Scene View has no play-mode behavior tick - call each render frame with the active camera position.
    /// </summary>
    public static void TickAllStreaming(SN.Vector3 cameraPos, float deltaSeconds)
    {
        if (SceneService.EditorRevealPending)
            return;
        for (int i = 0; i < s_activeSystems.Count; i++)
        {
            var sys = s_activeSystems[i];
            if (sys == null || !sys.IsActiveAndEnabled || !sys.AutoSpawn)
                continue;
            sys.TickStreaming(cameraPos, deltaSeconds);
        }
    }

    public void TickStreaming(SN.Vector3 cameraPos, float deltaSeconds)
    {
        if (!AutoSpawn) return;
        // The game view and the scene view both call this. A far orbit camera
        // must not wipe the forest the player camera just planted.
        if (SceneService.PlayMode)
        {
            var play = ResolveCameraPosition();
            if ((cameraPos - play).LengthSquared() > 80f * 80f)
                cameraPos = play;
        }
        EnsureInitialized();
        HonorFreshWorld();
        if (_terrain == null || _terrain.gameObject == null || _terrain.Config == null) return;

        if (_assetPlacements.Count == 0)
            TryPullDeferredPlanetVegetation();

        bool waitingForPlanetFile = _terrain.AsyncVegetationHydrationPending;
        bool usingAssets = UsePlanetAssetPlacements && _assetPlacements.Count > 0;

        // Avoid double-ticking on the exact same Play Mode frame, while still advancing
        // smoothly in Scene View when Game View is paused (Time.frameCount frozen).
        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        double wallElapsedSec = _lastStreamWallTicks == 0
            ? 1.0 / 60.0
            : (nowTicks - _lastStreamWallTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
        int frame = Time.frameCount;
        bool sameFrame = frame == _lastStreamFrame && wallElapsedSec < 0.010;
        bool surfaceMoved = QuadNode.VisibleEpoch != _vegSurfaceEpoch;
        // The render tick follows the LOD update in the same frame as Update. Run the
        // ground drop so grass follows that mesh, but do not plant the carpet a second time.
        if (sameFrame && !surfaceMoved)
            return;
        _lastStreamFrame = frame;
        _lastStreamWallTicks = nowTicks;
        if (sameFrame)
        {
            _streamTick++;
            NoteSurfaceEpoch(cameraPos);
            return;
        }
        _streamTick++;

        float dt = Math.Max(0f, deltaSeconds);
        if (dt <= 1e-6f)
            dt = (float)Math.Clamp(wallElapsedSec, 1.0 / 120.0, 0.1);
        _lastStreamDt = dt;

        PlanetWholePlanetForest.EnsureBaked(_terrain, this);
        EnsurePrebuiltWholePlanetTrees();

        RefreshClearZones(dt, Math.Max(1.7f, ResolveGpuGrassHeight(1f) * 0.38f));
        NoteSurfaceEpoch(cameraPos);
        // Carpet must run every frame. The asset-stream interval (0.10s+)
        // is what made walking grass trickle in.
        TickLocalGpuGrassCarpet(cameraPos, dt);

        // In Scene View (editor mode), moving the camera must NOT create/spawn or destroy trees
        // on the fly: Tier 1 and Tier 2 trees are already pre-built once from BiomeMap at start,
        // and only frustum/distance culled during rendering. A planet too large for that build
        // has no other trees, so there they follow the Scene View camera too.
        bool treesFollowCamera = TreesFollowCamera;
        if (!SceneService.PlayMode)
        {
            if (treesFollowCamera)
            {
                TickLocalTrees(cameraPos, dt);
                ReseatQueuedTrees(16);
            }
            return;
        }

#if XBOX_UWP
        // Trees, coral, and placed models are the imports that stacked on the
        // ground-texture decode. Grass cards stay; the models wait one beat.
        if (SceneRenderer.BiomeTexturesStreaming)
            return;
#endif
        if (UseGpuInstancedTrees && !treesFollowCamera && (_prebuiltTreesReady || _prebuildTreeSteps != null))
        {
            var camLocalT = _terrain.WorldToLocal(cameraPos);
            if (camLocalT.LengthSquared() > 1e-6f)
            {
                float radiusT = Math.Max(1f, _terrain.Config.EffectiveWorldRadius);
                UpdatePooledTreeColliders(SN.Vector3.Normalize(camLocalT), radiusT);
            }
        }
        else
        {
            TickLocalTrees(cameraPos, dt);
        }
        ReseatQueuedTrees(ConsoleTight ? 4 : 16);
        ReseatQueuedAssets();
        TickUnderwaterCoral(cameraPos, dt);

        _updateAccum += dt;
        float minInterval = Math.Max(0.10f, UpdateIntervalSeconds);
        if (_updateAccum < minInterval)
            return;
        _updateAccum = 0f;

        if (!usingAssets && (waitingForPlanetFile || UsePlanetAssetPlacements))
            return;
        if (!usingAssets && _terrain.ChunkManager == null)
            return;

        bool streamUsingAssets = usingAssets;
        int liveCount = streamUsingAssets ? _assetActive.Count : ActiveVegetationInstances;
        int maxStreamActive = ResolveActiveGrassCap() + ResolveActiveTreeCap();
        bool streamSaturated = streamUsingAssets && liveCount >= maxStreamActive;
        // Console must keep despawning behind the player; a 35 m gate left the
        // whole walked trail resident until the freeze.
        float moveThreshSq = ConsoleTight
            ? 6f * 6f
            : PlayPerfLimited ? 35f * 35f : VegRefreshMoveThresholdSq;
        if (!float.IsNaN(_lastVegCamPos.X) && liveCount > 0 && streamSaturated
            && SN.Vector3.DistanceSquared(cameraPos, _lastVegCamPos) < moveThreshSq)
        {
            return;
        }
        _lastVegCamPos = cameraPos;

        if (streamUsingAssets)
        {
            SpawnFromAssetPlacements(clearExisting: false, cameraOverride: cameraPos);
            DropProceduralLeafGroups();
        }
        else
        {
            RefreshVegetation(playTimeBudgetMs: 2.0);
        }

        if (!SceneService.PlayMode && (LastSpawnedThisUpdate > 0 || LastDespawnedThisUpdate > 0))
            SceneService.NotifyChanged();
    }

    public override void Update()
    {
        if (_terrain?.Config is { CameraIsFarFromPlanet: true } && _leafEntries.Count == 0 && _assetActive.Count == 0)
            return;
        TickStreaming(ResolveCameraPosition(), Math.Max(0f, (float)Time.deltaTime));
    }

    /// <summary>
    /// Remove live grass/trees whose seat sits inside a dig/build brush so they
    /// do not float over excavated crust. Streaming will refill dry land later.
    /// </summary>
    public void NotifySurfaceEdit(SN.Vector3 worldCenter, float worldRadius)
    {
        EnsureInitialized();
        if (_terrain?.Config == null) return;
        var local = _terrain.WorldToLocal(worldCenter);
        float len = local.Length();
        if (len < 1e-5f) return;
        var hitDir = local / len;

        float planetR = Math.Max(1f, len);
        float brushLocal = _terrain.WorldToLocalLength(Math.Max(0.75f, worldRadius));
        // Expand past brush so patch footprints / tall blades over the rim clear too.
        float clearR = brushLocal + Math.Max(2.5f, planetR * 0.004f);
        float ang = Math.Clamp(clearR / planetR, 0.002f, 0.45f);
        float minDot = MathF.Cos(ang);

        _carpetStale.Clear();
        foreach (var kv in _carpetDirs)
        {
            if (SN.Vector3.Dot(kv.Value, hitDir) >= minDot)
                _carpetStale.Add(kv.Key);
        }
        for (int i = 0; i < _carpetStale.Count; i++)
            RemoveCarpetPatch(_carpetStale[i]);
        // Dig/build changed the crust here; let those cells be re-tested.
        _carpetRejected.Clear();
        UnsettleCarpetBands();
        _treeSettled = false;

        _carpetStale.Clear();
        foreach (var kv in _carpetTreeDirs)
        {
            if (SN.Vector3.Dot(kv.Value, hitDir) >= minDot)
                _carpetStale.Add(kv.Key);
        }
        for (int i = 0; i < _carpetStale.Count; i++)
            RemoveLocalCarpetTree(_carpetStale[i]);

        // Clear Tier 2 whole-planet canopies in the excavated cone immediately.
        PlanetWholePlanetForest.RemoveInCone(_terrain, hitDir, minDot);

        _staleAssetIndices.Clear();
        foreach (var kv in _assetActive)
        {
            var e = kv.Value;
            var dir = e.SurfaceDir.LengthSquared() > 1e-8f
                ? SN.Vector3.Normalize(e.SurfaceDir)
                : SN.Vector3.UnitY;
            if (SN.Vector3.Dot(dir, hitDir) < minDot)
                continue;
            _staleAssetIndices.Add(kv.Key);
        }
        for (int i = 0; i < _staleAssetIndices.Count; i++)
        {
            int idx = _staleAssetIndices[i];
            if (!_assetActive.TryGetValue(idx, out var old))
                continue;
            if (old.IsGrass)
                PlanetGpuGrass.RemovePatch(this, old.GpuGrassToken != 0 ? old.GpuGrassToken : idx);
            else
                ReleaseSpawned(old.GameObject);
            _assetActive.Remove(idx);
        }

        // Also drop procedural leaf instances planted in the brush cone.
        foreach (var group in _leafEntries.Values)
        {
            for (int i = group.Count - 1; i >= 0; i--)
            {
                var e = group[i];
                var dir = e.SurfaceDir.LengthSquared() > 1e-8f
                    ? SN.Vector3.Normalize(e.SurfaceDir)
                    : SN.Vector3.UnitY;
                if (SN.Vector3.Dot(dir, hitDir) < minDot)
                    continue;
                if (e.IsGrass && e.GpuGrassToken != 0)
                    PlanetGpuGrass.RemovePatch(this, e.GpuGrassToken);
                ForgetScatterRock(e);
                ReleaseSpawned(e.GameObject);
                group.RemoveAt(i);
            }
        }
    }

    public override void OnDestroy()
    {
        s_activeSystems.Remove(this);
        ClearLocalCarpetTrees();
        ClearCarpetBookkeeping();
        PlanetGpuGrass.ClearOwner(this);
        PlanetGpuTrees.ClearOwner(this);
        PlanetWholePlanetForest.ClearPlanet(_terrain);
        GetComponent<PlanetScatterRenderer>()?.ClearInstances();
        foreach (var group in _leafEntries.Values)
            for (int i = 0; i < group.Count; i++)
                ReleaseSpawned(group[i].GameObject);
        _leafEntries.Clear();
        _runtimeRoot?.RemoveFromParent();
        _runtimeRoot = null;
        _gpuGrassMarker = null;
    }

    public void ApplyWeather(float wetness, float snowCoverage, float windMultiplier, float rainIntensity = 0f, float cloudiness = 0f)
    {
        _wetness = Math.Clamp(wetness, 0f, 1f);
        _snow = Math.Clamp(snowCoverage, 0f, 1f);
        _rain = Math.Clamp(rainIntensity, 0f, 1f);
        _cloudiness = Math.Clamp(cloudiness, 0f, 1f);
        _windMultiplier = Math.Max(0f, windMultiplier);
    }

    public void GetGpuGrassEnvironment(
        out float wetness,
        out float snow,
        out float rain,
        out float cloudiness,
        out float windMul,
        out float sunIntensity,
        out float atmoAmbient)
    {
        // Prefer the live weather snapshot so cover still works if ApplyWeather
        // missed a frame / pointed at a stale vegetation reference.
        wetness = Math.Max(_wetness, BiomeWeatherRuntime.Wetness);
        snow = Math.Max(_snow, BiomeWeatherRuntime.EffectiveSnowCover);
        rain = _rain;
        cloudiness = Math.Max(_cloudiness, 0f);
        windMul = _windMultiplier;
        var atmo = _terrain?.Atmosphere;
        // Follow day/night exactly - do not floor into "always dusk" values.
        sunIntensity = Math.Clamp(atmo?.SunIntensity ?? 1f, 0.02f, 2f);
        atmoAmbient = Math.Clamp(atmo?.Ambient ?? 0.18f, 0.02f, 1f);
    }

    public static bool TryGetActiveFoliageEnvironment(
        out float wetness,
        out float snow,
        out float rain,
        out float cloudiness,
        out float windMul,
        out float sunIntensity,
        out float atmoAmbient)
    {
        for (int i = 0; i < s_activeSystems.Count; i++)
        {
            var sys = s_activeSystems[i];
            if (sys == null || !sys.IsActiveAndEnabled)
                continue;
            sys.GetGpuGrassEnvironment(
                out wetness, out snow, out rain, out cloudiness,
                out windMul, out sunIntensity, out atmoAmbient);
            return true;
        }

        wetness = BiomeWeatherRuntime.Wetness;
        snow = BiomeWeatherRuntime.EffectiveSnowCover;
        rain = 0f;
        cloudiness = 0f;
        windMul = 1f;
        sunIntensity = 1f;
        atmoAmbient = 0.18f;
        return snow > 0.02f || wetness > 0.02f;
    }

    public PlanetVegetationAssetData ExportAssetData()
    {
        var center = GetWorldCenter();
        var placements = new List<PlanetVegetationPlacement>();
        foreach (var group in _leafEntries.Values)
        {
            for (int i = 0; i < group.Count; i++)
            {
                var e = group[i];
                var go = e.GameObject;

                // Placement "position" on the sphere is encoded as a unit direction from the planet pivot
                // (same convention as SampleSurfaceRadius / SpawnVegetationFromPlacement). Refresh from the
                // live transform so editor moves persist.
                var surfaceDir = e.SurfaceDir;
                float yawDeg = e.YawDeg;
                float scaleOut = Math.Max(0.01f, e.BaseScale);
                if (go != null)
                {
                    float dx = (float)go.Transform.Position.X - center.X;
                    float dy = (float)go.Transform.Position.Y - center.Y;
                    float dz = (float)go.Transform.Position.Z - center.Z;
                    surfaceDir = SafeNormalize(new SN.Vector3(dx, dy, dz), surfaceDir);
                    yawDeg = (float)go.Transform.Rotation.Y;
                    var s = go.Transform.Scale;
                    scaleOut = Math.Max(0.01f, (float)Math.Max(Math.Max(s.X, s.Y), s.Z));
                }

                // Imported FBX/OBJ trees usually store ModelPath on child MeshFilters only; resolve the hierarchy.
                string modelPath = ResolveVegetationModelPathForAsset(go, e.IsGrass);
                if (string.IsNullOrWhiteSpace(modelPath))
                    modelPath = e.ModelPath ?? "";

                string texturePath = e.IsGrass ? ResolveVegetationTexturePathForAsset(go) : (e.TexturePath ?? "");
                if (string.IsNullOrWhiteSpace(texturePath))
                    texturePath = e.TexturePath ?? "";

                string prefabPath = go != null && !string.IsNullOrWhiteSpace(go.PrefabPath)
                    ? go.PrefabPath!
                    : e.PrefabPath ?? "";

                placements.Add(new PlanetVegetationPlacement
                {
                    IsGrass = e.IsGrass,
                    BiomeName = e.BiomeName ?? "",
                    PrefabPath = PlanetAssetIO.NormalizeAssetReference(prefabPath),
                    ModelPath = PlanetAssetIO.NormalizeAssetReference(modelPath),
                    TexturePath = PlanetAssetIO.NormalizeAssetReference(texturePath),
                    DirX = surfaceDir.X,
                    DirY = surfaceDir.Y,
                    DirZ = surfaceDir.Z,
                    Scale = scaleOut,
                    YawDeg = yawDeg
                });
            }
        }
        if (placements.Count == 0 && _assetPlacements.Count > 0)
            placements.AddRange(_assetPlacements);
        if (UsePlanetAssetPlacements && _assetPlacements.Count > placements.Count)
        {
            placements.Clear();
            placements.AddRange(_assetPlacements);
        }
        return new PlanetVegetationAssetData
        {
            UseStoredPlacements = UsePlanetAssetPlacements,
            Placements = placements.ToArray()
        };
    }

    public void ImportAssetData(PlanetVegetationAssetData? data)
    {
        _assetPlacements.Clear();
        if (data?.Placements != null)
            _assetPlacements.AddRange(data.Placements.Where(p => p != null));
        for (int i = 0; i < _assetPlacements.Count; i++)
        {
            var p = _assetPlacements[i];
            p.PrefabPath = PlanetAssetIO.NormalizeAssetReference(p.PrefabPath);
            p.ModelPath = PlanetAssetIO.NormalizeAssetReference(p.ModelPath);
            p.TexturePath = PlanetAssetIO.NormalizeAssetReference(p.TexturePath);
        }
        _prunedWetPlacements = false;
        RebuildAssetPlacementAccel();
        QueuePlacementTemplateLoads();
        bool hasPlacements = _assetPlacements.Count > 0;
        UsePlanetAssetPlacements = AutoUseSavedPlacementsWhenPresent && hasPlacements;
        if (AutoSpawnWhenUsingSavedPlacements && UsePlanetAssetPlacements && hasPlacements)
            AutoSpawn = true;

        EnsureInitialized();
        // Drop disk snapshot only once memory matches an intentional import result.
        if (_assetPlacements.Count > 0)
            _terrain?.ReleaseVegetationDiskSnapshotAfterImport();
        else if (data != null && data.Placements != null && data.Placements.Length == 0)
            _terrain?.ReleaseVegetationDiskSnapshotAfterImport();

        if (AutoSpawn && UsePlanetAssetPlacements && _assetPlacements.Count > 0)
            WarmSpawnAfterDeferredImport();
    }

    void TryPullDeferredPlanetVegetation()
    {
        _terrain ??= GetComponent<PlanetTerrain>();
        _terrain?.TryApplyPendingOrDeferredVegetation(this);
    }

    /// <summary>
    /// Manual editor/runtime trigger to populate vegetation immediately.
    /// Useful for Scene View workflows when AutoSpawn is off.
    /// </summary>
    public void SpawnNow(bool clearExisting = false)
    {
        if (_terrain == null)
            _terrain = GetComponent<PlanetTerrain>();
        if (_terrain == null || _terrain.ChunkManager == null || _terrain.gameObject == null || _terrain.Config == null)
            return;

        if (_vegProfiles.Count == 0)
            _vegProfiles = VegetationProfileLibrary.LoadAll();

        if (clearExisting)
        {
            _felledAssets.Clear();
            _felledCarpet.Clear();
            _felledDirs.Clear();
            foreach (var group in _leafEntries.Values)
                for (int i = 0; i < group.Count; i++)
                    ReleaseSpawned(group[i].GameObject);
            _leafEntries.Clear();
            ClearLocalCarpetTrees();
            ClearCarpetBookkeeping();
            PlanetGpuGrass.ClearOwner(this);
            foreach (var kv in _assetActive)
            {
                if (!kv.Value.IsGrass)
                    ReleaseSpawned(kv.Value.GameObject);
            }
            ClearAssetActive();
            _assetPlacements.Clear();
            _prunedWetPlacements = false;
            RebuildAssetPlacementAccel();
            LastDespawnedThisUpdate = 0;
        }

        bool spawned = false;
        _manualSpawnPass = true;
        try
        {
            if (UsePlanetAssetPlacements && _assetPlacements.Count > 0 && !clearExisting)
            {
                PruneSubmergedAssetPlacements();
                int? warmBudget = _manualSpawnPass
                    ? Math.Clamp(Math.Max(MaxActiveAssetGrassPatches, 64), 64, 128)
                    : null;
                SpawnFromAssetPlacements(clearExisting: false, warmBudget);
            }
            else
            {
                if (UsePlanetAssetPlacements)
                {
                    _assetPlacements.Clear();
                    RebuildAssetPlacementAccel();
                }
                PopulateStoredPlacementsFromGrid();
                RefreshVegetation();
            }
            spawned = true;
        }
        finally
        {
            _manualSpawnPass = false;
        }
        if (spawned && (ActiveVegetationInstances > 0 || (UsePlanetAssetPlacements && _assetPlacements.Count > 0)))
        {
            _terrain?.SavePlanetAsset();
        }
        else if (spawned)
        {
            Log.Info("[PlanetVegetationSystem] Spawn completed with 0 instances; skipping .planet vegetation overwrite.");
        }
    }

    void RefreshVegetation(double playTimeBudgetMs = 0.0)
    {
        LastSpawnedThisUpdate = 0;
        LastDespawnedThisUpdate = 0;
        long budgetTicks = playTimeBudgetMs > 0.0
            ? (long)(playTimeBudgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0)
            : 0;
        long budgetStart = budgetTicks > 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        bool OverBudget()
            => budgetTicks > 0
               && (System.Diagnostics.Stopwatch.GetTimestamp() - budgetStart) >= budgetTicks;

        var cfg = _terrain!.Config!;
        var leaves = _terrain.ChunkManager!.GetRenderableLeaves();
        if (leaves.Count == 0 && _manualSpawnPass)
        {
            // Manual spawn should still work before chunk meshes finish generating.
            for (int f = 0; f < _terrain.ChunkManager.Faces.Length; f++)
                leaves.AddRange(_terrain.ChunkManager.Faces[f].GetLeafNodes());
        }
        if (leaves.Count == 0) return;

        var planetW = GetPlanetWorldMatrix();
        var center = GetWorldCenter();
        var camPos = ResolveCameraPosition();
        float worldRadius = Math.Max(1f, cfg.EffectiveWorldRadius);
        float spawnDist = PlayPerfLimited
            ? Math.Max(320f, worldRadius * 0.35f)
            : worldRadius * Math.Max(0.5f, ActiveDistanceMultiplier);
        float spawnDistSq = spawnDist * spawnDist;
        float cullDistSq = spawnDistSq * VegetationCullDistanceHysteresis * VegetationCullDistanceHysteresis;

        leaves.Sort((a, b) =>
        {
            var aw = LocalSpherePointToWorld(planetW, a.WorldCentre(worldRadius));
            var bw = LocalSpherePointToWorld(planetW, b.WorldCentre(worldRadius));
            return SN.Vector3.DistanceSquared(camPos, aw).CompareTo(SN.Vector3.DistanceSquared(camPos, bw));
        });

        bool fullPopulate = _manualSpawnPass && FullBiomePopulate;
        int spawnTickCap = ResolveSpawnTickCap(fullPopulate);

        // Map each terrain leaf to a stable face/UV cell (not LOD-specific) so split/merge does not despawn plants.
        var cellBestLeaf = new Dictionary<string, (QuadNode leaf, int lod)>(StringComparer.Ordinal);
        var cellDistSq = new Dictionary<string, float>(StringComparer.Ordinal);
        for (int i = 0; i < leaves.Count; i++)
        {
            var leaf = leaves[i];
            var leafCenter = LocalSpherePointToWorld(planetW, leaf.WorldCentre(worldRadius));
            float d2 = SN.Vector3.DistanceSquared(camPos, leafCenter);
            if (!fullPopulate && d2 > spawnDistSq)
                continue;

            string cellKey = BuildStableVegetationCellKey(leaf);
            if (!cellBestLeaf.TryGetValue(cellKey, out var prev) || leaf.LodLevel > prev.lod)
                cellBestLeaf[cellKey] = (leaf, leaf.LodLevel);
            if (!cellDistSq.TryGetValue(cellKey, out var bestD2) || d2 < bestD2)
                cellDistSq[cellKey] = d2;
        }

        int maxCells = fullPopulate
            ? cellBestLeaf.Count
            : Math.Max(64, MaxTrackedLeaves);
        var activeCells = cellBestLeaf.Keys
            .OrderBy(k => cellDistSq.TryGetValue(k, out var d) ? d : float.MaxValue)
            .Take(maxCells)
            .ToList();

        for (int i = 0; i < activeCells.Count; i++)
        {
            if (OverBudget()) break;
            if (!fullPopulate && LastSpawnedThisUpdate >= spawnTickCap)
                break;

            string cellKey = activeCells[i];
            if (!cellBestLeaf.TryGetValue(cellKey, out var picked))
                continue;
            EnsureLeafEntries(picked.leaf, cellKey);
            // Always drive vitality/regrowth from authored VegetationRegrowthRate/DecayRate
            // (weather wetness/snow modulate harshness via ApplyWeather).
            UpdateLeafVitality(cellKey);
            if (!fullPopulate && LastSpawnedThisUpdate >= spawnTickCap)
                break;
        }

        if (CullVegetationWhenLeafNotActive)
        {
            _staleLeafKeys.Clear();
            foreach (var k in _leafEntries.Keys)
            {
                if (string.Equals(k, "asset", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TryParseStableVegetationCellKey(k, out int face, out int iu, out int iv))
                {
                    var dir = StableCellCenterDirection(face, iu, iv);
                    var wp = LocalSpherePointToWorld(planetW, dir * worldRadius);
                    if (SN.Vector3.DistanceSquared(camPos, wp) <= cullDistSq)
                        continue;
                }
                _staleLeafKeys.Add(k);
            }
            for (int i = 0; i < _staleLeafKeys.Count && LastDespawnedThisUpdate < ResolveDespawnCap(); i++)
                DespawnLeaf(_staleLeafKeys[i]);
        }
    }

    int ResolveSpawnTickCap(bool fullPopulate)
    {
        if (fullPopulate || _manualSpawnPass)
            return Math.Max(16, _terrain?.Config?.MaxVegetationSpawnsPerUpdate ?? 16);
        int configCap = Math.Max(1, _terrain?.Config?.MaxVegetationSpawnsPerUpdate ?? 4);
        if (PlayPerfLimited)
        {
            if (VegetationStressTest)
                return configCap;
            return Math.Clamp(configCap, 8, 24);
        }
        if (VegetationStressTest)
            return configCap;
        return Math.Min(6, configCap);
    }

    int ResolveDespawnCap()
    {
        if (ConsoleTight)
            return 24;
        return PlayPerfLimited ? PlayMaxDespawnsPerRefresh : MaxDespawnsPerRefresh;
    }

    int ResolveActiveTreeCap()
    {
        int configured = Math.Max(8, MaxActiveAssetTrees);
        if (ConsoleTight)
            return Math.Clamp(configured, 24, 48);
        if (!PlayPerfLimited)
            return configured;
        return Math.Clamp(configured, 24, 96);
    }

    int ResolveActiveGrassCap()
    {
        int configured = Math.Max(4, MaxActiveAssetGrassPatches);
        if (ConsoleTight)
            return Math.Clamp(configured, 40, 96);
        if (!PlayPerfLimited)
            return Math.Min(configured, 1024);
        return Math.Clamp(configured, 96, 280);
    }

    float ResolveAssetActivationDistance(float worldRadius)
    {
        // Chord along the crust from the camera's surface projection.
        // Play used to clamp this to 180-340 m, which missed every stored
        // Earth placement (nearest is ~540 m from the default spawn).
        float r = Math.Max(1f, worldRadius);
        float configured = r * Math.Max(0.25f, AssetPlacementActivationDistanceMultiplier);
        return Math.Min(configured, r * 0.65f);
    }

    void SpawnFromAssetPlacements(bool clearExisting, int? budgetOverride = null, SN.Vector3? cameraOverride = null)
    {
        if (_terrain?.Config == null) return;
        if (clearExisting)
        {
            _felledAssets.Clear();
            _felledCarpet.Clear();
            _felledDirs.Clear();
            foreach (var group in _leafEntries.Values)
                for (int i = 0; i < group.Count; i++)
                    ReleaseSpawned(group[i].GameObject);
            _leafEntries.Clear();
            ClearLocalCarpetTrees();
            ClearCarpetBookkeeping();
            PlanetGpuGrass.ClearOwner(this);
            foreach (var kv in _assetActive)
            {
                if (!kv.Value.IsGrass)
                    ReleaseSpawned(kv.Value.GameObject);
            }
            ClearAssetActive();
        }

        LastSpawnedThisUpdate = 0;
        LastDespawnedThisUpdate = 0;
        int budget = ConsoleTight
            ? Math.Clamp(budgetOverride ?? 4, 1, 6)
            : _manualSpawnPass
                ? Math.Clamp(budgetOverride ?? 16, 8, 32)
                : Math.Clamp(budgetOverride ?? 16, 8, 20);
        const string key = "asset";
        if (!_leafEntries.TryGetValue(key, out var entries))
        {
            entries = new List<Entry>();
            _leafEntries[key] = entries;
        }

        float worldRadius = Math.Max(1f, _terrain.Config.EffectiveWorldRadius);
        float maxDist = ResolveAssetActivationDistance(worldRadius);
        float maxDistSq = maxDist * maxDist;
        var camPos = cameraOverride ?? ResolveCameraPosition();
        int grassCapWanted = ResolveActiveGrassCap();
        int treeCapWanted = ResolveActiveTreeCap();

        if (!TryUseCachedNearest(camPos, grassCapWanted, treeCapWanted))
        {
            CollectNearestPlacementIndices(
                isGrass: true,
                maxCount: grassCapWanted,
                maxDistSq: maxDistSq,
                cameraPos: camPos,
                _nearestGrass);
            CollectNearestPlacementIndices(
                isGrass: false,
                maxCount: treeCapWanted,
                maxDistSq: maxDistSq,
                cameraPos: camPos,
                _nearestTrees);
            CacheNearest(camPos, grassCapWanted, treeCapWanted);
        }

        int texN = Math.Min(_nearestGrass.Count, 12);
        for (int i = 0; i < texN; i++)
        {
            int gi = _nearestGrass[i];
            if ((uint)gi >= (uint)_assetPlacements.Count) continue;
            PlanetGrassTextureCache.Request(ResolveGrassTexturePath(_assetPlacements[gi]));
        }

        _wantedAssetSet.Clear();
        for (int i = 0; i < _nearestGrass.Count; i++)
            _wantedAssetSet.Add(_nearestGrass[i]);
        for (int i = 0; i < _nearestTrees.Count; i++)
            _wantedAssetSet.Add(_nearestTrees[i]);

        _staleAssetIndices.Clear();
        var camLocal = _terrain.WorldToLocal(camPos);
        var camDir = camLocal.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(camLocal) : SN.Vector3.UnitY;
        float despawnM = maxDist * 1.45f;
        foreach (var kv in _assetActive)
        {
            if (_wantedAssetSet.Contains(kv.Key))
                continue;
            var dir = kv.Value.SurfaceDir.LengthSquared() > 1e-8f
                ? SN.Vector3.Normalize(kv.Value.SurfaceDir)
                : SN.Vector3.UnitY;
            float awayM = (dir - camDir).Length() * worldRadius;
            if (awayM < despawnM)
                continue;
            _staleAssetIndices.Add(kv.Key);
        }
        int despawnCap = ResolveDespawnCap();
        for (int i = 0; i < _staleAssetIndices.Count && LastDespawnedThisUpdate < despawnCap; i++)
        {
            int idx = _staleAssetIndices[i];
            if (_assetActive.TryGetValue(idx, out var old))
            {
                if (old.IsGrass)
                    PlanetGpuGrass.RemovePatch(this, idx);
            else
                ReleaseSpawned(old.GameObject);
            _assetActive.Remove(idx);
            LastDespawnedThisUpdate++;
            }
        }

        _assetSpawnOrder.Clear();
        _assetSpawnOrder.AddRange(_nearestTrees);
        _assetSpawnOrder.AddRange(_nearestGrass);

        int grassCap = grassCapWanted;
        int treeCap = treeCapWanted;
        int activeGrass = 0;
        int activeTrees = 0;
        foreach (var kv in _assetActive)
        {
            if (kv.Value.IsGrass) activeGrass++;
            else activeTrees++;
        }

        int attempts = 0;
        int attemptCap = budget * 3 + 8;
        int treeSpawnsThisTick = 0;
        long spawnStart = System.Diagnostics.Stopwatch.GetTimestamp();
        long spawnBudgetTicks = (long)((ConsoleTight ? 1.5 : 4.0) * System.Diagnostics.Stopwatch.Frequency / 1000.0);
        foreach (var idx in _assetSpawnOrder)
        {
            if (budget <= 0 || attempts >= attemptCap) break;
            if (System.Diagnostics.Stopwatch.GetTimestamp() - spawnStart >= spawnBudgetTicks)
                break;
            if (_assetActive.ContainsKey(idx) || _felledAssets.Contains(idx)) continue;
            if (idx < 0 || idx >= _assetPlacements.Count) continue;
            attempts++;
            var p = _assetPlacements[idx];
            _deferSpawnForTemplate = false;
            if (p.IsGrass)
            {
                if (activeGrass >= grassCap) continue;
                if (!TryRegisterCheapGpuGrass(p, idx))
                    continue;
                activeGrass++;
                LastSpawnedThisUpdate++;
                budget--;
                continue;
            }
            if (activeTrees >= treeCap)
                continue;
            if (ConsoleTight && treeSpawnsThisTick >= 1)
                continue;
            if (!ConsoleTight && PlayPerfLimited && treeSpawnsThisTick >= 8)
                continue;
            if (InsideClearZone(SafeNormalize(new SN.Vector3(p.DirX, p.DirY, p.DirZ), SN.Vector3.UnitY)))
                continue;
            var go = SpawnVegetationFromPlacement(p, idx);
            if (_deferSpawnForTemplate)
                continue;
            if (go == null || go.Parent == null) continue;
            var entry = new Entry
            {
                GameObject = go,
                Biome = ResolveBiomeByName(p.BiomeName) ?? _terrain.OceanBiome,
                BiomeName = p.BiomeName ?? "",
                IsGrass = false,
                BaseScale = Math.Max(0.01f, p.Scale),
                Vitality = 1f,
                SurfaceDir = SafeNormalize(new SN.Vector3(p.DirX, p.DirY, p.DirZ), SN.Vector3.UnitY),
                YawDeg = p.YawDeg,
                PrefabPath = p.PrefabPath ?? "",
                ModelPath = p.ModelPath ?? "",
                TexturePath = p.TexturePath ?? "",
            };
            _assetActive[idx] = entry;
            RememberTreeGround(idx, entry.SurfaceDir, _assetTreeShellR);
            activeTrees++;
            treeSpawnsThisTick++;
            LastSpawnedThisUpdate++;
            budget--;
        }

        entries.Clear();
        entries.AddRange(_assetActive.Values);
    }

    /// <summary>
    /// After async <see cref="PlanetVegetationSceneLoader"/> import, applies a one-shot spawn budget so
    /// grass (which was easy to starve with <see cref="MaxAssetSpawnsPerUpdate"/>) appears with trees.
    /// </summary>
    public void WarmSpawnAfterDeferredImport()
    {
        if (_terrain == null)
            _terrain = GetComponent<PlanetTerrain>();
        if (!UsePlanetAssetPlacements || _assetPlacements.Count == 0 || _terrain?.Config == null)
            return;
        // Skip entirely during the first ~3s on console — hydrate/OnEnable warm spawn
        // was stacking with biome decode and rebooting Dev Mode before SwapBuffers.
        if (ConsoleTight && Time.frameCount < 90)
            return;
        EnsureInitialized();
        int budget = ConsoleTight ? 2 : 8;
        SpawnFromAssetPlacements(clearExisting: false, budgetOverride: budget);
    }

    void RebuildAssetPlacementAccel()
    {
        _assetDirs.Clear();
        _grassPlacementIdx.Clear();
        _treePlacementIdx.Clear();
        _grassBuckets.Clear();
        _treeBuckets.Clear();
        if (_assetPlacements.Count > _assetDirs.Capacity)
            _assetDirs.Capacity = _assetPlacements.Count;
        for (int i = 0; i < _assetPlacements.Count; i++)
            RegisterAssetPlacementAt(i);
        _cachedNearestCamDir = new SN.Vector3(float.NaN, float.NaN, float.NaN);
    }

    void RegisterAssetPlacementAt(int i)
    {
        var p = _assetPlacements[i];
        var dir = SafeNormalize(new SN.Vector3(p.DirX, p.DirY, p.DirZ), SN.Vector3.UnitY);
        if (i < _assetDirs.Count)
            _assetDirs[i] = dir;
        else
            _assetDirs.Add(dir);
        int bucket = PackDirBucket(dir);
        if (p.IsGrass)
        {
            _grassPlacementIdx.Add(i);
            AddToBucket(_grassBuckets, bucket, i);
        }
        else if (PlacementHasUsableTreeAsset(p, i))
        {
            _treePlacementIdx.Add(i);
            AddToBucket(_treeBuckets, bucket, i);
        }
    }

    static void AddToBucket(Dictionary<int, List<int>> buckets, int key, int index)
    {
        if (!buckets.TryGetValue(key, out var list))
        {
            list = new List<int>(8);
            buckets[key] = list;
        }
        list.Add(index);
    }

    const int DirBucketRes = 36;

    static int PackDirBucket(SN.Vector3 dir)
    {
        int x = Math.Clamp((int)((dir.X + 1f) * 0.5f * DirBucketRes), 0, DirBucketRes - 1);
        int y = Math.Clamp((int)((dir.Y + 1f) * 0.5f * DirBucketRes), 0, DirBucketRes - 1);
        int z = Math.Clamp((int)((dir.Z + 1f) * 0.5f * DirBucketRes), 0, DirBucketRes - 1);
        return (x * DirBucketRes + y) * DirBucketRes + z;
    }

    static void UnpackDirBucket(int key, out int x, out int y, out int z)
    {
        z = key % DirBucketRes;
        key /= DirBucketRes;
        y = key % DirBucketRes;
        x = key / DirBucketRes;
    }

    void DropProceduralLeafGroups()
    {
        if (_leafEntries.Count <= 1)
            return;
        _staleLeafKeys.Clear();
        foreach (var k in _leafEntries.Keys)
        {
            if (!string.Equals(k, "asset", StringComparison.Ordinal))
                _staleLeafKeys.Add(k);
        }
        for (int i = 0; i < _staleLeafKeys.Count; i++)
            DespawnLeaf(_staleLeafKeys[i]);
    }

    bool TryUseCachedNearest(SN.Vector3 cameraPos, int grassCap, int treeCap)
    {
        if (grassCap != _cachedNearestGrassCap || treeCap != _cachedNearestTreeCap)
            return false;
        if (_terrain == null || float.IsNaN(_cachedNearestCamDir.X))
            return false;
        var camLocal = _terrain.WorldToLocal(cameraPos);
        var camDir = camLocal.LengthSquared() < 1e-8f ? SN.Vector3.UnitY : SN.Vector3.Normalize(camLocal);
        return SN.Vector3.Dot(camDir, _cachedNearestCamDir) >= 0.997f;
    }

    void CacheNearest(SN.Vector3 cameraPos, int grassCap, int treeCap)
    {
        if (_terrain == null) return;
        var camLocal = _terrain.WorldToLocal(cameraPos);
        _cachedNearestCamDir = camLocal.LengthSquared() < 1e-8f ? SN.Vector3.UnitY : SN.Vector3.Normalize(camLocal);
        _cachedNearestGrassCap = grassCap;
        _cachedNearestTreeCap = treeCap;
    }

    bool TryRegisterCheapGpuGrass(PlanetVegetationPlacement p, int token)
    {
        if (_terrain?.Config == null) return false;
        var dir = SafeNormalize(new SN.Vector3(p.DirX, p.DirY, p.DirZ), SN.Vector3.UnitY);
        if (InsideClearZone(dir))
            return false;
        var center = ResolveGrassSeatLocal(dir);
        float localH = ResolveGpuGrassHeight(p.Scale);
        float localPatch = Math.Max(1.7f, ResolveGpuGrassHeight(1f) * 0.45f);
        int blades = Math.Clamp(GrassBladesPerPatch, 8, 12);
        string tex = ResolveGrassTexturePath(p);
        int placed = PlanetGpuGrass.RegisterPatch(this, token, center, dir, localH, p.YawDeg, localPatch, blades, tex);
        if (placed <= 0) return false;

        _assetActive[token] = new Entry
        {
            GameObject = EnsureGpuGrassMarker(),
            Biome = ResolveBiomeByName(p.BiomeName) ?? _terrain.OceanBiome,
            BiomeName = p.BiomeName ?? "",
            IsGrass = true,
            BaseScale = Math.Max(0.01f, p.Scale),
            Vitality = 1f,
            SurfaceDir = dir,
            YawDeg = p.YawDeg,
            PrefabPath = "",
            ModelPath = p.ModelPath ?? "",
            TexturePath = p.TexturePath ?? "",
            GpuGrassToken = token,
            SeatRadius = center.Length(),
        };
        return true;
    }

    GameObject EnsureGpuGrassMarker()
    {
        if (_gpuGrassMarker != null && _gpuGrassMarker.Parent != null)
            return _gpuGrassMarker;
        _gpuGrassMarker = new GameObject("GpuGrassBatch");
        AttachSpawnedInstance(_gpuGrassMarker);
        return _gpuGrassMarker;
    }

    SN.Vector3 ResolveGrassSeatLocal(SN.Vector3 dir)
    {
        if (TryPrepareCarpetClump(dir, out var center, out _))
            return center;
        dir = SafeNormalize(dir, SN.Vector3.UnitY);
        var local = _terrain!.SampleRenderedCrustLocal(dir);
        if (local.LengthSquared() < 1f)
            local = _terrain.SampleLocalCrustPoint(dir);
        if (local.LengthSquared() < 1f)
            local = dir * Math.Max(1f, _terrain.Config?.EffectiveWorldRadius ?? 1000f);
        float embed = _terrain.WorldToLocalLength(0.04f);
        return local - dir * embed;
    }

    /// <summary>
    /// Seats a GPU clump on the visible carved crust and rejects coastal cliff walls.
    /// Heightfield-only seats float in an arc over shore cuts; radial blades then
    /// stick out into the valley.
    /// </summary>
    bool TryPrepareCarpetClump(SN.Vector3 dir, out SN.Vector3 center, out SN.Vector3 upLocal, out SN.Vector3 surfaceNormal)
    {
        center = default;
        upLocal = SN.Vector3.UnitY;
        surfaceNormal = SN.Vector3.UnitY;
        if (_terrain?.Config == null)
            return false;
        dir = SafeNormalize(dir, SN.Vector3.UnitY);

        // The cubemap crust is what the chunk mesh is built from and costs one bilerp.
        // The carved crust and water table run river noise, so only chunks that
        // generated a water patch pay for them.
        bool baked = _terrain.HasBakedStandSurface;
        float crust = CarpetCrust(dir);
        if (crust < 1f)
            return false;

        PlanetWaterSurfaceSample water = default;
        bool wet = false;
        if (_terrain.EnableWater)
        {
            if (crust < _terrain.Config.SeaLevel - 0.25f)
                return false;
            wet = !baked || _terrain.HasWaterChunkAt(dir);
            if (wet)
            {
                if (baked)
                    crust = _terrain.SampleLocalCrustRadius(dir);
                water = _terrain.SampleWaterSurface(dir);
                if (water.Mask >= 0.22f && water.Kind != PlanetWaterKind.Lava && crust < water.Radius - 0.35f)
                    return false;
                if (crust < _terrain.Config.SeaLevel - 0.25f)
                    return false;
            }
        }

        float seatR = ResolveCarpetSeatRadius(dir, crust);
        var seat = dir * seatR;
        if (wet && water.Mask >= 0.18f && water.Kind != PlanetWaterKind.Lava && seatR < water.Radius - 0.25f)
            return false;

        // Slope from the same (visible-mesh) surface the seat uses. Mixing analytical
        // neighbours with a rendered centre gave wrong tilts on hills.
        CarpetTangentBasis(dir, out var t, out var b);
        float eps = Math.Max(2.4f, crust * 0.0024f);
        float step = eps / Math.Max(crust, 1f);
        var dT = SafeNormalize(dir + t * step, dir);
        var dB = SafeNormalize(dir + b * step, dir);
        float rT = ResolveCarpetSeatRadius(dT, crust);
        float rB = ResolveCarpetSeatRadius(dB, crust);
        var p0 = seat;
        var pT = dT * rT;
        var pB = dB * rB;
        var n = SN.Vector3.Cross(pT - p0, pB - p0);
        if (n.LengthSquared() < 1e-10f)
            n = dir;
        else
            n = SN.Vector3.Normalize(n);
        if (SN.Vector3.Dot(n, dir) < 0f)
            n = -n;

        float align = SN.Vector3.Dot(n, dir);
        if (align < 0.56f)
            return false;

        surfaceNormal = n;
        // Sink a little more on slopes: blade roots below the surface read as
        // grass, roots above it read as floating.
        float embed = _terrain.WorldToLocalLength(0.05f + (1f - align) * 0.45f);
        center = seat - dir * embed;
        float follow = Math.Clamp(0.58f + (1f - align) * 0.75f, 0.58f, 0.96f);
        upLocal = SafeNormalize(SN.Vector3.Lerp(dir, n, follow), dir);
        return true;
    }

    bool TryPrepareCarpetClump(SN.Vector3 dir, out SN.Vector3 center, out SN.Vector3 upLocal)
        => TryPrepareCarpetClump(dir, out center, out upLocal, out _);

    /// <summary>Patch footprint shrinks on slopes so edge blades stay near the surface plane.</summary>
    static float SlopePatchRadius(float patchR, SN.Vector3 dir, SN.Vector3 surfaceNormal)
    {
        float align = Math.Clamp(SN.Vector3.Dot(dir, surfaceNormal), 0f, 1f);
        return patchR * Math.Clamp(align * align, 0.45f, 1f);
    }

    /// <summary>Radius the grass sits at: the visible chunk mesh when it exists and is sane, else the heightfield.</summary>
    float ResolveCarpetSeatRadius(SN.Vector3 dir, out float crust)
    {
        crust = CarpetCrust(dir);
        return ResolveCarpetSeatRadius(dir, crust);
    }

    /// <summary>Planet-local crust from the baked cubemap (plus digs); live crust before the bake lands.</summary>
    float CarpetCrust(SN.Vector3 dir)
    {
        if (_terrain!.HasBakedStandSurface)
            return _terrain.WorldToLocalLength(_terrain.SampleEditedCubemapWorldRadius(dir));
        return _terrain.SampleLocalCrustRadius(dir);
    }

    float ResolveCarpetSeatRadius(SN.Vector3 dir, float crust)
    {
        float rendR = _terrain!.SampleRenderedCrustLocal(dir).Length();
        if (rendR <= 1f)
            return crust;
        // Sit on the mesh that is drawn. A 64 m cap left the clump on the cubemap
        // while the last LOD refine moved the hill, which is the floating grass.
        float limit = Math.Max(_terrain.WorldToLocalLength(400f), crust * 0.45f);
        if (crust <= 1f || MathF.Abs(rendR - crust) <= limit)
            return rendR;
        return crust;
    }

    float ResolveGpuGrassHeight(float scale)
    {
        // GrassBaseHeight and the placement scale set the height. A 4.5 m floor used to
        // override both, so lowering grass in the scene or the .planet did nothing.
        float worldH = Math.Clamp(GrassBaseHeight, 0.25f, 7.2f) * Math.Clamp(scale, 0.4f, 2.5f);
        return Math.Max(_terrain!.WorldToLocalLength(worldH), 0.2f);
    }

    string ResolveGrassTexturePath(PlanetVegetationPlacement? p)
    {
        if (p != null)
        {
            if (IsImageAssetPath(p.TexturePath))
                return PlanetAssetIO.NormalizeAssetReference(p.TexturePath);
            if (IsImageAssetPath(p.ModelPath))
                return PlanetAssetIO.NormalizeAssetReference(p.ModelPath);
        }
        return PlanetGrassTextureCache.Pick(p == null ? _carpetSeq++ : HashPlacement(p));
    }

    static int HashPlacement(PlanetVegetationPlacement p)
        => HashCode.Combine(p.DirX, p.DirY, p.DirZ, p.TexturePath ?? "", p.ModelPath ?? "");

    // Where a carpet tick's time went, for the rare tick that runs far past its 2 ms
    // budget (one froze play for 35 s with only "StepCarpetBand" on the stack).
    static long s_carpetProfDensity, s_carpetProfPrepare, s_carpetProfRegister, s_carpetProfPick, s_carpetProfReseat, s_carpetProfDrop, s_carpetProfRecycle;
    static int s_carpetProfVisited, s_carpetProfSampled, s_carpetProfPlanted, s_carpetProfLines;
    static string s_carpetProfStage = "";
    const double CarpetProfReportMs = 400.0;

    void TickLocalGpuGrassCarpet(SN.Vector3 cameraPos, float dt)
    {
        long tickStart = System.Diagnostics.Stopwatch.GetTimestamp();
        s_carpetProfDensity = s_carpetProfPrepare = s_carpetProfRegister = s_carpetProfPick = s_carpetProfReseat = s_carpetProfDrop = s_carpetProfRecycle = 0;
        s_carpetProfVisited = s_carpetProfSampled = s_carpetProfPlanted = 0;
        s_carpetProfStage = "start";
        try
        {
            TickLocalGpuGrassCarpetCore(cameraPos, dt);
        }
        finally
        {
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - tickStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (ms >= CarpetProfReportMs && s_carpetProfLines < 12)
            {
                s_carpetProfLines++;
                double k = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                var sb = new System.Text.StringBuilder(320);
                sb.Append($"[PlanetVegetation] carpet tick {ms:0} ms (budget {CarpetFrameBudgetSec * 1000:0} ms) stage={s_carpetProfStage}")
                  .Append($" density={s_carpetProfDensity * k:0}ms prepare={s_carpetProfPrepare * k:0}ms register={s_carpetProfRegister * k:0}ms pick={s_carpetProfPick * k:0}ms")
                  .Append($" reseat={s_carpetProfReseat * k:0}ms drop={s_carpetProfDrop * k:0}ms recycle={s_carpetProfRecycle * k:0}ms")
                  .Append($" visited={s_carpetProfVisited} sampled={s_carpetProfSampled} planted={s_carpetProfPlanted} patches={_carpetDirs.Count} rejected={_carpetRejected.Count}");
                for (int i = 0; i < _carpetBands.Length; i++)
                {
                    var b = _carpetBands[i];
                    sb.Append($" band{b.Id}[ring={b.Ring}/{b.Rings} k={b.K} added={b.Added} cut={(b.Cut ? 1 : 0)} settled={(b.Settled ? 1 : 0)} skip={(b.SkipDone ? 1 : 0)}]");
                }
                Log.Warning(sb.ToString());
            }
        }
    }

    void TickLocalGpuGrassCarpetCore(SN.Vector3 cameraPos, float dt)
    {
        if (_terrain?.Config == null) return;
        PlanetGrassTextureCache.EnsureCarpetMix();
        if (_carpetDirs.Count == 0 && PlanetGrassTextureCache.ReadyMixCount() < 10)
            return;

        var camLocal = _terrain.WorldToLocal(cameraPos);
        if (camLocal.LengthSquared() < 1e-6f) return;
        var camDir = SN.Vector3.Normalize(camLocal);
        float radius = Math.Max(1f, _terrain.Config.EffectiveWorldRadius);
        if (CameraTooHighForCarpet(camLocal, camDir))
        {
            // Orbit / far scene camera: the nadir carpet is invisible from up there
            // and used to leave stale clumps on whatever side the camera last faced.
            ClearCarpetPatches();
            _carpetCamDir = camDir;
            return;
        }
        // Desktop keeps a far hilltop carpet. Console must stay near the player or
        // walking freezes once thousands of patches stay resident.
        float outer = ConsoleTight
            ? Math.Clamp(radius * 0.28f, 180f, 240f)
            : Math.Clamp(radius * 0.40f, 260f, 400f);
        _carpetBands[2].RMax = outer;
        if (ConsoleTight)
        {
            _carpetBands[1].RMax = Math.Min(200f, outer * 0.9f);
            _carpetBands[0].RMax = Math.Min(_carpetBands[0].RMax, 95f);
        }
        var prevDir = float.IsNaN(_carpetCamDir.X) ? camDir : _carpetCamDir;
        var step = camDir - prevDir;
        float stepM = step.Length() * radius;
        // Walking speed, not metres per frame: at 5-8 FPS a walk is under a metre a frame,
        // which used to count as standing still.
        bool moving = stepM > 0.05f && stepM / Math.Max(dt, 1e-3f) > 1.5f;
        if (moving)
            _carpetMoveDir = SN.Vector3.Normalize(step);
        _carpetCamDir = camDir;

        float h = ResolveGpuGrassHeight(1f);
        float patchR = Math.Max(1.7f, h * 0.38f);
        // The sweep visits every patch. Each band keeps a margin of six metres and more
        // past its range, so it only has to run once the player has moved a step.
        int tickNow = _streamTick;
        float sinceDropM = float.IsNaN(_carpetDropDir.X)
            ? float.MaxValue
            : (camDir - _carpetDropDir).Length() * radius;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (sinceDropM >= 1f || tickNow - _carpetDropTick >= 30 || tickNow < _carpetDropTick)
        {
            s_carpetProfStage = "drop";
            DropCarpetOutsideBands(camDir, radius);
            _carpetDropDir = camDir;
            _carpetDropTick = tickNow;
        }
        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        s_carpetProfDrop += t1 - t0;

        // Grass planted on a coarse LOD floats once that chunk becomes a hill. Patches on
        // chunks whose mesh just changed are queued and checked first. The rolling slice
        // behind it covers anything a change did not announce.
        s_carpetProfStage = "reseat";
        ReseatQueuedCarpet(
            checkBudget: ConsoleTight ? 48 : 160,
            fixBudget: ConsoleTight ? 8 : (_reseatNear.Count > 24 ? 48 : 24),
            h);
        ReseatDriftedCarpet(
            checkBudget: ConsoleTight ? (moving ? 8 : 12) : (moving ? 16 : 48),
            fixBudget: ConsoleTight ? 3 : 6,
            h);
        long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
        s_carpetProfReseat += t2 - t1;

        // Modest raise vs empty-looking Xbox carpets; budgets below still bound work.
        int cap = ConsoleTight ? 1800 : (PlayPerfLimited ? 18000 : 22000);
        // Each new patch is a few cubemap/mesh samples; the frame deadline bounds the rest.
        int perTick = ConsoleTight
            ? (moving ? 36 : 22)
            : moving
                ? (PlayPerfLimited ? 360 : 420)
                : (PlayPerfLimited ? 300 : 360);
        // Until the surface cubemap bake lands, every candidate costs ~6 full
        // biome-graph noise evaluations. Trickle instead of freezing the first seconds.
        if (!_terrain.HasBakedStandSurface)
            perTick = Math.Min(perTick, ConsoleTight ? 32 : 120);
        // Bound rejections too: an all-ocean heading is otherwise ~70k water tests in one frame.
        _carpetSamplesLeft = _terrain.HasBakedStandSurface ? perTick * 3 : 160;
        _carpetDeadline = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(System.Diagnostics.Stopwatch.Frequency * (ConsoleTight ? 0.0035 : CarpetFrameBudgetSec));

        // Release grass behind the player only when the camera has actually traveled;
        // triggering RecycleFarCarpet while standing still causes an infinite delete/replant loop at the outer edge.
        int softCap = ConsoleTight ? (int)(cap * 0.8f) : cap - perTick;
        int slack = cap - _carpetDirs.Count;
        float sinceRecycleM = float.IsNaN(_carpetRecycleDir.X)
            ? float.MaxValue
            : (camDir - _carpetRecycleDir).Length() * radius;
        float recycleStepM = ConsoleTight ? 8f : 28f;
        float minKeepM = ConsoleTight ? 90f : 110f;
        if (sinceRecycleM > recycleStepM && (_carpetDirs.Count > softCap || slack < perTick))
        {
            s_carpetProfStage = "recycle";
            long r0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int need = Math.Max(perTick, _carpetDirs.Count - softCap);
            RecycleFarCarpet(camDir, radius, need, minKeepM, outer);
            _carpetRecycleDir = camDir;
            slack = cap - _carpetDirs.Count;
            s_carpetProfRecycle += System.Diagnostics.Stopwatch.GetTimestamp() - r0;
        }

        if (_carpetRejected.Count > MaxCarpetRejected)
        {
            _carpetRejected.Clear();
            UnsettleCarpetBands();
        }
        // Wake settled bands once when the mix first becomes plantable. Bands can settle
        // empty while waiting for cards; without this the carpet stays blank until you move.
        // Do not unsettle on every new decode — that restarts planting and looks like flicker.
        int mixReady = PlanetGrassTextureCache.ReadyMixCount();
        if (_carpetTexStamp < 10 && mixReady >= 10)
        {
            _carpetTexStamp = mixReady;
            UnsettleCarpetBands();
        }
        else if (mixReady > _carpetTexStamp)
            _carpetTexStamp = mixReady;

        if (slack <= 0) return;
        int want = Math.Min(slack, perTick);
        // Near band first: a frame cut short by the deadline still leaves grass at the feet.
        for (int i = 0; i < _carpetBands.Length && want > 0 && _carpetSamplesLeft > 0; i++)
        {
            s_carpetProfStage = "band" + i;
            want -= StepCarpetBand(_carpetBands[i], camDir, radius, h, patchR, want);
        }
        s_carpetProfStage = "done";
    }

    /// <summary>
    /// Continue <paramref name="band"/>'s ring walk around the player, planting unvisited cells.
    /// Returns the number of patches added this frame.
    /// </summary>
    int StepCarpetBand(CarpetBand band, SN.Vector3 camDir, float radius, float height, float basePatchR, int want)
    {
        if (want <= 0)
            return 0;
        if (band.Settled)
        {
            if ((camDir - band.SettledDir).Length() * radius <= band.SettleM)
                return 0;
            band.Settled = false;
        }
        if (float.IsNaN(band.Center.X) || band.Ring > band.Rings
            || (camDir - band.Center).Length() * radius > band.RestartM)
            BeginCarpetBandPass(band, camDir);

        float camDrift = (camDir - band.Center).Length() * radius;
        if (camDrift > band.CamDrift)
            band.CamDrift = camDrift;

        // Probes are denser than the cells so every cell in range is hit at least once.
        float probe = band.Spacing * 0.7f;
        float rMin2 = band.RMin * band.RMin;
        float rMax2 = band.RMax * band.RMax;
        float camMax = band.RMax * 1.05f / radius;
        float camMax2 = camMax * camMax;
        int cells = CarpetCellsPerEdge(radius, band.Spacing);
        float patchR = basePatchR * band.PatchScale;
        var origin = band.Center * radius;
        int added = 0;
        int visited = 0;

        // The region an earlier pass left fully decided, as seen from this pass's centre.
        // A probe's distance from that region's centre D, measured on D's tangent plane the
        // way that pass measured its own range, is R * tan(angle), and
        // tan^2 = (|P|^2 |D|^2 - (P.D)^2) / (P.D)^2 for the probe point P = R C + T px + B py.
        // Both products are polynomials in px and py. They are kept in doubles: the
        // difference is a few metres squared taken from the planet's radius squared.
        // The region is taken in by a cell and a half at each edge: a cell that straddles
        // the edge may have been reached only by a probe that was out of range.
        bool skipDone = band.SkipDone && !float.IsNaN(band.DoneCenter.X);
        float doneLo = 0f, doneHi = 0f, doneArc = 0f;
        double doneLo2 = 0, doneHi2 = 0, dd = 1;
        double pdC = 0, pdT = 0, pdB = 0;
        double ppCC = 0, ppTT = 0, ppBB = 0, ppCT = 0, ppCB = 0, ppTB = 0;
        double radius2 = (double)radius * radius;
        if (skipDone)
        {
            float edge = band.Spacing * 1.5f;
            doneLo = band.DoneLo > 0f ? band.DoneLo + edge : 0f;
            doneHi = band.DoneHi - edge;
            var done = band.DoneCenter;
            float chord = (band.Center - done).Length();
            if (doneHi <= doneLo || chord > 1f)
                skipDone = false;
            else
            {
                doneLo2 = (double)doneLo * doneLo;
                doneHi2 = (double)doneHi * doneHi;
                doneArc = 2f * MathF.Asin(chord * 0.5f);
                dd = Dot64(done, done);
                pdC = radius * Dot64(band.Center, done);
                pdT = Dot64(band.T, done);
                pdB = Dot64(band.B, done);
                ppCC = radius2 * Dot64(band.Center, band.Center);
                ppTT = Dot64(band.T, band.T);
                ppBB = Dot64(band.B, band.B);
                ppCT = 2.0 * radius * Dot64(band.Center, band.T);
                ppCB = 2.0 * radius * Dot64(band.Center, band.B);
                ppTB = 2.0 * Dot64(band.T, band.B);
            }
        }

        for (; band.Ring <= band.Rings; band.Ring++, band.K = 0)
        {
            if (band.Ring * probe > band.RMax)
            {
                band.Ring = band.Rings + 1;
                break;
            }
            // Whole ring inside the hole (mid/far annuli): nothing to plant here.
            if ((band.Ring + 1) * probe * 1.42f < band.RMin)
                continue;
            // Whole ring inside the decided region. Its probes sit between ring * probe and
            // that times root two from this pass's centre, and the two centres are doneArc apart.
            if (skipDone && band.K == 0)
            {
                float farArc = MathF.Atan(band.Ring * probe * 1.4143f / radius) + doneArc;
                float nearArc = MathF.Atan(band.Ring * probe / radius) - doneArc;
                if (farArc < 1.2f && radius * MathF.Tan(farArc) <= doneHi
                    && (doneLo <= 0f || (nearArc > 0f && radius * MathF.Tan(nearArc) >= doneLo)))
                    continue;
            }
            int perim = band.Ring == 0 ? 1 : band.Ring * 8;
            while (band.K < perim)
            {
                if (added >= want)
                    return added;
                if ((++visited & 63) == 0 && CarpetPastDeadline())
                {
                    band.Cut = true;
                    return added;
                }
                RingCell(band.Ring, band.K++, out int ix, out int iy);
                float px = ix * probe;
                float py = iy * probe;
                float d2 = px * px + py * py;
                if (d2 < rMin2 || d2 > rMax2)
                    continue;
                if (skipDone)
                {
                    double pd = pdC + px * pdT + py * pdB;
                    if (pd > 0.0)
                    {
                        double pp = ppCC + px * (px * ppTT + ppCT + py * ppTB) + py * (py * ppBB + ppCB);
                        double fromDone2 = radius2 * (pp * dd - pd * pd) / (pd * pd);
                        if (fromDone2 >= doneLo2 && fromDone2 <= doneHi2)
                            continue;
                    }
                }

                var probeDir = SafeNormalize(origin + band.T * px + band.B * py, band.Center);
                // Cheap hash checks first - the terrain sample below is the expensive part.
                int token = CarpetCellToken(band.Id, probeDir, cells, out int face, out int iu, out int iv);
                if (_carpetDirs.ContainsKey(token) || _carpetRejected.Contains(token))
                    continue;
                var dir = CarpetCellDir(token, face, iu, iv, cells);
                if ((dir - camDir).LengthSquared() > camMax2 || InsideClearZone(dir))
                    continue;

                s_carpetProfVisited++;
                long p0 = System.Diagnostics.Stopwatch.GetTimestamp();
                string? tex = PlanetGrassTextureCache.TryPickReady(token);
                long p1 = System.Diagnostics.Stopwatch.GetTimestamp();
                s_carpetProfPick += p1 - p0;
                if (string.IsNullOrWhiteSpace(tex))
                {
                    // Its card is still decoding: the cell is neither planted nor ruled out.
                    band.Undecided = true;
                    continue;
                }

                if (_carpetSamplesLeft-- <= 0 || CarpetOutOfTime())
                {
                    band.K--;
                    band.Cut = true;
                    return added;
                }
                s_carpetProfSampled++;
                float density = CarpetGrassDensity(dir);
                long p2 = System.Diagnostics.Stopwatch.GetTimestamp();
                s_carpetProfDensity += p2 - p1;
                if (density < 0f)
                {
                    // Chunk mesh not built yet: try again on a later pass.
                    band.Cut = true;
                    band.Undecided = true;
                    continue;
                }
                SN.Vector3 center = default, upLocal = default, surfN = default;
                bool reject = density <= 0.001f || CarpetCellRoll(token) >= density
                    || !TryPrepareCarpetClump(dir, out center, out upLocal, out surfN);
                long p3 = System.Diagnostics.Stopwatch.GetTimestamp();
                s_carpetProfPrepare += p3 - p2;
                if (reject)
                {
                    _carpetRejected.Add(token);
                    continue;
                }

                float yaw = CarpetCellYaw(token);
                float pr = SlopePatchRadius(patchR, dir, surfN);
                int registered = PlanetGpuGrass.RegisterPatch(this, token, center, upLocal, height, yaw, pr, band.Blades, tex, surfN, band.SingleCard);
                s_carpetProfRegister += System.Diagnostics.Stopwatch.GetTimestamp() - p3;
                if (registered <= 0)
                {
                    band.Undecided = true;
                    continue;
                }
                AddCarpetPatch(token, dir, center, yaw, patchR, band.Blades);
                s_carpetProfPlanted++;
                band.Added++;
                added++;
            }
        }

        // Every probe in range was walked by this pass or lies in the region an earlier
        // pass decided, so the whole range around this centre is decided now. The camera
        // must have stayed near the centre: cells are also limited to 1.05 x range from the
        // camera, and past 4% drift that limit starts to leave out cells this pass covers.
        if (!band.Undecided && !band.Tainted && band.CamDrift <= band.RMax * 0.04f)
        {
            band.DoneCenter = band.Center;
            band.DoneLo = band.RMin;
            band.DoneHi = band.RMax;
            // A whole-range walk counts once per place: from the same centre it lands
            // its probes on the same cells again.
            if (!band.SkipDone && band.FullPassesOwed > 0
                && (float.IsNaN(band.FullCenter.X)
                    || (band.Center - band.FullCenter).Length() * radius >= band.Spacing * 0.5f))
            {
                band.FullPassesOwed--;
                band.FullCenter = band.Center;
            }
        }

        // A full pass that found (almost) nothing new: idle until the player moves on.
        if (!band.Cut && band.Added <= 2)
        {
            band.Settled = true;
            band.SettledDir = camDir;
        }
        band.Ring = band.Rings + 1;
        return added;
    }

    /// <summary>Every this many passes the walk visits each probe again, whatever is on record as decided.</summary>
    const int CarpetFullPassEvery = 32;
    /// <summary>Whole-range walks, from different centres, before a band starts skipping what it has decided.</summary>
    const int CarpetFullPassesAfterReset = 2;

    static void BeginCarpetBandPass(CarpetBand band, SN.Vector3 camDir)
    {
        band.Center = camDir;
        CarpetTangentBasis(camDir, out band.T, out band.B);
        float probe = band.Spacing * 0.7f;
        band.Rings = Math.Clamp((int)MathF.Ceiling(band.RMax / probe) + 1, 2, 400);
        band.Ring = 0;
        band.K = 0;
        band.Added = 0;
        band.Cut = false;
        band.Undecided = false;
        band.Tainted = false;
        band.CamDrift = 0f;
        band.SkipDone = !float.IsNaN(band.DoneCenter.X)
            && band.FullPassesOwed <= 0
            && band.SkipPasses < CarpetFullPassEvery;
        band.SkipPasses = band.SkipDone ? band.SkipPasses + 1 : 0;
    }

    void UnsettleCarpetBands()
    {
        for (int i = 0; i < _carpetBands.Length; i++)
        {
            _carpetBands[i].Settled = false;
            ForgetCarpetDone(_carpetBands[i]);
        }
    }

    void ResetCarpetBands()
    {
        for (int i = 0; i < _carpetBands.Length; i++)
        {
            var band = _carpetBands[i];
            band.Settled = false;
            band.Center = new SN.Vector3(float.NaN);
            band.Ring = 0;
            band.K = 0;
            band.Rings = 0;
            ForgetCarpetDone(band);
        }
    }

    /// <summary>Cells in the band may have become plantable again: the next pass walks every probe.</summary>
    static void ForgetCarpetDone(CarpetBand band)
    {
        band.DoneCenter = new SN.Vector3(float.NaN);
        band.FullCenter = new SN.Vector3(float.NaN);
        band.FullPassesOwed = CarpetFullPassesAfterReset;
        // A pass under way may already have skipped or walked past the cells in question.
        band.Tainted = true;
    }

    /// <summary>
    /// A planted cell is about to be removed. If it lies in the range its band has on
    /// record as decided, or in the range of the pass under way, neither can be relied on:
    /// the cell is plantable again and nothing else would walk back to it.
    /// </summary>
    void NoteCarpetCellFreed(int token)
    {
        var band = _carpetBands[Math.Min(CarpetTokenBand(token), _carpetBands.Length - 1)];
        bool haveDone = !float.IsNaN(band.DoneCenter.X);
        bool inPass = !float.IsNaN(band.Center.X) && !band.Tainted;
        if (!haveDone && !inPass)
            return;
        if (_terrain?.Config == null || !_carpetDirs.TryGetValue(token, out var dir))
        {
            ForgetCarpetDone(band);
            return;
        }
        float radius = Math.Max(1f, _terrain.Config.EffectiveWorldRadius);
        // The cell's point is within a cell and a half of any probe that reached it.
        float reach = band.Spacing * 1.5f;
        if (haveDone && WithinCarpetRange(dir, band.DoneCenter, radius, band.DoneLo - reach, band.DoneHi + reach))
            ForgetCarpetDone(band);
        else if (inPass && WithinCarpetRange(dir, band.Center, radius, band.RMin - reach, band.RMax + reach))
            band.Tainted = true;
    }

    /// <summary>Is <paramref name="dir"/> between <paramref name="lo"/> and <paramref name="hi"/> metres from <paramref name="center"/>, measured on the tangent plane at the centre?</summary>
    static bool WithinCarpetRange(SN.Vector3 dir, SN.Vector3 center, float radius, float lo, float hi)
    {
        double along = Dot64(dir, center);
        if (along <= 0.0)
            return false;
        double along2 = along * along;
        double dist2 = (double)radius * radius * (Dot64(dir, dir) * Dot64(center, center) - along2) / along2;
        if (dist2 > (double)hi * hi)
            return false;
        return lo <= 0f || dist2 >= (double)lo * lo;
    }

    static double Dot64(SN.Vector3 a, SN.Vector3 b)
        => (double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z;

    /// <summary>Each band keeps only its own distance range; the neighbouring band plants the rest.</summary>
    void DropCarpetOutsideBands(SN.Vector3 camDir, float radius)
    {
        for (int i = 0; i < _bandKeepLo2.Length; i++)
        {
            var band = _carpetBands[Math.Min(i, _carpetBands.Length - 1)];
            float lo = band.RMin > 0f ? Math.Max(0f, band.RMin * 0.8f - 2f) / radius : 0f;
            float hi = (band.RMax * 1.15f + 6f) / radius;
            _bandKeepLo2[i] = lo * lo;
            _bandKeepHi2[i] = hi * hi;
        }
        _carpetStale.Clear();
        foreach (var kv in _carpetDirs)
        {
            int b = CarpetTokenBand(kv.Key);
            float d2 = (camDir - kv.Value).LengthSquared();
            if (d2 > _bandKeepHi2[b] || d2 < _bandKeepLo2[b])
                _carpetStale.Add(kv.Key);
        }
        for (int i = 0; i < _carpetStale.Count; i++)
            RemoveCarpetPatch(_carpetStale[i]);
    }

    /// <summary>Cells per cube-face edge for a planet-fixed grid of roughly <paramref name="spacing"/> metres.</summary>
    static int CarpetCellsPerEdge(float radius, float spacing)
        => Math.Clamp((int)MathF.Round(radius * (MathF.PI * 0.5f) / Math.Max(0.5f, spacing)), 8, 4095);

    /// <summary>
    /// Token of the planet-fixed cell containing <paramref name="dir"/>. Uses the exact inverse of
    /// the terrain's face warp so cells are near-equal area (central projection crowds the corners).
    /// </summary>
    static int CarpetCellToken(int band, SN.Vector3 dir, int cells, out int face, out int iu, out int iv)
    {
        var (f, u, v) = CubeSphereMath.SphereToCubeExact(dir);
        face = f;
        iu = Math.Clamp((int)(u * cells), 0, cells - 1);
        iv = Math.Clamp((int)(v * cells), 0, cells - 1);
        return unchecked((int)0xC0000000) | ((band & 3) << 27) | ((face & 7) << 24) | (iu << 12) | iv;
    }

    static int CarpetTokenBand(int token) => (token >> 27) & 3;

    /// <summary>Jittered, deterministic position inside a cell.</summary>
    static SN.Vector3 CarpetCellDir(int token, int face, int iu, int iv, int cells)
    {
        uint h = CellHash((uint)token);
        float ju = 0.15f + 0.7f * ((h & 0xFFFF) * (1f / 65536f));
        float jv = 0.15f + 0.7f * ((h >> 16) * (1f / 65536f));
        float inv = 1f / cells;
        return CubeSphereMath.FaceUVToDirection(face, (iu + ju) * inv, (iv + jv) * inv);
    }

    static float CarpetCellRoll(int token) => (CellHash((uint)token ^ 0x68E31DA4u) & 0xFFFFFF) * (1f / 16777216f);

    static float CarpetCellYaw(int token) => (CellHash((uint)token ^ 0xB5297A4Du) & 0xFFFF) * (360f / 65536f);

    static uint CellHash(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }

    /// <summary>
    /// Grass coverage 0..1 at <paramref name="dir"/> from the biome blend the visible chunk was
    /// shaded with (biome Vegetation Density). -1 while that chunk has no mesh yet.
    /// </summary>
    float CarpetGrassDensity(SN.Vector3 dir)
    {
        if (!_terrain!.TrySampleSurfaceBiomeBlend(dir, out var idx, out var wt))
            return -1f;
        var table = GrassDensityTable();
        float sum = 0f;
        float dens = 0f;
        AccumulateDensity(table, idx.X, wt.X, ref sum, ref dens);
        AccumulateDensity(table, idx.Y, wt.Y, ref sum, ref dens);
        AccumulateDensity(table, idx.Z, wt.Z, ref sum, ref dens);
        AccumulateDensity(table, idx.W, wt.W, ref sum, ref dens);
        float d = sum > 1e-4f ? Math.Clamp(dens / sum, 0f, 1f) : 0f;
        if (d > 0.001f && _terrain.Config?.Clearings is { Length: > 0 })
        {
            float clear = PlanetSurfaceUtility.SampleClearingMask(_terrain.Config, dir, _terrain.BiomeMap, out bool keepGrass);
            if (clear > 0.01f && !keepGrass)
                d *= 1f - clear;
        }
        if (d > 0.001f && _terrain.Config?.LandmarkPois is { Length: > 0 })
            d *= 1f - PlanetSurfaceUtility.SampleLandmarkFootprint(_terrain.Config, dir);
        return d;
    }

    /// <summary>
    /// Tree coverage 0..1 at <paramref name="dir"/> from the biome blend (biome Tree Density).
    /// Returns 0 when TreeDensity is 0 (no trees spawned).
    /// </summary>
    float CarpetTreeDensity(SN.Vector3 dir)
    {
        float d;
        var table = TreeDensityTable();
        if (_terrain!.TrySampleSurfaceBiomeBlend(dir, out var idx, out var wt))
        {
            float sum = 0f;
            float dens = 0f;
            AccumulateDensity(table, idx.X, wt.X, ref sum, ref dens);
            AccumulateDensity(table, idx.Y, wt.Y, ref sum, ref dens);
            AccumulateDensity(table, idx.Z, wt.Z, ref sum, ref dens);
            AccumulateDensity(table, idx.W, wt.W, ref sum, ref dens);
            d = sum > 1e-4f ? Math.Clamp(dens / sum, 0f, 1f) : 0f;
        }
        else
        {
            var b = SampleBiomeAtDir(dir);
            d = b != null ? Math.Clamp(b.TreeDensity, 0f, 1f) : 0f;
        }
        if (d > 0.001f && _terrain.Config?.Clearings is { Length: > 0 })
        {
            float clear = PlanetSurfaceUtility.SampleClearingMask(_terrain.Config, dir, _terrain.BiomeMap, out _);
            if (clear > 0.01f)
                d *= 1f - clear;
        }
        if (d > 0.001f && _terrain.Config?.LandmarkPois is { Length: > 0 })
            d *= 1f - PlanetSurfaceUtility.SampleLandmarkFootprint(_terrain.Config, dir);
        return d;
    }

    static void AccumulateDensity(float[] table, float index, float weight, ref float sum, ref float dens)
    {
        if (weight <= 1e-3f)
            return;
        int i = (int)MathF.Round(index);
        dens += weight * ((uint)i < (uint)table.Length ? table[i] : 0f);
        sum += weight;
    }

    static ulong ComputeGrassDensityHash(BiomeDefinition[]? biomes)
    {
        ulong h = 14695981039346656037UL;
        if (biomes == null) return h;
        for (int i = 0; i < biomes.Length; i++)
        {
            var b = biomes[i];
            if (b == null) continue;
            h = (h ^ b.BiomeIndex) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(b.VegetationDensity)) * 1099511628211UL;
        }
        return h;
    }

    static ulong ComputeTreeDensityHash(BiomeDefinition[]? biomes)
    {
        ulong h = 14695981039346656037UL;
        if (biomes == null) return h;
        for (int i = 0; i < biomes.Length; i++)
        {
            var b = biomes[i];
            if (b == null) continue;
            h = (h ^ b.BiomeIndex) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(b.TreeDensity)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(b.TreeMinScale)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(b.TreeMaxScale)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(b.TreeMaxSlope)) * 1099511628211UL;
        }
        return h;
    }

    /// <summary>Vegetation Density per <see cref="BiomeDefinition.BiomeIndex"/>; strictly 0 when a biome sets 0.</summary>
    float[] GrassDensityTable()
    {
        var biomes = _terrain?.Config?.Biomes;
        ulong hash = ComputeGrassDensityHash(biomes);
        if (ReferenceEquals(biomes, _grassDensitySource) && _grassDensityByBiome.Length > 0 && hash == _grassDensityHash)
            return _grassDensityByBiome;
        _grassDensitySource = biomes;
        _grassDensityHash = hash;
        var table = new float[256];
        Array.Fill(table, 0f);
        if (biomes != null)
        {
            for (int i = 0; i < biomes.Length; i++)
            {
                var b = biomes[i];
                if (b != null)
                    table[b.BiomeIndex] = Math.Max(0f, b.VegetationDensity);
            }
        }
        _grassDensityByBiome = table;
        return table;
    }

    /// <summary>Tree Density per <see cref="BiomeDefinition.BiomeIndex"/>; strictly 0 when a biome sets 0.</summary>
    float[] TreeDensityTable()
    {
        var biomes = _terrain?.Config?.Biomes;
        ulong hash = ComputeTreeDensityHash(biomes);
        if (ReferenceEquals(biomes, _treeDensitySource) && _treeDensityByBiome.Length > 0 && hash == _treeDensityHash)
            return _treeDensityByBiome;
        _treeDensitySource = biomes;
        _treeDensityHash = hash;
        var table = new float[256];
        Array.Fill(table, 0f);
        if (biomes != null)
        {
            for (int i = 0; i < biomes.Length; i++)
            {
                var b = biomes[i];
                if (b != null)
                    table[b.BiomeIndex] = Math.Max(0f, b.TreeDensity);
            }
        }
        _treeDensityByBiome = table;
        return table;
    }

    /// <summary>
    /// Rebuild the clear-zone list when zones change (and once a second, for moved props),
    /// then drop grass and trees already standing inside them.
    /// </summary>
    void RefreshClearZones(float dt, float marginLocal)
    {
        _clearZoneRefreshSec -= dt;
        bool landmarkPads = _terrain?.Config?.LandmarkPois is { Length: > 0 };
        var zones = VegetationClearZone.Active;
        if (_clearZoneVersion == VegetationClearZone.Version && (_clearZoneRefreshSec > 0f || (zones.Count == 0 && !landmarkPads)))
            return;
        _clearZoneVersion = VegetationClearZone.Version;
        _clearZoneRefreshSec = 1f;
        int before = ClearZoneSignature();
        _clearZones.Clear();
        if (_terrain == null)
            return;
        for (int i = 0; i < zones.Count; i++)
        {
            var z = zones[i];
            if (z == null || !z.IsActiveAndEnabled || !IsAttachedToScene(z.gameObject))
                continue;
            var local = _terrain.WorldToLocal(z.WorldCenter);
            float len = local.Length();
            if (len < 1e-3f)
                continue;
            float ang = (_terrain.WorldToLocalLength(z.Radius) + marginLocal) / len;
            _clearZones.Add((local / len, MathF.Cos(Math.Clamp(ang, 0f, 0.5f))));
        }
        // A zone that moved, shrank or went away leaves cells the carpet skipped while it
        // was there. They are plantable now, so no band may treat its range as decided.
        if (ClearZoneSignature() != before)
        {
            for (int i = 0; i < _carpetBands.Length; i++)
                ForgetCarpetDone(_carpetBands[i]);
        }
        if (_clearZones.Count > 0 || _terrain?.Config?.LandmarkPois is { Length: > 0 })
            ClearVegetationInZones();
    }

    int ClearZoneSignature()
    {
        var hash = new HashCode();
        hash.Add(_clearZones.Count);
        for (int i = 0; i < _clearZones.Count; i++)
        {
            hash.Add(_clearZones[i].Dir);
            hash.Add(_clearZones[i].MinDot);
        }
        return hash.ToHashCode();
    }

    static bool IsAttachedToScene(GameObject? go)
    {
        if (go == null)
            return false;
        var root = go;
        while (root.Parent != null)
            root = root.Parent;
        foreach (var r in SceneService.Root)
        {
            if (ReferenceEquals(r, root))
                return true;
        }
        return false;
    }

    bool InsideClearZone(SN.Vector3 dir)
    {
        for (int i = 0; i < _clearZones.Count; i++)
        {
            if (SN.Vector3.Dot(dir, _clearZones[i].Dir) >= _clearZones[i].MinDot)
                return true;
        }
        if (_terrain?.Config?.LandmarkPois is { Length: > 0 }
            && PlanetSurfaceUtility.SampleLandmarkFootprint(_terrain.Config, dir) > 0.2f)
            return true;
        return false;
    }

    void ClearVegetationInZones()
    {
        _carpetStale.Clear();
        foreach (var kv in _carpetDirs)
        {
            if (InsideClearZone(kv.Value))
                _carpetStale.Add(kv.Key);
        }
        for (int i = 0; i < _carpetStale.Count; i++)
            RemoveCarpetPatch(_carpetStale[i]);

        _carpetStale.Clear();
        foreach (var kv in _carpetTreeDirs)
        {
            if (InsideClearZone(kv.Value))
                _carpetStale.Add(kv.Key);
        }
        for (int i = 0; i < _carpetStale.Count; i++)
            RemoveLocalCarpetTree(_carpetStale[i]);

        _staleAssetIndices.Clear();
        foreach (var kv in _assetActive)
        {
            var e = kv.Value;
            if (e.SurfaceDir.LengthSquared() > 1e-8f && InsideClearZone(SN.Vector3.Normalize(e.SurfaceDir)))
                _staleAssetIndices.Add(kv.Key);
        }
        for (int i = 0; i < _staleAssetIndices.Count; i++)
        {
            int idx = _staleAssetIndices[i];
            if (!_assetActive.Remove(idx, out var old))
                continue;
            if (old.IsGrass)
                PlanetGpuGrass.RemovePatch(this, old.GpuGrassToken != 0 ? old.GpuGrassToken : idx);
            else
                ReleaseSpawned(old.GameObject);
        }
    }

    /// <summary>Time-only deadline check for walks that mostly skip already-planted cells.</summary>
    bool CarpetPastDeadline()
    {
        if (System.Diagnostics.Stopwatch.GetTimestamp() <= _carpetDeadline)
            return false;
        _carpetSamplesLeft = 0;
        return true;
    }

    /// <summary>
    /// Checked every few samples. Out of time also zeroes the sample budget so the
    /// walk is treated as cut short and the carpet does not mark itself settled.
    /// </summary>
    bool CarpetOutOfTime()
    {
        if ((_carpetSamplesLeft & 7) != 0)
            return false;
        if (System.Diagnostics.Stopwatch.GetTimestamp() <= _carpetDeadline)
            return false;
        _carpetSamplesLeft = 0;
        return true;
    }

    void AddCarpetPatch(int token, SN.Vector3 dir, SN.Vector3 centerLocal, float yaw, float patchR, int blades)
    {
        _carpetDirs[token] = dir;
        _carpetSeatR[token] = new CarpetSeat(centerLocal.Length(), yaw, patchR, blades);
    }

    void RemoveCarpetPatch(int token)
    {
        NoteCarpetCellFreed(token);
        PlanetGpuGrass.RemovePatch(this, token);
        _carpetDirs.Remove(token);
        _carpetSeatR.Remove(token);
    }

    const float CarpetMaxCameraAltitudeM = 700f;

    bool CameraTooHighForCarpet(SN.Vector3 camLocal, SN.Vector3 camDir)
    {
        if (_terrain == null) return true;
        float crustUnderCam = CarpetCrust(camDir);
        float altLocal = camLocal.Length() - MathF.Max(1f, crustUnderCam);
        bool high = altLocal > _terrain.WorldToLocalLength(CarpetMaxCameraAltitudeM);
        int tick = _streamTick;
        if (tick != _highCamTick)
        {
            _highCamTick = tick;
            if (high)
                _highCamSeconds += Math.Max(_lastStreamDt, 1f / 60f);
            else
                _highCamSeconds = 0f;
        }
        // One bad camera sample used to delete every tree, then the next tick planted them again.
        // Note: this only gates the near-surface carpet/local trees; Tier 2 whole-planet canopies stay active.
        return _highCamSeconds > 0.45f;
    }

    /// <summary>Remove only the carpet's GPU patches (asset-placement patches belong to the stream).</summary>
    void ClearCarpetPatches()
    {
        if (_carpetDirs.Count == 0)
            return;
        foreach (var token in _carpetDirs.Keys)
            PlanetGpuGrass.RemovePatch(this, token);
        ClearCarpetBookkeeping();
    }

    void ClearCarpetBookkeeping()
    {
        _carpetDirs.Clear();
        _carpetSeatR.Clear();
        _carpetRejected.Clear();
        _reseatNear.Clear();
        _reseatFar.Clear();
        _reseatQueued.Clear();
        ResetCarpetBands();
        _treeSettled = false;
    }

    /// <summary>Forget every live saved-placement instance, with what was remembered about its ground.</summary>
    void ClearAssetActive()
    {
        _assetActive.Clear();
        _assetTreeShellR.Clear();
        _reseatAssets.Clear();
        _reseatAssetsQueued.Clear();
    }

    /// <summary>
    /// Re-check a slice of planted patches against the current mesh. Drifted ones are
    /// re-registered in place (same token, dir, yaw) so grass snaps down/up without
    /// visibly relocating; only patches that are no longer valid land are removed.
    /// </summary>
    void ReseatDriftedCarpet(int checkBudget, int fixBudget, float height)
    {
        int n = _carpetDirs.Count;
        if (n == 0 || checkBudget <= 0 || _terrain == null)
            return;
        // Before the bake lands every sample is full live noise — not worth it.
        if (!_terrain.HasBakedStandSurface)
            return;
        float tol = CarpetSeatTolerance();

        _carpetDrifted.Clear();
        if (_carpetReseatCursor >= n)
            _carpetReseatCursor = 0;
        int start = _carpetReseatCursor;
        int end = Math.Min(n, start + checkBudget);
        int i = 0;
        foreach (var kv in _carpetDirs)
        {
            if (i >= end) break;
            if (i++ < start) continue;
            if (!_carpetSeatR.TryGetValue(kv.Key, out var seat))
                continue;
            float expect = ResolveCarpetSeatRadius(kv.Value, out _);
            if (expect <= 1f)
                continue;
            if (MathF.Abs(expect - seat.R) > tol)
                _carpetDrifted.Add(kv.Key);
        }
        _carpetReseatCursor = end >= n ? 0 : end;

        int fixes = Math.Min(fixBudget, _carpetDrifted.Count);
        for (int k = 0; k < fixes; k++)
        {
            int token = _carpetDrifted[k];
            if (_carpetDirs.TryGetValue(token, out var dir) && _carpetSeatR.TryGetValue(token, out var seat))
                ReseatCarpetPatch(token, dir, seat, height);
        }
    }

    /// <summary>Only real LOD-swap drift (~half a metre+), not bilinear stand-grid noise.</summary>
    float CarpetSeatTolerance() => Math.Max(0.5f, _terrain!.WorldToLocalLength(0.45f));

    /// <summary>Register the patch again where the ground is now. A patch that is no longer valid land is removed.</summary>
    void ReseatCarpetPatch(int token, SN.Vector3 dir, CarpetSeat seat, float height)
    {
        string? tex = PlanetGrassTextureCache.TryPickReady(token);
        bool singleCard = _carpetBands[Math.Min(CarpetTokenBand(token), _carpetBands.Length - 1)].SingleCard;
        if (string.IsNullOrWhiteSpace(tex))
        {
            RemoveCarpetPatch(token);
            return;
        }

        // The shell that is on screen. TryPrepare can refuse a steep refine and used to
        // leave the clump at the height it was planted, which is the float.
        dir = SafeNormalize(dir, SN.Vector3.UnitY);
        float shell = _terrain?.ChunkManager?.SampleVisibleLocalRadius(dir) ?? 0f;
        bool prepared = TryPrepareCarpetClump(dir, out var center, out var upLocal, out var surfN);
        if (shell > 1f)
            center = dir * shell - dir * (_terrain!.WorldToLocalLength(0.04f));
        else if (!prepared)
        {
            RemoveCarpetPatch(token);
            return;
        }
        if (!prepared)
        {
            upLocal = dir;
            surfN = dir;
        }

        if (PlanetGpuGrass.RegisterPatch(this, token, center, upLocal, height, seat.Yaw,
                SlopePatchRadius(seat.PatchR, dir, surfN), seat.Blades, tex, surfN, singleCard) <= 0)
        {
            RemoveCarpetPatch(token);
            return;
        }
        _carpetSeatR[token] = seat with { R = center.Length() };
    }

    // ── Following the ground when a chunk's mesh changes ──
    //
    // The chunk manager records which patch of which cube face was rebuilt, split or
    // merged. Only the grass and trees standing on those patches are looked at again,
    // a budgeted few per frame. Walking over the whole carpet to find them, every
    // frame the terrain was still streaming, cost more than planting it.

    /// <summary>Cells per cube-face edge in <see cref="_changedCells"/>: one bit per cell, a row per ulong.</summary>
    const int ChangeGrid = 64;
    readonly ulong[] _changedCells = new ulong[6 * ChangeGrid];
    readonly List<QuadNode.VisibleChange> _surfaceChanges = new();
    /// <summary>Carpet tokens waiting for a seat check. Near band first, it is the grass at the player's feet.</summary>
    readonly Queue<int> _reseatNear = new();
    readonly Queue<int> _reseatFar = new();
    readonly HashSet<int> _reseatQueued = new();
    readonly Queue<int> _reseatTrees = new();
    readonly HashSet<int> _reseatTreesQueued = new();
    readonly Queue<int> _reseatAssets = new();
    readonly HashSet<int> _reseatAssetsQueued = new();

    void NoteSurfaceEpoch(SN.Vector3 cameraPos)
    {
        int epoch = QuadNode.VisibleEpoch;
        int since = _vegSurfaceEpoch;
        if (epoch == since)
        {
            // A large refine is sampled a few clumps at a time so it does not hitch.
            if (_groundDropCursor > 0)
                DropCarpetOnChangedGround(false, default, 1f);
            return;
        }
        _vegSurfaceEpoch = epoch;
        // Nothing was planted against the ground before the first look.
        if (since < 0 || _terrain?.Config == null)
            return;
        if (_carpetDirs.Count == 0 && _carpetTreeDirs.Count == 0 && _assetActive.Count == 0)
            return;

        _surfaceChanges.Clear();
        bool overflow = !QuadNode.TryReadVisibleChanges(since, _surfaceChanges);
        if (!overflow)
        {
            // Keep rects still being scanned. Clearing them stranded the cursor
            // and the next pass sampled the wrong ground.
            if (_groundDropCursor <= 0)
                Array.Clear(_changedCells);
            for (int i = 0; i < _surfaceChanges.Count; i++)
                MarkChangedCells(_surfaceChanges[i]);
        }
        else
        {
            // More changes than the log holds. Do not synchronously enqueue tens of thousands
            // of distant patches; let rolling drift checks handle grass and queue only near trees.
            Array.Fill(_changedCells, ulong.MaxValue);
        }

        float radius = Math.Max(1f, _terrain.Config.EffectiveWorldRadius);
        var camLocal = _terrain.WorldToLocal(cameraPos);
        bool haveCam = camLocal.LengthSquared() > 1e-6f;
        var camDir = haveCam ? SN.Vector3.Normalize(camLocal) : SN.Vector3.UnitY;
        float nearTreeAng = Math.Clamp(420f / radius, 0.02f, 1.5f);
        float nearTreeChordSq = nearTreeAng * nearTreeAng;

        // Pause/play looks correct because it deletes the carpet and plants it again on
        // the mesh that is now showing. Moving the old instance kept the planted height.
        // Drop the clumps on the changed ground and let the normal planter rebuild them.
        DropCarpetOnChangedGround(overflow, camDir, radius);

        // Queue only nearby trees (capped per frame in ReseatQueuedTrees) instead of synchronously
        // reseating up to 12,000 prebuilt whole-planet GPU trees in one frame (~136 ms spike).
        foreach (var kv in _carpetTreeDirs)
        {
            if (haveCam && (kv.Value - camDir).LengthSquared() > nearTreeChordSq)
                continue;
            if (!overflow)
            {
                var (face, u, v) = CubeSphereMath.SphereToCubeExact(kv.Value);
                if (!CellChanged(face, u, v))
                    continue;
            }
            if (_reseatTreesQueued.Add(kv.Key))
                _reseatTrees.Enqueue(kv.Key);
        }

        foreach (var kv in _assetActive)
        {
            var d = kv.Value.SurfaceDir;
            if (d.LengthSquared() < 1e-8f)
                continue;
            if (!overflow)
            {
                var (face, u, v) = CubeSphereMath.SphereToCubeExact(SN.Vector3.Normalize(d));
                if (!CellChanged(face, u, v))
                    continue;
            }
            if (_reseatAssetsQueued.Add(kv.Key))
                _reseatAssets.Enqueue(kv.Key);
        }
    }

    void ReseatQueuedTrees(int budget)
    {
        if (_reseatTrees.Count == 0 || _terrain == null)
            return;
        long deadline = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(System.Diagnostics.Stopwatch.Frequency * 0.001);
        while (budget-- > 0 && _reseatTrees.Count > 0)
        {
            int token = _reseatTrees.Dequeue();
            _reseatTreesQueued.Remove(token);
            if (!_carpetTreeDirs.TryGetValue(token, out var dir))
                continue;
            if (_carpetTrees.TryGetValue(token, out var go))
                SlideOntoVisibleGround(go, dir, token, _treeShellR);
            else if (_gpuCarpetTrees.TryGetValue(token, out var rec))
                ReseatGpuCarpetTree(token, rec);
            if (System.Diagnostics.Stopwatch.GetTimestamp() > deadline)
                break;
        }
    }

    /// <summary>
    /// Remove carpet grass whose ground height actually changed, so the planter builds
    /// it again on the mesh now on screen. A parent chunk's rectangle also covers the
    /// player, and an overflow used to delete that grass when a far chunk refined.
    /// </summary>
    void DropCarpetOnChangedGround(bool overflow, SN.Vector3 camDir, float radius)
    {
        _ = camDir;
        _ = radius;
        // The change log overflowed, so we no longer know which chunk moved.
        // Wiping the nearby carpet is what reset the grass around the player.
        if (overflow || _carpetDirs.Count == 0)
            return;

        float tol = CarpetSeatTolerance();
        _carpetStale.Clear();
        // One shell sample is a mesh lookup. Doing that for every clump on a large
        // parent rectangle was a 20 ms hitch. Finish the rest over the next frames.
        int samples = 0;
        const int maxSamples = 20;
        int seen = 0;
        int visited = 0;
        bool resumed = _groundDropCursor > 0;
        bool finished = true;
        foreach (var kv in _carpetDirs)
        {
            int index = seen++;
            if (resumed && index < _groundDropCursor)
                continue;
            _groundDropCursor = index + 1;
            if (++visited >= 600)
            {
                finished = false;
                break;
            }
            var (face, u, v) = CubeSphereMath.SphereToCubeExact(kv.Value);
            if (!CellChanged(face, u, v))
                continue;
            if (!_carpetSeatR.TryGetValue(kv.Key, out var seat))
                continue;
            float shell = _terrain?.ChunkManager?.SampleVisibleLocalRadius(kv.Value) ?? 0f;
            samples++;
            // Still sitting on the mesh that is drawn. A neighboring refine must not touch it.
            if (shell <= 1f || MathF.Abs(shell - seat.R) > tol)
                _carpetStale.Add(kv.Key);
            if (samples >= maxSamples)
            {
                finished = false;
                break;
            }
        }
        if (finished)
            _groundDropCursor = 0;

        for (int i = 0; i < _carpetStale.Count; i++)
            RemoveCarpetPatch(_carpetStale[i]);
    }

    void MarkChangedCells(in QuadNode.VisibleChange change)
    {
        if ((uint)change.Face >= 6)
            return;
        int u0 = Math.Clamp((int)(change.U0 * ChangeGrid), 0, ChangeGrid - 1);
        int u1 = Math.Clamp((int)(change.U1 * ChangeGrid), 0, ChangeGrid - 1);
        int v0 = Math.Clamp((int)(change.V0 * ChangeGrid), 0, ChangeGrid - 1);
        int v1 = Math.Clamp((int)(change.V1 * ChangeGrid), 0, ChangeGrid - 1);
        int width = u1 - u0 + 1;
        ulong row = (width >= 64 ? ulong.MaxValue : (1UL << width) - 1UL) << u0;
        int at = change.Face * ChangeGrid;
        for (int v = v0; v <= v1; v++)
            _changedCells[at + v] |= row;
    }

    bool CellChanged(int face, float u, float v)
    {
        if ((uint)face >= 6)
            return false;
        int cu = Math.Clamp((int)(u * ChangeGrid), 0, ChangeGrid - 1);
        int cv = Math.Clamp((int)(v * ChangeGrid), 0, ChangeGrid - 1);
        return ((_changedCells[face * ChangeGrid + cv] >> cu) & 1UL) != 0UL;
    }

    /// <summary>Check queued carpet patches against the mesh now on screen and re-seat the ones that moved.</summary>
    void ReseatQueuedCarpet(int checkBudget, int fixBudget, float height)
    {
        if (_reseatNear.Count == 0 && _reseatFar.Count == 0)
            return;
        if (_terrain == null || !_terrain.HasBakedStandSurface)
            return;
        float tol = CarpetSeatTolerance();
        int fixes = 0;
        // Near clumps finish in this frame. A count cap left the last refine floating
        // until the queue caught up, which is what the screenshots show.
        long nearDeadline = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(System.Diagnostics.Stopwatch.Frequency * (ConsoleTight ? 0.0015 : 0.003));
        while (checkBudget > 0)
        {
            bool near = _reseatNear.Count > 0;
            var queue = near ? _reseatNear : _reseatFar;
            if (queue.Count == 0)
                break;
            int token = queue.Peek();
            if (!_carpetDirs.TryGetValue(token, out var dir) || !_carpetSeatR.TryGetValue(token, out var seat))
            {
                // Recycled or removed since it was queued.
                queue.Dequeue();
                _reseatQueued.Remove(token);
                continue;
            }
            checkBudget--;
            float expect = _terrain.ChunkManager?.SampleVisibleLocalRadius(dir) ?? 0f;
            if (expect <= 1f)
                expect = ResolveCarpetSeatRadius(dir, out _);
            if (expect <= 1f || MathF.Abs(expect - seat.R) <= tol)
            {
                queue.Dequeue();
                _reseatQueued.Remove(token);
                continue;
            }
            if (!near && fixes >= fixBudget)
                break;
            if (near && fixes >= 8 && System.Diagnostics.Stopwatch.GetTimestamp() > nearDeadline)
                break;
            queue.Dequeue();
            _reseatQueued.Remove(token);
            fixes++;
            ReseatCarpetPatch(token, dir, seat, height);
        }
    }

    /// <summary>Saved-placement grass and trees whose chunk changed: a few per frame.</summary>
    void ReseatQueuedAssets()
    {
        if (_reseatAssets.Count == 0 || _terrain == null)
            return;
        float tol = CarpetSeatTolerance();
        int budget = ConsoleTight ? 6 : 16;
        while (budget-- > 0 && _reseatAssets.Count > 0)
        {
            int key = _reseatAssets.Dequeue();
            _reseatAssetsQueued.Remove(key);
            if (!_assetActive.TryGetValue(key, out var e))
                continue;
            if (e.SurfaceDir.LengthSquared() < 1e-8f)
                continue;
            var dir = SN.Vector3.Normalize(e.SurfaceDir);
            if (!e.IsGrass)
            {
                if (e.GameObject != null)
                    SlideOntoVisibleGround(e.GameObject, dir, key, _assetTreeShellR);
                continue;
            }
            // Only patches planted by TryRegisterCheapGpuGrass carry a seat, keyed by placement index.
            if (e.SeatRadius <= 1f || (uint)key >= (uint)_assetPlacements.Count)
                continue;
            var center = ResolveGrassSeatLocal(dir);
            float seatR = center.Length();
            if (seatR <= 1f || MathF.Abs(seatR - e.SeatRadius) <= tol)
                continue;
            // The same registration it was planted with, on the ground as it is now.
            var p = _assetPlacements[key];
            if (PlanetGpuGrass.RegisterPatch(
                    this, e.GpuGrassToken, center, dir, ResolveGpuGrassHeight(p.Scale), p.YawDeg,
                    Math.Max(1.7f, ResolveGpuGrassHeight(1f) * 0.45f),
                    Math.Clamp(GrassBladesPerPatch, 8, 12), ResolveGrassTexturePath(p)) > 0)
                e.SeatRadius = seatR;
        }
    }

    /// <summary>
    /// Remember the anchor height a tree was just planted at, so a later change to the
    /// mesh under it can move the tree by exactly as much as its anchor moved.
    /// </summary>
    void RememberTreeGround(int key, SN.Vector3 dir, Dictionary<int, float> anchors)
    {
        if (_terrain == null)
            return;
        float anchor = _terrain.SampleVegetationAnchorLocal(SafeNormalize(dir, SN.Vector3.UnitY)).Length();
        if (anchor > 1f)
            anchors[key] = anchor;
        else
            anchors.Remove(key);
    }

    /// <summary>
    /// Move a planted tree along its radial by however much its anchor moved since it
    /// was planted (or last moved). The anchor is the same sample the tree was seated
    /// with, so the roots keep the depth they were sunk to. A tree with no remembered
    /// anchor is left where it is and remembered from here on.
    /// </summary>
    void SlideOntoVisibleGround(GameObject go, SN.Vector3 dir, int key, Dictionary<int, float> anchors)
    {
        if (go == null || _terrain == null)
            return;
        dir = SafeNormalize(dir, SN.Vector3.UnitY);
        float anchor = _terrain.SampleVegetationAnchorLocal(dir).Length();
        if (anchor <= 1f)
            return;
        if (!anchors.TryGetValue(key, out float prev) || prev <= 1f)
        {
            anchors[key] = anchor;
            return;
        }

        float delta = anchor - prev;
        if (MathF.Abs(delta) <= Math.Max(0.45f, _terrain.WorldToLocalLength(0.4f)))
            return;
        var pos = go.Transform.Position;
        var shifted = new SN.Vector3((float)pos.X, (float)pos.Y, (float)pos.Z) + dir * delta;
        go.Transform.Position = new Vector3(shifted.X, shifted.Y, shifted.Z);
        anchors[key] = anchor;
    }

    /// <summary>k-th cell on the perimeter of square ring <paramref name="ring"/> (8*ring cells, ring 0 = origin).</summary>
    static void RingCell(int ring, int k, out int ix, out int iy)
    {
        if (ring == 0) { ix = 0; iy = 0; return; }
        int side = k / (2 * ring);
        int off = k - side * 2 * ring;
        switch (side)
        {
            case 0: ix = -ring + off; iy = -ring; break;
            case 1: ix = ring; iy = -ring + off; break;
            case 2: ix = ring - off; iy = ring; break;
            default: ix = -ring; iy = ring - off; break;
        }
    }

    static void CarpetTangentBasis(SN.Vector3 dir, out SN.Vector3 t, out SN.Vector3 b)
    {
        t = SN.Vector3.Cross(MathF.Abs(dir.Y) > 0.95f ? SN.Vector3.UnitX : SN.Vector3.UnitY, dir);
        if (t.LengthSquared() < 1e-8f) t = SN.Vector3.UnitX;
        t = SN.Vector3.Normalize(t);
        b = SN.Vector3.Normalize(SN.Vector3.Cross(dir, t));
    }

    /// <summary>
    /// Remove up to <paramref name="need"/> grass patches, farthest distance tier first and,
    /// within a tier, patches behind the walking direction before the ones ahead.
    /// </summary>
    void RecycleFarCarpet(SN.Vector3 camDir, float radius, int need, float minKeepM, float outer)
    {
        if (need <= 0 || _carpetDirs.Count == 0)
            return;
        bool haveMove = !float.IsNaN(_carpetMoveDir.X);
        int removed = 0;
        for (int t = 0; t < 4 && removed < need; t++)
        {
            float tierM = Math.Max(minKeepM, outer * (0.95f - t * 0.15f)) / radius;
            float tierSq = tierM * tierM;
            for (int pass = 0; pass < 2 && removed < need; pass++)
            {
                bool behindOnly = pass == 0 && haveMove;
                if (pass == 1 && !haveMove)
                    break;
                _carpetStale.Clear();
                foreach (var kv in _carpetDirs)
                {
                    var delta = kv.Value - camDir;
                    if (delta.LengthSquared() <= tierSq)
                        continue;
                    if (behindOnly && SN.Vector3.Dot(delta, _carpetMoveDir) > 0f)
                        continue;
                    _carpetStale.Add(kv.Key);
                    if (removed + _carpetStale.Count >= need)
                        break;
                }
                for (int i = 0; i < _carpetStale.Count; i++)
                    RemoveCarpetPatch(_carpetStale[i]);
                removed += _carpetStale.Count;
            }
        }
    }

    /// <summary>Remove up to <paramref name="need"/> local trees, farthest distance tier first.</summary>
    void RecycleFarTrees(SN.Vector3 camDir, float radius, int need, float minKeepM)
    {
        if (need <= 0 || _carpetTreeDirs.Count == 0)
            return;
        int removed = 0;
        for (int t = 0; t < s_treeRecycleTiersM.Length && removed < need; t++)
        {
            float tierM = Math.Max(minKeepM, s_treeRecycleTiersM[t]) / radius;
            float tierSq = tierM * tierM;
            _carpetStale.Clear();
            foreach (var kv in _carpetTreeDirs)
            {
                if ((camDir - kv.Value).LengthSquared() <= tierSq)
                    continue;
                _carpetStale.Add(kv.Key);
                if (removed + _carpetStale.Count >= need)
                    break;
            }
            for (int i = 0; i < _carpetStale.Count; i++)
                RemoveLocalCarpetTree(_carpetStale[i]);
            removed += _carpetStale.Count;
        }
        _treeSettled = false;
    }

    void RecycleRearCarpet(
        Dictionary<int, SN.Vector3> dirs,
        SN.Vector3 camDir,
        SN.Vector3 step,
        float radius,
        int cap,
        int perTick,
        float minKeepM,
        bool removeGrass)
    {
        if (dirs.Count == 0 || step.LengthSquared() < 1e-12f)
            return;
        int need = perTick - (cap - dirs.Count);
        if (need <= 8) return;
        var move = SN.Vector3.Normalize(step);
        _carpetStale.Clear();
        foreach (var kv in dirs)
        {
            var delta = kv.Value - camDir;
            if (delta.Length() * radius < minKeepM)
                continue;
            if (SN.Vector3.Dot(delta, move) > -0.012f)
                continue;
            _carpetStale.Add(kv.Key);
        }
        int removed = 0;
        for (int i = 0; i < _carpetStale.Count && removed < need; i++)
        {
            int token = _carpetStale[i];
            if (removeGrass)
                PlanetGpuGrass.RemovePatch(this, token);
            dirs.Remove(token);
            _carpetSeatR.Remove(token);
            removed++;
        }
    }

    /// <summary>
    /// Deterministically pre-build all Tier 1 GPU-instanced trees across the entire planet once
    /// from the baked <see cref="PlanetSurfaceCubemap"/> and <see cref="BiomeMap"/> densities.
    /// Completely independent of camera position so flying around in Scene View or Play Mode
    /// never creates or mutates trees on the fly — rendering simply distance- and frustum-culls.
    /// </summary>
    public void EnsurePrebuiltWholePlanetTrees()
    {
        EnsureInitialized();
        if (!UseGpuInstancedTrees || _terrain == null || !_terrain.HasBakedStandSurface)
            return;
        var cubemap = _terrain.SurfaceCubemap;
        var config = _terrain.Config;
        if (cubemap == null || config == null)
            return;
        if (TreesFollowCamera)
        {
            // The planet was resized after a whole-planet build: those trees use another cell grid.
            if (_prebuiltTreesReady || _prebuildTreeSteps != null)
            {
                _prebuildTreeSteps = null;
                ClearLocalCarpetTrees();
                _treeSettled = false;
            }
            return;
        }

        EnsureLocalTreeModels();
        if (!WaitForProfileTreeFbxs())
            return;

        int hv = cubemap.HeightVersion;
        int sv = cubemap.SplatVersion;
        ulong rh = cubemap.RecipeHash;
        var biomes = config.Biomes ?? Array.Empty<BiomeDefinition>();
        ulong dh = ComputeTreeDensityHash(biomes);

        // A rebuild in progress keeps going one frame slice at a time until it lands.
        if (_prebuildTreeSteps == null)
        {
            if (_prebuiltTreesReady
                && _prebuiltTreeHeightVer == hv
                && _prebuiltTreeSplatVer == sv
                && _prebuiltTreeRecipeHash == rh
                && _prebuiltTreeDensityHash == dh
                && !(_carpetUsedFallbackTrees && _localTreeModels.Count > 0))
            {
                // Stand-in trees are final while the project has no tree model. Rebuilding because of them
                // cleared and replanted the whole planet without end, at two frame slices per frame.
                return;
            }
            _prebuildTreeSteps = PrebuildWholePlanetTreesSteps(cubemap, config, biomes, hv, sv, rh, dh);
        }

        // Spread the rebuild across frames in Scene View too. Finishing the whole planet
        // in one Scene View call froze the editor after the surface bake landed.
        _prebuildSliceDeadline = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(System.Diagnostics.Stopwatch.Frequency * PrebuildSliceSeconds);
        bool stillBuilding;
        try { stillBuilding = _prebuildTreeSteps.MoveNext(); }
        catch { _prebuildTreeSteps = null; throw; }
        if (!stillBuilding)
            _prebuildTreeSteps = null;
    }

    /// <summary>Frame slice (seconds) for the resumable whole-planet tree build in Play Mode.</summary>
    const double PrebuildSliceSeconds = 0.003;
    IEnumerator<bool>? _prebuildTreeSteps;
    long _prebuildSliceDeadline = long.MaxValue;

    /// <summary>
    /// Resumable body of <see cref="EnsurePrebuiltWholePlanetTrees"/>. Yields <c>true</c> when the
    /// frame slice is used up and the build continues next frame; the enumerator finishing means done.
    /// </summary>
    IEnumerator<bool> PrebuildWholePlanetTreesSteps(PlanetSurfaceCubemap cubemap, PlanetConfig config, BiomeDefinition[] biomes, int hv, int sv, ulong rh, ulong dh)
    {
        // Clear any prior tree instances before rebuilding deterministically.
        foreach (var go in _carpetTrees.Values)
            ReleaseSpawned(go);
        _carpetTrees.Clear();
        ClearPooledTreeColliders();
        _gpuCarpetTrees.Clear();
        PlanetGpuTrees.ClearOwner(this);
        _carpetTreeDirs.Clear();
        _carpetProceduralTreeTokens.Clear();
        _treeShellR.Clear();
        _reseatTrees.Clear();
        _reseatTreesQueued.Clear();
        _carpetUsedFallbackTrees = false;

        // Build per-splat-slot biome specs matching PlanetCubemapBaker.WriteNormalizedSplat.
        const int slotCount = PlanetSurfaceCubemap.SplatLayerCount;
        var slotDensity = new float[slotCount];
        var slotMinScale = new float[slotCount];
        var slotMaxScale = new float[slotCount];
        var slotMaxSlopeTan = new float[slotCount];
        var slotPopulated = new bool[slotCount];
        bool anyBiomeHasTrees = false;
        for (int i = 0; i < biomes.Length; i++)
        {
            var b = biomes[i];
            if (b == null) continue;
            int slot = Math.Clamp((int)b.BiomeIndex, 0, slotCount - 1);
            if (!slotPopulated[slot] || b.BiomeIndex == slot)
            {
                float d = Math.Clamp(b.TreeDensity, 0f, 1f);
                float minS = Math.Clamp(b.TreeMinScale > 0.05f ? b.TreeMinScale : 0.85f, 0.35f, 3f);
                float maxS = Math.Clamp(b.TreeMaxScale >= minS ? b.TreeMaxScale : minS + 0.35f, minS, 4f);
                float maxSlopeDeg = Math.Clamp(b.TreeMaxSlope > 1f ? b.TreeMaxSlope : 34f, 8f, 60f);
                slotDensity[slot] = d;
                slotMinScale[slot] = minS;
                slotMaxScale[slot] = maxS;
                slotMaxSlopeTan[slot] = MathF.Tan(maxSlopeDeg * (MathF.PI / 180f));
                slotPopulated[slot] = true;
                if (d > 0.001f)
                    anyBiomeHasTrees = true;
            }
        }

        if (!anyBiomeHasTrees)
        {
            _prebuiltTreeHeightVer = hv;
            _prebuiltTreeSplatVer = sv;
            _prebuiltTreeRecipeHash = rh;
            _prebuiltTreeDensityHash = dh;
            _prebuiltTreesReady = true;
            yield break;
        }

        int res = cubemap.Resolution;
        var heightFaces = cubemap.Height;
        var deltaFaces = cubemap.HeightDelta;
        var splat0Faces = cubemap.Splat0;
        var splat1Faces = cubemap.Splat1;

        float localRadius = MathF.Max(1f, config.Radius);
        float worldRadius = MathF.Max(1f, config.EffectiveWorldRadius);
        float seaLevel = config.SeaLevel;
        bool enableWater = _terrain.EnableWater;
        float texelArc = MathF.Max(0.25f, (MathF.PI * 0.5f * localRadius) / MathF.Max(1, res - 1));
        float invTwoTexel = 1f / (2f * texelArc);
        float shoreMargin = MathF.Max(1.2f, localRadius * 0.0012f);

        int cells = ConsoleTight
            ? Math.Clamp((int)MathF.Round(worldRadius * (MathF.PI * 0.5f) / 36f), 14, 34)
            : Math.Clamp((int)MathF.Round(worldRadius * (MathF.PI * 0.5f) / 22f), 20, 64);
        int maxTrees = ConsoleTight ? 2400 : 12000;
        float invCells = 1f / cells;

        float grassWorldH = Math.Clamp(Math.Max(GrassBaseHeight, 4.5f), 4.5f, 7.2f);
        float desiredHeight = Math.Max(16f, Math.Max(TreeBaseHeight * 2.2f, grassWorldH * 2.5f));
        float sinkLocal = _terrain.WorldToLocalLength(0.28f);
        float normalBlend = Math.Clamp(TreeSurfaceNormalBlend, 0f, 1f);
        float maxTiltRad = Math.Clamp(TreeMaxTiltFromRadialDegrees, 0f, 60f) * (MathF.PI / 180f);
        float minCosTilt = MathF.Cos(maxTiltRad);

        // Cache resolved GPU parts per model path for fast bulk registration.
        var partsCache = new Dictionary<string, (List<PlanetGpuTrees.SubmeshPart> Parts, float Extent)>(StringComparer.OrdinalIgnoreCase);
        List<PlanetGpuTrees.SubmeshPart>? procParts = null;
        float procExtent = 1f;

        int count = 0;
        for (int face = 0; face < 6 && count < maxTrees; face++)
        {
            var hArr = heightFaces[face];
            var dArr = deltaFaces[face];
            var s0Arr = splat0Faces[face];
            var s1Arr = splat1Faces[face];
            if (hArr == null || dArr == null || s0Arr == null || s1Arr == null)
                continue;

            for (int gy = 0; gy < cells && count < maxTrees; gy++)
            {
                for (int gx = 0; gx < cells && count < maxTrees; gx++)
                {
                    // Out of frame slice: resume at this same cell next frame.
                    if (SceneService.PlayMode && System.Diagnostics.Stopwatch.GetTimestamp() > _prebuildSliceDeadline)
                        yield return true;

                    int token = unchecked((int)0xC0000000) | ((TreeCellBand & 3) << 27) | ((face & 7) << 24) | ((gx & 0xFFF) << 12) | (gy & 0xFFF);
                    if (_felledCarpet.Contains(token))
                        continue;

                    uint hSeed = CellHash((uint)token);
                    float ju = 0.15f + 0.70f * ((hSeed & 0xFFFF) * (1f / 65536f));
                    float jv = 0.15f + 0.70f * ((hSeed >> 16) * (1f / 65536f));
                    float u = Math.Clamp((gx + ju) * invCells, 0f, 1f);
                    float v = Math.Clamp((gy + jv) * invCells, 0f, 1f);

                    int tx = Math.Clamp((int)(u * (res - 1)), 0, res - 1);
                    int ty = Math.Clamp((int)(v * (res - 1)), 0, res - 1);
                    int idx = ty * res + tx;

                    float h = hArr[idx] + dArr[idx];
                    float surfR = localRadius + h;
                    if (enableWater && surfR <= seaLevel + shoreMargin)
                        continue;

                    int txL = Math.Max(0, tx - 1);
                    int txR = Math.Min(res - 1, tx + 1);
                    int tyD = Math.Max(0, ty - 1);
                    int tyU = Math.Min(res - 1, ty + 1);
                    float dhdx = ((hArr[ty * res + txR] + dArr[ty * res + txR]) - (hArr[ty * res + txL] + dArr[ty * res + txL])) * invTwoTexel;
                    float dhdy = ((hArr[tyU * res + tx] + dArr[tyU * res + tx]) - (hArr[tyD * res + tx] + dArr[tyD * res + tx])) * invTwoTexel;
                    float slopeTan = MathF.Sqrt(dhdx * dhdx + dhdy * dhdy);

                    int sIdx = idx * 4;
                    float wSum = 0f, density = 0f, minScale = 0f, maxScale = 0f, maxSlopeTan = 0f;
                    for (int s = 0; s < 4; s++)
                    {
                        float w = s0Arr[sIdx + s];
                        if (w > 0.001f && slotPopulated[s])
                        {
                            density += slotDensity[s] * w;
                            minScale += slotMinScale[s] * w;
                            maxScale += slotMaxScale[s] * w;
                            maxSlopeTan += slotMaxSlopeTan[s] * w;
                            wSum += w;
                        }
                    }
                    for (int s = 0; s < 4; s++)
                    {
                        float w = s1Arr[sIdx + s];
                        int slot = s + 4;
                        if (w > 0.001f && slotPopulated[slot])
                        {
                            density += slotDensity[slot] * w;
                            minScale += slotMinScale[slot] * w;
                            maxScale += slotMaxScale[slot] * w;
                            maxSlopeTan += slotMaxSlopeTan[slot] * w;
                            wSum += w;
                        }
                    }

                    if (wSum > 1e-4f)
                    {
                        float invW = 1f / wSum;
                        density *= invW;
                        minScale *= invW;
                        maxScale *= invW;
                        maxSlopeTan *= invW;
                    }
                    else
                    {
                        density = 0f;
                    }

                    if (density <= 0.001f || slopeTan > MathF.Min(0.68f, maxSlopeTan))
                        continue;

                    float prob = Math.Clamp(density, 0f, 1f);
                    if (CarpetCellRoll(token ^ 0x5A17B3C9) >= prob)
                        continue;

                    var dir = CubeSphereMath.CubemapTexelDirection(face, u, v);
                    if (InsideClearZone(dir) || IsFelledNear(dir))
                        continue;

                    string? modelPath = PickReadyLocalTreeModel(token);
                    List<PlanetGpuTrees.SubmeshPart>? parts = null;
                    float meshExtent = 1f;
                    if (!string.IsNullOrWhiteSpace(modelPath))
                    {
                        if (!partsCache.TryGetValue(modelPath, out var cached))
                        {
                            string? abs = ResolveTreeModelAbsPath(modelPath);
                            if (!string.IsNullOrWhiteSpace(abs) && TryGetGpuTreeTemplateParts(abs, out var p, out var ext, out _))
                            {
                                cached = (p, ext);
                                partsCache[modelPath] = cached;
                            }
                            else
                            {
                                if (!string.IsNullOrWhiteSpace(abs))
                                    RequestTreeTemplateLoad(abs);
                                continue;
                            }
                        }
                        parts = cached.Parts;
                        meshExtent = cached.Extent;
                    }
                    else if (_localTreeModels.Count == 0)
                    {
                        procParts ??= GetOrCreateProceduralGpuTreeParts(out procExtent);
                        parts = procParts;
                        meshExtent = procExtent;
                        _carpetUsedFallbackTrees = true;
                        _carpetProceduralTreeTokens.Add(token);
                    }
                    else
                    {
                        continue;
                    }

                    if (parts == null || parts.Count == 0)
                        continue;

                    float rScale = (CellHash((uint)token ^ 0x3C6EF372u) & 0xFFFF) * (1f / 65536f);
                    float baseScale = minScale + (maxScale - minScale) * rScale;
                    float treePad = GetTreeRadialOutwardPadding(baseScale);

                    float worldScale = Math.Max(0.01f, baseScale);
                    if (meshExtent > 1e-4f)
                    {
                        float fit = desiredHeight / meshExtent;
                        worldScale *= Math.Clamp(fit, 0.12f, 200f);
                        float projected = meshExtent * worldScale;
                        if (projected < desiredHeight * 0.5f)
                            worldScale = (desiredHeight * 0.92f) / meshExtent;
                    }
                    worldScale = Math.Clamp(worldScale, 0.35f, 240f);
                    float localScale = _terrain.WorldToLocalLength(worldScale);

                    var localPos = dir * (surfR + _terrain.WorldToLocalLength(treePad) - sinkLocal);

                    // Subtle terrain-slope tilt clamped to TreeMaxTiltFromRadialDegrees.
                    var localUp = dir;
                    if (normalBlend > 0.001f && slopeTan > 0.01f)
                    {
                        CarpetTangentBasis(dir, out var tanU, out var tanV);
                        var slopeN = SafeNormalize(dir - tanU * dhdx - tanV * dhdy, dir);
                        var blended = SafeNormalize(SN.Vector3.Lerp(dir, slopeN, normalBlend), dir);
                        if (SN.Vector3.Dot(blended, dir) >= minCosTilt)
                            localUp = blended;
                    }

                    float yawRad = CarpetCellYaw(token) * (MathF.PI / 180f);
                    PlanetGpuTrees.AddOrUpdateTree(this, token, parts, localPos, localUp, localScale, yawRad, SN.Vector3.One);
                    _gpuCarpetTrees[token] = new GpuTreeRecord(dir, localPos, localUp, localScale, yawRad, baseScale, modelPath, treePad);
                    _carpetTreeDirs[token] = dir;
                    count++;
                }
            }
        }

        _prebuiltTreeHeightVer = hv;
        _prebuiltTreeSplatVer = sv;
        _prebuiltTreeRecipeHash = rh;
        _prebuiltTreeDensityHash = dh;
        _prebuiltTreesReady = true;
    }

    void TickLocalTrees(SN.Vector3 cameraPos, float dt)
    {
        if (_terrain?.Config == null) return;
        EnsureLocalTreeModels();
        if (!WaitForProfileTreeFbxs())
            return;

        var camLocal = _terrain.WorldToLocal(cameraPos);
        if (camLocal.LengthSquared() < 1e-6f) return;
        var camDir = SN.Vector3.Normalize(camLocal);
        float radius = Math.Max(1f, _terrain.Config.EffectiveWorldRadius);
        if (CameraTooHighForCarpet(camLocal, camDir))
        {
            ClearLocalCarpetTrees();
            _treeCamDir = camDir;
            return;
        }
        float outer = ConsoleTight
            ? Math.Clamp(radius * (UseGpuInstancedTrees ? 0.16f : 0.14f), UseGpuInstancedTrees ? 100f : 90f, UseGpuInstancedTrees ? 140f : 130f)
            : Math.Clamp(radius * (UseGpuInstancedTrees ? 0.20f : 0.22f), UseGpuInstancedTrees ? 130f : 160f, UseGpuInstancedTrees ? 180f : 240f);
        bool followCamera = TreesFollowCamera;
        if (followCamera)
            outer = Tier1TreeRangeMeters(radius); // plant as far as they are drawn
        var prevDir = float.IsNaN(_treeCamDir.X) ? camDir : _treeCamDir;
        var step = camDir - prevDir;
        float stepM = step.Length() * radius;
        // Collision correction and camera bob are not travel. Treating them as
        // movement deleted the outer trees and planted them again every tick.
        bool moving = stepM > 1.5f && stepM / Math.Max(dt, 1e-3f) > 3.5f;
        var fillDir = moving
            ? SafeNormalize(camDir + SafeNormalize(step, camDir) * (40f / radius), camDir)
            : camDir;
        _treeCamDir = camDir;

        float keep = outer * (followCamera ? 1.1f : 1.25f);
        float maxDirDeltaSq = (keep / radius) * (keep / radius);
        _carpetStale.Clear();
        foreach (var kv in _carpetTreeDirs)
        {
            if ((camDir - kv.Value).LengthSquared() > maxDirDeltaSq)
                _carpetStale.Add(kv.Key);
        }
        for (int i = 0; i < _carpetStale.Count; i++)
            RemoveLocalCarpetTree(_carpetStale[i]);
        if (_carpetStale.Count > 0 || moving)
            _treeSettled = false;

        int cap = UseGpuInstancedTrees
            ? (ConsoleTight ? 56 : (PlayPerfLimited ? 140 : 200))
            : (ConsoleTight ? 20 : (PlayPerfLimited ? 56 : 80));
        // Room for a dense forest out to the draw range, so the far edge is not recycled while walking.
        if (followCamera)
            cap = ConsoleTight ? 240 : 800;
        // Instanced trees write 48 bytes into a batch buffer (no GameObject allocation),
        // so we can fill far more trees per tick while staying within the 2 ms budget.
        int perTick = UseGpuInstancedTrees
            ? (ConsoleTight ? 6 : (moving ? 10 : 8))
            : (ConsoleTight ? 2 : (moving ? 3 : 2));
        long treeDeadline = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(System.Diagnostics.Stopwatch.Frequency * 0.002);

        // Free trees behind the player before the hard cap fills.
        int liveTrees = _carpetTreeDirs.Count;
        int softCap = ConsoleTight ? Math.Max(8, (int)(cap * 0.7f)) : cap - perTick;
        int slack = cap - liveTrees;
        float sinceRecycleM = float.IsNaN(_treeRecycleDir.X)
            ? float.MaxValue
            : (camDir - _treeRecycleDir).Length() * radius;
        float treeRecycleStepM = ConsoleTight ? 8f : 15f;
        if (sinceRecycleM > treeRecycleStepM && (liveTrees > softCap || slack < perTick))
        {
            int need = Math.Max(perTick, liveTrees - softCap);
            RecycleFarTrees(camDir, radius, need, minKeepM: ConsoleTight ? 55f : 90f);
            _treeRecycleDir = camDir;
            slack = cap - _carpetTreeDirs.Count;
        }
        if (UseGpuInstancedTrees && SceneService.PlayMode)
            UpdatePooledTreeColliders(camDir, radius);
        if (slack <= 0) return;
        int want = Math.Min(slack, perTick);

        if (!moving && _treeSettled)
        {
            bool drifted = float.IsNaN(_treeSettledDir.X)
                || (camDir - _treeSettledDir).Length() * radius > 1.0f;
            if (!drifted)
                return;
            _treeSettled = false;
        }

        CarpetTangentBasis(fillDir, out var t, out var b);
        // Planet-fixed cells: balanced spacing when GPU-instanced so near-ring forests stay dense and fast.
        float spacing = UseGpuInstancedTrees ? 18f : 22f;
        float probe = spacing * 0.7f;
        int cells = CarpetCellsPerEdge(radius, spacing);
        int n = Math.Clamp((int)MathF.Ceiling(outer / probe) + 1, 4, 48);
        float keepOut = 16f / radius;
        float reach = outer / radius;
        int added = 0;
        int spawnFailed = 0;
        int samplesLeft = _terrain.HasBakedStandSurface ? 160 : 24;
        var origin = fillDir * radius;
        for (int ring = 0; ring <= n && added < want && samplesLeft > 0; ring++)
        {
            int perim = ring == 0 ? 1 : ring * 8;
            for (int k = 0; k < perim && added < want && samplesLeft > 0; k++)
            {
                RingCell(ring, k, out int ix, out int iy);
                float px = ix * probe;
                float py = iy * probe;
                if (px * px + py * py > outer * outer)
                    continue;
                var probeDir = SafeNormalize(origin + t * px + b * py, fillDir);
                int token = CarpetCellToken(TreeCellBand, probeDir, cells, out int face, out int iu, out int iv);
                if (_carpetTreeDirs.ContainsKey(token) || _carpetRejected.Contains(token) || _felledCarpet.Contains(token))
                    continue;
                var dir = CarpetCellDir(token, face, iu, iv, cells);
                float dc2 = (dir - camDir).LengthSquared();
                if (dc2 < keepOut * keepOut || dc2 > reach * reach || InsideClearZone(dir))
                    continue;
                samplesLeft--;
                float treeDensity = CarpetTreeDensity(dir);
                if (treeDensity <= 0.001f || CarpetCellRoll(token ^ 0x5A17B3C9) >= treeDensity || !IsCheapDryLandForCarpet(dir))
                {
                    _carpetRejected.Add(token);
                    if (System.Diagnostics.Stopwatch.GetTimestamp() > treeDeadline)
                        samplesLeft = 0;
                    continue;
                }
                if (!TrySpawnLocalCarpetTree(token, dir))
                {
                    // Usually "model still importing". Stop this tick instead of
                    // allocating and deleting an object for every remaining cell.
                    spawnFailed++;
                    samplesLeft = 0;
                    break;
                }
                added++;
                if (System.Diagnostics.Stopwatch.GetTimestamp() > treeDeadline)
                {
                    samplesLeft = 0;
                    break;
                }
            }
        }

        if (!moving && added == 0 && spawnFailed == 0 && samplesLeft > 0)
        {
            _treeSettled = true;
            _treeSettledDir = camDir;
        }
    }

    void RecycleRearTrees(SN.Vector3 camDir, SN.Vector3 step, float radius, int cap, int perTick, float minKeepM)
    {
        int need = perTick - (cap - _carpetTrees.Count);
        if (need <= 1 || step.LengthSquared() < 1e-12f)
            return;
        var move = SN.Vector3.Normalize(step);
        _carpetStale.Clear();
        foreach (var kv in _carpetTreeDirs)
        {
            var delta = kv.Value - camDir;
            if (delta.Length() * radius < minKeepM)
                continue;
            if (SN.Vector3.Dot(delta, move) > -0.012f)
                continue;
            _carpetStale.Add(kv.Key);
        }
        int removed = 0;
        for (int i = 0; i < _carpetStale.Count && removed < need; i++)
        {
            RemoveLocalCarpetTree(_carpetStale[i]);
            removed++;
        }
    }

    void ClearLocalCarpetTrees()
    {
        foreach (var go in _carpetTrees.Values)
            ReleaseSpawned(go);
        _carpetTrees.Clear();
        ClearPooledTreeColliders();
        _gpuCarpetTrees.Clear();
        PlanetGpuTrees.ClearOwner(this);
        _carpetTreeDirs.Clear();
        _carpetProceduralTreeTokens.Clear();
        _treeShellR.Clear();
        _reseatTrees.Clear();
        _reseatTreesQueued.Clear();
        _carpetUsedFallbackTrees = false;
        _prebuiltTreesReady = false;
        _prebuiltTreeHeightVer = -1;
    }

    void ClearPooledTreeColliders()
    {
        foreach (var go in _pooledTreeColliders.Values)
            ReleaseSpawned(go);
        _pooledTreeColliders.Clear();
        _colliderTokenByGo.Clear();
    }

    void RemoveProceduralCarpetTrees()
    {
        if (_carpetProceduralTreeTokens.Count == 0)
            return;
        foreach (var token in _carpetProceduralTreeTokens.ToArray())
            RemoveLocalCarpetTree(token);
        _carpetProceduralTreeTokens.Clear();
    }

    void RemoveLocalCarpetTree(int token)
    {
        if (_carpetTrees.TryGetValue(token, out var go))
            ReleaseSpawned(go);
        _carpetTrees.Remove(token);
        if (_gpuCarpetTrees.Remove(token))
            PlanetGpuTrees.RemoveTree(this, token);
        if (_pooledTreeColliders.Remove(token, out var colGo))
        {
            _colliderTokenByGo.Remove(colGo);
            ReleaseSpawned(colGo);
        }
        _carpetTreeDirs.Remove(token);
        _carpetProceduralTreeTokens.Remove(token);
        _treeShellR.Remove(token);
    }

    /// <summary>Remove a chopped tree and keep that spot empty until vegetation is cleared.</summary>
    public static bool FellSpawnedTree(GameObject? go)
    {
        if (go == null) return false;
        for (int i = 0; i < s_activeSystems.Count; i++)
        {
            var sys = s_activeSystems[i];
            if (sys != null && sys.TryFellSpawnedTree(go))
                return true;
        }
        ReleaseSpawned(go);
        return true;
    }

    bool TryFellSpawnedTree(GameObject start)
    {
        for (var n = start; n != null; n = n.Parent)
        {
            if (_colliderTokenByGo.TryGetValue(n, out int gpuToken))
            {
                if (_carpetTreeDirs.TryGetValue(gpuToken, out var gpuDir))
                    RememberFelledDir(gpuDir);
                _felledCarpet.Add(gpuToken);
                RemoveLocalCarpetTree(gpuToken);
                return true;
            }

            int assetKey = 0;
            bool foundAsset = false;
            foreach (var kv in _assetActive)
            {
                if (kv.Value.IsGrass || !ReferenceEquals(kv.Value.GameObject, n))
                    continue;
                assetKey = kv.Key;
                foundAsset = true;
                break;
            }
            if (foundAsset)
            {
                RememberFelledDir(_assetActive[assetKey].SurfaceDir);
                _felledAssets.Add(assetKey);
                _assetActive.Remove(assetKey);
                ReleaseSpawned(n);
                return true;
            }

            int carpetToken = 0;
            bool foundCarpet = false;
            foreach (var kv in _carpetTrees)
            {
                if (!ReferenceEquals(kv.Value, n)) continue;
                carpetToken = kv.Key;
                foundCarpet = true;
                break;
            }
            if (foundCarpet)
            {
                if (_carpetTreeDirs.TryGetValue(carpetToken, out var dir))
                    RememberFelledDir(dir);
                _felledCarpet.Add(carpetToken);
                RemoveLocalCarpetTree(carpetToken);
                return true;
            }

            foreach (var group in _leafEntries.Values)
            {
                for (int i = group.Count - 1; i >= 0; i--)
                {
                    var e = group[i];
                    if (e.IsGrass || !ReferenceEquals(e.GameObject, n)) continue;
                    RememberFelledDir(e.SurfaceDir);
                    group.RemoveAt(i);
                    ReleaseSpawned(n);
                    return true;
                }
            }
        }
        return false;
    }

    void RememberFelledDir(SN.Vector3 dir)
    {
        if (dir.LengthSquared() < 1e-8f) return;
        dir = SN.Vector3.Normalize(dir);
        if (_terrain?.Config != null)
        {
            float planetR = MathF.Max(1f, _terrain.Config.EffectiveWorldRadius);
            float clearLocal = _terrain.WorldToLocalLength(9f);
            float minDot = MathF.Cos(Math.Clamp(clearLocal / planetR, 0.001f, 0.15f));
            PlanetWholePlanetForest.RemoveInCone(_terrain, dir, minDot);
        }
        if (IsFelledNear(dir)) return;
        _felledDirs.Add(dir);
    }

    bool IsFelledNear(SN.Vector3 dir)
    {
        if (_felledDirs.Count == 0 || dir.LengthSquared() < 1e-8f) return false;
        dir = SN.Vector3.Normalize(dir);
        for (int i = 0; i < _felledDirs.Count; i++)
        {
            if (SN.Vector3.Dot(dir, _felledDirs[i]) > 0.9992f)
                return true;
        }
        return false;
    }

    static void ReleaseSpawned(GameObject? go)
    {
        if (go == null) return;
        ReleaseColliders(go);
        try { go.RemoveFromParent(); } catch { }
    }

    static void ReleaseColliders(GameObject go)
    {
        foreach (var b in go.Behaviors)
        {
            if (b is not Collider col) continue;
            try { col.__OnDestroy(); } catch { }
        }
        for (int i = 0; i < go.Children.Count; i++)
            ReleaseColliders(go.Children[i]);
    }

    /// <summary>
    /// Mesh collider on the trunk mesh that the model already has.
    /// Leaf meshes are not colliders. No generated stand-in shape.
    /// </summary>
    void StampTrunkCollider(GameObject go)
    {
        if (go == null) return;
        StripOldTrunkColliders(go);
        if (!TryFindTrunkMeshFilter(go, out var host, out var mf) || mf.Mesh == null)
            return;

        var mc = host.AddBehavior<MeshCollider>();
        mc.ClearTargets();
        mc.Mesh = InflateTrunkMesh(mf.Mesh, TrunkColliderWorldPad(host));
        mc.BindToTargetTransform = true;
        mc.IsTrigger = false;
        if (!TreeTrunk.IsOn(host))
            host.AddBehavior<TreeTrunk>();
    }

    /// <summary>
    /// World metres to push the trunk collider out past the visible bark.
    /// The camera near-plane and the body capsule both need that gap, or the
    /// player rests in the wood and the view goes through it.
    /// </summary>
    const float TrunkColliderPadMeters = 0.34f;

    static float TrunkColliderWorldPad(GameObject host)
    {
        var w = SceneGraphUtil.AccumulateWorld(host);
        float sx = new SN.Vector3(w.M11, w.M12, w.M13).Length();
        float sy = new SN.Vector3(w.M21, w.M22, w.M23).Length();
        float sz = new SN.Vector3(w.M31, w.M32, w.M33).Length();
        float scale = MathF.Max(0.05f, (sx + sy + sz) / 3f);
        return TrunkColliderPadMeters / scale;
    }

    /// <summary>
    /// Copy of the trunk mesh, expanded sideways from its centre. The drawn mesh is left alone.
    /// </summary>
    static Mesh InflateTrunkMesh(Mesh source, float localPad)
    {
        var src = source.Vertices;
        var dst = new SN.Vector3[src.Length];
        double sx = 0, sz = 0;
        int n = 0;
        int stride = Math.Max(1, src.Length / 600);
        for (int i = 0; i < src.Length; i += stride)
        {
            sx += src[i].X;
            sz += src[i].Z;
            n++;
        }
        float cx = n > 0 ? (float)(sx / n) : 0f;
        float cz = n > 0 ? (float)(sz / n) : 0f;
        float pad = MathF.Max(0.01f, localPad);
        for (int i = 0; i < src.Length; i++)
        {
            var p = src[i];
            float dx = p.X - cx;
            float dz = p.Z - cz;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len > 1e-4f)
            {
                float k = pad / len;
                p.X += dx * k;
                p.Z += dz * k;
            }
            dst[i] = p;
        }

        var tris = source.TriIndices ?? Array.Empty<int>();
        var copy = new int[tris.Length];
        Array.Copy(tris, copy, tris.Length);
        return new Mesh(dst, Array.Empty<int>(), copy);
    }

    static bool TryFindTrunkMeshFilter(GameObject root, out GameObject host, out MeshFilter filter)
    {
        GameObject? bestHost = null;
        MeshFilter? best = null;
        float bestScore = float.NegativeInfinity;

        void Consider(GameObject n, MeshFilter mf, MeshRenderer? mr)
        {
            var mesh = mf.Mesh;
            if (mesh?.Vertices == null || mesh.Vertices.Length < 8 || mesh.TriIndices == null)
                return;
            bool named = IsTrunkLabel(n.Name) || IsTrunkLabel(mf.SourceNodeName) || IsTrunkLabel(mr?.Material?.Name);
            if (!named && mr != null)
            {
                for (int i = 0; i < mr.MaterialPaths.Count; i++)
                {
                    if (IsTrunkLabel(mr.MaterialPaths[i]))
                    {
                        named = true;
                        break;
                    }
                }
            }
            bool foliage = !named && (IsFoliageName(n.Name) || IsFoliageName(mr?.Material?.Name));
            if (!foliage && !named && mr != null)
            {
                for (int i = 0; i < mr.MaterialPaths.Count; i++)
                {
                    if (IsFoliageName(mr.MaterialPaths[i]))
                    {
                        foliage = true;
                        break;
                    }
                }
            }
            if (foliage)
                return;

            MeshExtents(mesh, out float ex, out float ey, out float ez);
            float horiz = MathF.Max(ex, ez);
            float thin = ey / MathF.Max(0.02f, horiz);
            float score = (named ? 10000f : 0f) + thin;
            if (score <= bestScore)
                return;
            bestScore = score;
            bestHost = n;
            best = mf;
        }

        void Walk(GameObject n)
        {
            var behaviors = n.Behaviors;
            int filterIndex = 0;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is not MeshFilter mf)
                    continue;
                MeshRenderer? mr = null;
                int seen = 0;
                for (int j = 0; j < behaviors.Count; j++)
                {
                    if (behaviors[j] is not MeshRenderer r)
                        continue;
                    if (seen == filterIndex)
                    {
                        mr = r;
                        break;
                    }
                    seen++;
                }
                Consider(n, mf, mr);
                filterIndex++;
            }
            for (int c = 0; c < n.Children.Count; c++)
                Walk(n.Children[c]);
        }

        Walk(root);
        host = bestHost!;
        filter = best!;
        return best != null;
    }

    static bool IsTrunkLabel(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return IsTrunkName(name);
    }

    static void StripOldTrunkColliders(GameObject root)
    {
        var removeNodes = new List<GameObject>();
        var strip = new List<Behavior>();
        void Walk(GameObject n)
        {
            if (!ReferenceEquals(n, root) && string.Equals(n.Name, "TrunkCollider", StringComparison.Ordinal))
            {
                removeNodes.Add(n);
                return;
            }
            foreach (var b in n.Behaviors)
            {
                if (b is TreeTrunk || b is CapsuleCollider || b is MeshCollider)
                    strip.Add(b);
            }
            for (int i = 0; i < n.Children.Count; i++)
                Walk(n.Children[i]);
        }
        Walk(root);
        for (int i = 0; i < strip.Count; i++)
        {
            var owner = strip[i].gameObject;
            if (owner != null)
                owner.RemoveBehavior(strip[i]);
        }
        for (int i = 0; i < removeNodes.Count; i++)
            ReleaseSpawned(removeNodes[i]);
    }

    static bool TryFindTrunkMesh(GameObject root, out GameObject host, out Mesh mesh)
    {
        GameObject foundHost = null!;
        Mesh foundMesh = null!;
        float best = -1f;
        void Consider(GameObject n, MeshFilter mf, float nameBias)
        {
            var m = mf.Mesh;
            if (m?.Vertices == null || m.Vertices.Length < 8) return;
            MeshExtents(m, out float ex, out float ey, out float ez);
            float longest = MathF.Max(ex, MathF.Max(ey, ez));
            float thick = longest <= ex + 1e-6f ? MathF.Max(ey, ez)
                : longest <= ey + 1e-6f ? MathF.Max(ex, ez)
                : MathF.Max(ex, ey);
            float aspect = longest / MathF.Max(0.02f, thick);
            float score = nameBias + aspect;
            if (score <= best) return;
            best = score;
            foundHost = n;
            foundMesh = m;
        }
        void Walk(GameObject n)
        {
            bool trunk = IsTrunkName(n.Name);
            bool foliage = !trunk && IsFoliageName(n.Name);
            if (!foliage)
            {
                foreach (var b in n.Behaviors)
                {
                    if (b is MeshFilter mf)
                        Consider(n, mf, trunk ? 1000f : 0f);
                }
            }
            for (int i = 0; i < n.Children.Count; i++)
                Walk(n.Children[i]);
        }
        Walk(root);
        if (foundMesh != null)
        {
            host = foundHost;
            mesh = foundMesh;
            return true;
        }
        void WalkAny(GameObject n)
        {
            foreach (var b in n.Behaviors)
            {
                if (b is MeshFilter mf)
                    Consider(n, mf, 0f);
            }
            for (int i = 0; i < n.Children.Count; i++)
                WalkAny(n.Children[i]);
        }
        WalkAny(root);
        host = foundHost;
        mesh = foundMesh;
        return foundMesh != null;
    }

    static void MeshExtents(Mesh mesh, out float ex, out float ey, out float ez)
    {
        var v = mesh.Vertices;
        float minX = v[0].X, maxX = v[0].X, minY = v[0].Y, maxY = v[0].Y, minZ = v[0].Z, maxZ = v[0].Z;
        int stride = Math.Max(1, v.Length / 400);
        for (int i = 0; i < v.Length; i += stride)
        {
            var p = v[i];
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
            if (p.Z < minZ) minZ = p.Z;
            if (p.Z > maxZ) maxZ = p.Z;
        }
        ex = maxX - minX;
        ey = maxY - minY;
        ez = maxZ - minZ;
    }

    static bool IsTrunkName(string? name)
    {
        if (string.IsNullOrEmpty(name) || IsFoliageName(name)) return false;
        return name.Contains("trunk", StringComparison.OrdinalIgnoreCase)
            || name.Contains("bark", StringComparison.OrdinalIgnoreCase)
            || name.Contains("stem", StringComparison.OrdinalIgnoreCase)
            || name.Contains("stump", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsFoliageName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return name.Contains("leaf", StringComparison.OrdinalIgnoreCase)
            || name.Contains("foliage", StringComparison.OrdinalIgnoreCase)
            || name.Contains("canopy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("needle", StringComparison.OrdinalIgnoreCase)
            || name.Contains("branch", StringComparison.OrdinalIgnoreCase)
            || name.Contains("twig", StringComparison.OrdinalIgnoreCase)
            || name.Contains("frond", StringComparison.OrdinalIgnoreCase);
    }

    void EnsureLocalTreeModels()
    {
        if (_localTreeScanDone && _localTreeModels.Count > 0)
            return;
        if (ProjectService.Current == null)
            return;
        // No profile model on disk yet (procedural trees only, or assets still copying):
        // look again every two seconds. A scan probes the disk for every profile entry,
        // and with nothing found the tree and coral ticks both ran it every frame.
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_localTreeScanDone && now - _localTreeScanAt < System.Diagnostics.Stopwatch.Frequency * 2)
            return;
        _localTreeScanAt = now;
        _localTreeScanDone = true;
        if (_vegProfiles.Count == 0)
            _vegProfiles = VegetationProfileLibrary.LoadAll();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddProfile(VegetationProfile? profile)
        {
            if (profile == null) return;
            ConsiderLocalTreeModel(profile.TreeModelPath, seen);
            var items = profile.TreeItems;
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (it != null)
                    ConsiderLocalTreeModel(it.ModelPath, seen);
            }
        }
        string universalId = string.IsNullOrWhiteSpace(UniversalVegetationProfileId) ? "Universal" : UniversalVegetationProfileId.Trim();
        var underwaterProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cfgBiomes = _terrain?.Config?.Biomes;
        if (cfgBiomes != null)
        {
            for (int i = 0; i < cfgBiomes.Length; i++)
            {
                var cb = cfgBiomes[i];
                if (cb == null || !cb.SpawnWater) continue;
                if (!string.IsNullOrWhiteSpace(cb.VegetationProfileId))
                    underwaterProfileIds.Add(cb.VegetationProfileId);
                if (!string.IsNullOrWhiteSpace(cb.Name))
                    underwaterProfileIds.Add(cb.Name);
            }
        }
        var lifeUw = GetComponent<PlanetLifeStreaming>()?.UnderwaterLife;
        if (lifeUw != null)
        {
            for (int i = 0; i < lifeUw.Length; i++)
                if (!string.IsNullOrWhiteSpace(lifeUw[i]?.ProfileId))
                    underwaterProfileIds.Add(lifeUw[i].ProfileId);
        }

        // Register underwater profile models first so they are dynamically excluded from the land tree pool
        // regardless of asset filename (no hardcoded "coral" path heuristics).
        foreach (var profile in _vegProfiles.Values)
        {
            if (profile == null || string.IsNullOrWhiteSpace(profile.Id))
                continue;
            if (underwaterProfileIds.Contains(profile.Id))
                RememberCoralModels(profile);
        }

        if (_vegProfiles.TryGetValue(universalId, out var universal) && !underwaterProfileIds.Contains(universalId))
            AddProfile(universal);
        foreach (var profile in _vegProfiles.Values)
        {
            if (profile == null || string.Equals(profile.Id, universalId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrWhiteSpace(profile.Id) && underwaterProfileIds.Contains(profile.Id))
                continue;
            AddProfile(profile);
        }
    }

    void RememberCoralModels(VegetationProfile profile)
    {
        var items = profile.TreeItems;
        if (items == null) return;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it == null || string.IsNullOrWhiteSpace(it.ModelPath)) continue;
            if (!IsSupportedModelPath(it.ModelPath)) continue;
            string path = PlanetAssetIO.NormalizeAssetReference(it.ModelPath);
            bool have = false;
            for (int c = 0; c < _coralModels.Count; c++)
            {
                if (string.Equals(_coralModels[c], path, StringComparison.OrdinalIgnoreCase))
                {
                    have = true;
                    break;
                }
            }
            if (!have)
            {
                _coralModels.Add(path);
                string? abs = ResolveTreeModelAbsPath(path);
                if (!string.IsNullOrWhiteSpace(abs))
                    RequestTreeTemplateLoad(abs);
            }
        }
    }

    bool IsUnderwaterModelPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || _coralModels.Count == 0) return false;
        string norm = PlanetAssetIO.NormalizeAssetReference(path);
        for (int i = 0; i < _coralModels.Count; i++)
            if (string.Equals(_coralModels[i], norm, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    bool WaitForProfileTreeFbxs()
    {
        if (_localTreeModels.Count == 0)
            return true;

        int ready = CountReadyLocalTreeModels();
        if (ready > 0)
        {
            // Drop only procedural stand-ins. Clearing the whole carpet made real trees
            // vanish and reappear every time another FBX finished.
            if (_carpetUsedFallbackTrees)
            {
                RemoveProceduralCarpetTrees();
                _carpetUsedFallbackTrees = false;
                _prebuiltTreesReady = false; // plant the real trees where the stand-ins were
                _treeSettled = false;
            }
            _treeImportWaitSec = 0f;
            return true;
        }

        for (int i = 0; i < _localTreeModels.Count; i++)
        {
            string? abs = ResolveTreeModelAbsPath(_localTreeModels[i]);
            if (!string.IsNullOrWhiteSpace(abs))
                RequestTreeTemplateLoad(abs);
        }

        _treeImportWaitSec += Math.Max(1f / 60f, (float)Time.deltaTime);
        // A synchronous FBX import on the game thread is a multi-second freeze at
        // scene start. Only fall back to it at most once if the background loader went idle.
        if (!_forcedMainThreadTreeLoadOnce && _treeImportWaitSec >= 4f && Volatile.Read(ref s_templateLoaderRunning) == 0 && s_pendingTemplateLoads.IsEmpty)
        {
            _treeImportWaitSec = 0f;
            _forcedMainThreadTreeLoadOnce = true;
#if !XBOX_UWP
            // Importing an FBX here runs on the game thread. On the Xbox player that
            // call does not return and the frame stops after the background loads finish.
            TryForceLoadProfileTreesOnMainThread();
#endif
        }

        // Profile has real FBXs - do not plant white procedural stand-ins.
        return CountReadyLocalTreeModels() > 0;
    }

    int CountReadyLocalTreeModels()
    {
        RefreshReadyTreeModels();
        return _readyTreeScratch.Count;
    }

    /// <summary>
    /// Fill <see cref="_readyTreeScratch"/> with the profile models whose template has loaded.
    /// Rebuilt only when a template was added or dropped. The tree tick asks every frame, and
    /// each ask used to resolve every model's path and build its cache key again.
    /// </summary>
    void RefreshReadyTreeModels()
    {
        int version = Volatile.Read(ref s_treeTemplateVersion);
        if (version == _readyTreeVersion && _readyTreeModelCount == _localTreeModels.Count)
            return;
        _readyTreeVersion = version;
        _readyTreeModelCount = _localTreeModels.Count;
        _readyTreeScratch.Clear();
        for (int i = 0; i < _localTreeModels.Count; i++)
        {
            string? abs = ResolveTreeModelAbsPath(_localTreeModels[i]);
            if (!string.IsNullOrWhiteSpace(abs) && TryGetReadyTreeTemplate(abs, out _))
                _readyTreeScratch.Add(_localTreeModels[i]);
        }
    }

    void TryForceLoadProfileTreesOnMainThread()
    {
        int max = Math.Min(3, _localTreeModels.Count);
        for (int i = 0; i < max; i++)
        {
            string? abs = ResolveTreeModelAbsPath(_localTreeModels[i]);
            if (string.IsNullOrWhiteSpace(abs) || !File.Exists(abs))
                continue;
            try { GetOrLoadTreeTemplate(abs); }
            catch (Exception ex)
            {
                Log.Warning($"[PlanetVegetationSystem] Failed to load tree template '{abs}': {ex.Message}");
            }
            if (TryGetReadyTreeTemplate(abs, out _))
                return;
        }
    }

    void ConsiderLocalTreeModel(string? stored, HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(stored) || !IsSupportedModelPath(stored))
            return;
        string? abs = ResolveTreeModelAbsPath(stored);
        if (string.IsNullOrWhiteSpace(abs) || !File.Exists(abs) || IsExcessivelyHeavySourceModel(abs))
            return;
        if (!seen.Add(abs))
            return;
        if (IsUnderwaterModelPath(stored))
            return;
        _localTreeModels.Add(PlanetAssetIO.NormalizeAssetReference(stored));
        RequestTreeTemplateLoad(abs);
    }

    bool TrySpawnLocalCarpetTree(int token, SN.Vector3 dir)
    {
        if (_terrain?.gameObject == null || _terrain.Config == null)
            return false;
        dir = SafeNormalize(dir, SN.Vector3.UnitY);
        string? model = PickReadyLocalTreeModel(token);
        bool procedural = string.IsNullOrWhiteSpace(model) && _localTreeModels.Count == 0;
        if (string.IsNullOrWhiteSpace(model) && !procedural)
            return false;
        var planetW = GetPlanetWorldMatrix();
        // Integer hash: Fract(token * 0.127f) on a ~1e9 token has no fractional bits, so
        // every tree got the same scale and faced the same way.
        float scale = 1.15f + (CellHash((uint)token ^ 0x3C6EF372u) & 0xFFFF) * (0.45f / 65536f);
        float treePad = GetTreeRadialOutwardPadding(scale);
        var radialW = LocalDirectionToWorld(planetW, dir);
        var surfN = SamplePlanetSurfaceNormal(_terrain, planetW, dir);
        var surface = VegetationWorldPoint(_terrain, planetW, dir, treePad);
        var placeUp = ResolvePlanetTreeWorldUp(radialW, surfN);
        float yaw = CarpetCellYaw(token);

        if (UseGpuInstancedTrees && TrySpawnGpuInstancedCarpetTree(token, dir, model, procedural, scale, treePad, placeUp, yaw))
            return true;

        var go = new GameObject($"LocalTree_{token:X8}");
        AttachSpawnedInstance(go);
        SetLocalCrustPosition(go, dir, treePad);

        bool spawned = false;
        if (!string.IsNullOrWhiteSpace(model))
            spawned = TrySpawnImportedVegetationMesh(go, model, isGrass: false, scale, surface, radialW, placeUp, yaw);
        if (!spawned && _localTreeModels.Count == 0 && !_deferSpawnForTemplate)
        {
            spawned = TrySpawnProceduralPlanetTree(go, scale, surface, radialW, placeUp, yaw);
            if (spawned)
            {
                _carpetUsedFallbackTrees = true;
                _carpetProceduralTreeTokens.Add(token);
            }
        }
        if (!spawned)
        {
            go.RemoveFromParent();
            return false;
        }

        _carpetTrees[token] = go;
        _carpetTreeDirs[token] = dir;
        RememberTreeGround(token, dir, _treeShellR);
        return true;
    }

    bool TrySpawnGpuInstancedCarpetTree(
        int token,
        SN.Vector3 dir,
        string? modelPath,
        bool allowProcedural,
        float baseScale,
        float treePad,
        SN.Vector3 placeUpWorld,
        float yawDeg)
    {
        if (_terrain?.Config == null) return false;
        List<PlanetGpuTrees.SubmeshPart>? parts = null;
        float meshExtent = 1f;

        if (!string.IsNullOrWhiteSpace(modelPath))
        {
            string? abs = ResolveTreeModelAbsPath(modelPath);
            if (string.IsNullOrWhiteSpace(abs) || !TryGetGpuTreeTemplateParts(abs, out parts, out meshExtent, out _))
            {
                if (!string.IsNullOrWhiteSpace(abs))
                    RequestTreeTemplateLoad(abs);
                return false;
            }
        }
        else if (allowProcedural)
        {
            parts = GetOrCreateProceduralGpuTreeParts(out meshExtent);
            _carpetUsedFallbackTrees = true;
            _carpetProceduralTreeTokens.Add(token);
        }
        else
        {
            return false;
        }

        if (parts == null || parts.Count == 0)
            return false;

        float grassWorldH = Math.Clamp(Math.Max(GrassBaseHeight, 4.5f), 4.5f, 7.2f);
        float desiredHeight = Math.Max(16f, Math.Max(TreeBaseHeight * 2.2f, grassWorldH * 2.5f));
        float worldScale = Math.Max(0.01f, baseScale);
        if (meshExtent > 1e-4f)
        {
            float fit = desiredHeight / meshExtent;
            worldScale *= Math.Clamp(fit, 0.12f, 200f);
            float projected = meshExtent * worldScale;
            if (projected < desiredHeight * 0.5f)
                worldScale = (desiredHeight * 0.92f) / meshExtent;
        }
        worldScale = Math.Clamp(worldScale, 0.35f, 240f);
        float localScale = _terrain.WorldToLocalLength(worldScale);

        // Seat flush onto visible ground (slightly sunk so roots never hover on slopes).
        var localPos = _terrain.SampleVegetationAnchorLocal(dir);
        float sinkLocal = _terrain.WorldToLocalLength(0.28f);
        localPos += dir * (_terrain.WorldToLocalLength(treePad) - sinkLocal);

        var planetW = GetPlanetWorldMatrix();
        SN.Vector3 localUp = dir;
        if (SN.Matrix4x4.Invert(planetW, out var invPlanet))
        {
            var upL = SN.Vector3.TransformNormal(placeUpWorld, invPlanet);
            if (upL.LengthSquared() > 1e-6f)
                localUp = SN.Vector3.Normalize(upL);
        }

        float yawRad = yawDeg * (MathF.PI / 180f);
        PlanetGpuTrees.AddOrUpdateTree(this, token, parts, localPos, localUp, localScale, yawRad, SN.Vector3.One);
        _gpuCarpetTrees[token] = new GpuTreeRecord(dir, localPos, localUp, localScale, yawRad, baseScale, modelPath, treePad);
        _carpetTreeDirs[token] = dir;
        RememberTreeGround(token, dir, _treeShellR);
        return true;
    }

    void ReseatGpuCarpetTree(int token, GpuTreeRecord rec)
    {
        if (_terrain == null) return;
        var localPos = _terrain.SampleVegetationAnchorLocal(rec.Dir);
        float sinkLocal = _terrain.WorldToLocalLength(0.28f);
        localPos += rec.Dir * (_terrain.WorldToLocalLength(rec.TrunkPad) - sinkLocal);
        PlanetGpuTrees.UpdateTreeTransform(this, token, localPos, rec.LocalUp, rec.Scale, rec.YawRad);
        _gpuCarpetTrees[token] = rec with { LocalPos = localPos };
        if (_pooledTreeColliders.TryGetValue(token, out var colGo))
            colGo.Transform.Position = new Vector3(localPos.X, localPos.Y, localPos.Z);
    }

    bool _forcedMainThreadTreeLoadOnce;
    SN.Vector3 _lastColliderPoolDir = new(float.NaN);
    readonly List<(int Token, float DistSq)> _nearTreeColliderScratch = new(32);
    readonly HashSet<int> _wantedTreeColliderScratch = new();
    readonly List<int> _coralDropScratch = new(16);

    /// <summary>
    /// Maintain a lightweight pool of up to 20 invisible trunk-collider GameObjects around the
    /// player in Play Mode so trunk collision and tree chopping still work with GPU-instanced trees.
    /// </summary>
    void UpdatePooledTreeColliders(SN.Vector3 camDir, float radius)
    {
        if (_terrain == null || _gpuCarpetTrees.Count == 0)
        {
            if (_pooledTreeColliders.Count > 0)
                ClearPooledTreeColliders();
            return;
        }

        // Skip scanning all prebuilt GPU trees until the player actually moves ~2.5 m.
        float invR = 1f / MathF.Max(1f, radius);
        float moveThresh = 2.5f * invR;
        if (!float.IsNaN(_lastColliderPoolDir.X)
            && (_lastColliderPoolDir - camDir).LengthSquared() < moveThresh * moveThresh
            && _pooledTreeColliders.Count > 0)
            return;

        // Update every few stream ticks to keep overhead near zero.
        if (++_colliderPoolTick % 4 != 0 && _pooledTreeColliders.Count > 0)
            return;
        _lastColliderPoolDir = camDir;

        const int maxColliders = 20;
        const float colliderRangeM = 36f;
        float rangeDir = colliderRangeM * invR;
        float rangeDirSq = rangeDir * rangeDir;

        // Collect nearby GPU trees sorted by distance (reusable scratch buffers, zero GC).
        var near = _nearTreeColliderScratch;
        near.Clear();
        foreach (var kv in _gpuCarpetTrees)
        {
            float d2 = (kv.Value.Dir - camDir).LengthSquared();
            if (d2 <= rangeDirSq)
                near.Add((kv.Key, d2));
        }

        if (near.Count > maxColliders)
        {
            near.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
            near.RemoveRange(maxColliders, near.Count - maxColliders);
        }

        var wanted = _wantedTreeColliderScratch;
        wanted.Clear();
        for (int i = 0; i < near.Count; i++)
            wanted.Add(near[i].Token);

        // Release colliders that moved out of the near pool.
        _carpetStale.Clear();
        foreach (var token in _pooledTreeColliders.Keys)
        {
            if (!wanted.Contains(token))
                _carpetStale.Add(token);
        }
        for (int i = 0; i < _carpetStale.Count; i++)
        {
            int tok = _carpetStale[i];
            if (_pooledTreeColliders.Remove(tok, out var old))
            {
                _colliderTokenByGo.Remove(old);
                ReleaseSpawned(old);
            }
        }

        // Spawn missing pooled trunk colliders (no MeshRenderer, only MeshCollider + TreeTrunk).
        for (int i = 0; i < near.Count; i++)
        {
            int tok = near[i].Token;
            if (_pooledTreeColliders.ContainsKey(tok))
                continue;
            if (!_gpuCarpetTrees.TryGetValue(tok, out var rec))
                continue;

            Mesh? trunkMesh = null;
            if (!string.IsNullOrWhiteSpace(rec.ModelPath))
            {
                string? abs = ResolveTreeModelAbsPath(rec.ModelPath);
                if (!string.IsNullOrWhiteSpace(abs) && TryGetGpuTreeTemplateParts(abs, out _, out _, out var tm))
                    trunkMesh = tm;
            }
            if (trunkMesh == null)
            {
                var proc = GetOrCreateProceduralGpuTreeParts(out _);
                if (proc.Count > 0) trunkMesh = proc[0].Mesh;
            }
            if (trunkMesh == null) continue;

            var colGo = new GameObject($"TreeCollider_{tok:X8}");
            AttachSpawnedInstance(colGo);
            colGo.Transform.Position = new Vector3(rec.LocalPos.X, rec.LocalPos.Y, rec.LocalPos.Z);
            colGo.Transform.Scale = new Vector3(rec.Scale, rec.Scale, rec.Scale);
            var planetW = GetPlanetWorldMatrix();
            var upW = LocalDirectionToWorld(planetW, rec.LocalUp);
            SetSurfaceAlignedRotation(colGo, upW, rec.YawRad * (180f / MathF.PI));

            var mc = colGo.AddBehavior<MeshCollider>();
            mc.ClearTargets();
            mc.Mesh = InflateTrunkMesh(trunkMesh, TrunkColliderWorldPad(colGo));
            mc.BindToTargetTransform = true;
            mc.IsTrigger = false;
            colGo.AddBehavior<TreeTrunk>();

            _pooledTreeColliders[tok] = colGo;
            _colliderTokenByGo[colGo] = tok;
        }
    }

    static bool TryGetGpuTreeTemplateParts(
        string absModelPath,
        out List<PlanetGpuTrees.SubmeshPart> parts,
        out float meshExtent,
        out Mesh? trunkMesh)
    {
        parts = null!;
        meshExtent = 1f;
        trunkMesh = null;
        if (!TryGetReadyTreeTemplate(absModelPath, out var tpl))
            return false;

        string key = TreeTemplateKeyFor(absModelPath).Key;
        lock (s_gpuTreeTemplateParts)
        {
            if (s_gpuTreeTemplateParts.TryGetValue(key, out var cached) && cached.Parts.Count > 0)
            {
                parts = cached.Parts;
                meshExtent = cached.MeshExtent;
                trunkMesh = cached.TrunkMesh;
                return true;
            }
        }

        if (tpl.Source == null)
            return false;

        var extracted = new List<PlanetGpuTrees.SubmeshPart>(4);
        Mesh? bestTrunk = null;
        CollectSubmeshPartsRecursive(tpl.Source, extracted, ref bestTrunk);
        if (extracted.Count == 0)
            return false;

        float ext = tpl.MeshExtent > 1e-3f ? tpl.MeshExtent : EstimateHierarchyVerticalExtent(tpl.Source);
        if (ext < 1e-3f) ext = 1f;
        bestTrunk ??= extracted[0].Mesh;

        lock (s_gpuTreeTemplateParts)
            s_gpuTreeTemplateParts[key] = (extracted, ext, bestTrunk);

        parts = extracted;
        meshExtent = ext;
        trunkMesh = bestTrunk;
        return true;
    }

    static bool IsColliderOrProxyName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("collider", StringComparison.OrdinalIgnoreCase)
            || name.Contains("collision", StringComparison.OrdinalIgnoreCase);
    }

    static void CollectSubmeshPartsRecursive(GameObject node, List<PlanetGpuTrees.SubmeshPart> dst, ref Mesh? trunkMesh)
    {
        if (node == null || !node.Enabled) return;
        if (IsColliderOrProxyName(node.Name))
            return;

        MeshFilter? pendingMf = null;
        foreach (var b in node.Behaviors)
        {
            if (b is MeshFilter f && f.Mesh != null)
            {
                pendingMf = f;
                continue;
            }
            if (b is MeshRenderer r && pendingMf?.Mesh != null)
            {
                bool skip = !r.Enabled
                    || IsColliderOrProxyName(pendingMf.SourceNodeName)
                    || IsColliderOrProxyName(r.Material?.Name);
                if (!skip && r.MaterialPaths != null)
                {
                    for (int mp = 0; mp < r.MaterialPaths.Count; mp++)
                    {
                        if (IsColliderOrProxyName(r.MaterialPaths[mp]))
                        {
                            skip = true;
                            break;
                        }
                    }
                }

                if (!skip)
                {
                    var mat = r.Material;
                    if (mat == null && r.MaterialPaths != null && r.MaterialPaths.Count > 0)
                    {
                        try { mat = ProjectService.MaterialsLoad(r.MaterialPaths[0]); }
                        catch (Exception ex)
                        {
                            Log.Warning($"[PlanetVegetationSystem] Failed to load vegetation material '{r.MaterialPaths[0]}': {ex.Message}");
                        }
                    }
                    if (mat != null)
                    {
                        try { MaterialUtil.EnsureOpaqueFoliageCutout(mat); } catch { }
                    }
                    dst.Add(new PlanetGpuTrees.SubmeshPart(pendingMf.Mesh, mat, true));
                    if (trunkMesh == null && (
                        (node.Name?.Contains("trunk", StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (node.Name?.Contains("bark", StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (pendingMf.SourceNodeName?.Contains("trunk", StringComparison.OrdinalIgnoreCase) ?? false)))
                    {
                        trunkMesh = pendingMf.Mesh;
                    }
                }
                pendingMf = null;
            }
        }
        if (pendingMf?.Mesh != null && !IsColliderOrProxyName(pendingMf.SourceNodeName))
            dst.Add(new PlanetGpuTrees.SubmeshPart(pendingMf.Mesh, null, true));

        for (int i = 0; i < node.Children.Count; i++)
            CollectSubmeshPartsRecursive(node.Children[i], dst, ref trunkMesh);
    }

    static List<PlanetGpuTrees.SubmeshPart> GetOrCreateProceduralGpuTreeParts(out float meshExtent)
    {
        meshExtent = 1f;
        if (s_proceduralGpuTreeParts != null)
            return s_proceduralGpuTreeParts;

        // Simple 2-part procedural tree (trunk + foliage crown) in unit height [0..1].
        var trunk = Mesh.CreateCylinder(sides: 6, radius: 0.08f, height: 0.50f);
        // Shift cylinder so base sits at y = 0.
        for (int i = 0; i < trunk.Vertices.Length; i++)
            trunk.Vertices[i] = new SN.Vector3(trunk.Vertices[i].X, trunk.Vertices[i].Y + 0.25f, trunk.Vertices[i].Z);

        var crown = Mesh.CreateCone(sides: 8, radius: 0.42f, height: 0.72f);
        for (int i = 0; i < crown.Vertices.Length; i++)
            crown.Vertices[i] = new SN.Vector3(crown.Vertices[i].X, crown.Vertices[i].Y + 0.64f, crown.Vertices[i].Z);

        var trunkMat = new Material { Name = "ProcTreeTrunk", BaseColor = Avalonia.Media.Color.FromArgb(255, 88, 60, 38), Roughness = 0.9f };
        var crownMat = new Material { Name = "ProcTreeCrown", BaseColor = Avalonia.Media.Color.FromArgb(255, 52, 118, 44), Roughness = 0.85f };

        s_proceduralGpuTreeParts = new List<PlanetGpuTrees.SubmeshPart>
        {
            new(trunk, trunkMat, false),
            new(crown, crownMat, true)
        };
        return s_proceduralGpuTreeParts;
    }

    /// <summary>Underwater profile meshes. Plant a few on the seabed near the camera.</summary>
    void TickUnderwaterCoral(SN.Vector3 cameraPos, float dt)
    {
        if (_terrain?.Config == null || !_terrain.EnableWater) return;
        if (_coralModels.Count == 0)
            EnsureLocalTreeModels();
        if (_coralModels.Count == 0) return;

        _coralTick += dt;
        if (_coralTick < 0.4f) return;
        _coralTick = 0f;

        var camLocal = _terrain.WorldToLocal(cameraPos);
        if (camLocal.LengthSquared() < 1e-6f) return;
        var camDir = SN.Vector3.Normalize(camLocal);
        float radius = Math.Max(1f, _terrain.Config.EffectiveWorldRadius);

        float keep = 90f;
        float maxDirDeltaSq = (keep / radius) * (keep / radius);
        var drop = _coralDropScratch;
        drop.Clear();
        foreach (var kv in _coralPatches)
        {
            var dir = RadialDirFromLocalPosition(new SN.Vector3(
                (float)kv.Value.Transform.Position.X,
                (float)kv.Value.Transform.Position.Y,
                (float)kv.Value.Transform.Position.Z));
            if ((camDir - dir).LengthSquared() > maxDirDeltaSq)
                drop.Add(kv.Key);
        }
        for (int i = 0; i < drop.Count; i++)
        {
            if (_coralPatches.TryGetValue(drop[i], out var old))
                old?.RemoveFromParent();
            _coralPatches.Remove(drop[i]);
        }

        const int cap = 28;
        if (_coralPatches.Count >= cap) return;

        CarpetTangentBasis(camDir, out var t, out var b);
        float probe = 14f;
        int added = 0;
        int probes = 0;
        long coralDeadline = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(System.Diagnostics.Stopwatch.Frequency * 0.0015);
        float seaTop = CoralSeaTop(out float carveMax);
        for (int ring = 1; ring <= 6 && added < 1 && _coralPatches.Count < cap; ring++)
        {
            int perim = ring * 6;
            for (int k = 0; k < perim && added < 1; k++)
            {
                if (++probes > 32 || System.Diagnostics.Stopwatch.GetTimestamp() > coralDeadline)
                    return;
                float ang = (k + ring * 0.37f) / perim * MathF.Tau;
                float dist = ring * probe;
                var dir = SafeNormalize(camDir * radius + t * (MathF.Cos(ang) * dist) + b * (MathF.Sin(ang) * dist), camDir);
                int token = CarpetCellToken(9, dir, 48, out _, out _, out _);
                if (_coralPatches.ContainsKey(token)) continue;
                // Two height lookups rule out ground that cannot be deep enough. Inland this
                // is every probe, and each one used to run the full dry-land and water tests.
                if (!CoralDepthPossible(dir, seaTop, carveMax)) continue;
                if (IsCheapDryLandForCarpet(dir)) continue;
                // Cliff faces next to the sea still sample as shallow water.
                // Corals need a real basin, not the shoreline.
                if (!PassesSlopeAltitude(dir, 0f, 18f, 0f, 1f)) continue;
                if (!TryGetWaterDepth(dir, out float depth) || depth < CoralMinDepth || depth > 40f) continue;
                if (!TrySpawnCoral(token, dir)) continue;
                added++;
            }
        }
    }

    const float CoralMinDepth = 8f;

    /// <summary>
    /// Highest water surface that can reach coral depth (planet-local), and the most the
    /// water carve can lower the crust below the baked height.
    /// </summary>
    float CoralSeaTop(out float carveMax)
    {
        var config = _terrain!.Config!;
        carveMax = 0f;
        var paths = config.WaterPaths;
        if (paths is { Length: > 0 })
        {
            for (int i = 0; i < paths.Length && i < PlanetWaterSampler.MaxWaterPaths; i++)
                carveMax += MathF.Abs(paths[i].Depth);
        }
        else if (config.HasRiver)
            carveMax += MathF.Abs(config.RiverDepth);
        if (config.UseFlowAccumulationRivers)
            carveMax += MathF.Abs(config.FlowRiverDepth);
        var bodies = config.WaterBodies;
        if (bodies != null)
        {
            // Each inland body lowers its basin by at most 4.
            for (int i = 0; i < bodies.Length && i < PlanetWaterSampler.MaxWaterBodies; i++)
            {
                if (bodies[i].Kind != PlanetWaterBodyKind.Ocean)
                    carveMax += 4f;
            }
        }
        return MathF.Max(config.SeaLevel, PlanetWaterSampler.GetOceanFillRadius(config));
    }

    /// <summary>
    /// False when the crust here cannot be under <see cref="CoralMinDepth"/> of water.
    /// Only the sea gets that deep. A lake fills at most 4.5 over its bed, and a river
    /// 0.35 over its bed or, where it runs out to the ocean, no higher than the sea.
    /// So the baked height, less what the water carve can take off, must sit that far
    /// below the sea surface.
    /// </summary>
    bool CoralDepthPossible(SN.Vector3 dir, float seaTop, float carveMax)
    {
        if (!_terrain!.HasBakedStandSurface)
            return true;
        float crust = _terrain.WorldToLocalLength(_terrain.SampleEditedCubemapWorldRadius(dir));
        if (crust - carveMax <= seaTop - CoralMinDepth)
            return true;
        // Dug or built ground. The water table reads the undug crust, so a pit can
        // hold more water than its bed height suggests. Leave those to the full test.
        float undug = _terrain.WorldToLocalLength(_terrain.SampleUndugStandWorldRadius(dir));
        return MathF.Abs(undug - crust) > 0.01f;
    }

    bool TrySpawnCoral(int token, SN.Vector3 dir)
    {
        if (_terrain?.gameObject == null || _coralModels.Count == 0) return false;
        dir = SafeNormalize(dir, SN.Vector3.UnitY);
        string model = _coralModels[(token < 0 ? -token : token) % _coralModels.Count];
        float scale = 1f;
        var planetW = GetPlanetWorldMatrix();
        var radialW = LocalDirectionToWorld(planetW, dir);
        var surfN = SamplePlanetSurfaceNormal(_terrain, planetW, dir);
        var surface = VegetationWorldPoint(_terrain, planetW, dir, 0.02f);
        var placeUp = ResolvePlanetTreeWorldUp(radialW, surfN);
        float yaw = CarpetCellYaw(token);
        var go = new GameObject($"Coral_{token:X8}");
        AttachSpawnedInstance(go);
        SetLocalCrustPosition(go, dir, 0.02f);
        if (!TrySpawnImportedVegetationMesh(go, model, isGrass: false, scale, surface, radialW, placeUp, yaw, scaleToTreeHeight: false))
        {
            go.RemoveFromParent();
            return false;
        }
        _coralPatches[token] = go;
        return true;
    }

    string? PickReadyLocalTreeModel(int token)
    {
        RefreshReadyTreeModels();
        if (_readyTreeScratch.Count == 0)
            return null;
        int idx = token < 0 ? -token : token;
        return _readyTreeScratch[idx % _readyTreeScratch.Count];
    }

    bool TrySpawnProceduralPlanetTree(
        GameObject go,
        float scale,
        SN.Vector3 surface,
        SN.Vector3 radialW,
        SN.Vector3 placeUp,
        float yawDeg)
    {
        if (go == null)
            return false;
        if (!go.Behaviors.OfType<MeshFilter>().Any())
            go.AddBehavior(new MeshFilter());
        if (!go.Behaviors.OfType<MeshRenderer>().Any())
            go.AddBehavior(new MeshRenderer());
        if (!go.Behaviors.OfType<TreeLOD>().Any())
            go.AddBehavior(new TreeLOD());
        var tree = go.Behaviors.OfType<Tree>().FirstOrDefault();
        if (tree == null)
        {
            tree = new Tree();
            go.AddBehavior(tree);
        }

        int seed = HashCode.Combine(go.Name, (int)(yawDeg * 10f));
        tree.ModelPath = "";
        tree.Shape = (Math.Abs(seed) % 3) switch
        {
            0 => CanopyShape.Cone,
            1 => CanopyShape.LayeredCone,
            _ => CanopyShape.Sphere
        };
        tree.TrunkHeight = 4.4f + Fract(seed * 0.17f) * 3.8f;
        tree.TrunkRadiusBottom = 0.22f + Fract(seed * 0.31f) * 0.16f;
        tree.TrunkRadiusTop = 0.08f + Fract(seed * 0.41f) * 0.08f;
        tree.CanopyRadius = 1.7f + Fract(seed * 0.23f) * 1.9f;
        tree.CanopyHeight = 2.4f + Fract(seed * 0.29f) * 2.6f;
        tree.TrunkSegments = 6;
        tree.CanopySegments = 7;
        tree.CanopyLayers = 3;
        tree.IsVegetation = true;
        tree.RebuildTree();

        float s = Math.Clamp(scale, 0.85f, 1.85f);
        go.Transform.Scale = new Vector3(s, s, s);
        SetSurfaceAlignedRotation(go, placeUp, yawDeg);
        SinkTreeRootsToSurface(go, surface, radialW, placeUp, s);
        if (!go.Behaviors.OfType<MeshFilter>().Any(mf => mf.Mesh != null))
            return false;
        StampTrunkCollider(go);
        return true;
    }

    bool IsCheapDryLandForCarpet(SN.Vector3 dir)
        => TryPrepareCarpetClump(dir, out _, out _);

    static float Fract(float x) => x - MathF.Floor(x);

    void CollectNearestPlacementIndices(bool isGrass, int maxCount, float maxDistSq, SN.Vector3 cameraPos, List<int> result)
    {
        result.Clear();
        if (_assetPlacements.Count == 0 || maxCount <= 0 || _terrain?.Config == null)
            return;
        if (_assetDirs.Count != _assetPlacements.Count || _grassBuckets.Count + _treeBuckets.Count == 0)
            RebuildAssetPlacementAccel();

        var buckets = isGrass ? _grassBuckets : _treeBuckets;
        if (buckets.Count == 0)
            return;

        float radius = Math.Max(1f, _terrain.Config.EffectiveWorldRadius);
        var camLocal = _terrain.WorldToLocal(cameraPos);
        var camDir = camLocal.LengthSquared() < 1e-8f
            ? SN.Vector3.UnitY
            : SN.Vector3.Normalize(camLocal);

        // |u-v|^2 on the unit sphere -> crust chord^2 = that * r^2. Ignores camera altitude.
        float maxDirDeltaSq = maxDistSq / (radius * radius);
        UnpackDirBucket(PackDirBucket(camDir), out int cx, out int cy, out int cz);

        float bin = 2f / DirBucketRes;
        float ang = MathF.Sqrt(Math.Max(1e-8f, maxDistSq)) / radius;
        // Occupied-bucket expand only. A cubic 16-ring is ~36k empty probes; a 50k
        // fallback with a k-heap is tens of milliseconds. Earth spawn sits ~540 m
        // from the nearest stored grass, so keep enough ring to reach ~0.65 R.
        int ring = Math.Clamp((int)MathF.Ceiling(ang / bin) + 1, 2, 16);

        if (_nearestIdxScratch.Length < maxCount)
        {
            _nearestIdxScratch = new int[maxCount];
            _nearestDistScratch = new float[maxCount];
        }
        int count = 0;

        for (int r = 0; r <= ring && count < maxCount; r++)
        {
            foreach (var kv in buckets)
            {
                if (count >= maxCount) break;
                UnpackDirBucket(kv.Key, out int x, out int y, out int z);
                int md = Math.Max(Math.Abs(x - cx), Math.Max(Math.Abs(y - cy), Math.Abs(z - cz)));
                if (md != r) continue;
                var list = kv.Value;
                for (int n = 0; n < list.Count && count < maxCount; n++)
                {
                    int i = list[n];
                    if ((uint)i >= (uint)_assetDirs.Count) continue;
                    float dirD2 = (camDir - _assetDirs[i]).LengthSquared();
                    if (dirD2 > maxDirDeltaSq) continue;
                    _nearestIdxScratch[count++] = i;
                }
            }
        }

        for (int i = 0; i < count; i++)
            result.Add(_nearestIdxScratch[i]);
    }

    void EnsureLeafEntries(QuadNode leaf, string key)
    {
        if (!_leafEntries.TryGetValue(key, out var entries))
        {
            entries = new List<Entry>();
            _leafEntries[key] = entries;
        }

        if (_terrain?.Config == null) return;

        if (!_manualSpawnPass && entries.Count > 0)
        {
            int existingTrees = 0;
            int existingGrass = 0;
            int existingExtra = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.IsGrass || e.Kind == VegKind.Grass) existingGrass++;
                else if (e.Kind is VegKind.Bush or VegKind.Rock or VegKind.Underwater or VegKind.Vein)
                    existingExtra++;
                else existingTrees++;
            }
            int treeDone = PlayPerfLimited ? Math.Min(4, MaxTreesPerLeaf) : MaxTreesPerLeaf;
            int grassDone = BatchGrassPerLeaf
                ? Math.Max(8, MaxGrassClumpsPerLeaf)
                : MaxGrassClumpsPerLeaf;
            int extraDone = Math.Max(2, MaxTreesPerLeaf);
            if (existingTrees >= treeDone && existingGrass >= grassDone && existingExtra >= extraDone)
                return;
        }

        int hardCap = Math.Max(1024, _terrain.Config.MaxVegetationInstances);
        int currentTotal = ActiveVegetationInstances;
        if (currentTotal >= hardCap) return;

        bool fullPopulate = _manualSpawnPass && FullBiomePopulate;
        int tickCap = ResolveSpawnTickCap(fullPopulate);
        int spawnBudget = fullPopulate
            ? Math.Max(64, hardCap - currentTotal)
            : tickCap - LastSpawnedThisUpdate;
        if (spawnBudget <= 0) return;

        var sample = SampleLeafBiome(leaf, seedOffset: 0);
        var biome = sample ?? _terrain.OceanBiome;
        var leafDir = CubeSphereMath.FaceUVToDirection(leaf.Face, (leaf.U0 + leaf.U1) * 0.5f, (leaf.V0 + leaf.V1) * 0.5f);
        bool hasDryLand = ShouldSpawnVegetationAt(leafDir) || LeafHasAnyDryLand(leaf);
        if (!hasDryLand)
        {
            // Underwater / vein recipes can still place without dry crust.
            var wetProfile = ResolveVegetationProfile(biome);
            int dummyBush = 0, dummyRock = 0, uw = 0, vein = 0;
            int wetTotal = ActiveVegetationInstances;
            int wetBudget = ResolveSpawnTickCap(false) - LastSpawnedThisUpdate;
            if (wetBudget > 0)
            {
                SpawnRecipeExtras(
                    leaf, entries, biome, wetProfile,
                    ref dummyBush, ref dummyRock, ref uw, ref vein,
                    ref wetTotal, ref wetBudget, hardCap, fullPopulate: false);
            }
            return;
        }

        biome = ResolveLandVegetationBiome(biome, leafDir);
        var profile = ResolveVegetationProfile(biome);

        if (!PassesGrowthAndPatchiness(biome, leafDir, isTree: false) &&
            !PassesGrowthAndPatchiness(biome, leafDir, isTree: true))
        {
            int dummyBush = 0, dummyRock = 0, uw = 0, vein = 0;
            SpawnRecipeExtras(
                leaf, entries, biome, profile,
                ref dummyBush, ref dummyRock, ref uw, ref vein,
                ref currentTotal, ref spawnBudget, hardCap, fullPopulate: false);
            return;
        }

        float treeDensityMul = GetAverageDensityMultiplier(profile?.TreeItems);
        float grassDensityMul = GetAverageDensityMultiplier(profile?.GrassItems);
        float leafArea01 = MathF.Max(1e-5f, MathF.Abs((leaf.U1 - leaf.U0) * (leaf.V1 - leaf.V0)));
        // Normalize UV leaf area into a practical multiplier so larger/coarser leaves
        // get proportionally more vegetation during full manual generation.
        float areaMul = Math.Clamp(leafArea01 * 1024f, 0.35f, 8f);
        int treeCapPerLeaf = fullPopulate
            ? Math.Max(1, (int)MathF.Round(MaxTreesPerLeaf * areaMul))
            : MaxTreesPerLeaf;
        int grassCapPerLeaf = fullPopulate
            ? Math.Max(1, (int)MathF.Round(MaxGrassClumpsPerLeaf * areaMul))
            : MaxGrassClumpsPerLeaf;
        if (PlayPerfLimited && !_manualSpawnPass)
            treeCapPerLeaf = Math.Min(treeCapPerLeaf, 4);
        int targetTrees = biome.TreeDensity <= 0.001f
            ? 0
            : Math.Clamp((int)MathF.Round(biome.TreeDensity * treeDensityMul * treeCapPerLeaf), 0, treeCapPerLeaf);
        int targetGrass = biome.VegetationDensity <= 0.001f
            ? 0
            : Math.Clamp((int)MathF.Round(biome.VegetationDensity * grassDensityMul * grassCapPerLeaf), 0, grassCapPerLeaf);

        int treeCount = 0;
        int grassCount = 0;
        int bushCount = 0;
        int rockCount = 0;
        int underwaterCount = 0;
        int veinCount = 0;
        for (int ei = 0; ei < entries.Count; ei++)
        {
            var e = entries[ei];
            if (e.IsGrass || e.Kind == VegKind.Grass) grassCount++;
            else if (e.Kind == VegKind.Bush) bushCount++;
            else if (e.Kind == VegKind.Rock) rockCount++;
            else if (e.Kind == VegKind.Underwater) underwaterCount++;
            else if (e.Kind == VegKind.Vein) veinCount++;
            else treeCount++;
        }
        int globalGrassCount = CountActiveGrassInstances();
        var center = GetWorldCenter();

        // Grass first - tree spawns were consuming the per-frame budget and grass never ran.
        if (BatchGrassPerLeaf)
        {
            if (UsePlanetAssetPlacements && _manualSpawnPass)
            {
                int grassPlacements = Math.Clamp(targetGrass * 3, 8, Math.Max(24, MaxGrassClumpsPerLeaf * 3));
                for (int gi = 0; gi < grassPlacements; gi++)
                {
                    if (_assetPlacements.Count >= Math.Max(256, MaxStoredPlacements))
                        break;
                    var p = BuildPlacementFromLeaf(leaf, biome, isGrass: true, grassCount + 97 + gi * 19, profile);
                    if (p == null) continue;
                    _assetPlacements.Add(p);
                    RegisterAssetPlacementAt(_assetPlacements.Count - 1);
                    grassCount++;
                }
            }
            else
            {
                var usableGrass = GetUsableGrassItems(profile);
                int typeBatches = Math.Max(8, Math.Min(24, Math.Max(usableGrass.Count, targetGrass)));
                int clumpsPerBatch = Math.Max(3, targetGrass / Math.Max(1, typeBatches / 2));
                int maxBladesPerBatch = PlayPerfLimited ? 28 : 96;

                while (grassCount < targetGrass && spawnBudget > 0 && currentTotal < hardCap
                       && globalGrassCount < Math.Max(8, MaxRuntimeGrassPatches))
                {
                    int ti = grassCount;
                    int salt = HashLeaf(leaf, 97 + ti * 131);
                    var item = ChooseGrassItem(profile, salt, ti);
                    if (item == null && ti > 0)
                    {
                        grassCount++;
                        continue;
                    }
                    var patchDir = OffsetPatchDirection(leaf, ti, Math.Max(8, typeBatches));
                    if (!ShouldSpawnVegetationAt(patchDir))
                    {
                        grassCount++;
                        continue;
                    }
                    var go = SpawnLeafGrassBatch(leaf, biome, clumpsPerBatch, profile, salt, item, patchDir, maxBladesPerBatch);
                    if (go == null || !TryReadGpuGrassToken(go, out int gpuToken) || !PlanetGpuGrass.HasPatch(this, gpuToken))
                    {
                        grassCount++;
                        spawnBudget--;
                        continue;
                    }

                    entries.Add(new Entry
                    {
                        GameObject = go,
                        Biome = biome,
                        BiomeName = biome.Name,
                        IsGrass = true,
                        Kind = VegKind.Grass,
                        BaseScale = 1f,
                        SurfaceDir = patchDir,
                        YawDeg = 0f,
                        ModelPath = item?.ModelPath ?? "",
                        TexturePath = IsImageAssetPath(item?.ModelPath) ? item!.ModelPath : DefaultPlanetGrassTexturePath,
                        PrefabPath = "",
                        GpuGrassToken = gpuToken
                    });
                    grassCount++;
                    globalGrassCount++;
                    currentTotal++;
                    spawnBudget--;
                    LastSpawnedThisUpdate++;
                }
            }
        }
        else while (grassCount < targetGrass && spawnBudget > 0 && currentTotal < hardCap)
        {
            if (UsePlanetAssetPlacements && _manualSpawnPass)
            {
                if (_assetPlacements.Count >= Math.Max(256, MaxStoredPlacements))
                    break;
                var p = BuildPlacementFromLeaf(leaf, biome, isGrass: true, grassCount + 97, profile);
                if (p == null) break;
                _assetPlacements.Add(p);
                RegisterAssetPlacementAt(_assetPlacements.Count - 1);
                grassCount++;
                continue;
            }
            if (globalGrassCount >= Math.Max(8, MaxRuntimeGrassPatches))
                break;
            var go = SpawnVegetationObject(leaf, biome, isGrass: true, grassCount + 97, profile);
            if (_deferSpawnForTemplate || go == null)
                break;
            if (go.Parent == null || (!HasMeshFilterDeep(go) && !TryReadGpuGrassToken(go, out _)))
            {
                grassCount++;
                spawnBudget--;
                continue;
            }
            var dir = RadialDirFromLocalPosition(new SN.Vector3(
                (float)go.Transform.Position.X,
                (float)go.Transform.Position.Y,
                (float)go.Transform.Position.Z));
            string grassModelPath = ResolveVegetationModelPathForAsset(go, true);
            if (string.IsNullOrWhiteSpace(grassModelPath))
                grassModelPath = DefaultPlanetGrassModelPath;
            entries.Add(new Entry
            {
                GameObject = go,
                Biome = biome,
                BiomeName = biome.Name,
                IsGrass = true,
                Kind = VegKind.Grass,
                BaseScale = (float)go.Transform.Scale.X,
                SurfaceDir = dir,
                YawDeg = SpawnYawFromLeaf(leaf, grassCount + 97),
                ModelPath = PlanetAssetIO.NormalizeAssetReference(grassModelPath),
                TexturePath = "",
                PrefabPath = go.PrefabPath ?? ""
            });
            grassCount++;
            globalGrassCount++;
            currentTotal++;
            spawnBudget--;
            LastSpawnedThisUpdate++;
        }

        while (treeCount < targetTrees && spawnBudget > 0 && currentTotal < hardCap)
        {
            if (UsePlanetAssetPlacements && _manualSpawnPass)
            {
                if (_assetPlacements.Count >= Math.Max(256, MaxStoredPlacements))
                    break;
                var p = BuildPlacementFromLeaf(leaf, biome, isGrass: false, treeCount + 17, profile);
                if (p == null || !PlacementHasUsableTreeAsset(p, _assetPlacements.Count))
                {
                    treeCount++;
                    spawnBudget--;
                    continue;
                }
                _assetPlacements.Add(p);
                RegisterAssetPlacementAt(_assetPlacements.Count - 1);
                treeCount++;
                continue;
            }
            var go = SpawnVegetationObject(leaf, biome, isGrass: false, treeCount + 17, profile);
            if (_deferSpawnForTemplate)
                break;
            if (go == null)
            {
                treeCount++;
                spawnBudget--;
                continue;
            }
            var dir = RadialDirFromLocalPosition(new SN.Vector3(
                (float)go.Transform.Position.X,
                (float)go.Transform.Position.Y,
                (float)go.Transform.Position.Z));
            if (IsFelledNear(dir))
            {
                ReleaseSpawned(go);
                treeCount++;
                continue;
            }
            entries.Add(new Entry
            {
                GameObject = go,
                Biome = biome,
                BiomeName = biome.Name,
                IsGrass = false,
                Kind = VegKind.Tree,
                BaseScale = (float)go.Transform.Scale.X,
                SurfaceDir = dir,
                YawDeg = SpawnYawFromLeaf(leaf, treeCount + 17),
                ModelPath = PlanetAssetIO.NormalizeAssetReference(ResolveVegetationModelPathForAsset(go, false)),
                TexturePath = "",
                PrefabPath = PlanetAssetIO.NormalizeAssetReference(go.PrefabPath ?? "")
            });
            treeCount++;
            currentTotal++;
            spawnBudget--;
            LastSpawnedThisUpdate++;
        }

        // Bushes / scatter rocks / underwater plants / ore markers (empty item lists = no spawn).
        SpawnRecipeExtras(
            leaf, entries, biome, profile,
            ref bushCount, ref rockCount, ref underwaterCount, ref veinCount,
            ref currentTotal, ref spawnBudget, hardCap, fullPopulate);
    }

    /// <summary>
    /// Place bushes (flora BushDensity + BushItems), scatter rocks, underwater kelp/coral,
    /// and vein rock markers. Empty profile item lists mean no spawn (no meadow-grass fallback).
    /// </summary>
    void SpawnRecipeExtras(
        QuadNode leaf,
        List<Entry> entries,
        BiomeDefinition biome,
        VegetationProfile? landProfile,
        ref int bushCount,
        ref int rockCount,
        ref int underwaterCount,
        ref int veinCount,
        ref int currentTotal,
        ref int spawnBudget,
        int hardCap,
        bool fullPopulate)
    {
        if (_terrain?.Config == null || spawnBudget <= 0 || currentTotal >= hardCap)
            return;

        int extraCap = fullPopulate
            ? Math.Max(2, MaxTreesPerLeaf)
            : Math.Max(1, Math.Min(MaxTreesPerLeaf, PlayPerfLimited ? 2 : MaxTreesPerLeaf));

        // ── Bushes ──
        var bushItems = GetUsableMeshItems(landProfile?.BushItems);
        float bushDensity = Math.Max(0f, biome.BushDensity);
        int targetBush = bushItems.Count > 0
            ? Math.Clamp((int)MathF.Round(bushDensity * GetAverageDensityMultiplier(landProfile?.BushItems) * extraCap), 0, extraCap)
            : 0;
        while (bushCount < targetBush && spawnBudget > 0 && currentTotal < hardCap)
        {
            int salt = bushCount + 401;
            var item = ChooseFromItems(bushItems, HashLeaf(leaf, 211 + salt));
            if (item == null) break;
            var go = SpawnMeshItemObject(leaf, biome, item, salt, VegKind.Bush, requireDryLand: true, requireGrowthTreeFilters: true);
            if (_deferSpawnForTemplate) break;
            if (go == null) { bushCount++; spawnBudget--; continue; }
            AddExtraEntry(entries, go, biome, VegKind.Bush, leaf, salt);
            bushCount++;
            currentTotal++;
            spawnBudget--;
            LastSpawnedThisUpdate++;
        }

        // ── Scatter rocks (GPU-instanced via PlanetScatterRenderer, no per-rock GameObject) ──
        var scatter = GetComponent<PlanetScatterRenderer>();
        var scatterRecipes = scatter?.Recipes;
        if (scatter != null && scatter.HasRoom && scatterRecipes is { Length: > 0 } && spawnBudget > 0)
        {
            for (int ri = 0; ri < scatterRecipes.Length && spawnBudget > 0 && currentTotal < hardCap && scatter.HasRoom; ri++)
            {
                var recipe = scatterRecipes[ri];
                if (recipe == null) continue;
                if (!string.IsNullOrWhiteSpace(recipe.TargetBiome)
                    && !string.Equals(biome.Name, recipe.TargetBiome, StringComparison.OrdinalIgnoreCase))
                    continue;

                var scatterProfile = ResolveProfileById(recipe.ProfileId) ?? landProfile;
                var rockItems = GetUsableMeshItems(scatterProfile?.RockItems);
                if (rockItems.Count == 0) continue;

                bool debris = string.Equals(recipe.ScatterType, "Debris", StringComparison.OrdinalIgnoreCase);
                float dens = Math.Max(0f, debris ? recipe.DebrisDensity : recipe.RockDensity);
                int targetRock = Math.Clamp((int)MathF.Round(dens * extraCap), 0, extraCap);
                while (rockCount < targetRock && spawnBudget > 0 && currentTotal < hardCap && scatter.HasRoom)
                {
                    int salt = rockCount + 701 + ri * 17;
                    float u = Random01(HashLeaf(leaf, 11 + salt));
                    float v = Random01(HashLeaf(leaf, 31 + salt));
                    var dir = CubeSphereMath.FaceUVToDirection(leaf.Face, u, v);
                    if (!ShouldSpawnVegetationAt(dir)) { rockCount++; spawnBudget--; continue; }
                    if (!PassesSlopeAltitude(dir, recipe.MinSlope, recipe.MaxSlope, recipe.MinAltitude, recipe.MaxAltitude))
                    { rockCount++; spawnBudget--; continue; }

                    var item = ChooseFromItems(rockItems, HashLeaf(leaf, 311 + salt));
                    if (item == null) break;

                    if (TrySpawnGpuInstancedScatterRock(scatter, leaf, biome, item, dir, salt, out int gpuRockToken, out float gpuRockScale, out float gpuRockYaw))
                    {
                        entries.Add(new Entry
                        {
                            GameObject = null!,
                            Biome = biome,
                            BiomeName = biome.Name,
                            IsGrass = false,
                            Kind = VegKind.Rock,
                            BaseScale = gpuRockScale,
                            SurfaceDir = SafeNormalize(dir, SN.Vector3.UnitY),
                            YawDeg = gpuRockYaw,
                            ModelPath = PlanetAssetIO.NormalizeAssetReference(item.ModelPath ?? ""),
                            TexturePath = "",
                            PrefabPath = "",
                            GpuRockToken = gpuRockToken
                        });
                        rockCount++;
                        currentTotal++;
                        spawnBudget--;
                        LastSpawnedThisUpdate++;
                        continue;
                    }
                    if (_deferSpawnForTemplate) break;

                    // Fallback for complex prefab rocks (non-model assets)
                    var go = SpawnMeshItemObject(leaf, biome, item, salt, VegKind.Rock, requireDryLand: true, requireGrowthTreeFilters: false, forcedDir: dir);
                    if (_deferSpawnForTemplate) break;
                    if (go == null) { rockCount++; spawnBudget--; continue; }
                    RegisterScatterRock(scatter, go, recipe.ScatterType, item.ModelPath);
                    AddExtraEntry(entries, go, biome, VegKind.Rock, leaf, salt);
                    rockCount++;
                    currentTotal++;
                    spawnBudget--;
                    LastSpawnedThisUpdate++;
                }
            }
        }

        // ── Underwater kelp (bush items) / coral (tree items) ──
        var life = GetComponent<PlanetLifeStreaming>();
        var underwater = life?.UnderwaterLife;
        float lifeScale = Math.Clamp(_terrain.Config.LifeScale, 0f, 2f);
        if (underwater is { Length: > 0 } && spawnBudget > 0)
        {
            bool waterPlanet = _terrain.EnableWater;
            for (int ui = 0; ui < underwater.Length && spawnBudget > 0 && currentTotal < hardCap; ui++)
            {
                var layer = underwater[ui];
                if (layer == null) continue;
                if (layer.RequireWaterPlanet && !waterPlanet) continue;

                var uwProfile = ResolveProfileById(layer.ProfileId);
                if (uwProfile == null) continue;

                // Kelp from BushItems
                var kelpItems = GetUsableMeshItems(uwProfile.BushItems);
                int kelpTarget = kelpItems.Count > 0
                    ? Math.Clamp((int)MathF.Round(Math.Max(0f, layer.KelpDensity) * lifeScale * extraCap), 0, extraCap)
                    : 0;
                // Coral from TreeItems
                var coralItems = GetUsableMeshItems(uwProfile.TreeItems);
                int coralTarget = coralItems.Count > 0
                    ? Math.Clamp((int)MathF.Round(Math.Max(0f, layer.CoralDensity) * lifeScale * extraCap), 0, extraCap)
                    : 0;
                int uwTarget = kelpTarget + coralTarget;
                int placedForLayer = 0;
                while (placedForLayer < uwTarget && underwaterCount < extraCap * 2
                       && spawnBudget > 0 && currentTotal < hardCap)
                {
                    int salt = underwaterCount + 1003 + ui * 23;
                    bool placeKelp = placedForLayer < kelpTarget;
                    var items = placeKelp ? kelpItems : coralItems;
                    if (items.Count == 0) { placedForLayer++; continue; }

                    float u = Random01(HashLeaf(leaf, 11 + salt));
                    float v = Random01(HashLeaf(leaf, 31 + salt));
                    var dir = CubeSphereMath.FaceUVToDirection(leaf.Face, u, v);
                    // Dry shore and the island crust are not a reef. Same test grass uses.
                    float minDepth = Math.Max(8f, layer.MinDepth);
                    float maxDepth = 40f;
                    if (ShouldSpawnVegetationAt(dir)
                        || !PassesSlopeAltitude(dir, 0f, 18f, 0f, 1f)
                        || !TryGetWaterDepth(dir, out float depth)
                        || depth < minDepth || depth > maxDepth)
                    {
                        underwaterCount++;
                        spawnBudget--;
                        placedForLayer++;
                        continue;
                    }

                    var item = ChooseFromItems(items, HashLeaf(leaf, 411 + salt));
                    if (item == null) break;
                    var go = SpawnMeshItemObject(leaf, biome, item, salt, VegKind.Underwater, requireDryLand: false, requireGrowthTreeFilters: false, forcedDir: dir);
                    if (_deferSpawnForTemplate) break;
                    if (go == null)
                    {
                        underwaterCount++;
                        spawnBudget--;
                        placedForLayer++;
                        continue;
                    }
                    AddExtraEntry(entries, go, biome, VegKind.Underwater, leaf, salt);
                    underwaterCount++;
                    placedForLayer++;
                    currentTotal++;
                    spawnBudget--;
                    LastSpawnedThisUpdate++;
                }
            }
        }

        // ── Resource veins (rock markers; name carries ResourceId) ──
        var veins = life?.ResourceVeins;
        if (veins is { Length: > 0 } && spawnBudget > 0)
        {
            var veinProfile = ResolveProfileById("Default") ?? landProfile;
            var veinRocks = GetUsableMeshItems(veinProfile?.RockItems);
            if (veinRocks.Count == 0)
                return;

            for (int vi = 0; vi < veins.Length && spawnBudget > 0 && currentTotal < hardCap; vi++)
            {
                var vein = veins[vi];
                if (vein == null || vein.Density <= 0.001f) continue;
                int veinTarget = Math.Clamp((int)MathF.Round(vein.Density * extraCap), 0, Math.Max(1, extraCap));
                int placed = 0;
                while (placed < veinTarget && veinCount < extraCap && spawnBudget > 0 && currentTotal < hardCap)
                {
                    int salt = veinCount + 1301 + vi * 29;
                    float u = Random01(HashLeaf(leaf, 11 + salt));
                    float v = Random01(HashLeaf(leaf, 31 + salt));
                    var dir = CubeSphereMath.FaceUVToDirection(leaf.Face, u, v);
                    if (!ShouldSpawnVegetationAt(dir))
                    {
                        veinCount++;
                        spawnBudget--;
                        placed++;
                        continue;
                    }

                    float freq = Math.Max(0.001f, vein.Frequency);
                    float n = PlanetLifeStreaming.PatchNoise01(dir * freq, vein.Seed);
                    if (n > Math.Clamp(vein.Density, 0f, 1f))
                    {
                        veinCount++;
                        spawnBudget--;
                        placed++;
                        continue;
                    }

                    // CaveOnlyBias: when high, require a second noise band that mimics cave-prone crust.
                    if (vein.CaveOnlyBias > 0.5f)
                    {
                        float caveN = PlanetLifeStreaming.PatchNoise01(dir, vein.Seed + 909);
                        if (caveN > (1f - Math.Clamp(vein.CaveOnlyBias, 0f, 1f) * 0.65f))
                        {
                            veinCount++;
                            spawnBudget--;
                            placed++;
                            continue;
                        }
                    }

                    var item = ChooseFromItems(veinRocks, HashLeaf(leaf, 511 + salt));
                    if (item == null) break;
                    var go = SpawnMeshItemObject(leaf, biome, item, salt, VegKind.Vein, requireDryLand: true, requireGrowthTreeFilters: false, forcedDir: dir);
                    if (_deferSpawnForTemplate) break;
                    if (go == null)
                    {
                        veinCount++;
                        spawnBudget--;
                        placed++;
                        continue;
                    }
                    string resourceId = string.IsNullOrWhiteSpace(vein.ResourceId) ? "Ore" : vein.ResourceId.Trim();
                    go.Name = $"BiomeVein_{resourceId}_{leaf.Face}";
                    go.AddBehavior(new PlanetVeinDeposit { ResourceId = resourceId });
                    AddExtraEntry(entries, go, biome, VegKind.Vein, leaf, salt);
                    veinCount++;
                    placed++;
                    currentTotal++;
                    spawnBudget--;
                    LastSpawnedThisUpdate++;
                }
            }
        }
    }

    bool TrySpawnGpuInstancedScatterRock(
        PlanetScatterRenderer scatter,
        QuadNode leaf,
        BiomeDefinition biome,
        VegetationProfileItem item,
        SN.Vector3 dir,
        int seedOffset,
        out int token,
        out float outScale,
        out float outYawDeg)
    {
        token = 0;
        outScale = 1f;
        outYawDeg = 0f;
        _deferSpawnForTemplate = false;

        if (_terrain?.Config == null || !scatter.HasRoom)
            return false;

        // Prefabs use the GameObject fallback path.
        bool isPrefab = !string.IsNullOrWhiteSpace(item.PrefabPath) && IsPrefabPath(item.PrefabPath);
        if (isPrefab || (!IsSupportedModelPath(item.ModelPath)))
            return false;

        string? abs = ResolveTreeModelAbsPath(item.ModelPath);
        if (string.IsNullOrWhiteSpace(abs))
            return false;

        if (!TryGetGpuTreeTemplateParts(abs, out var parts, out float meshExtent, out _))
        {
            RequestTreeTemplateLoad(abs);
            _deferSpawnForTemplate = true;
            return false;
        }
        if (parts == null || parts.Count == 0)
            return false;

        dir = SafeNormalize(dir, SN.Vector3.UnitY);

        float minScale = biome.TreeMinScale * Math.Max(0.05f, item.MinScale);
        float maxScale = biome.TreeMaxScale * Math.Max(0.05f, item.MaxScale);
        if (maxScale < minScale) (maxScale, minScale) = (minScale, maxScale);
        float baseScale = minScale + (maxScale - minScale) * Random01(HashLeaf(leaf, 97 + seedOffset));

        // Fit rock scale cleanly to world units (comparable to SpawnMeshItemObject).
        float desiredSize = Math.Max(1.8f, Math.Clamp(TreeBaseHeight * 0.45f, 1.8f, 6.5f));
        float worldScale = Math.Max(0.05f, baseScale);
        if (meshExtent > 1e-4f)
            worldScale *= Math.Clamp(desiredSize / meshExtent, 0.08f, 40f);
        worldScale = Math.Clamp(worldScale, 0.15f, 45f);
        float localScale = _terrain.WorldToLocalLength(worldScale);

        var planetW = GetPlanetWorldMatrix();
        var radialW = LocalDirectionToWorld(planetW, dir);
        var surfN = SamplePlanetSurfaceNormal(_terrain, planetW, dir);
        var placeUpWorld = ResolvePlanetTreeWorldUp(radialW, surfN);

        SN.Vector3 localUp = dir;
        if (SN.Matrix4x4.Invert(planetW, out var invPlanet))
        {
            var upL = SN.Vector3.TransformNormal(placeUpWorld, invPlanet);
            if (upL.LengthSquared() > 1e-6f)
                localUp = SN.Vector3.Normalize(upL);
        }

        // Seat flush into terrain crust so rocks never float on slopes.
        var localPos = _terrain.SampleVegetationAnchorLocal(dir);
        float sinkLocal = _terrain.WorldToLocalLength(0.18f);
        localPos -= dir * sinkLocal;

        float yawDeg = Random01(HashLeaf(leaf, 53 + seedOffset)) * 360f;
        float yawRad = yawDeg * (MathF.PI / 180f);

        // Use solid opaque backface culling for rock meshes.
        var rockParts = new List<PlanetGpuTrees.SubmeshPart>(parts.Count);
        for (int i = 0; i < parts.Count; i++)
            rockParts.Add(new PlanetGpuTrees.SubmeshPart(parts[i].Mesh, parts[i].Material, DoubleSided: false));

        int rockToken = _nextGpuRockToken++;
        if (rockToken == 0) rockToken = _nextGpuRockToken++;

        if (!scatter.TryAddGpuInstance(rockToken, rockParts, localPos, localUp, localScale, yawRad, SN.Vector3.One))
            return false;

        token = rockToken;
        outScale = worldScale;
        outYawDeg = yawDeg;
        return true;
    }

    void RegisterScatterRock(PlanetScatterRenderer? scatter, GameObject go, string? scatterType, string? modelPath)
    {
        if (scatter == null || go == null) return;
        var pos = SceneGraphUtil.AccumulateWorld(go).Translation;
        float scale = Math.Max(0.01f, (float)go.Transform.Scale.X);
        scatter.TryAddInstance(new PlanetScatterRenderer.ScatterInstance(
            pos, scale, 0f, scatterType ?? "Rock", modelPath ?? ""));
    }

    void ForgetScatterRock(Entry e)
    {
        if (e.Kind != VegKind.Rock) return;
        if (e.GpuRockToken != 0)
        {
            GetComponent<PlanetScatterRenderer>()?.RemoveGpuInstance(e.GpuRockToken);
            return;
        }
        if (e.GameObject == null) return;
        var pos = SceneGraphUtil.AccumulateWorld(e.GameObject).Translation;
        GetComponent<PlanetScatterRenderer>()?.RemoveNearest(pos);
    }

    void AddExtraEntry(List<Entry> entries, GameObject go, BiomeDefinition biome, VegKind kind, QuadNode leaf, int salt)
    {
        var dir = RadialDirFromLocalPosition(new SN.Vector3(
            (float)go.Transform.Position.X,
            (float)go.Transform.Position.Y,
            (float)go.Transform.Position.Z));
        entries.Add(new Entry
        {
            GameObject = go,
            Biome = biome,
            BiomeName = biome.Name,
            IsGrass = false,
            Kind = kind,
            BaseScale = (float)go.Transform.Scale.X,
            SurfaceDir = dir,
            YawDeg = SpawnYawFromLeaf(leaf, salt),
            ModelPath = PlanetAssetIO.NormalizeAssetReference(ResolveVegetationModelPathForAsset(go, false)),
            TexturePath = "",
            PrefabPath = PlanetAssetIO.NormalizeAssetReference(go.PrefabPath ?? "")
        });
    }

    /// <summary>
    /// Spawn a prefab/model item with no procedural-tree fallback.
    /// Returns null when the item has no usable mesh (empty lists stay empty).
    /// </summary>
    GameObject? SpawnMeshItemObject(
        QuadNode leaf,
        BiomeDefinition biome,
        VegetationProfileItem item,
        int seedOffset,
        VegKind kind,
        bool requireDryLand,
        bool requireGrowthTreeFilters,
        SN.Vector3? forcedDir = null)
    {
        _deferSpawnForTemplate = false;
        var dir = forcedDir ?? CubeSphereMath.FaceUVToDirection(
            leaf.Face,
            Random01(HashLeaf(leaf, 11 + seedOffset)),
            Random01(HashLeaf(leaf, 31 + seedOffset)));
        dir = SafeNormalize(dir, SN.Vector3.UnitY);

        if (requireDryLand && !ShouldSpawnVegetationAt(dir))
            return null;
        if (requireGrowthTreeFilters && !PassesGrowthAndPatchiness(biome, dir, isTree: true))
            return null;

        bool hasPrefab = !string.IsNullOrWhiteSpace(item.PrefabPath) && IsPrefabPath(item.PrefabPath);
        bool hasModel = IsSupportedModelPath(item.ModelPath);
        if (!hasPrefab && !string.IsNullOrWhiteSpace(item.ModelPath) && IsPrefabPath(item.ModelPath))
        {
            hasPrefab = true;
        }
        if (!hasPrefab && !hasModel)
            return null;

        var planetW = GetPlanetWorldMatrix();
        float pad = kind == VegKind.Underwater ? 0.02f : GetTreeRadialOutwardPadding(0.8f);
        var radialW = LocalDirectionToWorld(planetW, dir);
        var surfN = SamplePlanetSurfaceNormal(_terrain!, planetW, dir);
        var surface = VegetationWorldPoint(_terrain!, planetW, dir, pad);
        var placeUp = ResolvePlanetTreeWorldUp(radialW, surfN);

        string namePrefix = kind switch
        {
            VegKind.Bush => "BiomeBush",
            VegKind.Rock => "BiomeRock",
            VegKind.Underwater => "BiomeUw",
            VegKind.Vein => "BiomeVein",
            _ => "BiomeExtra"
        };
        var go = new GameObject($"{namePrefix}_{leaf.Face}");
        AttachSpawnedInstance(go);
        SetLocalCrustPosition(go, dir, pad);
        float yawDeg = Random01(HashLeaf(leaf, 53 + seedOffset)) * 360f;

        float minScale;
        float maxScale;
        if (kind == VegKind.Underwater)
        {
            // Keep underwater meshes off the tree-height fit so they stay under the surface.
            minScale = 0.08f;
            maxScale = 0.16f;
        }
        else
        {
            minScale = biome.TreeMinScale * Math.Max(0.05f, item.MinScale);
            maxScale = biome.TreeMaxScale * Math.Max(0.05f, item.MaxScale);
        }
        if (maxScale < minScale) (maxScale, minScale) = (minScale, maxScale);
        float scale = minScale + (maxScale - minScale) * Random01(HashLeaf(leaf, 97 + seedOffset));

        string prefabPath = hasPrefab
            ? (!string.IsNullOrWhiteSpace(item.PrefabPath) ? item.PrefabPath : item.ModelPath)
            : "";
        if (!string.IsNullOrWhiteSpace(prefabPath))
        {
            var prefab = Prefab.Load(prefabPath);
            if (prefab != null && prefab.Instantiate(_terrain!.gameObject!) is GameObject inst)
            {
                AttachSpawnedInstance(inst);
                SetLocalCrustPosition(inst, dir, pad);
                inst.Transform.Scale = new Vector3(scale, scale, scale);
                SetSurfaceAlignedRotation(inst, placeUp, yawDeg);
                SinkTreeRootsToSurface(inst, surface, radialW, placeUp, scale);
                go.RemoveFromParent();
                return inst;
            }
        }

        if (hasModel && TrySpawnImportedVegetationMesh(go, item.ModelPath, isGrass: false, scale, surface, radialW, placeUp, yawDeg, scaleToTreeHeight: kind != VegKind.Underwater))
            return go;
        if (_deferSpawnForTemplate)
        {
            go.RemoveFromParent();
            return null;
        }

        go.RemoveFromParent();
        return null;
    }

    bool TryGetWaterDepth(SN.Vector3 dir, out float depth)
    {
        depth = 0f;
        if (_terrain?.Config == null || !_terrain.EnableWater)
            return false;
        dir = SafeNormalize(dir, SN.Vector3.UnitY);
        float crust = _terrain.WorldToLocalLength(_terrain.SampleHeightfieldRadius(dir));
        if (crust < 1e-3f)
            crust = _terrain.SampleVegetationAnchorLocal(dir).Length();
        var water = _terrain.SampleWaterSurface(dir);
        if (water.Mask < 0.18f || water.Kind == PlanetWaterKind.Lava)
            return false;
        depth = water.Radius - crust;
        return depth > 0.05f;
    }

    bool PassesSlopeAltitude(SN.Vector3 dir, float minSlope, float maxSlope, float minAlt, float maxAlt)
    {
        if (_terrain == null) return true;
        var planetW = GetPlanetWorldMatrix();
        var radialW = LocalDirectionToWorld(planetW, dir);
        var surfN = SamplePlanetSurfaceNormal(_terrain, planetW, dir);
        float align = Math.Clamp(SN.Vector3.Dot(SafeNormalize(surfN, radialW), SafeNormalize(radialW, SN.Vector3.UnitY)), -1f, 1f);
        float slopeDeg = MathF.Acos(align) * (180f / MathF.PI);
        float maxS = maxSlope > 0f ? maxSlope : 55f;
        if (slopeDeg < minSlope || slopeDeg > maxS)
            return false;

        float sea = _terrain.Config?.SeaLevel ?? 0.35f;
        float surf = _terrain.WorldToLocalLength(_terrain.SampleHeightfieldRadius(SafeNormalize(dir, SN.Vector3.UnitY)));
        float amp = 50f;
        float alt01 = Math.Clamp((surf - sea) / amp, 0f, 1f);
        float maxA = maxAlt > 0f ? maxAlt : 1f;
        return alt01 >= minAlt && alt01 <= maxA;
    }

    VegetationProfile? ResolveProfileById(string? id)
    {
        if (_vegProfiles.Count == 0)
            _vegProfiles = VegetationProfileLibrary.LoadAll();
        if (string.IsNullOrWhiteSpace(id))
            return _vegProfiles.TryGetValue("Default", out var d) ? d : null;
        if (_vegProfiles.TryGetValue(id.Trim(), out var p))
            return p;
        return _vegProfiles.TryGetValue("Default", out var def) ? def : null;
    }

    static List<VegetationProfileItem> GetUsableMeshItems(List<VegetationProfileItem>? raw)
    {
        var list = new List<VegetationProfileItem>(8);
        if (raw == null) return list;
        for (int i = 0; i < raw.Count; i++)
        {
            var it = raw[i];
            if (it == null || it.Weight <= 0f) continue;
            if (IsUsableTreeModelItem(it))
                list.Add(it);
        }
        return list;
    }

    static VegetationProfileItem? ChooseFromItems(List<VegetationProfileItem> items, int seed)
    {
        if (items.Count == 0) return null;
        float total = 0f;
        for (int i = 0; i < items.Count; i++)
            total += Math.Max(0f, items[i].Weight) * Math.Clamp(items[i].DensityMultiplier, 0f, 3f);
        if (total <= 1e-5f) return items[0];
        float r = Random01(seed) * total;
        float acc = 0f;
        for (int i = 0; i < items.Count; i++)
        {
            acc += Math.Max(0f, items[i].Weight) * Math.Clamp(items[i].DensityMultiplier, 0f, 3f);
            if (r <= acc) return items[i];
        }
        return items[^1];
    }

    void UpdateLeafVitality(string key)
    {
        if (!_leafEntries.TryGetValue(key, out var entries)) return;

        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var e = entries[i];
            // Mild wetness helps growth; heavy snow / storms still stress plants.
            float stress = Math.Clamp(_snow * 0.65f + MathF.Max(0f, _wetness - 0.55f) * 0.35f, 0f, 1f);
            float moistureHelp = Math.Clamp(_wetness * 0.35f, 0f, 0.35f);
            float growth = e.Biome.VegetationRegrowthRate
                * Math.Max(0.1f, e.Biome.SeasonalGrowthMultiplier)
                * (1f - stress + moistureHelp);
            float decay = e.Biome.VegetationDecayRate * stress;
            e.Vitality = Math.Clamp(e.Vitality + (growth - decay) * Math.Max(0.05f, UpdateIntervalSeconds), 0f, 1f);

            // One indexed look over the object's behaviors. This runs for every tracked
            // plant several times a second, and OfType().FirstOrDefault() made an iterator
            // and a boxed enumerator on each of its three asks.
            Tree? t = null;
            VegetationPainter? vp = null;
            GameObject? plant = e.GameObject;
            var behaviors = plant?.Behaviors;
            if (behaviors != null)
            {
                for (int b = 0; b < behaviors.Count; b++)
                {
                    if (t == null && behaviors[b] is Tree tree) t = tree;
                    else if (vp == null && behaviors[b] is VegetationPainter painter) vp = painter;
                }
            }

            if (t != null && plant != null)
            {
                float lifeScale = 0.55f + e.Vitality * 0.65f;
                float scale = Math.Max(0.01f, e.BaseScale) * lifeScale;
                var s = plant.Transform.Scale;
                s.X = scale;
                s.Y = scale;
                s.Z = scale;
                plant.Transform.Scale = s;
                t.WindSway = Math.Clamp((e.IsGrass ? 1f : 0.65f) * _windMultiplier, 0f, 3f);
                t.WindSpeed = Math.Clamp((e.IsGrass ? 1.35f : 1f) * _windMultiplier, 0f, 4f);
            }

            if (vp != null)
            {
                vp.WindStrength = Math.Clamp(0.35f + _windMultiplier * 0.5f, 0f, 3f);
                vp.WindSpeed = Math.Clamp(0.8f + _windMultiplier * 0.8f, 0f, 4f);
            }

            if (RemoveVegetationWhenVitalityExhausted && e.Vitality <= 0.02f)
            {
                if (e.IsGrass)
                    PlanetGpuGrass.RemovePatch(this, e.GpuGrassToken);
                ForgetScatterRock(e);
                ReleaseSpawned(e.GameObject);
                entries.RemoveAt(i);
                LastDespawnedThisUpdate++;
            }
        }
    }

    void DespawnLeaf(string key)
    {
        if (!_leafEntries.TryGetValue(key, out var entries)) return;
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].IsGrass)
                PlanetGpuGrass.RemovePatch(this, entries[i].GpuGrassToken);
            ForgetScatterRock(entries[i]);
            ReleaseSpawned(entries[i].GameObject);
        }
        LastDespawnedThisUpdate += entries.Count;
        _leafEntries.Remove(key);
    }

    int CountActiveGrassInstances()
    {
        int count = 0;
        foreach (var group in _leafEntries.Values)
        {
            for (int i = 0; i < group.Count; i++)
            {
                if (group[i].IsGrass)
                    count++;
            }
        }
        return count;
    }

    BiomeDefinition? ResolveBiomeByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || _terrain?.Config?.Biomes == null) return null;
        var biomes = _terrain.Config.Biomes;
        for (int i = 0; i < biomes.Length; i++)
            if (string.Equals(biomes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return biomes[i];
        return null;
    }

    GameObject? SpawnVegetationFromPlacement(PlanetVegetationPlacement p, int index)
    {
        _deferSpawnForTemplate = false;
        if (_terrain?.gameObject == null || _terrain.Config == null) return null;
        if (!p.IsGrass)
            EnrichTreePlacementFromProfile(p, index);
        var dir = SafeNormalize(new SN.Vector3(p.DirX, p.DirY, p.DirZ), SN.Vector3.UnitY);
        var planetW = GetPlanetWorldMatrix();
        float treePad = GetTreeRadialOutwardPadding(p.IsGrass ? 1f : Math.Max(0.01f, p.Scale));
        var radialW = LocalDirectionToWorld(planetW, dir);
        var surfN = SamplePlanetSurfaceNormal(_terrain, planetW, dir);
        var surfaceGrass = VegetationWorldPoint(_terrain, planetW, dir, 0f);
        var surfaceTree = VegetationWorldPoint(_terrain, planetW, dir, treePad);
        var placeUp = p.IsGrass
            ? ResolvePlanetGrassWorldUp(radialW, surfN)
            : ResolvePlanetTreeWorldUp(radialW, surfN);
        float yawDeg = p.YawDeg;
        var go = new GameObject(p.IsGrass ? $"AssetGrass_{index}" : $"AssetTree_{index}");
        AttachSpawnedInstance(go);
        if (!p.IsGrass)
            SetLocalCrustPosition(go, dir, treePad);

        string prefabPath = p.PrefabPath ?? "";
        if (string.IsNullOrWhiteSpace(prefabPath) && (p.ModelPath ?? "").EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            prefabPath = p.ModelPath;
        if (!string.IsNullOrWhiteSpace(prefabPath))
        {
            var prefab = Prefab.Load(prefabPath);
            if (prefab != null && prefab.Instantiate(_terrain.gameObject) is GameObject inst)
            {
                AttachSpawnedInstance(inst);
                SetLocalCrustPosition(inst, dir, p.IsGrass ? 0f : treePad);
                float s = Math.Max(0.01f, p.Scale);
                inst.Transform.Scale = new Vector3(s, s, s);
                if (p.IsGrass)
                    SeatGrassOnSurface(inst, surfaceGrass, radialW, placeUp, s);
                else
                {
                    SetSurfaceAlignedRotation(inst, placeUp, yawDeg);
                    SinkTreeRootsToSurface(inst, surfaceTree, radialW, placeUp, s);
                    StampTrunkCollider(inst);
                }
                if (p.IsGrass)
                    SetSurfaceAlignedRotation(inst, placeUp, yawDeg);
                go.RemoveFromParent();
                return inst;
            }
        }

        if (p.IsGrass)
        {
            float grassScale = Math.Max(0.01f, p.Scale);
            if (TrySpawnPlanetGrassBillboard(go, p, dir, grassScale, surfaceGrass, radialW, placeUp, yawDeg, index))
            return go;

            if (_deferSpawnForTemplate)
            {
                go.RemoveFromParent();
                return null;
            }

            go.RemoveFromParent();
            return null;
        }

        if (!string.IsNullOrWhiteSpace(p.ModelPath) && IsSupportedModelPath(p.ModelPath))
        {
            if (TrySpawnImportedVegetationMesh(go, p.ModelPath, isGrass: false, Math.Max(0.01f, p.Scale), surfaceTree, radialW, placeUp, yawDeg))
                return go;
            if (_deferSpawnForTemplate)
            {
                go.RemoveFromParent();
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(p.ModelPath) || !IsSupportedModelPath(p.ModelPath))
        {
            if (TrySpawnProceduralPlanetTree(go, Math.Max(0.85f, p.Scale), surfaceTree, radialW, placeUp, yawDeg))
                return go;
        }

        go.RemoveFromParent();
        return null;
    }

    GameObject? SpawnVegetationObject(QuadNode leaf, BiomeDefinition biome, bool isGrass, int seedOffset, VegetationProfile? profile)
    {
        _deferSpawnForTemplate = false;
        float u = Random01(HashLeaf(leaf, 11 + seedOffset));
        float v = Random01(HashLeaf(leaf, 31 + seedOffset));
        var dir = CubeSphereMath.FaceUVToDirection(leaf.Face, u, v);
        if (!ShouldSpawnVegetationAt(dir) || !PassesGrowthAndPatchiness(biome, dir, isTree: !isGrass))
            return null;

        var planetW = GetPlanetWorldMatrix();
        float approxTreeScale = isGrass ? 1f : (biome.TreeMinScale + biome.TreeMaxScale) * 0.5f;
        float treePad = GetTreeRadialOutwardPadding(approxTreeScale);
        var radialW = LocalDirectionToWorld(planetW, dir);
        var surfN = SamplePlanetSurfaceNormal(_terrain, planetW, dir);
        var surfaceGrass = VegetationWorldPoint(_terrain!, planetW, dir, 0f);
        var surfaceTree = VegetationWorldPoint(_terrain, planetW, dir, treePad);
        var placeUp = isGrass
            ? ResolvePlanetGrassWorldUp(radialW, surfN)
            : ResolvePlanetTreeWorldUp(radialW, surfN);

        var go = new GameObject(isGrass ? $"BiomeGrass_{leaf.Face}" : $"BiomeTree_{leaf.Face}");
        AttachSpawnedInstance(go);
        SetLocalCrustPosition(go, dir, isGrass ? 0f : treePad);
        float yawDeg = Random01(HashLeaf(leaf, 53 + seedOffset)) * 360f;

        var item = ChooseItem(profile, isGrass, HashLeaf(leaf, 197 + seedOffset));
        if (!isGrass)
        {
            var flora = GetComponent<PlanetFloraSpawner>();
            if (flora != null && item != null && !flora.TryRegisterMesh(item.ModelPath))
            {
                go.RemoveFromParent();
                return null;
            }
        }
        string prefabPath = item?.PrefabPath ?? "";
        if (string.IsNullOrWhiteSpace(prefabPath) && !string.IsNullOrWhiteSpace(item?.ModelPath) && IsPrefabPath(item.ModelPath))
            prefabPath = item.ModelPath;
        if (!string.IsNullOrWhiteSpace(prefabPath))
        {
            var prefab = Prefab.Load(prefabPath);
            if (prefab != null && prefab.Instantiate(_terrain.gameObject!) is GameObject inst)
            {
                AttachSpawnedInstance(inst);
                SetLocalCrustPosition(inst, dir, isGrass ? 0f : treePad);
                float prefMinScale = isGrass ? biome.GrassMinScale : biome.TreeMinScale;
                float prefMaxScale = isGrass ? biome.GrassMaxScale : biome.TreeMaxScale;
                if (item != null)
                {
                    prefMinScale *= item.MinScale;
                    prefMaxScale *= item.MaxScale;
                }
                if (prefMaxScale < prefMinScale) (prefMaxScale, prefMinScale) = (prefMinScale, prefMaxScale);
                float prefScale = prefMinScale + (prefMaxScale - prefMinScale) * Random01(HashLeaf(leaf, 97 + seedOffset));
                inst.Transform.Scale = new Vector3(prefScale, prefScale, prefScale);
                if (isGrass)
                    SeatGrassOnSurface(inst, surfaceGrass, radialW, placeUp, prefScale);
                else
                {
                    SetSurfaceAlignedRotation(inst, placeUp, yawDeg);
                    SinkTreeRootsToSurface(inst, surfaceTree, radialW, placeUp, prefScale);
                    StampTrunkCollider(inst);
                }
                if (isGrass)
                    SetSurfaceAlignedRotation(inst, placeUp, yawDeg);
                go.RemoveFromParent();
                return inst;
            }
        }
        if (isGrass)
        {
            float baseScale = biome.GrassMinScale;
            float maxBaseScale = biome.GrassMaxScale;
            if (item != null)
            {
                baseScale *= item.MinScale;
                maxBaseScale *= item.MaxScale;
            }
            if (maxBaseScale < baseScale) (baseScale, maxBaseScale) = (maxBaseScale, baseScale);
            float grassScale = baseScale + (maxBaseScale - baseScale) * Random01(HashLeaf(leaf, 97 + seedOffset));
            grassScale = Math.Max(0.01f, grassScale);

            if (item != null && IsImageAssetPath(item.ModelPath))
            {
                var fake = new PlanetVegetationPlacement
                {
                    TexturePath = item.ModelPath,
                    ModelPath = item.ModelPath,
                    Scale = grassScale
                };
                if (TrySpawnPlanetGrassBillboard(go, fake, dir, grassScale, surfaceGrass, radialW, placeUp, yawDeg, _nextGpuGrassToken--))
                    return go;
            }
            if (_deferSpawnForTemplate)
            {
                go.RemoveFromParent();
                return null;
            }

            go.RemoveFromParent();
            return null;
        }

        bool wantsImportedTree = item != null && IsSupportedModelPath(item.ModelPath);
        if (wantsImportedTree)
        {
            float minScaleImported = biome.TreeMinScale * item!.MinScale;
            float maxScaleImported = biome.TreeMaxScale * item.MaxScale;
            if (maxScaleImported < minScaleImported)
                (maxScaleImported, minScaleImported) = (minScaleImported, maxScaleImported);
            float importedScale = minScaleImported + (maxScaleImported - minScaleImported) * Random01(HashLeaf(leaf, 97 + seedOffset));
            if (TrySpawnImportedVegetationMesh(go, item.ModelPath, isGrass: false, importedScale, surfaceTree, radialW, placeUp, yawDeg))
            return go;
            if (_deferSpawnForTemplate)
            {
                go.RemoveFromParent();
                return null;
            }
        }

        float procScale = biome.TreeMinScale + (biome.TreeMaxScale - biome.TreeMinScale) * Random01(HashLeaf(leaf, 97 + seedOffset));
        if (TrySpawnProceduralPlanetTree(go, Math.Max(0.85f, procScale), surfaceTree, radialW, placeUp, yawDeg))
            return go;

        go.RemoveFromParent();
        return null;
    }

    PlanetVegetationPlacement? BuildPlacementFromLeaf(QuadNode leaf, BiomeDefinition biome, bool isGrass, int seedOffset, VegetationProfile? profile)
    {
        float u = Random01(HashLeaf(leaf, 11 + seedOffset));
        float v = Random01(HashLeaf(leaf, 31 + seedOffset));
        var dir = CubeSphereMath.FaceUVToDirection(leaf.Face, u, v);
        for (int attempt = 0; attempt < 6 && !ShouldSpawnVegetationAt(dir); attempt++)
        {
            u = Random01(HashLeaf(leaf, 11 + seedOffset + 17 * (attempt + 1)));
            v = Random01(HashLeaf(leaf, 31 + seedOffset + 29 * (attempt + 1)));
            dir = CubeSphereMath.FaceUVToDirection(leaf.Face, u, v);
        }
        if (!ShouldSpawnVegetationAt(dir))
            return null;
        float yawDeg = Random01(HashLeaf(leaf, 53 + seedOffset)) * 360f;
        var item = ChooseItem(profile, isGrass, HashLeaf(leaf, 197 + seedOffset));

        string prefabPath = item?.PrefabPath ?? "";
        string modelPath = "";
        string texturePath = "";
        if (item != null && !string.IsNullOrWhiteSpace(item.ModelPath))
        {
            if (IsPrefabPath(item.ModelPath) && string.IsNullOrWhiteSpace(prefabPath))
                prefabPath = item.ModelPath;
            else if (isGrass && IsImageAssetPath(item.ModelPath))
                texturePath = item.ModelPath;
            else if (isGrass && !IsSupportedModelPath(item.ModelPath) && !IsPrefabPath(item.ModelPath))
                modelPath = DefaultPlanetGrassModelPath;
            else
                modelPath = item.ModelPath;
        }
        if (isGrass && string.IsNullOrWhiteSpace(texturePath) && string.IsNullOrWhiteSpace(modelPath))
            texturePath = DefaultPlanetGrassTexturePath;

        float minScale = isGrass ? biome.GrassMinScale : biome.TreeMinScale;
        float maxScale = isGrass ? biome.GrassMaxScale : biome.TreeMaxScale;
        if (item != null)
        {
            minScale *= item.MinScale;
            maxScale *= item.MaxScale;
        }
        if (maxScale < minScale) (maxScale, minScale) = (minScale, maxScale);
        float scale = minScale + (maxScale - minScale) * Random01(HashLeaf(leaf, 97 + seedOffset));

        return new PlanetVegetationPlacement
        {
            IsGrass = isGrass,
            BiomeName = biome.Name ?? "",
            PrefabPath = PlanetAssetIO.NormalizeAssetReference(prefabPath),
            ModelPath = PlanetAssetIO.NormalizeAssetReference(modelPath),
            TexturePath = PlanetAssetIO.NormalizeAssetReference(texturePath),
            DirX = dir.X,
            DirY = dir.Y,
            DirZ = dir.Z,
            Scale = Math.Max(0.01f, scale),
            YawDeg = yawDeg
        };
    }

    static float EstimateMeshVerticalExtent(Mesh? mesh)
    {
        var verts = mesh?.Vertices;
        if (verts == null || verts.Length == 0) return 0f;
        float minY = verts[0].Y, maxY = verts[0].Y;
        for (int i = 1; i < verts.Length; i++)
        {
            float y = verts[i].Y;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
        return MathF.Max(0f, maxY - minY);
    }

    static float EstimateMeshExtent(Mesh? mesh)
    {
        var verts = mesh?.Vertices;
        if (verts == null || verts.Length == 0) return 0f;
        float minX = verts[0].X, maxX = verts[0].X;
        float minY = verts[0].Y, maxY = verts[0].Y;
        float minZ = verts[0].Z, maxZ = verts[0].Z;
        for (int i = 1; i < verts.Length; i++)
        {
            float x = verts[i].X;
            float y = verts[i].Y;
            float z = verts[i].Z;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }
        float ex = MathF.Max(0f, maxX - minX);
        float ey = MathF.Max(0f, maxY - minY);
        float ez = MathF.Max(0f, maxZ - minZ);
        return MathF.Max(ex, MathF.Max(ey, ez));
    }

    bool TrySpawnImportedVegetationMesh(
        GameObject go,
        string modelPath,
        bool isGrass,
        float baseScale,
        SN.Vector3 surface,
        SN.Vector3 radialW,
        SN.Vector3 placeUp,
        float yawDeg,
        bool scaleToTreeHeight = true)
    {
        if (!TrySetupImportedTree(go, modelPath, out float meshExtent))
            return false;

        float importedScale = Math.Max(0.01f, baseScale);
        if (!scaleToTreeHeight)
        {
            // Caller asked for the authored scale, not the tree-height fit.
            importedScale = meshExtent > 1e-4f ? 3.2f / meshExtent : 1f;
        }
        else
        {
            float grassWorldH = Math.Clamp(Math.Max(GrassBaseHeight, 4.5f), 4.5f, 7.2f);
            float desiredHeight = isGrass
                ? Math.Max(1.8f, GrassBaseHeight * 2.4f)
                : Math.Max(16f, Math.Max(TreeBaseHeight * 2.2f, grassWorldH * 2.5f));
            if (meshExtent > 1e-4f)
            {
                float fit = desiredHeight / meshExtent;
                importedScale *= Math.Clamp(fit, 0.12f, 200f);
                float projected = meshExtent * importedScale;
                if (projected < desiredHeight * 0.5f)
                    importedScale = (desiredHeight * 0.92f) / meshExtent;
            }

            importedScale = isGrass
                ? Math.Clamp(importedScale, 0.75f, 6f)
                : Math.Clamp(importedScale, 0.35f, 240f);
        }
        go.Transform.Scale = new Vector3(importedScale, importedScale, importedScale);
        if (!isGrass)
            ApplyImportedTreeRenderSettingsRecursive(go);
        if (isGrass)
            ApplyImportedGrassCardCutoutRecursive(go);
        if (isGrass)
            SeatGrassOnSurface(go, surface, radialW, placeUp, importedScale);
        else
        {
            SetSurfaceAlignedRotation(go, placeUp, yawDeg);
            SinkTreeRootsToSurface(go, surface, radialW, placeUp, importedScale);
        }
        if (isGrass)
            SetSurfaceAlignedRotation(go, placeUp, yawDeg);
        ApplyImportedTreeMeshEulerCorrection(go);
        if (!isGrass)
            StampTrunkCollider(go);
        return true;
    }

    bool TrySetupImportedTree(GameObject go, string modelPath, out float meshExtent)
    {
        meshExtent = 0f;
        string? abs = ResolveTreeModelAbsPath(modelPath);
        if (string.IsNullOrWhiteSpace(abs) || !TreeModelFileExists(abs))
            return false;

        if (!TryGetReadyTreeTemplate(abs, out var tpl))
        {
            RequestTreeTemplateLoad(abs);
            if (_manualSpawnPass && !SceneService.PlayMode)
            {
                GetOrLoadTreeTemplate(abs);
                if (!TryGetReadyTreeTemplate(abs, out tpl))
                    return false;
            }
            else
            {
                _deferSpawnForTemplate = true;
                return false;
            }
        }

        if (tpl.Source != null)
        {
            AttachImportedTreeFromTemplate(tpl.Source, go);
            ApplyImportedTreeRenderSettingsRecursive(go);
            // Materials were resolved when the template was imported on a worker thread.
            meshExtent = tpl.MeshExtent > 1e-3f ? tpl.MeshExtent : EstimateHierarchyVerticalExtent(go);
            if (meshExtent < 1e-3f)
                meshExtent = tpl.MeshExtent;
            DisablePlanetImportedTreeLod(go);
            return go.Behaviors.OfType<MeshFilter>().Any(mf => mf.Mesh != null)
                   || go.Children.Any(c => HasMeshFilterDeep(c));
        }


        if (tpl.Mesh == null)
            return false;

        var mf = go.Behaviors.OfType<MeshFilter>().FirstOrDefault() ?? go.AddBehavior<MeshFilter>();
        mf.Mesh = tpl.Mesh;
        mf.ModelPath = "";
        meshExtent = tpl.MeshExtent > 1e-3f ? tpl.MeshExtent : EstimateMeshVerticalExtent(tpl.Mesh);

        var mr = go.Behaviors.OfType<MeshRenderer>().FirstOrDefault() ?? go.AddBehavior<MeshRenderer>();
        if (tpl.Material != null)
        {
            mr.MaterialPaths.Clear();
            mr.ResolvedMaterials.Clear();
            mr.Material = tpl.Material;
        }
        mr.DoubleSided = true;

        ResolveImportedTreeMaterialsRecursive(go);
        DisablePlanetImportedTreeLod(go);
        return true;
    }

    static void AttachImportedTreeFromTemplate(GameObject src, GameObject dest)
    {
        if (src == null || dest == null) return;

        CopyImportedMeshBehaviors(src, dest);
        var children = src.Children;
        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child == null) continue;
            if (!string.IsNullOrEmpty(child.Name) &&
                child.Name.Contains("collider", StringComparison.OrdinalIgnoreCase))
                continue;
            var clone = new GameObject(child.Name);
            dest.AddChild(clone);
            clone.Transform.Position = new Vector3(0, 0, 0);
            clone.Transform.Rotation = new Vector3(0, 0, 0);
            clone.Transform.Scale = new Vector3(1, 1, 1);
            AttachImportedTreeFromTemplate(child, clone);
        }
    }

    static void CopyImportedMeshBehaviors(GameObject src, GameObject dest)
    {
        MeshFilter? pendingMf = null;
        foreach (var b in src.Behaviors)
        {
            if (b is MeshFilter f && f.Mesh != null)
            {
                pendingMf = f;
                continue;
            }
            if (b is not MeshRenderer r || pendingMf?.Mesh == null)
                continue;

            var newMf = dest.AddBehavior<MeshFilter>();
            newMf.Mesh = pendingMf.Mesh;
            newMf.ModelPath = "";
            newMf.SourceNodeName = pendingMf.SourceNodeName ?? "";
            var newMr = dest.AddBehavior<MeshRenderer>();
            newMr.DoubleSided = true;
            newMr.CastShadows = r.CastShadows;
            newMr.ReceiveShadows = r.ReceiveShadows;
            if (r.Material != null)
                newMr.Material = r.Material;
            for (int i = 0; i < r.MaterialPaths.Count; i++)
                newMr.MaterialPaths.Add(r.MaterialPaths[i]);
            pendingMf = null;
        }

        if (pendingMf?.Mesh == null)
            return;
        var loneMf = dest.AddBehavior<MeshFilter>();
        loneMf.Mesh = pendingMf.Mesh;
        loneMf.ModelPath = "";
        loneMf.SourceNodeName = pendingMf.SourceNodeName ?? "";
        var loneMr = dest.AddBehavior<MeshRenderer>();
        loneMr.DoubleSided = true;
    }

    static void ResolveImportedTreeMaterialsRecursive(GameObject root)
    {
        foreach (var b in root.Behaviors)
        {
            if (b is MeshRenderer mr)
            {
                mr.DoubleSided = true;
                bool alreadyTextured = MeshRendererHasBoundAlbedo(mr);
                if (!alreadyTextured)
                {
                    try { mr.ResolveMaterials(); } catch { }
                }
                if (mr.Material != null)
                {
                    try
                    {
                        MaterialUtil.TryBindColAlphaSiblingMaps(mr.Material, ProjectService.Current?.RootPath);
                        MaterialUtil.EnsureOpaqueFoliageCutout(mr.Material);
                    }
                    catch { }
                    if (mr.Material.AlphaCutoff < 0.05f)
                        mr.Material.AlphaCutoff = 0.45f;
                }
            }
        }
        foreach (var c in root.Children)
            ResolveImportedTreeMaterialsRecursive(c);
    }

    /// <summary>
    /// SpeedTree / Pine_002 exports often ship a shared "billboards" material stub with no textures,
    /// plus separate billboard cards. Bind sibling TIFFs from Materials/ and drop broken cards.
    /// </summary>
    static void FixSpeedTreeImportedTreeMaterials(GameObject root, string modelAbsPath)
    {
        if (root == null || string.IsNullOrWhiteSpace(modelAbsPath)) return;
        string? modelDir = Path.GetDirectoryName(Path.GetFullPath(modelAbsPath));
        if (string.IsNullOrEmpty(modelDir)) return;
        string materialsDir = Path.Combine(modelDir, "Materials");
        if (!Directory.Exists(materialsDir)) return;

        string? branchesAlbedo = FindTextureFile(materialsDir, "Branches_Albedo", "Branches_albedo");
        string? trunkAlbedo = FindTextureFile(materialsDir, "trunk_Albedo", "trunk_albedo");
        string? branchesMask = FindTextureFile(materialsDir, "Branches_MaskMap", "Branches_maskmap");
        string? projectRoot = ProjectService.Current?.RootPath;

        void Walk(GameObject node)
        {
            MeshFilter? mf = null;
            MeshRenderer? mr = null;
            foreach (var b in node.Behaviors)
            {
                if (b is MeshFilter f) mf = f;
                else if (b is MeshRenderer r) mr = r;
            }

            bool nodeIsBillboard = IsTreeBillboardLodNodeName(node.Name);
            bool meshIsCard = mf != null && IsPaperThinBillboardMesh(mf.Mesh);

            if (mr != null && !MeshRendererHasBoundAlbedo(mr) && !meshIsCard && !nodeIsBillboard)
            {
                string hint = node.Name ?? "";
                string? tex = null;
                string? mask = null;
                if (hint.Contains("trunk", StringComparison.OrdinalIgnoreCase))
                    tex = trunkAlbedo;
                else
                {
                    tex = branchesAlbedo ?? trunkAlbedo;
                    mask = branchesMask;
                }

                if (!string.IsNullOrWhiteSpace(tex))
                    TryBindAlbedoOnMaterial(mr.Material, tex, projectRoot, mask);
            }

            if (mf != null && mr != null && !MeshRendererHasBoundAlbedo(mr) && (nodeIsBillboard || meshIsCard))
                RemoveMeshBehaviors(node);

            for (int i = node.Children.Count - 1; i >= 0; i--)
            {
                var child = node.Children[i];
                Walk(child);
                if (child.Behaviors.Count == 0 && child.Children.Count == 0)
                    child.RemoveFromParent();
            }
        }

        Walk(root);
    }

    static string? FindTextureFile(string dir, params string[] baseNames)
    {
        string[] exts = { ".tif", ".tga", ".png", ".jpg", ".jpeg", ".webp" };
        for (int i = 0; i < baseNames.Length; i++)
        {
            for (int e = 0; e < exts.Length; e++)
            {
                string path = Path.Combine(dir, baseNames[i] + exts[e]);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }

    static void TryBindAlbedoOnMaterial(Material? mat, string absAlbedo, string? projectRoot, string? absMask = null)
    {
        if (mat == null || !File.Exists(absAlbedo)) return;
        try
        {
            var albedo = Texture2D.FromFile(absAlbedo);
            mat.Textures.Clear();
            string rel = !string.IsNullOrWhiteSpace(projectRoot)
                ? Path.GetRelativePath(Path.GetFullPath(projectRoot), Path.GetFullPath(absAlbedo)).Replace('\\', '/')
                : absAlbedo;
            mat.Textures.Add(new RuntimeTexSlot
            {
                Usage = "Albedo",
                Texture = albedo,
                SourcePath = rel,
                FaceMask = -1
            });

            if (!string.IsNullOrWhiteSpace(absMask) && File.Exists(absMask))
            {
                var mask = Texture2D.FromFile(absMask);
                string relMask = !string.IsNullOrWhiteSpace(projectRoot)
                    ? Path.GetRelativePath(Path.GetFullPath(projectRoot), Path.GetFullPath(absMask)).Replace('\\', '/')
                    : absMask;
                mat.Textures.Add(new RuntimeTexSlot
                {
                    Usage = "Opacity",
                    Texture = mask,
                    SourcePath = relMask,
                    FaceMask = -1
                });
            }
        }
        catch { }
    }

    static void RemoveMeshBehaviors(GameObject node)
    {
        var remove = new List<Behavior>(4);
        foreach (var b in node.Behaviors)
        {
            if (b is MeshFilter or MeshRenderer)
                remove.Add(b);
        }
        for (int i = 0; i < remove.Count; i++)
            node.RemoveBehavior(remove[i]);
    }

    static bool MeshRendererHasBoundAlbedo(MeshRenderer mr)
    {
        if (mr.Material?.Textures == null) return false;
        foreach (var s in mr.Material.Textures)
        {
            if (s is RuntimeTexSlot rts && rts.Texture != null)
                return true;
        }
        return false;
    }

    static void ApplyImportedGrassCardCutoutRecursive(GameObject root)
    {
        foreach (var b in root.Behaviors)
        {
            if (b is MeshRenderer mr && mr.Material != null)
            {
                mr.DoubleSided = true;
                try { MaterialUtil.EnsureVegetationCardCutout(mr.Material); } catch { }
            }
        }
        foreach (var c in root.Children)
            ApplyImportedGrassCardCutoutRecursive(c);
    }

    static void ConfigurePlanetGrassPainter(
        VegetationPainter painter,
        VegetationProfileItem? item,
        VegetationProfile? profile,
        string? placementTexture = null)
    {
        string? texture = null;

        void ConsiderTexture(string? path)
        {
            if (IsImageAssetPath(path))
                texture ??= path;
        }

        ConsiderTexture(placementTexture);
        ConsiderTexture(item?.ModelPath);
        ConsiderTexture(profile?.GrassModelPath);

        texture ??= DefaultPlanetGrassTexturePath;
        painter.TexturePath = PlanetAssetIO.NormalizeAssetReference(texture);
        // Planet grass streams as cross-blade billboards. Meadow FBX clumps import on the
        // main thread and often render as huge gray silhouettes when materials are not ready.
        painter.CustomMeshPath = "";
    }

    float ResolvePlanetGrassWorldHeight(float placementScale = 1f)
    {
        float r = _terrain?.Config?.EffectiveWorldRadius ?? 1000f;
        float scale = Math.Max(0.85f, placementScale);
        return Math.Clamp(Math.Max(GrassBaseHeight * 5f, r * 0.0045f) * scale, 4f, 14f);
    }

    void ApplyPlanetGrassScale(VegetationPainter painter, float placementScale = 1f)
    {
        float worldH = ResolvePlanetGrassWorldHeight(placementScale);
        painter.GrassHeight = worldH;
        painter.GrassWidth = Math.Clamp(worldH * 0.42f, 0.9f, 4f);
        painter.MinScale = Math.Max(1.15f, placementScale);
        painter.MaxScale = Math.Max(painter.MinScale + 0.2f, placementScale * 1.45f);
    }

    static bool IsImageAssetPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tga", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".psd", StringComparison.OrdinalIgnoreCase);
    }

    static void DisablePlanetImportedTreeLod(GameObject go)
    {
        if (go.Behaviors.OfType<TreeLOD>().FirstOrDefault() is not TreeLOD treeLod)
            return;
        treeLod.Lod1Start = 0f;
        treeLod.Lod2Start = 0f;
        treeLod.ImpostorStart = 0f;
        treeLod.BillboardAtlas = null;
    }

    static bool TryReadGpuGrassToken(GameObject go, out int token)
    {
        token = 0;
        const string prefix = "GpuGrass_";
        var name = go?.Name;
        if (string.IsNullOrEmpty(name) || !name.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        return int.TryParse(name.AsSpan(prefix.Length), out token);
    }

    static bool HasMeshFilterDeep(GameObject g)
    {
        foreach (var b in g.Behaviors)
            if (b is MeshFilter mf && mf.Mesh != null)
                return true;
        foreach (var c in g.Children)
            if (HasMeshFilterDeep(c))
                return true;
        return false;
    }

    static void ApplyImportedTreeRenderSettingsRecursive(GameObject g)
    {
        MeshFilter? mf = null;
        foreach (var b in g.Behaviors)
        {
            if (b is MeshFilter f)
                mf = f;
            if (b is not MeshRenderer mr)
                continue;
            mr.DoubleSided = true;
            // Needle cards are a big quad with a cutout. The shadow pass draws the
            // whole quad, so the canopy becomes a solid black block.
            bool cutout = mr.Material != null && (mr.Material.AlphaCutoff > 0.05f || mr.Material.LumaClip > 0.05f);
            bool foliage = IsFoliageName(g.Name)
                || IsFoliageName(mf?.SourceNodeName)
                || IsFoliageName(mr.Material?.Name);
            if (!foliage && mr.MaterialPaths != null)
            {
                for (int i = 0; i < mr.MaterialPaths.Count; i++)
                {
                    if (IsFoliageName(mr.MaterialPaths[i]))
                    {
                        foliage = true;
                        break;
                    }
                }
            }
            if (cutout || foliage)
                mr.CastShadows = false;
        }
        foreach (var c in g.Children)
            ApplyImportedTreeRenderSettingsRecursive(c);
    }

    static float EstimateHierarchyVerticalExtent(GameObject root)
    {
        float maxH = 0f;
        void Walk(GameObject node)
        {
            foreach (var b in node.Behaviors)
            {
                if (b is MeshFilter mf && mf.Mesh != null)
                    maxH = MathF.Max(maxH, EstimateMeshVerticalExtent(mf.Mesh));
            }
            foreach (var c in node.Children)
                Walk(c);
        }
        Walk(root);
        return maxH;
    }

    static float EstimateHierarchyMeshExtent(GameObject root)
    {
        float maxE = 0f;
        void Walk(GameObject node)
        {
            foreach (var b in node.Behaviors)
            {
                if (b is MeshFilter mf && mf.Mesh != null)
                    maxE = MathF.Max(maxE, EstimateMeshExtent(mf.Mesh));
            }
            foreach (var c in node.Children)
                Walk(c);
        }
        Walk(root);
        return maxE;
    }

    static bool TemplateHasVisual(ImportedTreeTemplate? tpl)
        => tpl != null && (tpl.Source != null || tpl.Mesh != null);

    static string TreeTemplateKey(string absModelPath, bool grassOrient)
        => Path.GetFullPath(absModelPath) + TreeTemplateCacheKeySuffix + (grassOrient ? "|zupy" : "");

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Full, string Key)> s_treeTemplateKeys =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Full path and template cache key of a model. Every tree that spawns asks for its
    /// template, and building the key normalised the path twice and joined three strings.
    /// </summary>
    static (string Full, string Key) TreeTemplateKeyFor(string absModelPath)
    {
        // A relative path resolves against the working directory, which can change.
        if (!Path.IsPathFullyQualified(absModelPath))
        {
            string resolved = Path.GetFullPath(absModelPath);
            return (resolved, TreeTemplateKey(resolved, LooksLikeImportedGrassModel(resolved)));
        }
        if (s_treeTemplateKeys.TryGetValue(absModelPath, out var known))
            return known;
        string full = Path.GetFullPath(absModelPath);
        var made = (full, TreeTemplateKey(full, LooksLikeImportedGrassModel(full)));
        if (s_treeTemplateKeys.Count > 1024)
            s_treeTemplateKeys.Clear();
        s_treeTemplateKeys[absModelPath] = made;
        return made;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long At, bool Exists, bool Heavy, long Written)> s_treeFileSeen =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Is the model file on disk, and is it too heavy to import? Every tree that spawns
    /// asks, and so does every spawn waiting on an import, so the disk is asked at most
    /// once a second per file. A model deleted, added or replaced while running is
    /// noticed within that second.
    /// </summary>
    static (bool Exists, bool Heavy, long Written) TreeModelFileState(string absModelPath)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (s_treeFileSeen.TryGetValue(absModelPath, out var seen)
            && now - seen.At < System.Diagnostics.Stopwatch.Frequency)
            return (seen.Exists, seen.Heavy, seen.Written);
        bool exists;
        try { exists = File.Exists(absModelPath); }
        catch { exists = false; }
        bool heavy = !exists || IsExcessivelyHeavySourceModel(absModelPath);
        if (s_treeFileSeen.Count > 1024)
            s_treeFileSeen.Clear();
        long written = exists ? FileWriteTicks(absModelPath) : 0;
        s_treeFileSeen[absModelPath] = (now, exists, heavy, written);
        return (exists, heavy, written);
    }

    static long FileWriteTicks(string path)
    {
        try { return File.GetLastWriteTimeUtc(path).Ticks; }
        catch { return 0; }
    }

    static bool TreeModelFileExists(string absModelPath) => TreeModelFileState(absModelPath).Exists;

    static bool TryGetReadyTreeTemplate(string absModelPath, out ImportedTreeTemplate tpl)
    {
        string cacheKey = TreeTemplateKeyFor(absModelPath).Key;
        lock (s_treeTemplateLock)
        {
            if (s_treeTemplateCache.TryGetValue(cacheKey, out tpl!) && TemplateHasVisual(tpl))
                return true;
        }
        tpl = null!;
        return false;
    }

    static void RequestTreeTemplateLoad(string absModelPath)
    {
        if (string.IsNullOrWhiteSpace(absModelPath))
            return;
        var (full, cacheKey) = TreeTemplateKeyFor(absModelPath);
        // A spawn waiting on an import asks again every frame. Loaded or already queued
        // is answered from memory; only a new request goes on to look at the file.
        lock (s_treeTemplateLock)
        {
            if (s_treeTemplateCache.TryGetValue(cacheKey, out var loaded) && TemplateHasVisual(loaded))
                return;
            if (s_queuedTemplateLoads.Contains(full))
                return;
        }
        var file = TreeModelFileState(full);
        if (!file.Exists || file.Heavy)
            return;
        if (s_failedTreeTemplates.TryGetValue(cacheKey, out long failedAt) && failedAt == file.Written)
            return;
        absModelPath = full;
        lock (s_treeTemplateLock)
        {
            if (s_treeTemplateCache.TryGetValue(cacheKey, out var existing))
            {
                if (TemplateHasVisual(existing))
                    return;
                s_treeTemplateCache.Remove(cacheKey);
                Interlocked.Increment(ref s_treeTemplateVersion);
            }
            if (!s_queuedTemplateLoads.Add(absModelPath))
                return;
        }
        s_pendingTemplateLoads.Enqueue(absModelPath);
        KickTemplateLoader();
    }

    static void KickTemplateLoader()
    {
        if (Interlocked.CompareExchange(ref s_templateLoaderRunning, 1, 0) != 0)
            return;
        Task.Run(TemplateLoaderLoop);
    }

    static void TemplateLoaderLoop()
    {
        try
        {
            while (s_pendingTemplateLoads.TryDequeue(out var path))
            {
                try { GetOrLoadTreeTemplate(path); }
                catch (Exception ex)
                {
                    Log.Warning($"[PlanetVegetationSystem] Background tree template load failed for '{path}': {ex.Message}");
                }
                lock (s_treeTemplateLock)
                    s_queuedTemplateLoads.Remove(path);
            }
        }
        finally
        {
            Interlocked.Exchange(ref s_templateLoaderRunning, 0);
            if (!s_pendingTemplateLoads.IsEmpty)
                KickTemplateLoader();
        }
    }

    void QueueProfileTemplateLoads()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int queued = 0;
        int limit = ConsoleTight ? 6 : int.MaxValue;
        foreach (var profile in _vegProfiles.Values)
        {
            if (profile == null) continue;
            if (queued >= limit) break;
            if (!string.IsNullOrWhiteSpace(profile.TreeModelPath) && seen.Add(profile.TreeModelPath))
            {
                QueueStoredModelLoad(profile.TreeModelPath);
                queued++;
            }
            if (profile.TreeItems != null)
            {
                foreach (var it in profile.TreeItems)
                {
                    if (queued >= limit) break;
                    if (it == null || string.IsNullOrWhiteSpace(it.ModelPath) || !seen.Add(it.ModelPath))
                        continue;
                    QueueStoredModelLoad(it.ModelPath);
                    queued++;
                }
            }
        }
    }

    void QueuePlacementTemplateLoads()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int queued = 0;
        int limit = ConsoleTight ? 6 : 8;
        for (int t = 0; t < _treePlacementIdx.Count && queued < limit; t++)
        {
            int i = _treePlacementIdx[t];
            if ((uint)i >= (uint)_assetPlacements.Count) continue;
            var p = _assetPlacements[i];
            string path = ResolveTreeModelPathForPlacement(p, i);
            if (string.IsNullOrWhiteSpace(path) || !seen.Add(path))
                continue;
            QueueStoredModelLoad(path);
            queued++;
        }
    }

    void QueueItemModelLoads(IEnumerable<VegetationProfileItem>? items)
    {
        if (items == null) return;
        foreach (var it in items)
        {
            if (it == null) continue;
            QueueStoredModelLoad(it.ModelPath);
        }
    }

    void QueueStoredModelLoad(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored) || !IsSupportedModelPath(stored))
            return;
        string? abs = ResolveTreeModelAbsPath(stored);
        if (!string.IsNullOrWhiteSpace(abs))
            RequestTreeTemplateLoad(abs);
    }

    static ImportedTreeTemplate GetOrLoadTreeTemplate(string absModelPath)
    {
        absModelPath = Path.GetFullPath(absModelPath);
        bool grassOrient = LooksLikeImportedGrassModel(absModelPath);
        string cacheKey = absModelPath + TreeTemplateCacheKeySuffix + (grassOrient ? "|zupy" : "");
        lock (s_treeTemplateLock)
        {
            if (s_treeTemplateCache.TryGetValue(cacheKey, out var hit) && TemplateHasVisual(hit))
                return hit;
            if (s_treeTemplateCache.Remove(cacheKey))
                Interlocked.Increment(ref s_treeTemplateVersion);
        }

        var tpl = new ImportedTreeTemplate();
        if (IsExcessivelyHeavySourceModel(absModelPath))
            return tpl;
        long written = FileWriteTicks(absModelPath);
        if (s_failedTreeTemplates.TryGetValue(cacheKey, out long failedAt) && failedAt == written)
            return tpl;
        string failure = "nothing left to draw after import";

        try
        {
            var root = Importers.ModelImporter.ImportModel(absModelPath);
            if (!grassOrient)
                StripTreeBillboardMeshes(root);
            PreferBestLodPerMeshStem(root);
            EnsurePlanetImportedTreeCrustLocal(root, forceGrassZUp: false, isGrass: grassOrient);
            if (!grassOrient)
            {
                StripPaperThinTreeMeshes(root);
                FixSpeedTreeImportedTreeMaterials(root, absModelPath);
            }
            ResolveImportedTreeMaterialsRecursive(root);
            int tris = CountHierarchyTriangles(root);
            if (tris <= 0)
            {
                RememberFailedTemplate(absModelPath, cacheKey, written, failure);
                return tpl;
            }

            // Keep the live baked hierarchy. JSON mesh DTOs omit UVs, which makes
            // alpha-tested pine needles disappear (GPU samples 0,0 = transparent).
            tpl.Source = root;
            tpl.MeshExtent = EstimateHierarchyVerticalExtent(root);

            var mf = FindFirstComponent<MeshFilter>(root);
            if (mf?.Mesh != null)
            {
                tpl.Mesh = mf.Mesh;
                if (tpl.MeshExtent < 1e-3f)
                    tpl.MeshExtent = EstimateMeshVerticalExtent(tpl.Mesh);
            }

            var mr = FindFirstComponent<MeshRenderer>(root);
            if (mr?.Material != null)
                tpl.Material = mr.Material;
            else if (mr != null && mr.MaterialPaths.Count > 0)
            {
                try { tpl.Material = ProjectService.MaterialsLoad(mr.MaterialPaths[0]); }
                catch (Exception ex)
                {
                    Log.Warning($"[PlanetVegetationSystem] Failed to load tree template material '{mr.MaterialPaths[0]}': {ex.Message}");
                }
            }
        }
        catch (Exception ex) { failure = ex.Message; }

        if (!TemplateHasVisual(tpl))
        {
            RememberFailedTemplate(absModelPath, cacheKey, written, failure);
            return tpl;
        }
        s_failedTreeTemplates.TryRemove(cacheKey, out _);

        lock (s_treeTemplateLock)
        {
            if (!s_treeTemplateCache.ContainsKey(cacheKey)
                && s_treeTemplateCache.Count >= MaxTreeTemplateCacheEntries)
            {
                var oldest = s_treeTemplateCache.Keys.FirstOrDefault();
                if (oldest != null)
                    s_treeTemplateCache.Remove(oldest);
            }
            s_treeTemplateCache[cacheKey] = tpl;
            Interlocked.Increment(ref s_treeTemplateVersion);
            return tpl;
        }
    }

    /// <summary>Spawns ask for their model every frame; without this a bad one is imported again several times a second.</summary>
    static void RememberFailedTemplate(string absModelPath, string cacheKey, long written, string why)
    {
        s_failedTreeTemplates[cacheKey] = written;
        Log.Warning($"[PlanetVegetationSystem] Plant model '{absModelPath}' cannot be used: {why}. It is skipped until the file changes.");
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_treeAbsPaths =
        new(StringComparer.OrdinalIgnoreCase);
    static string? s_treeAbsPathsRoot;

    /// <summary>
    /// Stored model reference to a file on disk. The answer is kept once the file has been
    /// found: the tree tick asks for every profile model each frame, and each ask was one
    /// or two file-system probes.
    /// </summary>
    static string? ResolveTreeModelAbsPath(string stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        string? root = ProjectService.Current?.RootPath;
        if (!string.Equals(root, s_treeAbsPathsRoot, StringComparison.OrdinalIgnoreCase))
        {
            // Relative references mean a different file under another project.
            s_treeAbsPaths.Clear();
            s_treeAbsPathsRoot = root;
        }
        if (s_treeAbsPaths.TryGetValue(stored, out var known))
            return known;

        string? found = FindTreeModelOnDisk(stored, out bool exists);
        if (exists && found != null)
            s_treeAbsPaths[stored] = found;
        return found;
    }

    static string? FindTreeModelOnDisk(string stored, out bool exists)
    {
        exists = false;
        try
        {
            if (Path.IsPathRooted(stored))
            {
                if (File.Exists(stored))
                {
                    exists = true;
                    return Path.GetFullPath(stored);
                }
                string? remapped = AssetPathRemap.FindExisting(stored);
                exists = remapped != null;
                return remapped;
            }
            var proj = ProjectService.Current;
            if (proj == null)
                return Path.GetFullPath(stored);
            string rel = stored.Replace('\\', '/');
            string fromRoot = Path.Combine(proj.RootPath, rel);
            if (File.Exists(fromRoot))
            {
                exists = true;
                return fromRoot;
            }
            if (!string.IsNullOrWhiteSpace(proj.AssetsPath))
            {
                string fromAssets = Path.Combine(proj.AssetsPath, rel);
                if (File.Exists(fromAssets))
                {
                    exists = true;
                    return fromAssets;
                }
            }
            string? existing = AssetPathRemap.FindExisting(stored);
            exists = existing != null;
            return existing ?? fromRoot;
        }
        catch { return null; }
    }

    static bool IsExcessivelyHeavySourceModel(string absPath)
    {
        try
        {
            var fi = new FileInfo(absPath);
            if (!fi.Exists) return true;
            return fi.Length > MaxImportedTreeSourceBytes;
        }
        catch { return true; }
    }

    static int CountMeshTriangles(Mesh? mesh)
    {
        if (mesh?.TriIndices == null) return 0;
        return mesh.TriIndices.Length / 3;
    }

    static int CountHierarchyTriangles(GameObject root)
    {
        int n = 0;
        void Walk(GameObject node)
        {
            foreach (var b in node.Behaviors)
            {
                if (b is MeshFilter mf)
                    n += CountMeshTriangles(mf.Mesh);
            }
            foreach (var c in node.Children)
                Walk(c);
        }
        Walk(root);
        return n;
    }

    /// <summary>Lower rank = higher-quality mesh (LOD0 before LOD3).</summary>
    static int LodQualityRank(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return -1;
        if (name.Contains("LOD3", StringComparison.OrdinalIgnoreCase)) return 3;
        if (name.Contains("LOD2", StringComparison.OrdinalIgnoreCase)) return 2;
        if (name.Contains("LOD1", StringComparison.OrdinalIgnoreCase)) return 1;
        if (name.Contains("LOD0", StringComparison.OrdinalIgnoreCase)) return 0;
        return -1;
    }

    /// <summary>Strip extra LOD meshes per stem; keep the highest-quality available (LOD0 before LOD3).</summary>
    static string LodStemKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        int idx = name.IndexOf("LOD", StringComparison.OrdinalIgnoreCase);
        if (idx <= 0) return name;
        return name.Substring(0, idx).TrimEnd('_', ' ');
    }

    static void PreferBestLodPerMeshStem(GameObject root)
    {
        if (root == null) return;

        var groups = new Dictionary<string, List<(GameObject go, int rank)>>(StringComparer.OrdinalIgnoreCase);
        void Collect(GameObject node)
        {
            int rank = LodQualityRank(node.Name);
            if (rank >= 0)
            {
                string stem = LodStemKey(node.Name);
                if (string.IsNullOrEmpty(stem))
                    stem = node.Name ?? "";
                if (!groups.TryGetValue(stem, out var list))
                {
                    list = new List<(GameObject, int)>();
                    groups[stem] = list;
                }
                list.Add((node, rank));
            }
            foreach (var c in node.Children)
                Collect(c);
        }
        Collect(root);
        if (groups.Count == 0) return;

        foreach (var list in groups.Values)
        {
            int want = int.MaxValue;
            for (int i = 0; i < list.Count; i++)
            {
                int rank = list[i].rank;
                if (rank < want)
                    want = rank;
            }
            if (want == int.MaxValue)
                continue;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].rank != want)
                    list[i].go.RemoveFromParent();
            }
        }
    }

    static bool IsTreeBillboardLodNodeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.Contains("billboard", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Contains("impostor", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Contains("imposter", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Contains("LOD3", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static void StripTreeBillboardMeshes(GameObject root)
    {
        if (root == null) return;
        void Walk(GameObject node)
        {
            for (int i = node.Children.Count - 1; i >= 0; i--)
            {
                var child = node.Children[i];
                if (child == null) continue;
                if (IsTreeBillboardLodNodeName(child.Name))
                    child.RemoveFromParent();
                else
                    Walk(child);
            }
        }
        Walk(root);
    }

    static bool IsPaperThinBillboardMesh(Mesh? mesh)
    {
        var verts = mesh?.Vertices;
        if (verts == null || verts.Length < 3) return false;
        float minX = verts[0].X, maxX = verts[0].X;
        float minY = verts[0].Y, maxY = verts[0].Y;
        float minZ = verts[0].Z, maxZ = verts[0].Z;
        for (int i = 1; i < verts.Length; i++)
        {
            var v = verts[i];
            if (v.X < minX) minX = v.X;
            if (v.X > maxX) maxX = v.X;
            if (v.Y < minY) minY = v.Y;
            if (v.Y > maxY) maxY = v.Y;
            if (v.Z < minZ) minZ = v.Z;
            if (v.Z > maxZ) maxZ = v.Z;
        }
        float ex = MathF.Max(1e-5f, maxX - minX);
        float ey = MathF.Max(1e-5f, maxY - minY);
        float ez = MathF.Max(1e-5f, maxZ - minZ);
        float maxE = MathF.Max(ex, MathF.Max(ey, ez));
        float minE = MathF.Min(ex, MathF.Min(ey, ez));
        if (maxE < 1e-4f) return true;
        return minE / maxE < 0.07f;
    }

    static void StripPaperThinTreeMeshes(GameObject root)
    {
        if (root == null) return;
        void Walk(GameObject node)
        {
            bool stripCards = false;
            foreach (var b in node.Behaviors)
            {
                if (b is MeshFilter mf && IsPaperThinBillboardMesh(mf.Mesh))
                {
                    stripCards = true;
                    break;
                }
            }
            if (stripCards)
            {
                var remove = new List<Behavior>(4);
                foreach (var b in node.Behaviors)
                {
                    if (b is MeshFilter or MeshRenderer)
                        remove.Add(b);
                }
                for (int i = 0; i < remove.Count; i++)
                    node.RemoveBehavior(remove[i]);
            }

            for (int i = node.Children.Count - 1; i >= 0; i--)
            {
                var child = node.Children[i];
                Walk(child);
                bool hasMesh = false;
                foreach (var b in child.Behaviors)
                {
                    if (b is MeshFilter mf && mf.Mesh != null)
                    {
                        hasMesh = true;
                        break;
                    }
                }
                if (!hasMesh && child.Children.Count == 0 && child.Behaviors.Count == 0)
                    child.RemoveFromParent();
            }
        }
        Walk(root);
    }

    /// <summary>
    /// FBX node translations stay in source units after vertices are normalized to ~1.
    /// Baking into the root and putting feet at Y=0 keeps instances on the crust instead of in orbit.
    /// </summary>
    static void BakeImportedTreeToModelSpace(GameObject root, bool forceZUpToYUp = false, bool isGrass = false)
    {
        if (root == null) return;

        void BakeNode(GameObject node, SN.Matrix4x4 parentW)
        {
            var W = TransformUtil.WorldFromTransform(node.Transform) * parentW;
            foreach (var b in node.Behaviors)
            {
                if (b is not MeshFilter mf || mf.Mesh?.Vertices == null) continue;
                var verts = mf.Mesh.Vertices;
                var norms = mf.Mesh.Normals;
                SN.Matrix4x4.Invert(W, out var invW);
                var nMat = SN.Matrix4x4.Transpose(invW);
                for (int i = 0; i < verts.Length; i++)
                    verts[i] = SN.Vector3.Transform(verts[i], W);
                if (norms != null)
                {
                    for (int i = 0; i < norms.Length; i++)
                    {
                        var n = SN.Vector3.TransformNormal(norms[i], nMat);
                        norms[i] = n.LengthSquared() > 1e-12f ? SN.Vector3.Normalize(n) : SN.Vector3.UnitY;
                    }
                }
            }
            foreach (var c in node.Children)
                BakeNode(c, W);
        }
        BakeNode(root, SN.Matrix4x4.Identity);

        void ResetXform(GameObject n)
        {
            n.Transform.Position = new Vector3(0, 0, 0);
            n.Transform.Rotation = new Vector3(0, 0, 0);
            n.Transform.Scale = new Vector3(1, 1, 1);
            foreach (var c in n.Children)
                ResetXform(c);
        }
        ResetXform(root);
        if (isGrass)
            ReorientGrassTuftToYUp(root);
        else
            ReorientImportedTreeMeshesToYUp(root, forceZUpToYUp);

        float minY = float.MaxValue, minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
        bool any = false;
        void Acc(GameObject node)
        {
            bool skip = !string.IsNullOrEmpty(node.Name) &&
                        node.Name.Contains("collider", StringComparison.OrdinalIgnoreCase);
            if (!skip)
            {
                foreach (var b in node.Behaviors)
                {
                    if (b is not MeshFilter mf || mf.Mesh?.Vertices == null) continue;
                    var verts = mf.Mesh.Vertices;
                    for (int i = 0; i < verts.Length; i++)
                    {
                        var v = verts[i];
                        any = true;
                        if (v.Y < minY) minY = v.Y;
                        if (v.X < minX) minX = v.X;
                        if (v.X > maxX) maxX = v.X;
                        if (v.Z < minZ) minZ = v.Z;
                        if (v.Z > maxZ) maxZ = v.Z;
                    }
                }
            }
            foreach (var c in node.Children)
                Acc(c);
        }
        Acc(root);
        if (!any) return;

        var shift = new SN.Vector3(-0.5f * (minX + maxX), -minY, -0.5f * (minZ + maxZ));
        void Shift(GameObject node)
        {
            foreach (var b in node.Behaviors)
            {
                if (b is not MeshFilter mf || mf.Mesh?.Vertices == null) continue;
                var verts = mf.Mesh.Vertices;
                for (int i = 0; i < verts.Length; i++)
                    verts[i] += shift;
            }
            foreach (var c in node.Children)
                Shift(c);
        }
        Shift(root);
    }

    /// <summary>
    /// Meadow FBX is Z-up (Unity prefab Rx(-90)). Tree "longest Z" reorient is wrong for squat
    /// clumps: width along Z looks like Z-up and flattens a Y-up tuft, or skips a real Z-up tuft.
    /// Height of a squat tuft is the smallest AABB axis - rotate only when that axis is Z.
    /// </summary>
    static void ReorientGrassTuftToYUp(GameObject root)
    {
        float minX = float.MaxValue, maxX = float.MinValue;
        float minY = float.MaxValue, maxY = float.MinValue;
        float minZ = float.MaxValue, maxZ = float.MinValue;
        bool any = false;
        void Acc(GameObject node)
        {
            bool skip = !string.IsNullOrEmpty(node.Name) &&
                        node.Name.Contains("collider", StringComparison.OrdinalIgnoreCase);
            if (!skip)
            {
                foreach (var b in node.Behaviors)
                {
                    if (b is not MeshFilter mf || mf.Mesh?.Vertices == null) continue;
                    var verts = mf.Mesh.Vertices;
                    for (int i = 0; i < verts.Length; i++)
                    {
                        var v = verts[i];
                        any = true;
                        if (v.X < minX) minX = v.X;
                        if (v.X > maxX) maxX = v.X;
                        if (v.Y < minY) minY = v.Y;
                        if (v.Y > maxY) maxY = v.Y;
                        if (v.Z < minZ) minZ = v.Z;
                        if (v.Z > maxZ) maxZ = v.Z;
                    }
                }
            }
            foreach (var c in node.Children)
                Acc(c);
        }
        Acc(root);
        if (!any) return;

        float ex = maxX - minX, ey = maxY - minY, ez = maxZ - minZ;
        // Already sitting on XZ (Y is height, even if squat) - but not if Z is clearly the trunk.
        if (ey <= ez && ey <= ex && ez < MathF.Max(ex, ey) * 1.12f)
            return;
        // Paper-thin XY cards: already Y-up billboards (Z is thickness).
        float footprint = MathF.Max(ex, ey);
        if (ez < footprint * 0.18f)
            return;
        // Height along Z (Megascans / Unity Z-up) - same Rx(-90) as the Unity prefab.
        if (ez >= ey && ez >= ex)
            RotateImportedVertsAroundX(root, -MathF.PI * 0.5f);
    }

    static void RotateImportedVertsAroundX(GameObject root, float radians)
    {
        var rot = SN.Matrix4x4.CreateRotationX(radians);
        SN.Matrix4x4.Invert(rot, out var invRot);
        var nRot = SN.Matrix4x4.Transpose(invRot);
        void Rot(GameObject node)
        {
            foreach (var b in node.Behaviors)
            {
                if (b is not MeshFilter mf || mf.Mesh?.Vertices == null) continue;
                var verts = mf.Mesh.Vertices;
                var norms = mf.Mesh.Normals;
                for (int i = 0; i < verts.Length; i++)
                    verts[i] = SN.Vector3.Transform(verts[i], rot);
                if (norms != null)
                {
                    for (int i = 0; i < norms.Length; i++)
                    {
                        var n = SN.Vector3.TransformNormal(norms[i], nRot);
                        norms[i] = n.LengthSquared() > 1e-12f ? SN.Vector3.Normalize(n) : SN.Vector3.UnitY;
                    }
                }
            }
            foreach (var c in node.Children)
                Rot(c);
        }
        Rot(root);
    }

    static void RotateImportedVertsAroundZ(GameObject root, float radians)
    {
        var rot = SN.Matrix4x4.CreateRotationZ(radians);
        SN.Matrix4x4.Invert(rot, out var invRot);
        var nRot = SN.Matrix4x4.Transpose(invRot);
        void Rot(GameObject node)
        {
            foreach (var b in node.Behaviors)
            {
                if (b is not MeshFilter mf || mf.Mesh?.Vertices == null) continue;
                var verts = mf.Mesh.Vertices;
                var norms = mf.Mesh.Normals;
                for (int i = 0; i < verts.Length; i++)
                    verts[i] = SN.Vector3.Transform(verts[i], rot);
                if (norms != null)
                {
                    for (int i = 0; i < norms.Length; i++)
                    {
                        var n = SN.Vector3.TransformNormal(norms[i], nRot);
                        norms[i] = n.LengthSquared() > 1e-12f ? SN.Vector3.Normalize(n) : SN.Vector3.UnitY;
                    }
                }
            }
            foreach (var c in node.Children)
                Rot(c);
        }
        Rot(root);
    }

    /// <summary>
    /// Planet spawn assumes baked local +Y is the trunk. Unity/Megascans FBX is often Z-up
    /// (sometimes X-up). Pick the single 90 deg rotation that makes the AABB tallest in Y.
    /// </summary>
    static void ReorientImportedTreeMeshesToYUp(GameObject root, bool forceZUpToYUp = false)
    {
        _ = forceZUpToYUp;
        if (!TryMeasureImportedAabb(root, out float ex, out float ey, out float ez))
            return;

        // Already standing: Y is the unique longest axis.
        if (ey >= ex && ey >= ez)
            return;

        // Z-up (Unity vegetation): Rx(-90) maps +Z -> +Y.
        if (ez >= ex && ez > ey)
        {
            RotateImportedVertsAroundX(root, -MathF.PI * 0.5f);
            return;
        }

        // X-up: Rz(+90) maps +X -> +Y.
        if (ex > ey && ex > ez)
            RotateImportedVertsAroundZ(root, MathF.PI * 0.5f);
    }

    static bool TryMeasureImportedAabb(GameObject root, out float ex, out float ey, out float ez)
    {
        ex = ey = ez = 0f;
        float minX = float.MaxValue, maxX = float.MinValue;
        float minY = float.MaxValue, maxY = float.MinValue;
        float minZ = float.MaxValue, maxZ = float.MinValue;
        bool any = false;

        void Acc(GameObject node)
        {
            bool skip = !string.IsNullOrEmpty(node.Name) &&
                        node.Name.Contains("collider", StringComparison.OrdinalIgnoreCase);
            if (!skip)
            {
                foreach (var b in node.Behaviors)
                {
                    if (b is not MeshFilter mf || mf.Mesh?.Vertices == null) continue;
                    var verts = mf.Mesh.Vertices;
                    for (int i = 0; i < verts.Length; i++)
                    {
                        var v = verts[i];
                        any = true;
                        if (v.X < minX) minX = v.X;
                        if (v.X > maxX) maxX = v.X;
                        if (v.Y < minY) minY = v.Y;
                        if (v.Y > maxY) maxY = v.Y;
                        if (v.Z < minZ) minZ = v.Z;
                        if (v.Z > maxZ) maxZ = v.Z;
                    }
                }
            }
            foreach (var c in node.Children)
                Acc(c);
        }
        Acc(root);
        if (!any) return false;
        ex = maxX - minX;
        ey = maxY - minY;
        ez = maxZ - minZ;
        return true;
    }

    static void EnsurePlanetImportedTreeCrustLocal(GameObject root, bool forceGrassZUp = false, bool isGrass = false)
    {
        if (root == null) return;
        ClearImportedModelPathRecursive(root);
        BakeImportedTreeToModelSpace(root, forceGrassZUp, isGrass);
        CollapseImportedTreeToRoot(root);
    }

    static bool LooksLikeImportedGrassModel(string path) => VegetationProfileLibrary.IsGrassVegetationAsset(path);

    /// <summary>
    /// Merge imported FBX submeshes onto the spawn root with identity transforms so
    /// only the crust anchor moves the tree (no Assimp child translations in orbit).
    /// </summary>
    static void CollapseImportedTreeToRoot(GameObject root)
    {
        var parts = new List<(Mesh mesh, MeshRenderer? srcMr, string nodeName)>();

        void Collect(GameObject node)
        {
            bool skip = !string.IsNullOrEmpty(node.Name) &&
                        node.Name.Contains("collider", StringComparison.OrdinalIgnoreCase);
            if (!skip)
            {
                MeshFilter? mf = null;
                MeshRenderer? mr = null;
                foreach (var b in node.Behaviors)
                {
                    if (b is MeshFilter f) mf = f;
                    else if (b is MeshRenderer r) mr = r;
                }
                if (mf?.Mesh != null)
                {
                    string nodeName = !string.IsNullOrEmpty(mf.SourceNodeName) ? mf.SourceNodeName : node.Name;
                    parts.Add((mf.Mesh, mr, nodeName));
                }
            }

            var ch = node.Children;
            for (int i = 0; i < ch.Count; i++)
                Collect(ch[i]);
        }
        Collect(root);

        while (root.Children.Count > 0)
            root.Children[0].RemoveFromParent();

        var remove = new List<Behavior>();
        foreach (var b in root.Behaviors)
        {
            if (b is MeshFilter or MeshRenderer)
                remove.Add(b);
        }
        for (int i = 0; i < remove.Count; i++)
            root.RemoveBehavior(remove[i]);

        for (int i = 0; i < parts.Count; i++)
        {
            var (mesh, srcMr, nodeName) = parts[i];
            var mf = new MeshFilter { Mesh = mesh, ModelPath = "", SourceNodeName = nodeName ?? "" };
            var mr = new MeshRenderer { DoubleSided = srcMr?.DoubleSided ?? true };
            if (srcMr?.Material != null)
                mr.Material = srcMr.Material;
            if (srcMr != null)
            {
                for (int p = 0; p < srcMr.MaterialPaths.Count; p++)
                    mr.MaterialPaths.Add(srcMr.MaterialPaths[p]);
            }
            root.AddBehavior(mf);
            root.AddBehavior(mr);
        }

        root.Transform.Position = new Vector3(0, 0, 0);
        root.Transform.Rotation = new Vector3(0, 0, 0);
        root.Transform.Scale = new Vector3(1, 1, 1);
    }

    static void ClearImportedModelPathRecursive(GameObject node)
    {
        foreach (var b in node.Behaviors)
        {
            if (b is MeshFilter mf)
                mf.ModelPath = "";
        }
        foreach (var c in node.Children)
            ClearImportedModelPathRecursive(c);
    }

    static T? FindFirstComponent<T>(GameObject go) where T : Behavior
    {
        foreach (var b in go.Behaviors)
            if (b is T t) return t;
        foreach (var c in go.Children)
        {
            var t = FindFirstComponent<T>(c);
            if (t != null) return t;
        }
        return null;
    }

    /// <summary>
    /// Estimates terrain normal in <strong>world space</strong> from height samples (planet-local directions, same as meshes).
    /// </summary>
    static SN.Vector3 SamplePlanetSurfaceNormal(PlanetTerrain planet, SN.Matrix4x4 planetWorld, SN.Vector3 dir)
    {
        if (dir.LengthSquared() < 1e-8f)
            return LocalDirectionToWorld(planetWorld, SN.Vector3.UnitY);
        dir = SN.Vector3.Normalize(dir);

        var t = SN.Vector3.Cross(MathF.Abs(dir.Y) > 0.95f ? SN.Vector3.UnitX : SN.Vector3.UnitY, dir);
        if (t.LengthSquared() < 1e-8f)
            t = SN.Vector3.UnitX;
        t = SN.Vector3.Normalize(t);
        var b = SN.Vector3.Normalize(SN.Vector3.Cross(dir, t));

        const float eps = 0.0018f;
        var dirT = SN.Vector3.Normalize(dir + t * eps);
        var dirB = SN.Vector3.Normalize(dir + b * eps);

        var p0 = planet.SampleVegetationAnchorLocal(dir);
        var pT = planet.SampleVegetationAnchorLocal(dirT);
        var pB = planet.SampleVegetationAnchorLocal(dirB);

        var p0w = SN.Vector3.Transform(p0, planetWorld);
        var pTw = SN.Vector3.Transform(pT, planetWorld);
        var pBw = SN.Vector3.Transform(pB, planetWorld);

        var n = SN.Vector3.Cross(pTw - p0w, pBw - p0w);
        if (n.LengthSquared() < 1e-8f)
            return LocalDirectionToWorld(planetWorld, dir);
        n = SN.Vector3.Normalize(n);
        var center = new SN.Vector3(planetWorld.M41, planetWorld.M42, planetWorld.M43);
        var outward = SafeNormalize(p0w - center, n);
        if (SN.Vector3.Dot(n, outward) < 0f)
            n = -n;
        return n;
    }

    static SN.Vector3 BlendRadialWithSurfaceNormal(SN.Vector3 radialDir, SN.Vector3 surfaceNormal, float t)
    {
        radialDir = SafeNormalize(radialDir, SN.Vector3.UnitY);
        surfaceNormal = SafeNormalize(surfaceNormal, radialDir);
        if (SN.Vector3.Dot(surfaceNormal, radialDir) < 0f)
            surfaceNormal = -surfaceNormal;
        var blended = SN.Vector3.Lerp(radialDir, surfaceNormal, Math.Clamp(t, 0f, 1f));
        return SafeNormalize(blended, radialDir);
    }

    /// <summary>
    /// Tree trunk "up" in world space: follows slope on gentle ground, falls back toward radial on cliffs where
    /// <c>radial vs sampled normal</c> would otherwise produce a nearly horizontal blend.
    /// </summary>
    SN.Vector3 ResolvePlanetTreeWorldUp(SN.Vector3 radialW, SN.Vector3 surfNW)
    {
        radialW = SafeNormalize(radialW, SN.Vector3.UnitY);
        surfNW = SafeNormalize(surfNW, radialW);
        if (SN.Vector3.Dot(surfNW, radialW) < 0f)
            surfNW = -surfNW;

        float align = Math.Clamp(SN.Vector3.Dot(radialW, surfNW), 0f, 1f);
        // Squared: steep faces (low align) stay mostly radial; flat areas keep full blend strength.
        float slopeFollow = align * align;
        float t = Math.Clamp(TreeSurfaceNormalBlend, 0f, 1f) * slopeFollow;
        var blended = BlendRadialWithSurfaceNormal(radialW, surfNW, t);

        float maxTilt = Math.Clamp(TreeMaxTiltFromRadialDegrees, 4f, 62f);
        var up = ClampUpToMaxTiltFromRadial(radialW, blended, maxTilt);
        // Never grow into the rock: trunk "up" must stay in the same hemisphere as planet outward.
        if (SN.Vector3.Dot(up, radialW) < 0f)
            up = -up;
        return up;
    }

    /// <summary>
    /// Wide grass tufts must sit on the slope. Trees stay radial on cliffs; grass follows the
    /// sampled normal more as the slope steepens so clumps don't hover off the face.
    /// </summary>
    SN.Vector3 ResolvePlanetGrassWorldUp(SN.Vector3 radialW, SN.Vector3 surfNW)
    {
        radialW = SafeNormalize(radialW, SN.Vector3.UnitY);
        surfNW = SafeNormalize(surfNW, radialW);
        if (SN.Vector3.Dot(surfNW, radialW) < 0f)
            surfNW = -surfNW;

        float align = Math.Clamp(SN.Vector3.Dot(radialW, surfNW), 0f, 1f);
        // Follow the hillside, not planet radial - radial-up looks "standing vertical"
        // on coastal slopes and leaves the downhill side hovering.
        float t = Math.Clamp(0.88f + (1f - align) * 0.12f, 0.82f, 1f);
        var blended = BlendRadialWithSurfaceNormal(radialW, surfNW, t);
        var up = ClampUpToMaxTiltFromRadial(radialW, blended, 88f);
        if (SN.Vector3.Dot(up, radialW) < 0f)
            up = -up;
        return up;
    }

    static SN.Vector3 SlerpUnitVectors(SN.Vector3 a, SN.Vector3 b, float t)
    {
        a = SN.Vector3.Normalize(a);
        b = SN.Vector3.Normalize(b);
        t = Math.Clamp(t, 0f, 1f);
        float dot = Math.Clamp(SN.Vector3.Dot(a, b), -1f, 1f);
        float omega = MathF.Acos(dot);
        if (omega < 1e-4f || float.IsNaN(omega))
            return SafeNormalize(SN.Vector3.Lerp(a, b, t), a);
        float so = MathF.Sin(omega);
        float s0 = MathF.Sin((1f - t) * omega) / so;
        float s1 = MathF.Sin(t * omega) / so;
        return SafeNormalize(a * s0 + b * s1, a);
    }

    /// <summary>Constrains <paramref name="up"/> so its angle from <paramref name="radial"/> is at most <paramref name="maxTiltDeg"/>.</summary>
    static SN.Vector3 ClampUpToMaxTiltFromRadial(SN.Vector3 radial, SN.Vector3 up, float maxTiltDeg)
    {
        radial = SN.Vector3.Normalize(radial);
        up = SN.Vector3.Normalize(up);
        float d = Math.Clamp(SN.Vector3.Dot(up, radial), -1f, 1f);
        float ang = MathF.Acos(d);
        float maxR = maxTiltDeg * (MathF.PI / 180f);
        if (ang <= maxR || float.IsNaN(ang))
            return up;
        float u = maxR / ang;
        return SlerpUnitVectors(radial, up, u);
    }

    /// <summary>
    /// Orients local +Y along planet trunk-up using <see cref="TransformUtil.AlignLocalUp"/> - the same
    /// explicit rotation matrix path used by the player capsule on planets (stable on slopes, no Euler drift).
    /// </summary>
    static void SetSurfaceAlignedRotation(GameObject go, SN.Vector3 trunkUpWorld, float yawDeg)
    {
        var forwardHint = BuildTreeForwardHint(trunkUpWorld, yawDeg);
        SN.Vector3 up = trunkUpWorld;
        SN.Vector3 fwd = forwardHint;
        if (go.Parent != null)
        {
            var pw = SceneGraphUtil.AccumulateWorld(go.Parent);
            if (SN.Matrix4x4.Invert(pw, out var invPw))
            {
                up = SN.Vector3.TransformNormal(trunkUpWorld, invPw);
                fwd = SN.Vector3.TransformNormal(forwardHint, invPw);
            }
        }
        TransformUtil.AlignLocalUp(go.Transform, up, fwd);
    }

    static SN.Vector3 BuildTreeForwardHint(SN.Vector3 trunkUpWorld, float yawDeg)
    {
        var worldUp = SafeNormalize(trunkUpWorld, SN.Vector3.UnitY);
        var refAxis = ReferenceAxisLeastAligned(worldUp);
        var side = SN.Vector3.Cross(refAxis, worldUp);
        if (side.LengthSquared() < 1e-8f)
        {
            refAxis = MathF.Abs(refAxis.X) > 0.5f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
            side = SN.Vector3.Cross(refAxis, worldUp);
        }
        side = SN.Vector3.Normalize(side);
        var baseFwd = SN.Vector3.Normalize(SN.Vector3.Cross(worldUp, side));
        float yawRad = yawDeg * (MathF.PI / 180f);
        return SN.Vector3.Normalize(side * MathF.Cos(yawRad) + baseFwd * MathF.Sin(yawRad));
    }

    /// <summary>
    /// Legacy euler helper - prefer <see cref="SetSurfaceAlignedRotation"/>.
    /// </summary>
    static Vector3 SurfaceAlignedRotation(GameObject go, SN.Vector3 trunkUpWorld, float yawDeg)
    {
        var colBasis = BuildTreeAlignMatrixColumnBasis(trunkUpWorld, yawDeg);
        var mRow = SN.Matrix4x4.Transpose(colBasis);

        if (go.Parent == null)
            return TransformUtil.EulerDegreesFromRotationMatrix3x3(mRow);

        var pw = SceneGraphUtil.AccumulateWorld(go.Parent);
        var invParentRot = InvertRotation3x3(ExtractRotation3x3(pw));
        var localCombined = mRow * invParentRot;
        var rotOnly = OrthonormalizeRotationPart(localCombined);
        return TransformUtil.EulerDegreesFromRotationMatrix3x3(rotOnly);
    }

    /// <summary>Right-handed column basis: local +X, +Y (trunk up), +Z as world axes (column-vector math).</summary>
    static SN.Matrix4x4 BuildTreeAlignMatrixColumnBasis(SN.Vector3 trunkUpWorld, float yawDeg)
    {
        var worldUp = SafeNormalize(trunkUpWorld, SN.Vector3.UnitY);
        var refAxis = ReferenceAxisLeastAligned(worldUp);
        var side = SN.Vector3.Cross(refAxis, worldUp);
        if (side.LengthSquared() < 1e-8f)
        {
            refAxis = MathF.Abs(refAxis.X) > 0.5f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
            side = SN.Vector3.Cross(refAxis, worldUp);
        }
        side = SN.Vector3.Normalize(side);
        var fwd = SN.Vector3.Normalize(SN.Vector3.Cross(worldUp, side));
        float yawRad = yawDeg * (MathF.PI / 180f);
        float cy = MathF.Cos(yawRad), sy = MathF.Sin(yawRad);
        var xAxis = side * cy + fwd * sy;
        var zAxis = SN.Vector3.Normalize(SN.Vector3.Cross(xAxis, worldUp));

        return new SN.Matrix4x4(
            xAxis.X, worldUp.X, zAxis.X, 0f,
            xAxis.Y, worldUp.Y, zAxis.Y, 0f,
            xAxis.Z, worldUp.Z, zAxis.Z, 0f,
            0f, 0f, 0f, 1f);
    }

    static SN.Vector3 ReferenceAxisLeastAligned(SN.Vector3 v)
    {
        v = SN.Vector3.Normalize(v);
        float ax = MathF.Abs(v.X), ay = MathF.Abs(v.Y), az = MathF.Abs(v.Z);
        if (ax <= ay && ax <= az) return SN.Vector3.UnitX;
        if (ay <= az) return SN.Vector3.UnitY;
        return SN.Vector3.UnitZ;
    }

    static SN.Matrix4x4 ExtractRotation3x3(SN.Matrix4x4 world)
    {
        var c0 = new SN.Vector3(world.M11, world.M21, world.M31);
        var c1 = new SN.Vector3(world.M12, world.M22, world.M32);
        var c2 = new SN.Vector3(world.M13, world.M23, world.M33);
        float l0 = c0.Length();
        float l1 = c1.Length();
        float l2 = c2.Length();
        if (l0 > 1e-6f) c0 /= l0;
        if (l1 > 1e-6f) c1 /= l1;
        if (l2 > 1e-6f) c2 /= l2;
        return OrthonormalizeRotationPart(new SN.Matrix4x4(
            c0.X, c1.X, c2.X, 0f,
            c0.Y, c1.Y, c2.Y, 0f,
            c0.Z, c1.Z, c2.Z, 0f,
            0f, 0f, 0f, 1f));
    }

    static SN.Matrix4x4 InvertRotation3x3(SN.Matrix4x4 rotation)
        => SN.Matrix4x4.Transpose(OrthonormalizeRotationPart(rotation));

    static SN.Vector3 RadialDirFromLocalPosition(SN.Vector3 localPos)
        => SafeNormalize(localPos, SN.Vector3.UnitY);

    static float SpawnYawFromLeaf(QuadNode leaf, int seedOffset)
        => Random01(HashLeaf(leaf, 53 + seedOffset)) * 360f;

    static SN.Matrix4x4 OrthonormalizeRotationPart(in SN.Matrix4x4 m)
    {
        var c0 = new SN.Vector3(m.M11, m.M21, m.M31);
        var c1 = new SN.Vector3(m.M12, m.M22, m.M32);
        var c2 = new SN.Vector3(m.M13, m.M23, m.M33);
        if (c0.LengthSquared() < 1e-10f)
            return SN.Matrix4x4.Identity;
        c0 = SN.Vector3.Normalize(c0);
        c1 -= c0 * SN.Vector3.Dot(c1, c0);
        if (c1.LengthSquared() < 1e-10f)
            c1 = SN.Vector3.Normalize(SN.Vector3.Cross(SN.Vector3.UnitY, c0));
        else
            c1 = SN.Vector3.Normalize(c1);
        c2 = SN.Vector3.Normalize(SN.Vector3.Cross(c0, c1));
        return new SN.Matrix4x4(
            c0.X, c1.X, c2.X, 0f,
            c0.Y, c1.Y, c2.Y, 0f,
            c0.Z, c1.Z, c2.Z, 0f,
            0f, 0f, 0f, 1f);
    }

    static SN.Vector3 SafeNormalize(SN.Vector3 v, SN.Vector3 fallback)
    {
        float lsq = v.LengthSquared();
        if (lsq < 1e-8f) return fallback;
        return v / MathF.Sqrt(lsq);
    }

    BiomeDefinition ResolveLandVegetationBiome(BiomeDefinition sampled, SN.Vector3 dir)
    {
        if (_terrain?.Config == null) return sampled;
        if (!ShouldSpawnVegetationAt(dir))
            return sampled;

        // Strictly preserve the biome's authored VegetationDensity and TreeDensity (never inflate 0 -> 1 or 2).
        if (UseUniversalLandVegetation && !string.IsNullOrWhiteSpace(UniversalVegetationProfileId))
        {
            return new BiomeDefinition
            {
                Name = sampled.Name,
                BiomeIndex = sampled.BiomeIndex,
                VegetationDensity = Math.Max(0f, sampled.VegetationDensity),
                TreeDensity = Math.Max(0f, sampled.TreeDensity),
                BushDensity = Math.Max(0f, sampled.BushDensity),
                VegetationProfileId = UniversalVegetationProfileId,
                GrassMinScale = sampled.GrassMinScale,
                GrassMaxScale = sampled.GrassMaxScale,
                TreeMinScale = sampled.TreeMinScale,
                TreeMaxScale = sampled.TreeMaxScale,
            };
        }

        return sampled;
    }

    bool IsWaterPlanet()
    {
        if (_terrain == null || !_terrain.EnableWater || _terrain.Config == null)
            return false;
        return _terrain.SeaLevelFraction >= Math.Clamp(WaterPlanetSeaLevelFraction, 0.5f, 0.995f);
    }

    bool ShouldSpawnVegetationAt(SN.Vector3 dir)
    {
        if (_terrain?.Config == null) return true;
        if (_terrain.Config.LandmarkPois is { Length: > 0 }
            && PlanetSurfaceUtility.SampleLandmarkFootprint(_terrain.Config, dir) > 0.2f)
            return false;
        if (!_terrain.EnableWater) return true;
        return IsDryLandForVegetation(dir);
    }

    bool IsDryLandForVegetation(SN.Vector3 dir)
    {
        if (_terrain?.Config == null) return true;
        if (!_terrain.EnableWater) return true;
        dir = SafeNormalize(dir, SN.Vector3.UnitY);

        float crust = _terrain.WorldToLocalLength(_terrain.SampleHeightfieldRadius(dir));
        if (crust < 1e-3f)
            crust = _terrain.SampleVegetationAnchorLocal(dir).Length();

        var water = _terrain.SampleWaterSurface(dir);
        const float shorePad = 0.20f;
        // Trust the water mask for coasts. A global ocean-fill sphere clips dry hillside
        // benches that sit slightly below fill radius but above the actual shoreline.
        if (water.Mask >= 0.18f && water.Kind != PlanetWaterKind.Lava && crust < water.Radius - shorePad)
            return false;

        if (PlanetSurfaceUtility.SampleVolcanoRockMask(_terrain.Config, dir) > 0.15f
            || PlanetSurfaceUtility.SampleMagmaBowl(_terrain.Config, dir) > 0.05f)
            return false;

        if (_terrain.Config.LavaRivers is { Length: > 0 }
            && PlanetSurfaceUtility.SampleLavaRiverMask(_terrain.Config, dir, _terrain.BiomeMap) > 0.12f)
            return false;

        return IsAboveSea(dir);
    }

    bool LeafHasAnyDryLand(QuadNode leaf)
    {
        for (int i = 0; i < 9; i++)
        {
            if (ShouldSpawnVegetationAt(OffsetPatchDirection(leaf, i, 9)))
                return true;
        }
        return false;
    }

    void PopulateStoredPlacementsFromGrid()
    {
        if (_terrain?.Config == null) return;
        if (_vegProfiles.Count == 0)
            _vegProfiles = VegetationProfileLibrary.LoadAll();

        int cells = ResolveVegetationCellsPerFaceEdge();
        s_vegetationCellsPerFaceEdge = cells;
        int grassPerCell = Math.Max(6, MaxGrassClumpsPerLeaf);
        int treePerCell = Math.Max(1, MaxTreesPerLeaf / 2);
        int cap = Math.Max(256, MaxStoredPlacements);

        for (int face = 0; face < 6; face++)
        {
            for (int iu = 0; iu < cells; iu++)
            {
                for (int iv = 0; iv < cells; iv++)
                {
                    if (_assetPlacements.Count >= cap)
                        return;

                    var dir = StableCellCenterDirection(face, iu, iv);
                    int salt = face * 73856093 ^ iu * 19349663 ^ iv * 83492791;
                    if (!ShouldSpawnVegetationAt(dir))
                    {
                        dir = JitterCellDirection(face, iu, iv, cells, salt + 11);
                        if (!ShouldSpawnVegetationAt(dir))
                            continue;
                    }

                    var biome = SampleBiomeAtDir(dir) ?? _terrain.OceanBiome;
                    if (biome.SpawnWater)
                        continue;
                    biome = ResolveLandVegetationBiome(biome, dir);
                    var profile = ResolveVegetationProfile(biome);
                    bool hasGrass = profile?.GrassItems?.Any(it => it != null && it.Weight > 0f) == true;
                    bool hasTrees = GetUsableTreeItems(profile).Count > 0;
                    if (!hasGrass && !hasTrees)
                        continue;

                    int cellGrass = biome.VegetationDensity <= 0.001f
                        ? 0
                        : Math.Clamp((int)MathF.Round(grassPerCell * Math.Clamp(biome.VegetationDensity, 0f, 1f)), 0, grassPerCell);
                    int cellTrees = biome.TreeDensity <= 0.001f
                        ? 0
                        : Math.Clamp((int)MathF.Round(treePerCell * Math.Clamp(biome.TreeDensity, 0f, 1f)), 0, treePerCell);

                    if (hasGrass && cellGrass > 0)
                    {
                        for (int g = 0; g < cellGrass && _assetPlacements.Count < cap; g++)
                        {
                            var placeDir = JitterCellDirection(face, iu, iv, cells, salt + 97 + g * 19);
                            var p = BuildPlacementAtDirection(placeDir, biome, isGrass: true, salt + g * 19, profile);
                            if (p == null) continue;
                            _assetPlacements.Add(p);
                            RegisterAssetPlacementAt(_assetPlacements.Count - 1);
                        }
                    }

                    if (hasTrees && cellTrees > 0 && ShouldSpawnVegetationAt(dir) && PassesGrowthAndPatchiness(biome, dir, isTree: true))
                    {
                        for (int t = 0; t < cellTrees && _assetPlacements.Count < cap; t++)
                        {
                            var placeDir = JitterCellDirection(face, iu, iv, cells, salt + 221 + t * 31);
                            var p = BuildPlacementAtDirection(placeDir, biome, isGrass: false, salt + 40 + t * 31, profile);
                            if (p == null || !PlacementHasUsableTreeAsset(p, _assetPlacements.Count))
                                continue;
                            _assetPlacements.Add(p);
                            RegisterAssetPlacementAt(_assetPlacements.Count - 1);
                        }
                    }
                }
            }
        }
    }

    SN.Vector3 JitterCellDirection(int face, int iu, int iv, int cells, int salt)
    {
        float u = (iu + 0.15f + Random01(salt + 3) * 0.7f) / cells;
        float v = (iv + 0.15f + Random01(salt + 9) * 0.7f) / cells;
        return CubeSphereMath.FaceUVToDirection(face, Math.Clamp(u, 0f, 1f), Math.Clamp(v, 0f, 1f));
    }

    BiomeDefinition? SampleBiomeAtDir(SN.Vector3 dir)
    {
        dir = SafeNormalize(dir, SN.Vector3.UnitY);
        float height = 0f;
        if (_terrain!.Config != null)
        {
            float r = _terrain.WorldToLocalLength(_terrain.SampleHeightfieldRadius(dir));
            height = r - _terrain.Config.Radius;
        }
        float alt = _terrain.Map?.NormalizeAltitude(height) ?? -1f;
        return _terrain.Map?.GetDominantBiome(dir, alt);
    }

    PlanetVegetationPlacement? BuildPlacementAtDirection(
        SN.Vector3 dir,
        BiomeDefinition biome,
        bool isGrass,
        int seedOffset,
        VegetationProfile? profile)
    {
        dir = SafeNormalize(dir, SN.Vector3.UnitY);
        if (!ShouldSpawnVegetationAt(dir))
            return null;
        if (!PassesGrowthAndPatchiness(biome, dir, isTree: !isGrass) && isGrass)
        {
            // Grass still belongs on dry land even if patch noise would thin it.
        }
        else if (!isGrass && !PassesGrowthAndPatchiness(biome, dir, isTree: true))
            return null;

        float yawDeg = Random01(seedOffset * 53) * 360f;
        var item = ChooseItem(profile, isGrass, seedOffset * 197);
        string prefabPath = item?.PrefabPath ?? "";
        string modelPath = "";
        string texturePath = "";
        if (item != null && !string.IsNullOrWhiteSpace(item.ModelPath))
        {
            if (IsPrefabPath(item.ModelPath) && string.IsNullOrWhiteSpace(prefabPath))
                prefabPath = item.ModelPath;
            else if (isGrass && IsImageAssetPath(item.ModelPath))
                texturePath = item.ModelPath;
            else if (isGrass && !IsSupportedModelPath(item.ModelPath) && !IsPrefabPath(item.ModelPath))
                modelPath = DefaultPlanetGrassModelPath;
            else
                modelPath = item.ModelPath;
        }
        if (isGrass && string.IsNullOrWhiteSpace(texturePath) && string.IsNullOrWhiteSpace(modelPath))
            texturePath = DefaultPlanetGrassTexturePath;

        float minScale = isGrass ? biome.GrassMinScale : biome.TreeMinScale;
        float maxScale = isGrass ? biome.GrassMaxScale : biome.TreeMaxScale;
        if (item != null)
        {
            minScale *= item.MinScale;
            maxScale *= item.MaxScale;
        }
        if (maxScale < minScale) (maxScale, minScale) = (minScale, maxScale);
        float scale = minScale + (maxScale - minScale) * Random01(seedOffset * 97);

        return new PlanetVegetationPlacement
        {
            IsGrass = isGrass,
            BiomeName = biome.Name ?? "",
            PrefabPath = PlanetAssetIO.NormalizeAssetReference(prefabPath),
            ModelPath = PlanetAssetIO.NormalizeAssetReference(modelPath),
            TexturePath = PlanetAssetIO.NormalizeAssetReference(texturePath),
            DirX = dir.X,
            DirY = dir.Y,
            DirZ = dir.Z,
            Scale = Math.Max(0.01f, scale),
            YawDeg = yawDeg
        };
    }

    void PruneSubmergedAssetPlacements()
    {
        if (_prunedWetPlacements || _terrain?.Config == null || _assetPlacements.Count == 0)
            return;
        // Walking 50k water samples at play start freezes the game.
        if (_assetPlacements.Count > 4000)
        {
            _prunedWetPlacements = true;
            return;
        }
        if (_terrain.Map == null && _terrain.EnableWater)
            return;
        _prunedWetPlacements = true;
        int kept = 0;
        for (int i = 0; i < _assetPlacements.Count; i++)
        {
            var p = _assetPlacements[i];
            var dir = SafeNormalize(new SN.Vector3(p.DirX, p.DirY, p.DirZ), SN.Vector3.UnitY);
            if (!ShouldSpawnVegetationAt(dir))
                continue;
            if (kept != i)
                _assetPlacements[kept] = p;
            kept++;
        }
        if (kept == _assetPlacements.Count)
        {
            RebuildAssetPlacementAccel();
            return;
        }
        if (kept < _assetPlacements.Count)
            _assetPlacements.RemoveRange(kept, _assetPlacements.Count - kept);
        ClearLocalCarpetTrees();
        ClearCarpetBookkeeping();
        PlanetGpuGrass.ClearOwner(this);
        ClearAssetActive();
        RebuildAssetPlacementAccel();
    }

    /// <summary>
    /// Honors VegetationPatchiness (clustered noise threshold), growth temp/moisture,
    /// and for trees slope + altitude treeline reject.
    /// </summary>
    bool PassesGrowthAndPatchiness(BiomeDefinition biome, SN.Vector3 dir, bool isTree)
    {
        if (_terrain == null) return true;

        float patchiness = Math.Clamp(biome.VegetationPatchiness, 0f, 1f);
        // Grass should carpet dry land. Keep only a light scatter so fields stay ~90% covered.
        float threshold = isTree ? patchiness * 0.55f : patchiness * 0.08f;
        float n = PlanetLifeStreaming.PatchNoise01(dir, isTree ? 917 : 311);
        if (n < threshold)
            return false;

        if (_terrain.Map != null)
        {
            float temp = _terrain.Map.GetTemperature(dir);
            float moist = _terrain.Map.GetMoisture(dir);
            float tMin = Math.Min(biome.GrowthTemperatureMin, biome.GrowthTemperatureMax);
            float tMax = Math.Max(biome.GrowthTemperatureMin, biome.GrowthTemperatureMax);
            float mMin = Math.Min(biome.GrowthMoistureMin, biome.GrowthMoistureMax);
            float mMax = Math.Max(biome.GrowthMoistureMin, biome.GrowthMoistureMax);
            if (temp < tMin || temp > tMax) return false;
            if (moist < mMin || moist > mMax) return false;
        }

        if (!isTree) return true;

        var planetW = GetPlanetWorldMatrix();
        var radialW = LocalDirectionToWorld(planetW, dir);
        var surfN = SamplePlanetSurfaceNormal(_terrain, planetW, dir);
        float align = Math.Clamp(SN.Vector3.Dot(SafeNormalize(surfN, radialW), SafeNormalize(radialW, SN.Vector3.UnitY)), -1f, 1f);
        float slopeDeg = MathF.Acos(align) * (180f / MathF.PI);
        float minSlope = biome.TreeMinSlope;
        float maxSlope = biome.TreeMaxSlope > 0f ? biome.TreeMaxSlope : 35f;
        if (slopeDeg < minSlope || slopeDeg > maxSlope)
            return false;

        float sea = _terrain.Config?.SeaLevel ?? 0.35f;
        float surf = _terrain.WorldToLocalLength(_terrain.SampleHeightfieldRadius(SafeNormalize(dir, SN.Vector3.UnitY)));
        float amp = MathF.Max(1f, _terrain.Config?.Biomes?.Length > 0
            ? MathF.Max(1f, biome.HeightAmplitude)
            : 50f);
        float alt01 = Math.Clamp((surf - sea) / amp, 0f, 1f);
        float minAlt = biome.TreeMinAltitude;
        float maxAlt = biome.TreeMaxAltitude > 0f ? biome.TreeMaxAltitude : 0.85f;
        if (alt01 < minAlt || alt01 > maxAlt)
            return false;

        return true;
    }

    bool IsAboveSea(SN.Vector3 dir)
    {
        if (_terrain?.Config == null) return true;
        float sea = _terrain.Config.SeaLevel;
        var n = SafeNormalize(dir, SN.Vector3.UnitY);
        float surf = _terrain.WorldToLocalLength(_terrain.SampleHeightfieldRadius(n));
        return surf >= sea + 0.12f;
    }

    BiomeDefinition? SampleLeafBiome(QuadNode leaf, int seedOffset)
    {
        float u = Random01(HashLeaf(leaf, 101 + seedOffset));
        float v = Random01(HashLeaf(leaf, 131 + seedOffset));
        var dir = CubeSphereMath.FaceUVToDirection(leaf.Face, u, v);
        float height = 0f;
        if (_terrain!.Config != null)
        {
            float r = _terrain.WorldToLocalLength(_terrain.SampleHeightfieldRadius(dir));
            height = r - _terrain.Config.Radius;
        }
        float alt = _terrain.Map?.NormalizeAltitude(height) ?? -1f;
        return _terrain.Map?.GetDominantBiome(dir, alt);
    }

    VegetationProfile? ResolveVegetationProfile(BiomeDefinition biome)
    {
        if (_vegProfiles.Count == 0)
            _vegProfiles = VegetationProfileLibrary.LoadAll();
        if (UseUniversalLandVegetation
            && !string.IsNullOrWhiteSpace(UniversalVegetationProfileId)
            && _vegProfiles.TryGetValue(UniversalVegetationProfileId, out var universal))
            return universal;
        string id = string.IsNullOrWhiteSpace(biome.VegetationProfileId) ? "Default" : biome.VegetationProfileId;
        if (_vegProfiles.TryGetValue(id, out var p))
            return p;
        return _vegProfiles.TryGetValue("Default", out var def) ? def : null;
    }

    static float GetAverageDensityMultiplier(List<VegetationProfileItem>? items)
    {
        if (items == null || items.Count == 0) return 1f;
        float totalW = 0f;
        float weighted = 0f;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it == null) continue;
            float w = Math.Max(0f, it.Weight);
            totalW += w;
            weighted += w * Math.Clamp(it.DensityMultiplier, 0f, 3f);
        }
        if (totalW <= 1e-5f) return 1f;
        return weighted / totalW;
    }

    static VegetationProfileItem? ChooseItem(VegetationProfile? profile, bool isGrass, int seed)
    {
        var raw = isGrass ? profile?.GrassItems : profile?.TreeItems;
        if (raw == null || raw.Count == 0) return null;
        var items = raw;
        if (isGrass)
        {
            var models = new List<VegetationProfileItem>();
            for (int i = 0; i < raw.Count; i++)
            {
                var it = raw[i];
                if (it == null || it.Weight <= 0f) continue;
                if (IsUsableGrassModelItem(it))
                    models.Add(it);
            }
            if (models.Count == 0) return null;
            items = models;
        }
        else
        {
            var models = new List<VegetationProfileItem>();
            for (int i = 0; i < raw.Count; i++)
            {
                var it = raw[i];
                if (it == null || it.Weight <= 0f) continue;
                if (IsUsableTreeModelItem(it))
                    models.Add(it);
            }
            if (models.Count == 0) return null;
            items = models;
        }
        float total = 0f;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it == null) continue;
            total += Math.Max(0f, it.Weight) * Math.Clamp(it.DensityMultiplier, 0f, 3f);
        }
        if (total <= 1e-5f) return items[0];
        float r = Random01(seed) * total;
        float acc = 0f;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it == null) continue;
            acc += Math.Max(0f, it.Weight) * Math.Clamp(it.DensityMultiplier, 0f, 3f);
            if (r <= acc) return it;
        }
        return items[^1];
    }

    static bool IsUsableGrassModelItem(VegetationProfileItem it)
    {
        if (!string.IsNullOrWhiteSpace(it.PrefabPath) && IsPrefabPath(it.PrefabPath))
            return true;
        if (!string.IsNullOrWhiteSpace(it.ModelPath)
            && (IsSupportedModelPath(it.ModelPath) || IsPrefabPath(it.ModelPath) || IsImageAssetPath(it.ModelPath)))
            return true;
        return false;
    }

    static bool IsUsableTreeModelItem(VegetationProfileItem it)
    {
        if (!string.IsNullOrWhiteSpace(it.PrefabPath) && IsPrefabPath(it.PrefabPath))
            return true;
        if (!string.IsNullOrWhiteSpace(it.ModelPath) && IsSupportedModelPath(it.ModelPath))
            return true;
        return false;
    }

    static List<VegetationProfileItem> GetUsableTreeItems(VegetationProfile? profile)
    {
        var list = new List<VegetationProfileItem>(8);
        var raw = profile?.TreeItems;
        if (raw == null) return list;
        for (int i = 0; i < raw.Count; i++)
        {
            var it = raw[i];
            if (it != null && it.Weight > 0f && IsUsableTreeModelItem(it))
                list.Add(it);
        }
        return list;
    }

    static int HashPlacement(PlanetVegetationPlacement p, int index)
    {
        unchecked
        {
            int h = 17;
            h = h * 31 + index;
            h = h * 31 + (int)(p.DirX * 1000f);
            h = h * 31 + (int)(p.DirY * 1000f);
            h = h * 31 + (int)(p.DirZ * 1000f);
            return h;
        }
    }

    VegetationProfileItem? ResolveTreeItemForPlacement(PlanetVegetationPlacement p, int index)
    {
        var dir = SafeNormalize(new SN.Vector3(p.DirX, p.DirY, p.DirZ), SN.Vector3.UnitY);
        var biome = ResolveBiomeByName(p.BiomeName);
        if (biome != null)
            biome = ResolveLandVegetationBiome(biome, dir);
        else if (_terrain != null)
            biome = ResolveLandVegetationBiome(_terrain.OceanBiome, dir);
        var profile = biome != null ? ResolveVegetationProfile(biome) : null;
        return ChooseItem(profile, isGrass: false, HashPlacement(p, index));
    }

    void EnrichTreePlacementFromProfile(PlanetVegetationPlacement p, int index)
    {
        bool needsModel = string.IsNullOrWhiteSpace(p.ModelPath) || !IsSupportedModelPath(p.ModelPath);
        bool needsPrefab = string.IsNullOrWhiteSpace(p.PrefabPath) || !IsPrefabPath(p.PrefabPath);
        if (!needsModel && !needsPrefab)
            return;

        var item = ResolveTreeItemForPlacement(p, index);
        if (item == null)
            return;
        if (needsPrefab && !string.IsNullOrWhiteSpace(item.PrefabPath))
            p.PrefabPath = PlanetAssetIO.NormalizeAssetReference(item.PrefabPath);
        if (needsModel && IsSupportedModelPath(item.ModelPath))
            p.ModelPath = PlanetAssetIO.NormalizeAssetReference(item.ModelPath);
    }

    bool PlacementHasUsableTreeAsset(PlanetVegetationPlacement p, int index)
    {
        if (p == null || p.IsGrass)
            return false;
        // Pine FBX paths in the profile are often missing on disk. Still accept
        // the placement - spawn uses a procedural tree when import cannot run.
        if (!string.IsNullOrWhiteSpace(p.PrefabPath) && IsPrefabPath(p.PrefabPath))
            return true;
        if (!string.IsNullOrWhiteSpace(p.ModelPath) && IsSupportedModelPath(p.ModelPath))
            return true;
        return true;
    }

    string? ResolveTreeModelPathForPlacement(PlanetVegetationPlacement p, int index)
    {
        if (!string.IsNullOrWhiteSpace(p.ModelPath) && IsSupportedModelPath(p.ModelPath))
            return p.ModelPath;
        var item = ResolveTreeItemForPlacement(p, index);
        return item != null && IsSupportedModelPath(item.ModelPath) ? item.ModelPath : null;
    }

    static List<VegetationProfileItem> GetUsableGrassItems(VegetationProfile? profile)
    {
        var list = new List<VegetationProfileItem>(8);
        var raw = profile?.GrassItems;
        if (raw == null) return list;
        for (int i = 0; i < raw.Count; i++)
        {
            var it = raw[i];
            if (it != null && it.Weight > 0f && IsUsableGrassModelItem(it))
                list.Add(it);
        }
        return list;
    }

    static VegetationProfileItem? ChooseGrassItem(VegetationProfile? profile, int seed, int batchIndex)
    {
        var items = GetUsableGrassItems(profile);
        if (items.Count == 0)
            return ChooseItem(profile, isGrass: true, seed);
        if (batchIndex < items.Count)
            return items[batchIndex];
        return ChooseItem(profile, isGrass: true, seed);
    }

    static SN.Vector3 OffsetPatchDirection(QuadNode leaf, int index, int count)
    {
        float uMid = (leaf.U0 + leaf.U1) * 0.5f;
        float vMid = (leaf.V0 + leaf.V1) * 0.5f;
        if (count <= 1)
            return CubeSphereMath.FaceUVToDirection(leaf.Face, uMid, vMid);

        float uSpan = MathF.Abs(leaf.U1 - leaf.U0);
        float vSpan = MathF.Abs(leaf.V1 - leaf.V0);
        float fu = Random01(HashLeaf(leaf, 11 + index * 17)) - 0.5f;
        float fv = Random01(HashLeaf(leaf, 31 + index * 17)) - 0.5f;
        float u = Math.Clamp(uMid + fu * uSpan * 0.42f, 0f, 1f);
        float v = Math.Clamp(vMid + fv * vSpan * 0.42f, 0f, 1f);
        return CubeSphereMath.FaceUVToDirection(leaf.Face, u, v);
    }

    static string ResolveGrassModelPath(string? itemModelPath, VegetationProfile? profile)
    {
        if (IsSupportedModelPath(itemModelPath))
            return itemModelPath!;
        if (profile != null && IsSupportedModelPath(profile.GrassModelPath))
            return profile.GrassModelPath;
        return DefaultPlanetGrassModelPath;
    }

    /// <summary>
    /// Model path to store in <see cref="PlanetVegetationPlacement"/> / <see cref="Entry"/>.
    /// Imported trees attach <see cref="MeshFilter"/> (with <see cref="MeshFilter.ModelPath"/>) on children
    /// (e.g. FBX sub-meshes), so root-only lookups miss the asset reference.
    /// </summary>
    static string ResolveVegetationModelPathForAsset(GameObject? go, bool isGrass)
    {
        if (go == null) return "";
            var painter = go.Behaviors.OfType<VegetationPainter>().FirstOrDefault();
        if (isGrass && !string.IsNullOrWhiteSpace(painter?.CustomMeshPath))
                return painter.CustomMeshPath.Trim();

        var tree = go.Behaviors.OfType<Tree>().FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(tree?.ModelPath))
            return tree.ModelPath.Trim();

        foreach (var b in go.Behaviors)
        {
            if (b is MeshFilter mf && !string.IsNullOrWhiteSpace(mf.ModelPath))
                return mf.ModelPath.Trim();
        }

        foreach (var c in go.Children)
        {
            var path = FindDescendantMeshModelPathRecursive(c);
            if (!string.IsNullOrWhiteSpace(path))
                return path;
        }

        return "";
    }

    static string FindDescendantMeshModelPathRecursive(GameObject g)
    {
        foreach (var b in g.Behaviors)
        {
            if (b is MeshFilter mf && !string.IsNullOrWhiteSpace(mf.ModelPath))
                return mf.ModelPath.Trim();
        }

        foreach (var c in g.Children)
        {
            var path = FindDescendantMeshModelPathRecursive(c);
            if (!string.IsNullOrWhiteSpace(path))
                return path;
        }

        return "";
    }

    static string ResolveVegetationTexturePathForAsset(GameObject? go)
    {
        if (go == null) return "";
        var painter = go.Behaviors.OfType<VegetationPainter>().FirstOrDefault();
        return string.IsNullOrWhiteSpace(painter?.TexturePath) ? "" : painter.TexturePath.Trim();
    }

    static bool IsSupportedModelPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".fbx" or ".obj" or ".gltf" or ".glb" or ".dae" or ".3ds";
    }

    static bool IsPrefabPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return string.Equals(Path.GetExtension(path), ".prefab", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The camera the player sees through. Finding it is a walk over the whole scene,
    /// which ran every frame. The one found is kept until it is switched off, stops
    /// being the main camera, or half a second has passed.
    /// </summary>
    Camera? ResolvePlayCamera()
    {
        float now = Time.time;
        var cam = _playCam;
        if (cam != null
            && cam.Enabled
            && cam.gameObject != null
            && cam.IsMain == _playCamIsMain
            && now >= _playCamFoundAt
            && now - _playCamFoundAt < 0.5f)
            return cam;

        cam = SceneQuery.FindBehaviors<Camera>().FirstOrDefault(c => c.Enabled && c.IsMain)
           ?? SceneQuery.FindBehaviors<Camera>().FirstOrDefault(c => c.Enabled);
        _playCam = cam;
        _playCamIsMain = cam != null && cam.IsMain;
        _playCamFoundAt = now;
        return cam;
    }

    SN.Vector3 ResolveCameraPosition()
    {
        if (SceneService.PlayMode)
        {
            var playCam = ResolvePlayCamera();
            if (playCam != null && playCam.TryGetWorldLookRay(out var playOrigin, out _))
                return playOrigin;
        }

        if (_terrain != null && _terrain.LastCameraPosition.LengthSquared() > 1e-6f)
            return _terrain.LastCameraPosition;

        var cam = SceneQuery.FindBehaviors<Camera>().FirstOrDefault(c => c.Enabled && c.IsMain)
               ?? SceneQuery.FindBehaviors<Camera>().FirstOrDefault(c => c.Enabled);
        if (cam != null && cam.TryGetWorldLookRay(out var origin, out _))
            return origin;
        return GetWorldCenter();
    }

    SN.Vector3 GetWorldCenter()
    {
        if (_terrain?.gameObject == null) return SN.Vector3.Zero;
        var world = SceneGraphUtil.AccumulateWorld(_terrain.gameObject);
        return new SN.Vector3(world.M41, world.M42, world.M43);
    }

    SN.Matrix4x4 GetPlanetWorldMatrix()
    {
        if (_terrain?.gameObject == null) return SN.Matrix4x4.Identity;
        return SceneGraphUtil.AccumulateWorld(_terrain.gameObject);
    }

    void EnsureRuntimeRoot()
    {
        if (_terrain?.gameObject == null)
            return;

        if (_runtimeRoot != null && _runtimeRoot.Parent == _terrain.gameObject)
            return;

        _runtimeRoot = _terrain.gameObject.Children.FirstOrDefault(c =>
            c.Name == RuntimeRootName && c.HideInHierarchy);

        if (_runtimeRoot == null)
        {
            _runtimeRoot = new GameObject(RuntimeRootName)
            {
                HideInHierarchy = true,
                IsRuntimeGenerated = true
            };
            _terrain.gameObject.AddChild(_runtimeRoot);
        }
    }

    void AttachSpawnedInstance(GameObject go)
    {
        if (go == null || _terrain?.gameObject == null)
            return;

        go.IsRuntimeGenerated = true;
        EnsureRuntimeRoot();
        var parent = _runtimeRoot ?? _terrain.gameObject;
        if (go.Parent != parent)
        {
            go.RemoveFromParent();
            parent.AddChild(go);
        }

        if (HideInstancesInHierarchy)
            go.HideInHierarchy = true;
    }

    GameObject? SpawnLeafGrassBatch(
        QuadNode leaf,
        BiomeDefinition biome,
        int clumpCount,
        VegetationProfile? profile,
        int seedSalt,
        VegetationProfileItem? item = null,
        SN.Vector3? patchDirOverride = null,
        int maxBladesCap = 0)
    {
        if (_terrain == null || clumpCount <= 0)
            return null;

        var leafDir = patchDirOverride ?? CubeSphereMath.FaceUVToDirection(leaf.Face, (leaf.U0 + leaf.U1) * 0.5f, (leaf.V0 + leaf.V1) * 0.5f);
        float patchRadius = PlanetGrassPatchRadius();
        int maxBlades = maxBladesCap > 0
            ? maxBladesCap
            : (PlayPerfLimited ? 12 : 160);
        int bladeCount = Math.Clamp(clumpCount * Math.Max(4, GrassBladesPerPatch), 8, maxBlades);

        var go = new GameObject($"BiomeGrassBatch_{leaf.Face}_{leaf.LodLevel}_{seedSalt & 255}");
        AttachSpawnedInstance(go);

        item ??= ChooseItem(profile, isGrass: true, seedSalt);
        float grassMinScale = Math.Max(1.0f, biome.GrassMinScale);
        float grassMaxScale = Math.Max(grassMinScale, biome.GrassMaxScale);
        if (item != null)
        {
            grassMinScale *= Math.Max(1.0f, item.MinScale);
            grassMaxScale *= Math.Max(1.0f, item.MaxScale);
        }
        if (grassMaxScale < grassMinScale)
            (grassMaxScale, grassMinScale) = (grassMinScale, grassMaxScale);

        int token = _nextGpuGrassToken--;
        go.Transform.Position = new Vector3(0, 0, 0);
        var center = ResolveGrassSeatLocal(leafDir);
        float localH = ResolveGpuGrassHeight(1f);
        string tex = PlanetGrassTextureCache.Pick(token);
        int placed = PlanetGpuGrass.RegisterPatch(
            this, token, center, leafDir, localH, 0f,
            Math.Max(0.35f, _terrain.WorldToLocalLength(patchRadius)),
            Math.Clamp(bladeCount, 6, 10), tex);
        if (placed <= 0)
        {
            go.RemoveFromParent();
            return null;
        }
        go.Name = $"GpuGrass_{token}";
        return go;
    }

    bool TrySpawnPlanetGrassBillboard(
        GameObject go,
        PlanetVegetationPlacement p,
        SN.Vector3 dir,
        float scale,
        SN.Vector3 surfaceGrass,
        SN.Vector3 radialW,
        SN.Vector3 placeUp,
        float yawDeg,
        int gpuToken)
    {
        if (_terrain == null) return false;
        string tex = !string.IsNullOrWhiteSpace(p.TexturePath) ? p.TexturePath.Trim() : "";
        if (string.IsNullOrWhiteSpace(tex) && IsImageAssetPath(p.ModelPath))
            tex = p.ModelPath.Trim();
        if (string.IsNullOrWhiteSpace(tex))
            tex = DefaultPlanetGrassTexturePath;

        var center = ResolveGrassSeatLocal(dir);
        float localH = ResolveGpuGrassHeight(scale);
        int blades = Math.Clamp(GrassBladesPerPatch, 6, 10);
        int placed = PlanetGpuGrass.RegisterPatch(
            this, gpuToken, center, dir, localH, yawDeg,
            Math.Max(0.35f, localH * 0.45f), blades, tex);
        if (placed > 0)
            go.Name = $"GpuGrass_{gpuToken}";
        return placed > 0;
    }

    void SetLocalCrustPosition(GameObject go, SN.Vector3 dir, float worldPad)
    {
        if (go == null || _terrain == null) return;
        var local = _terrain.SampleVegetationAnchorLocal(dir);
        if (worldPad != 0f)
            local += SafeNormalize(dir, SN.Vector3.UnitY) * _terrain.WorldToLocalLength(worldPad);
        go.Transform.Position = new Vector3(local.X, local.Y, local.Z);
    }

    float PlanetGrassPatchRadius()
        => Math.Max(0.55f, (_terrain?.Config?.EffectiveWorldRadius ?? 1000f) * 0.00115f);

    static SN.Vector3 VegetationWorldPoint(PlanetTerrain planet, SN.Matrix4x4 planetWorld, SN.Vector3 dir, float treePad)
    {
        var local = planet.SampleVegetationAnchorLocal(dir);
        var world = LocalSpherePointToWorld(planetWorld, local);
        if (treePad != 0f)
            world += LocalDirectionToWorld(planetWorld, dir) * treePad;
        return world;
    }

    /// <summary>Planet-local point (same space as chunk meshes: <c>FaceUVToDirection * radius</c>) -> world.</summary>
    static SN.Vector3 LocalSpherePointToWorld(SN.Matrix4x4 planetWorld, SN.Vector3 localOffsetFromPlanetPivot)
        => SN.Vector3.Transform(localOffsetFromPlanetPivot, planetWorld);

    /// <summary>Unit direction in planet-local cube-sphere space -> world (ignores translation).</summary>
    static SN.Vector3 LocalDirectionToWorld(SN.Matrix4x4 planetWorld, SN.Vector3 localDir)
    {
        var d = SN.Vector3.TransformNormal(localDir, planetWorld);
        return SafeNormalize(d, SN.Vector3.UnitY);
    }

    /// <summary>World-space meters to add to sampled radius for tree anchors (bias + scale-aware minimum).</summary>
    /// <param name="approximateUniformScale">Larger imported/biome tree scales need a bit more radial push so scaled feet clear the shell.</param>
    float GetTreeRadialOutwardPadding(float approximateUniformScale = 1f)
    {
        float bias = Math.Max(0f, TreeRadialSurfaceBias);
        float scalePad = Math.Clamp(approximateUniformScale * 0.025f, 0f, 0.25f);
        return bias + scalePad;
    }

    /// <summary>
    /// Plant a wide grass tuft on the visible heightfield crust. Tree root-sink also tucks along
    /// planet radial, which buries the uphill side of a clump and lifts the downhill side off cliffs.
    /// Density raycasts are not used while the visible mesh is the heightfield shell.
    /// </summary>
    void SeatGrassOnSurface(GameObject go, SN.Vector3 surfacePoint, SN.Vector3 radialOutward, SN.Vector3 grassUpWorld, float uniformScale)
    {
        if (go == null || _terrain?.gameObject == null) return;
        radialOutward = SafeNormalize(radialOutward, SN.Vector3.UnitY);
        var grassUp = SafeNormalize(grassUpWorld, radialOutward);
        if (SN.Vector3.Dot(grassUp, radialOutward) < 0f)
            grassUp = -grassUp;

        SceneGraphUtil.SetPositionWorld(go, surfacePoint);

        float planeH = 0f;
        float foot = Math.Clamp(uniformScale * 0.35f, 0.12f, 0.9f);
        var planetW = GetPlanetWorldMatrix();
        var center = new SN.Vector3(planetW.M41, planetW.M42, planetW.M43);
        var t1 = SN.Vector3.Cross(grassUp, radialOutward);
        if (t1.LengthSquared() < 1e-8f)
            t1 = SN.Vector3.Cross(grassUp, MathF.Abs(grassUp.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX);
        t1 = SafeNormalize(t1, SN.Vector3.UnitX);
        var t2 = SafeNormalize(SN.Vector3.Cross(grassUp, t1), SN.Vector3.UnitZ);
        float hSum = 0f;
        int hCount = 0;
        void AccCrust(SN.Vector3 worldOffset)
        {
            var probe = surfacePoint + worldOffset;
            var local = _terrain.WorldToLocal(probe);
            if (local.LengthSquared() < 1e-10f) return;
            var dir = SN.Vector3.Normalize(local);
            var crustW = LocalSpherePointToWorld(planetW, _terrain.SampleVegetationAnchorLocal(dir));
            hSum += SN.Vector3.Dot(crustW - surfacePoint, grassUp);
            hCount++;
        }
        AccCrust(SN.Vector3.Zero);
        AccCrust(t1 * foot);
        AccCrust(-t1 * foot);
        AccCrust(t2 * foot);
        AccCrust(-t2 * foot);
        if (hCount > 0)
            planeH = hSum / hCount;

        var terrainW = SceneGraphUtil.AccumulateWorld(_terrain.gameObject);
        float minAlongUp = float.MaxValue;
        float maxAlongUp = float.MinValue;
        void Walk(GameObject node, SN.Matrix4x4 parentW)
        {
            if (!string.IsNullOrEmpty(node.Name) &&
                node.Name.Contains("collider", StringComparison.OrdinalIgnoreCase))
                return;
            var W = TransformUtil.WorldFromTransform(node.Transform) * parentW;
            foreach (var b in node.Behaviors)
            {
                if (b is not MeshFilter mf || !mf.Enabled) continue;
                var vtx = mf.Mesh?.Vertices;
                if (vtx == null || vtx.Length == 0) continue;
                for (int i = 0; i < vtx.Length; i++)
                {
                    var wp = SN.Vector3.Transform(vtx[i], W);
                    float h = SN.Vector3.Dot(wp - surfacePoint, grassUp);
                    if (h < minAlongUp) minAlongUp = h;
                    if (h > maxAlongUp) maxAlongUp = h;
                }
            }
            foreach (var c in node.Children)
                Walk(c, W);
        }
        Walk(go, terrainW);
        if (minAlongUp >= float.MaxValue - 1f) return;

        float tuftH = Math.Max(0.04f, maxAlongUp - minAlongUp);
        float embed = Math.Clamp(uniformScale * 0.008f, 0.002f, 0.014f);
        float delta = (planeH - embed) - minAlongUp;
        float maxShift = tuftH * 0.55f;
        delta = Math.Clamp(delta, -maxShift, maxShift);
        if (MathF.Abs(delta) < 1e-4f) return;

        var worldMat = SceneGraphUtil.AccumulateWorld(go);
        var origin = new SN.Vector3(worldMat.M41, worldMat.M42, worldMat.M43);
        SceneGraphUtil.SetPositionWorld(go, origin + grassUp * delta);
    }

    /// <summary>
    /// After scale/orientation are final, nudge the tree so mesh "feet" sit near the analytical anchor.
    /// Uses <paramref name="trunkUpWorld"/> (same as placement up) so tilted trees don't pick the wrong extreme
    /// vertex along radial alone - then a radial pass matches the planet shell. Visible chunk meshes can still differ
    /// slightly from <see cref="PlanetTerrain.SampleSurfaceRadius"/> (LOD / isosurface), which can look like floating.
    /// </summary>
    void SinkTreeRootsToSurface(GameObject go, SN.Vector3 surfacePoint, SN.Vector3 radialOutward, SN.Vector3 trunkUpWorld, float uniformScale)
    {
        if (go == null || _terrain?.gameObject == null) return;
        radialOutward = SafeNormalize(radialOutward, SN.Vector3.UnitY);
        var trunkUp = SafeNormalize(trunkUpWorld, radialOutward);
        if (SN.Vector3.Dot(trunkUp, radialOutward) < 0f)
            trunkUp = -trunkUp;

        float embedUp = Math.Clamp(uniformScale * 0.05f, 0.02f, 0.45f);
        float targetMinUp = -embedUp;

        var terrainW = SceneGraphUtil.AccumulateWorld(_terrain.gameObject);

        float MinDotAlongAxis(SN.Vector3 axis)
        {
            axis = SafeNormalize(axis, radialOutward);
            float minV = float.MaxValue;
            void Walk(GameObject node, SN.Matrix4x4 parentW)
            {
                var W = TransformUtil.WorldFromTransform(node.Transform) * parentW;
                foreach (var b in node.Behaviors)
                {
                    if (b is not MeshFilter mf || !mf.Enabled) continue;
                    var vtx = mf.Mesh?.Vertices;
                    if (vtx == null || vtx.Length == 0) continue;
                    // Height of a vertex along the axis is dot(v * W - surfacePoint, axis).
                    // Carrying the axis into mesh space makes that one dot product per
                    // vertex. A tree is thousands of vertices and each used to be moved
                    // to world space first, for every tree planted.
                    float ax = W.M11 * axis.X + W.M12 * axis.Y + W.M13 * axis.Z;
                    float ay = W.M21 * axis.X + W.M22 * axis.Y + W.M23 * axis.Z;
                    float az = W.M31 * axis.X + W.M32 * axis.Y + W.M33 * axis.Z;
                    float lowest = float.MaxValue;
                    for (int i = 0; i < vtx.Length; i++)
                    {
                        ref readonly var p = ref vtx[i];
                        float h = p.X * ax + p.Y * ay + p.Z * az;
                        if (h < lowest) lowest = h;
                    }
                    lowest += (W.M41 - surfacePoint.X) * axis.X
                              + (W.M42 - surfacePoint.Y) * axis.Y
                              + (W.M43 - surfacePoint.Z) * axis.Z;
                    if (lowest < minV) minV = lowest;
                }
                foreach (var c in node.Children)
                    Walk(c, W);
            }

            Walk(go, terrainW);
            return minV;
        }

        void ShiftAlong(SN.Vector3 axis, float targetMin)
        {
            axis = SafeNormalize(axis, radialOutward);
            float minV = MinDotAlongAxis(axis);
            if (minV >= float.MaxValue - 1f) return;
            float delta = targetMin - minV;
            if (MathF.Abs(delta) < 1e-4f) return;
            var worldMat = SceneGraphUtil.AccumulateWorld(go);
            var origin = new SN.Vector3(worldMat.M41, worldMat.M42, worldMat.M43);
            SceneGraphUtil.SetPositionWorld(go, origin + axis * delta);
        }

        // Seat feet on the visible crust along trunk up; avoid radial tuck (buried trunks on volumetric LOD).
        ShiftAlong(trunkUp, targetMinUp);
    }

    void ApplyImportedTreeMeshEulerCorrection(GameObject go)
    {
        var c = ImportedTreeMeshEulerCorrection;
        if (Math.Abs(c.X) < 1e-6 && Math.Abs(c.Y) < 1e-6 && Math.Abs(c.Z) < 1e-6)
            return;
        var extra = SN.Matrix4x4.CreateFromYawPitchRoll(
            TransformUtil.Deg2Rad((float)c.Y),
            TransformUtil.Deg2Rad((float)c.X),
            TransformUtil.Deg2Rad((float)c.Z));
        var current = go.Transform.TryGetExplicitRotationMatrix(out var r)
            ? r
            : SN.Matrix4x4.CreateFromQuaternion(go.Transform.GetRotationQuaternion());
        go.Transform.SetExplicitRotationMatrix(OrthonormalizeRotationPart(extra * current));
    }

    static int HashLeaf(QuadNode leaf, int salt)
    {
        unchecked
        {
            int h = 17;
            h = h * 31 + leaf.Face;
            string cell = BuildStableVegetationCellKey(leaf);
            for (int i = 0; i < cell.Length; i++)
                h = h * 31 + cell[i];
            h = h * 31 + salt;
            return h;
        }
    }

    static string BuildStableVegetationCellKey(QuadNode leaf)
        => BuildStableVegetationCellKey(leaf.Face, leaf.UCentre, leaf.VCentre);

    static string BuildStableVegetationCellKey(int face, float u, float v)
    {
        int cells = Math.Clamp(s_vegetationCellsPerFaceEdge, 8, 128);
        int iu = Math.Clamp((int)MathF.Floor(u * cells), 0, cells - 1);
        int iv = Math.Clamp((int)MathF.Floor(v * cells), 0, cells - 1);
        return $"{face}:{iu}:{iv}";
    }

    static bool TryParseStableVegetationCellKey(string key, out int face, out int iu, out int iv)
    {
        face = iu = iv = 0;
        if (string.IsNullOrEmpty(key)) return false;
        int c1 = key.IndexOf(':');
        int c2 = c1 >= 0 ? key.IndexOf(':', c1 + 1) : -1;
        if (c1 < 0 || c2 < 0) return false;
        return int.TryParse(key.AsSpan(0, c1), out face)
               && int.TryParse(key.AsSpan(c1 + 1, c2 - c1 - 1), out iu)
               && int.TryParse(key.AsSpan(c2 + 1), out iv);
    }

    static SN.Vector3 StableCellCenterDirection(int face, int iu, int iv)
    {
        int cells = Math.Clamp(s_vegetationCellsPerFaceEdge, 8, 128);
        float u = (iu + 0.5f) / cells;
        float v = (iv + 0.5f) / cells;
        return CubeSphereMath.FaceUVToDirection(face, u, v);
    }

    static float Random01(int seed)
    {
        unchecked
        {
            uint x = (uint)seed;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            return (x & 0x00FFFFFF) / 16777215f;
        }
    }
}
