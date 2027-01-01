#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Importers;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// Face/UV cell streaming glue for planet life. Shared key space with
/// <see cref="PlanetVegetationSystem"/> so LOD splits do not pop plants.
/// Holds compiled fauna, underwater, vein, geyser/waterfall emitter, and landmark POI tables.
/// </summary>
[ComponentCategory("Environment")]
public sealed class PlanetLifeStreaming : Behavior
{
    public const int CellsPerFaceEdge = 18;
    const int MaxActiveMistEmitters = 10;
    const int MaxActivePois = 24;

    [Persist] public int CellsPerEdge { get; set; } = CellsPerFaceEdge;
    /// <summary>Comma-separated node name tokens skipped when auto-adding solid MeshColliders on streamed landmarks (e.g. "door, gate, archway").</summary>
    [Persist] public string PassThroughNodeTokens { get; set; } = "door";

    FaunaLayerRecipe[] _fauna = Array.Empty<FaunaLayerRecipe>();
    UnderwaterLifeRecipe[] _underwater = Array.Empty<UnderwaterLifeRecipe>();
    ResourceVeinRecipe[] _veins = Array.Empty<ResourceVeinRecipe>();
    GeyserRecipe[] _geysers = Array.Empty<GeyserRecipe>();
    WaterfallSpringRecipe[] _waterfallSprings = Array.Empty<WaterfallSpringRecipe>();
    LandmarkPoiRecipe[] _landmarkPois = Array.Empty<LandmarkPoiRecipe>();

    struct RoofShelter
    {
        public string Key;
        public GameObject Owner;
        public SN.Vector3 Origin;
        public SN.Vector3 Up;
        public float RadiusSq;
        public float MinH;
        public float MaxH;
    }

    static readonly List<RoofShelter> s_roofs = new();

    /// <summary>Move cached roof shelters with the world, or only those under <paramref name="subtree"/>.</summary>
    internal static void ShiftRoofs(SN.Vector3 delta, GameObject? subtree)
    {
        for (int i = 0; i < s_roofs.Count; i++)
        {
            var s = s_roofs[i];
            if (subtree != null)
            {
                var p = s.Owner;
                while (p != null && !ReferenceEquals(p, subtree)) p = p.Parent;
                if (p == null) continue;
            }
            s.Origin += delta;
            s_roofs[i] = s;
        }
    }

    /// <summary>True when <paramref name="worldPos"/> is under a streamed landmark roof.</summary>
    public static bool BlocksPrecipitation(SN.Vector3 worldPos)
    {
        for (int i = 0; i < s_roofs.Count; i++)
        {
            var s = s_roofs[i];
            var d = worldPos - s.Origin;
            float h = SN.Vector3.Dot(d, s.Up);
            if (h < s.MinH || h > s.MaxH) continue;
            var lateral = d - s.Up * h;
            if (lateral.LengthSquared() <= s.RadiusSq)
                return true;
        }
        return false;
    }

    public FaunaLayerRecipe[] FaunaLayers => _fauna;
    public UnderwaterLifeRecipe[] UnderwaterLife => _underwater;
    public ResourceVeinRecipe[] ResourceVeins => _veins;
    public GeyserRecipe[] Geysers => _geysers;
    public WaterfallSpringRecipe[] WaterfallSprings => _waterfallSprings;
    public LandmarkPoiRecipe[] LandmarkPois => _landmarkPois;

    /// <summary>Inspector readout — bound waterfall recipes after biome graph apply.</summary>
    public int BoundWaterfallCount => _waterfallSprings.Length;
    /// <summary>Inspector readout — bound geyser recipes after biome graph apply.</summary>
    public int BoundGeyserCount => _geysers.Length;
    /// <summary>Inspector readout — bound landmark POI recipes after biome graph apply.</summary>
    public int BoundPoiCount => _landmarkPois.Length;
    /// <summary>Inspector readout — live streamed landmark POIs near the camera.</summary>
    public int ActivePoiCount => _activePois.Count;
    /// <summary>Inspector readout — live mist/steam emitters near the camera.</summary>
    public int ActiveMistCount => _activeEmitters.Count;
    /// <summary>Live waterfalls (visible under Waterfalls (Runtime) in hierarchy).</summary>
    public int ActiveWaterfallCount
    {
        get
        {
            int n = 0;
            foreach (var se in _activeEmitters.Values)
                if (se.IsWaterfall) n++;
            return n;
        }
    }
    /// <summary>Debug: points probed for a highland stream on the last search tick.</summary>
    public int DebugWaterfallProbes { get; private set; }
    /// <summary>Debug: stretches of highland stream found near the camera since the search last restarted.</summary>
    public int DebugStreamCellsFound => _streamVisited.Count;
    /// <summary>Debug: stream points traced downhill that had no drop worth drawing.</summary>
    public int DebugWaterfallRejected { get; private set; }
    /// <summary>Debug: 0 = only real cliffs accepted, 1 = steep steps too, 2 = any stretch that tumbles downhill.</summary>
    public int DebugWaterfallRelaxLevel => _waterfallRelax;

    /// <summary>Keep streamed waterfall roots visible in the Hierarchy panel for testing.</summary>
    [Persist] public bool ShowWaterfallsInHierarchy { get; set; } = true;

    sealed class StreamedEmitter
    {
        public string Key = "";
        public GameObject Go = null!;
        /// <summary>Geyser steam. Waterfalls draw their own mist and leave this null.</summary>
        public ParticleEmitter? Emitter;
        public bool IsGeyser;
        public bool IsWaterfall;
        public float EruptionInterval;
        public float BaseRate;
        public float PhaseOffset;

        // Waterfalls only.
        public PlanetWaterfallSheet? Sheet;
        /// <summary>Where the course of the water is traced from: on the stream, or just below its bank for a spill.</summary>
        public SN.Vector3 StartDir;
        /// <summary>For a spill, the point on the stream the water is drawn leaving. Zero otherwise.</summary>
        public SN.Vector3 LeadDir;
        /// <summary>Where the water goes over the edge. Two falls never share a lip.</summary>
        public SN.Vector3 LipDir;
        /// <summary>The water keeps to the stream's course, rather than spilling from its bank.</summary>
        public bool FollowsStream;
        /// <summary>Points along the fall and the crust radius it was built against.</summary>
        public SN.Vector3[] ProbeDirs = Array.Empty<SN.Vector3>();
        public float[] ProbeRadii = Array.Empty<float>();
        public int Relax;
        public float BaseWidth;
        public float MistScale = 1f;
        public int Seed;
        /// <summary>Full width of the sheet where it is falling. Fixed when the course is traced.</summary>
        public float Width;
        /// <summary>Ticks to wait before this fall may be re-draped again.</summary>
        public int RebuildHold;
        /// <summary>The course the water takes. Kept, so a re-drape does not move the fall.</summary>
        public PlanetWaterfallGeometry.FlowPath? Path;
        /// <summary>Finest chunk level the course has been traced on.</summary>
        public int TracedLod;
    }

    /// <summary>A fall whose course has been traced and whose sheet is still to be draped.</summary>
    sealed class PlannedFall
    {
        public PlanetWaterfallGeometry.FlowPath Path = null!;
        public PlanetWaterfallGeometry.Settings Settings = null!;
        public SN.Vector3 Root;
        public SN.Vector3 LeadFrom;
        public SN.Vector3 Lip;
        public bool FollowsStream;
        public int Relax;
        public float BaseWidth;
        public float MistScale;
        public int Seed;
    }

    const int MaxActiveWaterfalls = 5;
    /// <summary>
    /// Falls are landmarks: they are looked for, and kept, much farther out than steam.
    /// Planet-local metres.
    /// </summary>
    const float WaterfallRange = 420f;
    /// <summary>Cheap stream-mask probes per search tick.</summary>
    const int WaterfallProbeBudget = 24;
    /// <summary>Stream points examined in detail per search tick.</summary>
    const int WaterfallVisitBudget = 6;
    /// <summary>Time a search tick may spend before it leaves the rest of its points for the next one.</summary>
    const int WaterfallSearchMillis = 3;
    /// <summary>Metres between the tops of two falls.</summary>
    const float WaterfallSpacing = 28f;
    /// <summary>Stream drawn above the lip, so the sheet grows out of the water that feeds it.</summary>
    const float WaterfallLead = 7f;
    /// <summary>Stride and reach of the walk up a stream to the top of a steep stretch.</summary>
    const float LipWalkStep = 4f;
    const float LipWalkReach = 320f;
    /// <summary>Width multiple at which the stream mask is read for finding and following a stream.</summary>
    const float StreamBandScale = 6f;
    const string WaterfallRootName = "Waterfalls (Runtime)";

    sealed class StreamedPoi
    {
        public string Key = "";
        public GameObject Go = null!;
        public SN.Vector3 SeedDir;
        public SN.Vector3 PlaceUp;
        public float PadHeight;
        public float PadOuterMeters;
        public bool IsCellPoi;
    }

    static readonly List<PlanetLifeStreaming> s_active = new();
    static readonly HashSet<string> s_warnedPoiPaths = new(StringComparer.OrdinalIgnoreCase);

    readonly Dictionary<string, StreamedEmitter> _activeEmitters = new(StringComparer.Ordinal);
    readonly Dictionary<string, StreamedPoi> _activePois = new(StringComparer.Ordinal);
    readonly HashSet<string> _rejectedPoiCells = new(StringComparer.Ordinal);
    readonly HashSet<string> _visitedPoiCellsScratch = new(StringComparer.Ordinal);
    readonly List<string> _pruneBuf = new();
    float _streamTimer;
    float _waterfallRefreshTimer;
    float _scenePoiTimer;
    GameObject? _waterfallRoot;

    // Waterfall search: walk the highland streams near the camera a few points per tick.
    readonly Queue<SN.Vector3> _streamSeeds = new();
    readonly List<SN.Vector3> _streamWaiting = new();
    readonly HashSet<long> _streamVisited = new();
    SN.Vector3 _waterfallSearchCentre;
    int _waterfallScatter;
    int _waterfallSearchTicks;
    int _waterfallDryTicks;
    int _waterfallRelax;
    int _waterfallSerial;
    bool _waterfallFaulted;
    PlannedFall? _plannedFall;

    public override void OnEnable()
    {
        base.OnEnable();
        if (gameObject == null) return;
        var behaviors = gameObject.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] is not PlanetLifeStreaming existing) continue;
            if (ReferenceEquals(existing, this)) break;
            gameObject.RemoveBehavior(this);
            return;
        }
        if (!s_active.Contains(this))
            s_active.Add(this);
        SyncRecipesFromTerrain();
    }

    public override void OnDisable()
    {
        s_active.Remove(this);
        base.OnDisable();
        ClearStreamedObjects();
    }

    public override void OnDestroy()
    {
        s_active.Remove(this);
        ClearStreamedObjects();
        base.OnDestroy();
    }

    void SyncRecipesFromTerrain()
    {
        var cfg = GetComponent<PlanetTerrain>()?.Config;
        if (cfg == null) return;
        if (_landmarkPois.Length == 0 && cfg.LandmarkPois is { Length: > 0 })
            _landmarkPois = cfg.LandmarkPois;
        if (_geysers.Length == 0 && cfg.Geysers is { Length: > 0 })
            _geysers = cfg.Geysers;
        if (_waterfallSprings.Length == 0 && cfg.WaterfallSprings is { Length: > 0 })
            _waterfallSprings = cfg.WaterfallSprings;
    }

    public void BindRecipe(PlanetRecipe? recipe)
    {
        ClearStreamedObjects();
        s_warnedPoiPaths.Clear();
        _streamTimer = 0f;
        _scenePoiTimer = 0f;
        if (recipe == null)
        {
            _fauna = Array.Empty<FaunaLayerRecipe>();
            _underwater = Array.Empty<UnderwaterLifeRecipe>();
            _veins = Array.Empty<ResourceVeinRecipe>();
            _geysers = Array.Empty<GeyserRecipe>();
            _waterfallSprings = Array.Empty<WaterfallSpringRecipe>();
            _landmarkPois = Array.Empty<LandmarkPoiRecipe>();
            return;
        }
        _fauna = recipe.FaunaLayers ?? Array.Empty<FaunaLayerRecipe>();
        _underwater = recipe.UnderwaterLife ?? Array.Empty<UnderwaterLifeRecipe>();
        _veins = recipe.ResourceVeins ?? Array.Empty<ResourceVeinRecipe>();
        _geysers = recipe.Geysers ?? Array.Empty<GeyserRecipe>();
        _waterfallSprings = recipe.WaterfallSprings ?? Array.Empty<WaterfallSpringRecipe>();
        _landmarkPois = recipe.LandmarkPois ?? Array.Empty<LandmarkPoiRecipe>();
    }

    /// <summary>
    /// Stream landmark POIs in Edit-mode Scene View so authored landmarks appear when orbiting
    /// or inspecting a planet without needing to enter Play mode. Spawned POIs are marked
    /// <see cref="GameObject.IsRuntimeGenerated"/> so they are never saved into scene files.
    /// </summary>
    public static void TickSceneViewAll(SN.Vector3 cameraPos, float dt)
    {
        if (s_active.Count == 0) return;
        float clampedDt = MathF.Min(0.25f, MathF.Max(0f, dt));
        for (int i = 0; i < s_active.Count; i++)
        {
            var life = s_active[i];
            if (life == null || !life.IsActiveAndEnabled || life.gameObject == null)
                continue;
            life.TickSceneViewPois(cameraPos, clampedDt);
        }
    }

    void TickSceneViewPois(SN.Vector3 cameraPos, float dt)
    {
        var terrain = GetComponent<PlanetTerrain>();
        if (terrain?.Config == null) return;
        // FBX landmark imports on the first scene frames kept the window Not Responding
        // after the hierarchy was already in memory.
        if (SceneService.EditorRevealPending || terrain.SurfaceBakePending)
            return;
        SyncRecipesFromTerrain();
        if (_landmarkPois.Length == 0) return;

        _scenePoiTimer -= dt;
        if (_scenePoiTimer > 0f) return;
        _scenePoiTimer = 0.5f;

        var config = terrain.Config;
        var worldCenter = SceneGraphUtil.AccumulateWorld(gameObject!).Translation;
        var camVec = cameraPos - worldCenter;
        float camDist = camVec.Length();
        if (camDist < 1f) return;
        var camDir = camVec / camDist;
        float worldScale = MathF.Max(0.0001f, config.WorldRadiusScale);
        float streamRadius = MathF.Max(140f, config.Radius * 0.18f);
        float maxAng = Math.Clamp(streamRadius / MathF.Max(1f, config.Radius), 0.04f, 0.55f);

        if (config.GeologyNoise == null)
            config.GeologyNoise = new Game_Engine.Core.Noise.SimplexNoise(config.Seed + 11000);

        float poiAng = Math.Clamp(maxAng * 2.2f, 0.12f, 0.85f);
        UpdateLandmarkPois(terrain, config, camDir, poiAng, worldScale, maxSpawnsPerTick: 2);
    }

    public override void Update()
    {
        if (gameObject == null) return;
        var terrainCheck = GetComponent<PlanetTerrain>();
        if (terrainCheck?.Config is { CameraIsFarFromPlanet: true }
            && _activeEmitters.Count == 0 && _activePois.Count == 0)
            return;
        SyncRecipesFromTerrain();
        bool hasEmitters = _geysers.Length > 0 || _waterfallSprings.Length > 0;
        bool hasPois = _landmarkPois.Length > 0;
        if (!hasEmitters && !hasPois) return;

        // Always keep the test folder in Hierarchy while waterfall recipes are bound.
        if (_waterfallSprings.Length > 0 && ShowWaterfallsInHierarchy)
            EnsureWaterfallRoot();

        float dt = MathF.Min(0.1f, Time.deltaTime);
        float now = Time.time;

        // Pulse active geyser emitters every frame (cheap scalar check)
        foreach (var se in _activeEmitters.Values)
        {
            if (!se.IsGeyser || se.Emitter == null || se.EruptionInterval <= 0.5f) continue;
            float phase = ((now + se.PhaseOffset) % se.EruptionInterval) / se.EruptionInterval;
            // Erupt strongly for ~22% of the cycle, simmer gently otherwise
            se.Emitter.EmissionRate = phase < 0.22f ? se.BaseRate : se.BaseRate * 0.14f;
        }

        // Fast waterfall re-drape cadence (~4 Hz) so stream/waterfall ribbons stay hugged to
        // the live terrain mesh while 10x planet LOD chunks refine underneath them.
        if (!_waterfallFaulted && _waterfallSprings.Length > 0 && _activeEmitters.Count > 0)
        {
            _waterfallRefreshTimer -= dt;
            if (_waterfallRefreshTimer <= 0f)
            {
                _waterfallRefreshTimer = 0.25f;
                var fastTerrain = GetComponent<PlanetTerrain>();
                if (fastTerrain?.Config != null)
                {
                    try { RefreshWaterfalls(fastTerrain, fastTerrain.Config); }
                    catch (Exception ex)
                    {
                        _waterfallFaulted = true;
                        Log.Warning($"[Waterfall] Refresh stopped after an error: {ex.Message}");
                    }
                }
            }
        }

        _streamTimer -= dt;
        if (_streamTimer > 0f) return;
        _streamTimer = 1f;

        var terrain = GetComponent<PlanetTerrain>();
        if (terrain?.Config == null) return;
        var config = terrain.Config;
        var worldCenter = SceneGraphUtil.AccumulateWorld(gameObject).Translation;
        var camPos = terrain.LastCameraPosition;
        var camVec = camPos - worldCenter;
        float camDist = camVec.Length();
        if (camDist < 1f) return;
        var camDir = camVec / camDist;
        float worldScale = MathF.Max(0.0001f, config.WorldRadiusScale);
        float streamRadius = MathF.Max(140f, config.Radius * 0.18f);
        float maxAng = Math.Clamp(streamRadius / MathF.Max(1f, config.Radius), 0.04f, 0.55f);

        // Anchors need GeologyNoise; graph stream can run before RebuildPhysicsNoise wires it.
        if ((hasEmitters || hasPois) && config.GeologyNoise == null)
            config.GeologyNoise = new Game_Engine.Core.Noise.SimplexNoise(config.Seed + 11000);

        if (hasEmitters)
        {
            float camAltitude = camDist / worldScale - config.Radius;
            UpdateMistEmitters(terrain, config, camDir, maxAng, worldScale, camAltitude);
        }
        if (hasPois)
        {
            // Landmarks are sparse globe anchors — stream a wider cone than mist emitters.
            float poiAng = Math.Clamp(maxAng * 2.2f, 0.12f, 0.85f);
            UpdateLandmarkPois(terrain, config, camDir, poiAng, worldScale, maxSpawnsPerTick: 3);
        }
    }

    void UpdateMistEmitters(PlanetTerrain terrain, PlanetConfig config, SN.Vector3 camDir, float maxAng,
        float worldScale, float camAltitude)
    {
        float cosCut = MathF.Cos(maxAng);
        float cosDespawn = MathF.Cos(maxAng * 1.35f);
        float fallAng = Math.Clamp(MathF.Max(WaterfallRange / MathF.Max(1f, config.Radius), maxAng), 0.04f, 0.6f);
        float cosFall = MathF.Cos(fallAng);
        float cosFallDespawn = MathF.Cos(fallAng * 1.35f);

        // Prune far emitters
        _pruneBuf.Clear();
        foreach (var kv in _activeEmitters)
        {
            var localPos = new SN.Vector3((float)kv.Value.Go.Transform.Position.X,
                                          (float)kv.Value.Go.Transform.Position.Y,
                                          (float)kv.Value.Go.Transform.Position.Z);
            float len = localPos.Length();
            float limit = kv.Value.IsWaterfall ? cosFallDespawn : cosDespawn;
            if (len < 1e-3f || SN.Vector3.Dot(localPos / len, camDir) < limit)
                _pruneBuf.Add(kv.Key);
        }
        RemovePruned();

        if (!_waterfallFaulted)
        {
            try
            {
                // LOD refinement moves the drawn rock. Falls built on the old shell are re-draped.
                RefreshWaterfalls(terrain, config);
                // From orbit the shell is far too coarse to place water on. Falls have their
                // own limit: a field of geysers must not use up the room for them.
                if (camAltitude < 900f)
                    SearchWaterfalls(terrain, config, camDir, cosFall);
            }
            catch (Exception ex)
            {
                // One bad sample must not throw every second for the rest of the session.
                _waterfallFaulted = true;
                Log.Warning($"[Waterfall] Placement stopped after an error: {ex.Message}");
            }
        }

        SpawnGeyserSteam(terrain, config, camDir, cosCut, worldScale);
    }

    void RemovePruned()
    {
        bool removedWaterfall = false;
        for (int i = 0; i < _pruneBuf.Count; i++)
        {
            if (!_activeEmitters.Remove(_pruneBuf[i], out var se)) continue;
            removedWaterfall |= se.IsWaterfall;
            DestroyStreamed(se.Go);
        }
        _pruneBuf.Clear();
        if (removedWaterfall)
            SceneService.NotifyChanged(markDirty: false);
    }

    /// <summary>
    /// Take a streamed object out of the scene and tear its components down.
    /// <see cref="GameObject.RemoveFromParent"/> alone leaves them registered: a waterfall
    /// removed that way stayed in the draw list and went on rendering where it had been.
    /// </summary>
    static void DestroyStreamed(GameObject? go)
    {
        if (go == null) return;
        DestroyBehaviours(go);
        go.RemoveFromParent();
    }

    static void DestroyBehaviours(GameObject go)
    {
        var behaviors = go.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            try { behaviors[i].__OnDestroy(); } catch { }
        }
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
            DestroyBehaviours(children[i]);
    }

    GameObject EnsureWaterfallRoot()
    {
        if (gameObject == null)
            return _waterfallRoot ?? new GameObject(WaterfallRootName);

        if (_waterfallRoot != null && ReferenceEquals(_waterfallRoot.Parent, gameObject))
        {
            _waterfallRoot.HideInHierarchy = !ShowWaterfallsInHierarchy;
            return _waterfallRoot;
        }

        // Reuse an existing root after domain reloads / rebind.
        for (int i = 0; i < gameObject.Children.Count; i++)
        {
            var c = gameObject.Children[i];
            if (c != null && c.Name == WaterfallRootName)
            {
                // Whatever is already under it belongs to an earlier run and is not tracked.
                for (int k = c.Children.Count - 1; k >= 0; k--)
                    DestroyStreamed(c.Children[k]);
                _waterfallRoot = c;
                _waterfallRoot.HideInHierarchy = !ShowWaterfallsInHierarchy;
                _waterfallRoot.IsRuntimeGenerated = true;
                return _waterfallRoot;
            }
        }

        _waterfallRoot = new GameObject(WaterfallRootName)
        {
            HideInHierarchy = !ShowWaterfallsInHierarchy,
            IsRuntimeGenerated = true
        };
        gameObject.AddChild(_waterfallRoot);
        SceneService.NotifyChanged();
        return _waterfallRoot;
    }

    // ───────────────────────────── waterfalls ─────────────────────────────

    /// <summary>
    /// Radius of the crust that is actually drawn along <paramref name="dir"/>, on the exact
    /// triangle. The per-frame vegetation cache is no use here: it snaps to cells about
    /// 2.6 m wide, which on a cliff is several metres of height.
    /// </summary>
    static float CrustRadius(PlanetTerrain terrain, SN.Vector3 dir)
    {
        float r = terrain.SampleRenderedCrustLocal(dir).Length();
        return r > 1f ? r : 0f;
    }

    static float CrustRadiusForRedrape(PlanetTerrain terrain, SN.Vector3 dir)
    {
        float r = terrain.SampleRenderedCrustLocal(dir).Length();
        if (r > 1f) return r;
        float fallback = terrain.SampleLocalCrustRadius(dir);
        return fallback > 1f ? fallback : 0f;
    }

    static float SeaRadius(PlanetConfig config)
        => PlanetWaterSampler.UsesMultiLevelWater(config)
            ? PlanetWaterSampler.GetOceanFillRadius(config)
            : config.SeaLevel;

    static PlanetWaterfallGeometry.Settings MakeWaterfallSettings(PlanetConfig config, int relax)
    {
        var s = new PlanetWaterfallGeometry.Settings
        {
            SeaRadius = SeaRadius(config),
            // Tall faces need a longer course than the old 240 m cap, or the sheet
            // stops part-way down and a second fall starts in the gap.
            MaxLength = Math.Clamp(300f + config.MaxSurfaceRelief() * 0.08f, 320f, 680f),
            MaxTail = 200f,
            DryTail = 80f
        };
        // Real cliffs first. When a stream is close and nothing that steep is, settle for
        // steep steps, then for any stretch where the stream tumbles downhill.
        switch (relax)
        {
            case 0:
                break;
            case 1:
                s.SteepSlope = 0.6f;
                s.MinFallDrop = 6f;
                s.MinPeakSlope = 0.85f;
                break;
            default:
                s.SteepSlope = 0.45f;
                s.MinFallDrop = 4.5f;
                s.MinPeakSlope = 0.6f;
                break;
        }
        return s;
    }

    static PlanetWaterfallGeometry.WaterSampler MakeWaterSampler(PlanetTerrain terrain, PlanetConfig config)
    {
        float sea = SeaRadius(config);
        return (dir, crustRadius, afterFall) =>
        {
            var w = terrain.SampleWaterSurfaceCached(dir);
            if (w.Mask >= 0.2f && w.Radius > crustRadius + 0.1f)
            {
                switch (w.Kind)
                {
                    case PlanetWaterKind.Ocean:
                    case PlanetWaterKind.Lake:
                    case PlanetWaterKind.Pond:
                        return w.Radius;
                    case PlanetWaterKind.River:
                        // The stream the water left only counts again once the fall is over.
                        if (afterFall) return w.Radius;
                        break;
                }
            }
            // The water mesh floods any ground below the sea, whatever the sampler says.
            return sea > 1f && crustRadius < sea - 0.2f ? sea : 0f;
        };
    }

    /// <summary>A tall fall carries a wide sheet.</summary>
    static float FallWidth(float baseWidth, float fallDrop)
        => Math.Clamp(MathF.Max(baseWidth, fallDrop * 0.42f), 8f, 22f);

    /// <summary>The brook above a fall and the run-off below it stay about as wide as the stream.</summary>
    static float BrookWidth(float baseWidth)
        => Math.Clamp(baseWidth * 0.5f, 3.5f, 6f);

    /// <summary>
    /// Look for places where a highland stream reaches a drop. Streams are only a few metres
    /// wide, so the search finds one with cheap probes and then walks along it, a handful of
    /// points per tick.
    /// </summary>
    void SearchWaterfalls(PlanetTerrain terrain, PlanetConfig config, SN.Vector3 camDir, float cosCut)
    {
        DebugWaterfallProbes = 0;
        // Wait until surface bake and active terrain LOD chunk refinement finish before
        // tracing or spawning waterfalls, so ribbons never spawn onto coarse pre-LOD shells.
        if (terrain.SurfaceBakePending)
            return;
        var chunks = terrain.ChunkManager;
        if (chunks == null || chunks.ActiveJobs > 0 || chunks.PendingCompletedJobs > 0)
            return;

        if (_plannedFall != null)
        {
            if (!terrain.IsTerrainFinalForVegetation(_plannedFall.Root))
                return;
            var plan = _plannedFall;
            _plannedFall = null;
            BuildPlannedWaterfall(terrain, config, plan);
            return;
        }
        if (!terrain.HasHighlandStreams)
            return;
        int active = ActiveWaterfallCount;
        if (active >= MaxActiveWaterfalls)
            return;

        WaterfallSpringRecipe? recipe = null;
        for (int i = 0; i < _waterfallSprings.Length; i++)
        {
            if (_waterfallSprings[i].MistIntensity <= 0.02f) continue;
            recipe = _waterfallSprings[i];
            break;
        }
        if (recipe == null)
            return;

        float radius = MathF.Max(1f, config.Radius);
        bool moved = SN.Vector3.Dot(camDir, _waterfallSearchCentre) < MathF.Cos(60f / radius);
        if (moved)
            _waterfallDryTicks = 0;
        // With nothing to show yet, accept gentler drops the longer the search goes on.
        int relax = active > 0 ? 0 : _waterfallDryTicks >= 30 ? 2 : _waterfallDryTicks >= 12 ? 1 : 0;
        if (moved || relax != _waterfallRelax || ++_waterfallSearchTicks > 120)
        {
            // New ground, new rules, or the shell has had time to refine: look again.
            _streamVisited.Clear();
            _streamSeeds.Clear();
            _streamWaiting.Clear();
            _waterfallSearchTicks = 0;
            _waterfallSearchCentre = camDir;
            _waterfallRelax = relax;
            DebugWaterfallRejected = 0;
        }

        // Stream points whose chunk was being rebuilt last tick get another look.
        for (int i = 0; i < _streamWaiting.Count; i++)
            _streamSeeds.Enqueue(_streamWaiting[i]);
        _streamWaiting.Clear();

        float maxAng = MathF.Acos(Math.Clamp(cosCut, -1f, 1f));
        int visits = WaterfallVisitBudget;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        long allowance = System.Diagnostics.Stopwatch.Frequency * WaterfallSearchMillis / 1000;
        for (int probe = 0; probe < WaterfallProbeBudget && visits > 0; probe++)
        {
            // Tracing a stream point down a hillside takes milliseconds. Once one has been
            // paid for, the rest wait for the next tick rather than stack up in this frame.
            if (System.Diagnostics.Stopwatch.GetTimestamp() - started > allowance)
                break;
            var seed = _streamSeeds.Count > 0
                ? _streamSeeds.Dequeue()
                : ScatterAroundCamera(camDir, _waterfallScatter++, recipe.Seed, maxAng);
            if (SN.Vector3.Dot(seed, camDir) < cosCut) continue;
            DebugWaterfallProbes++;

            if (!TrySnapToStream(terrain, radius, ref seed)) continue;
            // Wait for the final refined LOD mesh before judging the ground, and do not write
            // the spot off: keep it queued until terrain LOD finishes refining here.
            if (!terrain.IsTerrainFinalForVegetation(seed))
            {
                if (_streamWaiting.Count < 64) _streamWaiting.Add(seed);
                continue;
            }
            if (!_streamVisited.Add(StreamCell(seed, radius))) continue;
            visits--;

            EnqueueStreamNeighbours(terrain, radius, seed, camDir, cosCut);
            if (TryPlanWaterfall(terrain, config, recipe, seed, relax))
            {
                _waterfallDryTicks = 0;
                return; // one fall at a time: it is built next tick
            }
        }

        if (active == 0 && _streamVisited.Count > 0)
            _waterfallDryTicks++;
    }

    /// <summary>
    /// Five-metre cell on the sphere, for remembering which stream points were examined.
    /// Smaller than the stride the search takes along a stream, so the next point along is
    /// never mistaken for the one just visited.
    /// </summary>
    static long StreamCell(SN.Vector3 dir, float radius)
    {
        float q = radius / 5f;
        long x = (long)MathF.Round(dir.X * q);
        long y = (long)MathF.Round(dir.Y * q);
        long z = (long)MathF.Round(dir.Z * q);
        return ((x & 0x1FFFFF) << 42) | ((y & 0x1FFFFF) << 21) | (z & 0x1FFFFF);
    }

    /// <summary>
    /// Move a point that is near a highland stream onto its centre line. False when it is
    /// not near one, or the stream there is too faint to be drawn as water.
    /// </summary>
    static bool TrySnapToStream(PlanetTerrain terrain, float radius, ref SN.Vector3 dir)
    {
        if (!PlanetWaterfallGeometry.SnapToStream(MakeStreamSampler(terrain), radius, ref dir, out _))
            return false;
        // The band only says where a stream would run. This asks whether one does, and
        // whether the point has landed on its water rather than beside it.
        return terrain.SampleStreamMask(dir, 1.5f) >= PlanetWaterfallGeometry.StreamPresent;
    }

    /// <summary>
    /// Queue the two points where the stream crosses a ring around <paramref name="dir"/>, so
    /// the search walks along it in both directions.
    /// </summary>
    void EnqueueStreamNeighbours(PlanetTerrain terrain, float radius, SN.Vector3 dir, SN.Vector3 camDir, float cosCut)
    {
        if (_streamSeeds.Count > 128)
            return;
        PlanetWaterfallGeometry.Basis(dir, out var e1, out var e2);
        const int count = 16;
        float ang = 10f / radius;
        Span<float> reading = stackalloc float[count];
        int first = -1;
        for (int i = 0; i < count; i++)
        {
            float a = i * (2f * MathF.PI / count);
            var p = SN.Vector3.Normalize(dir + (e1 * MathF.Cos(a) + e2 * MathF.Sin(a)) * ang);
            reading[i] = terrain.SampleStreamBand(p, StreamBandScale);
            if (first < 0 || reading[i] > reading[first]) first = i;
        }
        if (first < 0 || reading[first] < 0.1f)
            return;
        // The other crossing is somewhere on the far side of the ring.
        int second = -1;
        for (int k = count / 4 + 1; k < count - count / 4; k++)
        {
            int i = (first + k) % count;
            if (second < 0 || reading[i] > reading[second]) second = i;
        }

        Enqueue(first);
        if (second >= 0 && reading[second] >= 0.1f) Enqueue(second);

        void Enqueue(int i)
        {
            float a = i * (2f * MathF.PI / count);
            var p = SN.Vector3.Normalize(dir + (e1 * MathF.Cos(a) + e2 * MathF.Sin(a)) * ang);
            if (SN.Vector3.Dot(p, camDir) < cosCut) return;
            if (_streamVisited.Contains(StreamCell(p, radius))) return;
            _streamSeeds.Enqueue(p);
        }
    }

    /// <summary>
    /// Trace the water downhill from a point on a stream and, when it really drops, keep the
    /// course for <see cref="BuildPlannedWaterfall"/> to build next tick. Tracing and
    /// draping are each several milliseconds; together in one frame they showed as a hitch.
    /// </summary>
    bool TryPlanWaterfall(PlanetTerrain terrain, PlanetConfig config, WaterfallSpringRecipe recipe,
        SN.Vector3 streamDir, int relax)
    {
        float radius = MathF.Max(1f, config.Radius);
        float minCos = MathF.Cos(WaterfallSpacing / radius);
        if (NearActiveFall(streamDir, minCos) || NearActiveFallPath(streamDir, radius))
            return false;

        PlanetWaterfallGeometry.RadiusSampler crust = d => CrustRadius(terrain, d);
        float r0 = crust(streamDir);
        if (r0 <= 1f)
            return false;

        // Which way the hillside falls, taken wide enough to ignore the stream's own channel.
        // Level country is turned away here, before the costly trace.
        var settings = MakeWaterfallSettings(config, relax);
        if (!PlanetWaterfallGeometry.Gradient(crust, streamDir, r0, 9f, out var trend))
            return false;
        float trendSlope = trend.Length();
        if (trendSlope < 0.08f)
            return false;
        var downhill = -trend / trendSlope;
        float r20 = crust(SN.Vector3.Normalize(streamDir + downhill * (20f / r0)));
        float r40 = crust(SN.Vector3.Normalize(streamDir + downhill * (40f / r0)));
        bool dropsSoon = r20 > 1f && r0 - r20 >= settings.MinFallDrop * 0.6f;
        bool dropsLater = r40 > 1f && r0 - r40 >= settings.MinFallDrop;
        if (!dropsSoon && !dropsLater)
            return false;

        // A point part-way down a steep stretch is not where the water starts to fall.
        // Every point of that stretch leads back up to the one place where it does.
        var stream = MakeStreamSampler(terrain);
        var present = MakeStreamPresence(terrain);
        var top = streamDir;
        if (PlanetWaterfallGeometry.FindStreamLip(crust, stream, present, streamDir, settings.SteepSlope,
                LipWalkStep, LipWalkReach,
                // These points all belong to the fall being placed. Do not examine them again.
                c => _streamVisited.Add(StreamCell(c, radius)), out var walked))
        {
            if (NearActiveFall(walked, minCos))
                return false;
            float rTop = crust(walked);
            if (rTop > 1f && PlanetWaterfallGeometry.Gradient(crust, walked, rTop, 9f, out var topTrend)
                         && topTrend.Length() > 0.02f)
            {
                top = walked;
                downhill = -SN.Vector3.Normalize(topTrend);
                r0 = rTop;
            }
        }

        // The steep stretch of the stream is the fall: the water keeps to the stream's course
        // and ends back in it. Where the stream runs along the hillside instead of down it,
        // the water spills over its lower bank and finds its own way.
        var water = MakeWaterSampler(terrain, config);
        bool followsStream = true;
        var root = top;
        SN.Vector3 leadFrom = default;
        var path = PlanetWaterfallGeometry.Trace(crust, water, root, settings, stream, present);
        if (path == null || !path.HasFall(settings))
        {
            followsStream = false;
            root = BankBelowStream(terrain, top, downhill, r0);
            leadFrom = top;
            path = PlanetWaterfallGeometry.Trace(crust, water, root, settings);
            if (path == null || !path.HasFall(settings))
            {
                DebugWaterfallRejected++;
                return false;
            }
        }

        // Stream points a long way up it all trace down to this same fall, and must not
        // each lay a sheet of their own over it.
        if (!FinishCourse(path, crust, settings, leadFrom, null, radius) || !path.HasFall(settings))
            return false;
        var lip = path.Nodes[path.FallStartNode].Dir;
        if (NearActiveFall(lip, minCos))
            return false;

        float baseWidth = Math.Clamp(recipe.ChannelWidth * config.Radius * 0.6f, 6f, 12f);
        settings.Width = FallWidth(baseWidth, path.FallDrop);
        settings.BrookWidth = BrookWidth(baseWidth);
        _plannedFall = new PlannedFall
        {
            Path = path,
            Settings = settings,
            Root = root,
            LeadFrom = leadFrom,
            Lip = lip,
            FollowsStream = followsStream,
            Relax = relax,
            BaseWidth = baseWidth,
            // The recipe's default mist setting gives the full effect.
            MistScale = Math.Clamp(recipe.MistIntensity / 0.8f, 0f, 1.5f),
            Seed = recipe.Seed
        };
        return true;
    }

    /// <summary>
    /// The second half of placing a fall, a tick after its course was traced: drape the
    /// sheet over the rock and put it in the scene.
    /// </summary>
    void BuildPlannedWaterfall(PlanetTerrain terrain, PlanetConfig config, PlannedFall plan)
    {
        PlanetWaterfallGeometry.RadiusSampler crust = d => CrustRadius(terrain, d);
        var path = plan.Path;
        var start = path.Nodes[0].Dir;
        float startR = crust(start);
        if (startR <= 1f)
            return;
        var origin = start * startR;
        var ribbon = PlanetWaterfallGeometry.BuildRibbon(path, crust, origin, plan.Settings,
            MakeWaterSampler(terrain, config));
        if (ribbon == null)
            return;

        int serial = ++_waterfallSerial;
        var go = new GameObject($"WaterfallSheet_{serial}")
        {
            HideInHierarchy = !ShowWaterfallsInHierarchy,
            IsRuntimeGenerated = true
        };
        // The object sits at the top of the fall; the mesh is built relative to it.
        go.Transform.Position = new Vector3(origin.X, origin.Y, origin.Z);

        var se = new StreamedEmitter
        {
            Key = $"wf:{serial}",
            Go = go,
            IsWaterfall = true,
            Sheet = go.AddBehavior<PlanetWaterfallSheet>(),
            StartDir = plan.Root,
            LeadDir = plan.LeadFrom,
            LipDir = plan.Lip,
            FollowsStream = plan.FollowsStream,
            Relax = plan.Relax,
            BaseWidth = plan.BaseWidth,
            MistScale = plan.MistScale,
            Seed = plan.Seed + serial,
            Path = path,
            Width = plan.Settings.Width
        };
        ApplyWaterfallGeometry(se, ribbon);
        se.TracedLod = FallLod(terrain, se);

        EnsureWaterfallRoot().AddChild(go);
        _activeEmitters[se.Key] = se;
        SceneService.NotifyChanged(markDirty: false);
        Log.Info($"[Waterfall] {go.Name}: {ribbon.FallDrop:F0} m fall, {ribbon.Length:F0} m of water" +
                 (plan.FollowsStream ? ", down the stream's course" : ", spilling from the stream's bank") +
                 (path.End == PlanetWaterfallGeometry.EndKind.Water ? ", reaches water"
                     : path.End == PlanetWaterfallGeometry.EndKind.Joins ? ", joins another fall" : ""));
    }

    /// <summary>
    /// Finish a traced course: start it back at the stream a spill comes from, begin the
    /// sheet just above the lip, and end it where it runs into a fall that is already there.
    /// False when it turns out to be that other fall's water.
    /// </summary>
    bool FinishCourse(PlanetWaterfallGeometry.FlowPath path, PlanetWaterfallGeometry.RadiusSampler crust,
        PlanetWaterfallGeometry.Settings settings, SN.Vector3 leadFrom, StreamedEmitter? self, float radius)
    {
        if (leadFrom.LengthSquared() > 0.5f)
            PlanetWaterfallGeometry.PrependLead(path, crust, leadFrom, settings);
        PlanetWaterfallGeometry.TrimLead(path, WaterfallLead, settings);

        // Two falls that run into the same gully would be drawn one on top of the other
        // from there down. The later one ends at the meeting.
        float reach = 6f / radius;
        float reachSq = reach * reach;
        var nodes = path.Nodes;
        int meet = -1;
        for (int i = 0; i < nodes.Count && meet < 0; i++)
        {
            foreach (var other in _activeEmitters.Values)
            {
                if (!other.IsWaterfall || ReferenceEquals(other, self) || other.Path == null) continue;
                // A fall that itself ends by joining another lies on that other's course at
                // its foot. Meeting it there must not cut the main fall off part-way down.
                if (other.Path.End == PlanetWaterfallGeometry.EndKind.Joins) continue;
                var theirs = other.Path.Nodes;
                for (int k = 0; k < theirs.Count; k += 2)
                {
                    if ((nodes[i].Dir - theirs[k].Dir).LengthSquared() > reachSq) continue;
                    meet = i;
                    break;
                }
                if (meet >= 0) break;
            }
        }
        if (meet < 0)
            return true;

        // Met before it had fallen any distance of its own: it is the same water.
        if (meet <= path.FallStartNode
            || nodes[path.FallStartNode].Radius - nodes[meet].Radius < settings.MinFallDrop)
            return false;
        PlanetWaterfallGeometry.EndAt(path, meet + 2, PlanetWaterfallGeometry.EndKind.Joins, settings);
        return true;
    }

    /// <summary>True when a fall already goes over the edge within the spacing of <paramref name="dir"/>.</summary>
    bool NearActiveFall(SN.Vector3 dir, float minCos)
    {
        foreach (var other in _activeEmitters.Values)
        {
            if (other.IsWaterfall && SN.Vector3.Dot(other.LipDir, dir) > minCos)
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="dir"/> already lies on a fall that is drawn.
    /// A point further down the same face must not start a second sheet.
    /// </summary>
    bool NearActiveFallPath(SN.Vector3 dir, float radius)
    {
        float reachSq = (16f / MathF.Max(1f, radius)) * (16f / MathF.Max(1f, radius));
        foreach (var other in _activeEmitters.Values)
        {
            if (!other.IsWaterfall || other.Path == null)
                continue;
            var nodes = other.Path.Nodes;
            for (int i = 0; i < nodes.Count; i += 2)
            {
                if ((nodes[i].Dir - dir).LengthSquared() <= reachSq)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The band a stream's course is found and followed by. The water itself is a couple of
    /// metres across, too narrow to steer a metre-and-a-half stride, so the band is six times
    /// that. It is the cheap, shape-only reading: following a stream takes hundreds of them.
    /// </summary>
    static PlanetWaterfallGeometry.StreamSampler MakeStreamSampler(PlanetTerrain terrain)
        => d => terrain.SampleStreamBand(d, StreamBandScale);

    /// <summary>
    /// Whether the stream really runs at a point on its course: inside its altitude range,
    /// in a biome that carries it. Costly, so it is asked once per stride at most.
    /// </summary>
    static PlanetWaterfallGeometry.StreamSampler MakeStreamPresence(PlanetTerrain terrain)
        => d => terrain.SampleStreamMask(d, 3f);

    /// <summary>
    /// A point just outside the stream on its downhill side: where the water would spill
    /// when the stream runs across a slope instead of down it.
    /// </summary>
    static SN.Vector3 BankBelowStream(PlanetTerrain terrain, SN.Vector3 streamDir, SN.Vector3 downhill, float radius)
    {
        var p = streamDir;
        for (int i = 1; i <= 6; i++)
        {
            p = SN.Vector3.Normalize(streamDir + downhill * (i * 1.5f / radius));
            if (terrain.SampleStreamMask(p, 1f) < 0.05f)
                break;
        }
        return p;
    }

    static void ApplyWaterfallGeometry(StreamedEmitter se, PlanetWaterfallGeometry.Ribbon ribbon)
    {
        PlanetWaterfallGeometry.Mist? mist = null;
        if (se.MistScale >= 0.1f)
        {
            for (int i = 0; i < ribbon.Plunges.Count; i++)
            {
                var plunge = ribbon.Plunges[i];
                plunge.Strength = Math.Clamp(plunge.Strength * se.MistScale, 0f, 1.25f);
                ribbon.Plunges[i] = plunge;
            }
            mist = PlanetWaterfallGeometry.BuildMist(ribbon, se.Seed);
        }
        se.Sheet!.SetGeometry(ribbon, mist);
        se.ProbeDirs = ribbon.ProbeDirs;
        se.ProbeRadii = ribbon.ProbeRadii;
    }

    /// <summary>Finest chunk level drawn anywhere under the fall.</summary>
    static int FallLod(PlanetTerrain terrain, StreamedEmitter se)
    {
        var chunks = terrain.ChunkManager;
        if (chunks == null)
            return 0;
        int lod = 0;
        for (int i = 0; i < se.ProbeDirs.Length; i++)
        {
            var node = chunks.FindRenderableAtDirection(se.ProbeDirs[i]);
            if (node != null && node.LodLevel > lod)
                lod = node.LodLevel;
        }
        return lod;
    }

    /// <summary>
    /// A fall is draped on the shell that was drawn when it was placed. When a finer or
    /// coarser LOD moves that rock, the sheet is laid on it again. The course of the water
    /// is kept, so the fall stays where it is while chunks swap under it; it is only traced
    /// afresh the first time finer rock than it has yet seen arrives, one fall per tick.
    /// </summary>
    void RefreshWaterfalls(PlanetTerrain terrain, PlanetConfig config)
    {
        bool traced = false;
        _pruneBuf.Clear();
        foreach (var se in _activeEmitters.Values)
        {
            if (!se.IsWaterfall || se.Sheet == null) continue;

            float worst = 0f;
            int validProbes = 0;
            for (int i = 0; i < se.ProbeDirs.Length; i++)
            {
                float r = CrustRadius(terrain, se.ProbeDirs[i]);
                if (r <= 1f) continue;
                validProbes++;
                worst = MathF.Max(worst, MathF.Abs(r - se.ProbeRadii[i]));
            }
            if (validProbes == 0) continue;

            int liveLod = FallLod(terrain, se);
            bool lodChanged = liveLod != se.TracedLod;

            // Bypass RebuildHold immediately if LOD refinement shifted the terrain by >= 1.5 m
            // so ribbons never hang in mid-air on 10x planets.
            if (se.RebuildHold > 0 && worst < 1.5f && !lodChanged)
            {
                se.RebuildHold--;
                continue;
            }
            if (worst < 0.30f && !lodChanged) continue;

            bool finer = se.Path == null || liveLod > se.TracedLod;
            if (finer && traced && worst < 1.5f) continue; // this one's trace waits for the next tick
            traced |= finer;
            se.RebuildHold = 1;
            if (!RebuildWaterfall(terrain, config, se, finer))
                _pruneBuf.Add(se.Key); // finer rock shows there is no drop here after all
        }
        RemovePruned();
    }

    /// <summary>False when the fall should be taken away.</summary>
    bool RebuildWaterfall(PlanetTerrain terrain, PlanetConfig config, StreamedEmitter se, bool trace)
    {
        PlanetWaterfallGeometry.RadiusSampler crust = d => CrustRadiusForRedrape(terrain, d);
        var settings = MakeWaterfallSettings(config, se.Relax);
        var water = MakeWaterSampler(terrain, config);
        var path = se.Path;
        if (trace || path == null)
        {
            se.TracedLod = Math.Max(se.TracedLod, FallLod(terrain, se));
            path = PlanetWaterfallGeometry.Trace(crust, water, se.StartDir, settings,
                se.FollowsStream ? MakeStreamSampler(terrain) : null, MakeStreamPresence(terrain));
            if (path == null)
                return true; // no mesh at the top this instant: keep what is drawn
            // Another level can shave a little off the drop. Give the fall up only when it is really gone.
            if (path.Nodes.Count < 8 || path.FallDrop < settings.MinFallDrop * 0.5f)
                return false;
            if (!FinishCourse(path, crust, settings, se.LeadDir, se, MathF.Max(1f, config.Radius)))
                return false;
            se.Width = FallWidth(se.BaseWidth, path.FallDrop);
        }
        else if (!PlanetWaterfallGeometry.Redrape(path, crust, settings))
        {
            return true; // part of it has no mesh this instant: try again next tick
        }

        settings.Width = se.Width;
        settings.BrookWidth = BrookWidth(se.BaseWidth);
        var topNode = path.Nodes[0];
        var origin = topNode.Dir * topNode.Radius;
        se.Go.Transform.Position = new Vector3(origin.X, origin.Y, origin.Z);
        var ribbon = PlanetWaterfallGeometry.BuildRibbon(path, crust, origin, settings, water);
        if (ribbon == null)
            return true;
        ApplyWaterfallGeometry(se, ribbon);
        se.Path = path;
        se.LipDir = path.Nodes[path.FallStartNode].Dir;
        return true;
    }

    static SN.Vector3 ScatterAroundCamera(SN.Vector3 cam, int index, int seed, float maxAng)
    {
        if (cam.LengthSquared() < 1e-8f)
            cam = SN.Vector3.UnitY;
        else
            cam = SN.Vector3.Normalize(cam);
        float a = index * 2.399963f + (seed & 255) * 0.017f;
        float u = (index * 0.618034f) % 1f;
        float rad = Math.Clamp(maxAng, 0.05f, 0.7f) * (0.2f + 0.8f * u);
        var seedV = MathF.Abs(cam.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        var t0 = SN.Vector3.Normalize(SN.Vector3.Cross(seedV, cam));
        var t1 = SN.Vector3.Normalize(SN.Vector3.Cross(cam, t0));
        return SN.Vector3.Normalize(cam + (t0 * MathF.Cos(a) + t1 * MathF.Sin(a)) * rad);
    }

    // ───────────────────────────── geysers ─────────────────────────────

    void SpawnGeyserSteam(PlanetTerrain terrain, PlanetConfig config, SN.Vector3 camDir, float cosCut, float worldScale)
    {
        // Waterfalls share the table but are counted against their own limit.
        int steam = _activeEmitters.Count - ActiveWaterfallCount;
        for (int i = 0; i < _geysers.Length && steam < MaxActiveMistEmitters; i++)
        {
            var gy = _geysers[i];
            var dirs = PlanetSurfaceUtility.GetGeyserAnchors(config, gy, i);
            for (int k = 0; k < dirs.Length && steam < MaxActiveMistEmitters; k++)
            {
                var dir = dirs[k];
                if (SN.Vector3.Dot(dir, camDir) < cosCut) continue;
                string key = $"gy:{i}:{k}";
                if (_activeEmitters.ContainsKey(key)) continue;

                float r = terrain.SampleSurfaceRadius(dir) / worldScale;
                var localPos = dir * (r + 0.4f);
                var go = new GameObject($"GeyserSteam_{i}_{k}") { IsRuntimeGenerated = true, HideInHierarchy = true };
                go.Transform.Position = new Vector3(localPos.X, localPos.Y, localPos.Z);
                var pe = new ParticleEmitter
                {
                    EmissionRate = 28f,
                    MaxParticles = 120,
                    Shape = EmitterShape.Cone,
                    ConeAngle = 14f,
                    ShapeRadius = 0.6f,
                    Lifetime = Math.Clamp(gy.PlumeHeight * 0.14f, 0.8f, 4.5f),
                    StartSpeed = Math.Clamp(gy.PlumeHeight * 0.45f, 3f, 22f),
                    StartSize = 0.8f,
                    EndSize = 2.8f,
                    EmissionDirection = dir,
                    StartColor = new SN.Vector4(0.92f, 0.95f, 0.98f, 0.65f),
                    EndColor = new SN.Vector4(0.85f, 0.90f, 0.95f, 0f),
                    PlayOnAwake = true,
                    Loop = true
                };
                go.AddBehavior(pe);
                pe.Play();
                gameObject?.AddChild(go);
                _activeEmitters[key] = new StreamedEmitter
                {
                    Key = key,
                    Go = go,
                    Emitter = pe,
                    IsGeyser = true,
                    EruptionInterval = MathF.Max(2f, gy.EruptionIntervalSec),
                    BaseRate = 28f,
                    PhaseOffset = (k * 3.17f + i * 7.13f) % MathF.Max(2f, gy.EruptionIntervalSec)
                };
                steam++;
            }
        }
    }

    // ───────────────────────────── landmark POIs ─────────────────────────────

    /// <summary>
    /// Planets larger than 1.5× the 1 km reference radius have up to 100× the surface area, so a
    /// fixed 28-anchor globe scatter leaves kilometers of empty continent between buildings.
    /// Supplement with deterministic planet-fixed cells around the camera (no re-bake needed).
    /// </summary>
    internal static bool UsesLargePlanetPoiCells(PlanetConfig? config)
        => config != null && config.Radius > PlanetConfig.ReferenceRadius * 1.5f;

    /// <summary>Cell width (meters) matching the authored 1 km planet's building spacing.</summary>
    internal static float PoiCellSpacingMeters(LandmarkPoiRecipe poi)
    {
        int count = Math.Clamp(poi.MaxCount, 1, 64);
        float refArea = 4f * MathF.PI * PlanetConfig.ReferenceRadius * PlanetConfig.ReferenceRadius * 0.65f;
        float areaPerPoi = refArea / count;
        float minCell = MathF.Max(poi.MinSpacing * 1.5f, 180f);
        return Math.Clamp(MathF.Sqrt(areaPerPoi), minCell, 2400f);
    }

    internal static int PoiCellsPerEdge(float planetRadius, float cellMeters)
        => Math.Clamp((int)MathF.Round(MathF.Max(1f, planetRadius) * (MathF.PI * 0.5f) / MathF.Max(40f, cellMeters)), 4, 512);

    internal static SN.Vector3 PoiCellCandidateDir(int poiIndex, int seed, int face, int cx, int cy, int cellsPerEdge, int subAttempt)
    {
        uint h = HashPoiCell((uint)poiIndex, (uint)seed, (uint)face, (uint)cx, (uint)cy, (uint)subAttempt);
        float ju = 0.18f + 0.64f * ((h & 0xFFFFu) * (1f / 65536f));
        float jv = 0.18f + 0.64f * (((h >> 16) & 0xFFFFu) * (1f / 65536f));
        float inv = 1f / Math.Max(1, cellsPerEdge);
        return CubeSphereMath.FaceUVToDirection(face, (cx + ju) * inv, (cy + jv) * inv);
    }

    static uint HashPoiCell(uint poiIndex, uint seed, uint face, uint cx, uint cy, uint sub)
    {
        uint h = 2166136261u;
        h = (h ^ (poiIndex + 17u)) * 16777619u;
        h = (h ^ (seed + 0x9E3779B9u)) * 16777619u;
        h = (h ^ (face * 73856093u)) * 16777619u;
        h = (h ^ (cx * 19349663u)) * 16777619u;
        h = (h ^ (cy * 83492791u)) * 16777619u;
        h = (h ^ (sub * 2654435761u)) * 16777619u;
        h ^= h >> 16;
        h *= 0x7FEB352Du;
        h ^= h >> 15;
        h *= 0x846CA68Bu;
        h ^= h >> 16;
        return h;
    }

    void UpdateLandmarkPois(
        PlanetTerrain terrain,
        PlanetConfig config,
        SN.Vector3 camDir,
        float maxAng,
        float worldScale,
        int maxSpawnsPerTick = 3)
    {
        float radius = MathF.Max(1f, config.Radius);
        float cosCut = MathF.Cos(maxAng * 1.4f);
        float cosDespawn = MathF.Cos(maxAng * 1.85f);
        float cosCellDespawn = MathF.Cos(Math.Clamp(1650f / radius, 0.04f, 0.75f));

        _pruneBuf.Clear();
        foreach (var kv in _activePois)
        {
            var sp = kv.Value;
            var localPos = new SN.Vector3((float)sp.Go.Transform.Position.X,
                                          (float)sp.Go.Transform.Position.Y,
                                          (float)sp.Go.Transform.Position.Z);
            float len = localPos.Length();
            float despawnCos = sp.IsCellPoi ? cosCellDespawn : cosDespawn;
            if (len < 1e-3f || SN.Vector3.Dot(localPos / len, camDir) < despawnCos)
                _pruneBuf.Add(kv.Key);
        }
        for (int i = 0; i < _pruneBuf.Count; i++)
        {
            if (_activePois.Remove(_pruneBuf[i], out var sp))
            {
                RemoveRoofShelter(_pruneBuf[i]);
                terrain.UnregisterRuntimeLandmarkPad(sp.Key, sp.SeedDir, sp.PadHeight, sp.PadOuterMeters);
                DestroyStreamed(sp.Go);
            }
        }

        if (_activePois.Count >= MaxActivePois) return;

        int spawnedThisTick = 0;
        var biomeMap = terrain.BiomeMap;
        bool useCells = UsesLargePlanetPoiCells(config);
        for (int i = 0; i < _landmarkPois.Length && _activePois.Count < MaxActivePois && spawnedThisTick < maxSpawnsPerTick; i++)
        {
            var poi = _landmarkPois[i];
            if (string.IsNullOrWhiteSpace(poi.PrefabPath)) continue;
            var dirs = PlanetSurfaceUtility.GetLandmarkPoiAnchors(config, poi, i);
            for (int k = 0; k < dirs.Length && _activePois.Count < MaxActivePois && spawnedThisTick < maxSpawnsPerTick; k++)
            {
                var seedDir = dirs[k];
                if (SN.Vector3.Dot(seedDir, camDir) < cosCut) continue;
                string key = $"poi:{i}:{k}";
                if (_activePois.ContainsKey(key)) continue;
                // Sit on the same FeatureDirs anchor the height bake flattens — no jitter,
                // or the building would leave the leveled pad and hills would clip through.
                if (!TryValidateLandmarkSite(terrain, config, biomeMap, poi, seedDir, checkWideSlope: false, out var crustLocal, out var placeUp, out _))
                    continue;

                float yawDeg = ((poi.Seed * 17 + k * 47) & 1023) * (360f / 1024f);
                string name = $"{(string.IsNullOrWhiteSpace(poi.PoiId) ? "POI" : poi.PoiId)}_{i}_{k}";
                if (TrySpawnLandmarkInstance(terrain, config, key, name, poi, seedDir, crustLocal, placeUp, yawDeg, isCellPoi: false))
                    spawnedThisTick++;
            }

            if (useCells && _activePois.Count < MaxActivePois && spawnedThisTick < maxSpawnsPerTick)
            {
                spawnedThisTick += StreamLargePlanetPoiCells(
                    terrain, config, biomeMap, poi, i, dirs, camDir,
                    maxSpawnsPerTick - spawnedThisTick);
            }
        }
    }

    int StreamLargePlanetPoiCells(
        PlanetTerrain terrain,
        PlanetConfig config,
        BiomeMap? biomeMap,
        LandmarkPoiRecipe poi,
        int poiIndex,
        SN.Vector3[] primaryAnchors,
        SN.Vector3 camDir,
        int spawnBudget)
    {
        if (spawnBudget <= 0) return 0;
        if (_rejectedPoiCells.Count > 4096)
            _rejectedPoiCells.Clear();

        float radius = MathF.Max(1f, config.Radius);
        float cellMeters = PoiCellSpacingMeters(poi);
        int cellsPerEdge = PoiCellsPerEdge(radius, cellMeters);
        float spawnRangeM = Math.Clamp(cellMeters * 2.1f, 900f, 1300f);
        float probeStepM = cellMeters * 0.65f;
        int rings = Math.Clamp((int)MathF.Ceiling(spawnRangeM / MathF.Max(60f, probeStepM)), 1, 6);
        float cosRange = MathF.Cos(Math.Clamp(spawnRangeM / radius, 0.02f, 0.6f));
        float minSpaceM = MathF.Max(poi.MinSpacing, 80f);
        float cosTooClose = MathF.Cos(Math.Clamp(minSpaceM / radius, 0.001f, 0.35f));

        // Tangent basis around the camera for cross-face ring traversal (nearest buildings spawn first).
        var refAxis = MathF.Abs(camDir.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        var tanU = SN.Vector3.Normalize(SN.Vector3.Cross(refAxis, camDir));
        var tanV = SN.Vector3.Normalize(SN.Vector3.Cross(camDir, tanU));
        var origin = camDir * radius;

        _visitedPoiCellsScratch.Clear();
        int spawned = 0;
        int cellChecks = 0;
        const int maxCellChecksPerTick = 24;

        for (int ring = 0; ring <= rings && spawned < spawnBudget && _activePois.Count < MaxActivePois && cellChecks < maxCellChecksPerTick; ring++)
        {
            int perim = ring == 0 ? 1 : ring * 8;
            for (int k = 0; k < perim && spawned < spawnBudget && _activePois.Count < MaxActivePois && cellChecks < maxCellChecksPerTick; k++)
            {
                PoiRingOffset(ring, k, out int ix, out int iy);
                float px = ix * probeStepM;
                float py = iy * probeStepM;
                if (px * px + py * py > spawnRangeM * spawnRangeM)
                    continue;

                var probeDir = SN.Vector3.Normalize(origin + tanU * px + tanV * py);
                var (face, u, v) = CubeSphereMath.SphereToCubeExact(probeDir);
                int cx = Math.Clamp((int)(u * cellsPerEdge), 0, cellsPerEdge - 1);
                int cy = Math.Clamp((int)(v * cellsPerEdge), 0, cellsPerEdge - 1);

                string key = $"poi:{poiIndex}:c:{face}:{cx}:{cy}";
                if (!_visitedPoiCellsScratch.Add(key)) continue;
                if (_activePois.ContainsKey(key) || _rejectedPoiCells.Contains(key)) continue;
                cellChecks++;

                // Try up to 10 deterministic spots inside the cell and pick the flattest valid bench.
                bool found = false;
                SN.Vector3 bestDir = default;
                SN.Vector3 bestCrust = default;
                SN.Vector3 bestUp = default;
                float bestSlope = float.MaxValue;
                int bestSub = 0;

                for (int sub = 0; sub < 10; sub++)
                {
                    var candDir = PoiCellCandidateDir(poiIndex, poi.Seed, face, cx, cy, cellsPerEdge, sub);
                    if (SN.Vector3.Dot(candDir, camDir) < cosRange)
                        continue;
                    if (!TryValidateLandmarkSite(terrain, config, biomeMap, poi, candDir, checkWideSlope: true, out var cLocal, out var cUp, out float slopeDeg))
                        continue;
                    if (IsPoiTooClose(candDir, primaryAnchors, cosTooClose))
                        continue;
                    if (slopeDeg < bestSlope)
                    {
                        found = true;
                        bestSlope = slopeDeg;
                        bestDir = candDir;
                        bestCrust = cLocal;
                        bestUp = cUp;
                        bestSub = sub;
                        if (slopeDeg <= 2.0f) break; // already very flat
                    }
                }

                if (!found)
                {
                    _rejectedPoiCells.Add(key);
                    continue;
                }

                uint hYaw = HashPoiCell((uint)poiIndex, (uint)poi.Seed, (uint)face, (uint)cx, (uint)cy, (uint)(bestSub + 19));
                float yawDeg = (hYaw & 1023u) * (360f / 1024f);
                string name = $"{(string.IsNullOrWhiteSpace(poi.PoiId) ? "POI" : poi.PoiId)}_{poiIndex}_c{face}_{cx}_{cy}";
                if (TrySpawnLandmarkInstance(terrain, config, key, name, poi, bestDir, bestCrust, bestUp, yawDeg, isCellPoi: true))
                    spawned++;
                else
                    _rejectedPoiCells.Add(key);
            }
        }
        return spawned;
    }

    static void PoiRingOffset(int ring, int k, out int ix, out int iy)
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

    bool IsPoiTooClose(SN.Vector3 dir, SN.Vector3[] primaryAnchors, float cosLimit)
    {
        for (int i = 0; i < primaryAnchors.Length; i++)
            if (SN.Vector3.Dot(dir, primaryAnchors[i]) > cosLimit)
                return true;
        foreach (var sp in _activePois.Values)
            if (SN.Vector3.Dot(dir, sp.SeedDir) > cosLimit)
                return true;
        return false;
    }

    /// <summary>Compute flat inner radius and outer hillside blend radius (meters) for a building pad.</summary>
    internal static (float FlatMeters, float OuterMeters) ComputeLandmarkPadRadii(float footprintRadius, float authoredFlattenRadius)
    {
        float fp = Math.Clamp(footprintRadius, 4f, 45f);
        float authored = authoredFlattenRadius > 1f ? MathF.Min(authoredFlattenRadius, 55f) : 24f;
        float flat = Math.Clamp(MathF.Max(fp * 1.45f, authored), 20f, 70f);
        float outer = flat * 1.6f;
        return (flat, outer);
    }

    bool TrySpawnLandmarkInstance(
        PlanetTerrain terrain,
        PlanetConfig config,
        string key,
        string name,
        LandmarkPoiRecipe poi,
        SN.Vector3 seedDir,
        SN.Vector3 crustLocal,
        SN.Vector3 placeUp,
        float yawDeg,
        bool isCellPoi)
    {
        var spawned = TryInstantiatePoiAsset(poi.PrefabPath);
        if (spawned == null) return false;
        spawned.Name = name;
        spawned.IsRuntimeGenerated = true;
        // Keep streamed landmarks out of the scene Hierarchy tree (in Play and Edit Scene View).
        spawned.HideInHierarchy = true;

        var normDir = SN.Vector3.Normalize(seedDir);
        // Flatten the terrain into a level radial pad under the building (same system as baked
        // primary pads, extended to runtime cell POIs and micro-relief with zero re-bake).
        float padR = terrain.SampleLocalCrustRadius(normDir);
        if (padR <= 1f) padR = crustLocal.Length();
        float padHeight = padR - config.Radius;
        var padPos = normDir * padR;
        var flatUp = normDir;

        float sc = MathF.Max(0.05f, poi.Scale);
        spawned.Transform.Scale = new Vector3(sc, sc, sc);
        spawned.Transform.Position = new Vector3(padPos.X, padPos.Y, padPos.Z);

        // Explicit matrix alignment (same path as trees) — Euler from quaternion drifts off radial up.
        AlignLandmarkUp(spawned, flatUp, yawDeg);

        float footprintR = Math.Clamp(MeasureLocalHorizontalRadius(spawned, flatUp), 4f, 45f);
        var (flatMeters, outerMeters) = ComputeLandmarkPadRadii(footprintR, poi.FlattenRadius);
        terrain.RegisterRuntimeLandmarkPad(key, normDir, padHeight, flatMeters, outerMeters);

        SeatLandmarkOnCrust(spawned, padPos, flatUp);
        EnsureLandmarkCollidersForTokens(spawned, PassThroughNodeTokens);
        gameObject?.AddChild(spawned);
        AttachLandmarkClearZone(spawned, flatUp);
        RegisterRoofShelter(key, spawned, flatUp);

        _activePois[key] = new StreamedPoi
        {
            Key = key,
            Go = spawned,
            SeedDir = normDir,
            PlaceUp = flatUp,
            PadHeight = padHeight,
            PadOuterMeters = outerMeters,
            IsCellPoi = isCellPoi
        };
        Log.Info($"[LandmarkPOI] Spawned '{spawned.Name}' from '{poi.PrefabPath}' (active={_activePois.Count}, flatPad={flatMeters:F0}m)");
        return true;
    }

    static bool TryValidateLandmarkSite(
        PlanetTerrain terrain,
        PlanetConfig config,
        BiomeMap? biomeMap,
        LandmarkPoiRecipe poi,
        SN.Vector3 dir,
        bool checkWideSlope,
        out SN.Vector3 crustLocal,
        out SN.Vector3 placeUp,
        out float slopeDeg)
    {
        crustLocal = SN.Vector3.Zero;
        placeUp = dir;
        slopeDeg = 0f;
        dir = SN.Vector3.Normalize(dir);

        // True ocean basin only — coastal shelf / inland lakes handled by water depth.
        if (PlanetSurfaceUtility.IsOceanBasinColumn(config, dir))
            return false;

        // Keep buildings off active volcano cones/calderas and lava channels.
        if (PlanetSurfaceUtility.SampleVolcanoRockMask(config, dir) > 0.15f
            || PlanetSurfaceUtility.SampleLavaRiverMask(config, dir, biomeMap) > 0.08f)
            return false;

        float crustR = terrain.SampleLocalCrustRadius(dir);
        bool confirmedDryLand = false;
        if (terrain.EnableWater)
        {
            if (crustR < config.SeaLevel + 0.5f)
                return false;
            var water = terrain.SampleWaterSurface(dir);
            // Require dry footing: crust clearly above the water table, and avoid placing new
            // buildings directly on top of a stream/river course.
            if (water.Mask >= 0.22f && water.Kind != PlanetWaterKind.Lava && crustR < water.Radius + 0.8f)
                return false;
            if (checkWideSlope && (water.Kind == PlanetWaterKind.River && water.Mask >= 0.1f || terrain.SampleStreamBand(dir, 5f) > 0.25f))
                return false;
            confirmedDryLand = true;
        }
        else if (crustR >= config.Radius + 0.5f)
        {
            confirmedDryLand = true;
        }

        if (biomeMap != null)
        {
            float alt = biomeMap.NormalizeAltitude(crustR - config.Radius);
            var blends = biomeMap.GetBiomes(dir, alt);
            if (!LandmarkBiomeAllowed(poi.TargetBiome, blends, confirmedDryLand))
                return false;
        }

        crustLocal = terrain.SampleVegetationAnchorLocal(dir);
        if (crustLocal.LengthSquared() < 1f)
            crustLocal = dir * crustR;

        placeUp = dir;
        bool hasSlopeNormal = TrySampleLandmarkSlopeNormal(terrain, config, dir, out var surfN);
        if (poi.AlignToNormal && hasSlopeNormal)
        {
            if (SN.Vector3.Dot(surfN, placeUp) < 0f) surfN = -surfN;
            placeUp = SN.Vector3.Normalize(SN.Vector3.Lerp(placeUp, surfN, 0.65f));
        }

        float minSlope = MathF.Max(0f, poi.MinSlope);
        float maxSlope = poi.MaxSlope > 0.5f ? poi.MaxSlope : 32f;
        if (hasSlopeNormal)
        {
            float align = Math.Clamp(SN.Vector3.Dot(SN.Vector3.Normalize(surfN), dir), -1f, 1f);
            slopeDeg = MathF.Acos(align) * (180f / MathF.PI);
            if (slopeDeg < minSlope || slopeDeg > maxSlope)
                return false;
        }

        // For un-flattened natural cell POIs, also measure the wider 14 m slope so the cell
        // picker prefers the flattest bench without rejecting authored MaxSlope hillsides.
        if (checkWideSlope)
        {
            var refAxis = MathF.Abs(dir.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
            var t = SN.Vector3.Normalize(SN.Vector3.Cross(refAxis, dir));
            var b = SN.Vector3.Normalize(SN.Vector3.Cross(dir, t));
            float wideEps = Math.Clamp(14f / MathF.Max(1f, config.Radius), 0.0004f, 0.015f);
            float minW = crustR, maxW = crustR;
            for (int k = 0; k < 4; k++)
            {
                float a = k * (MathF.PI * 0.5f);
                var p = SN.Vector3.Normalize(dir + (t * MathF.Cos(a) + b * MathF.Sin(a)) * wideEps);
                float r = terrain.SampleLocalCrustRadius(p);
                if (r < minW) minW = r;
                if (r > maxW) maxW = r;
            }
            float wideSlopeDeg = MathF.Atan2((maxW - minW) * 0.5f, 14f) * (180f / MathF.PI);
            if (wideSlopeDeg > slopeDeg)
                slopeDeg = wideSlopeDeg;
        }

        return true;
    }

    internal static bool LandmarkBiomeAllowed(string? targetBiome, BiomeBlend[] blends, bool confirmedDryLand = false)
    {
        if (blends == null || blends.Length == 0) return true;

        // When water checks have not already verified dry ground, reject water-dominated blends.
        // On confirmed dry inland plains, low normalized altitude (e.g. on 10 km worlds with tall
        // boosted mountains) can still list Ocean in the blend and must not block buildings.
        if (!confirmedDryLand)
        {
            float waterW = 0f;
            for (int i = 0; i < blends.Length; i++)
            {
                if (blends[i].Weight < 0.15f) continue;
                if (blends[i].Biome?.SpawnWater == true)
                    waterW += blends[i].Weight;
            }
            if (waterW >= 0.45f)
                return false;
        }

        if (string.IsNullOrWhiteSpace(targetBiome))
            return true;

        float landTotal = 0f;
        for (int i = 0; i < blends.Length; i++)
        {
            if (blends[i].Biome?.SpawnWater == true && confirmedDryLand) continue;
            landTotal += MathF.Max(0f, blends[i].Weight);
        }

        for (int i = 0; i < blends.Length; i++)
        {
            if (blends[i].Biome?.SpawnWater == true && confirmedDryLand) continue;
            float share = landTotal > 1e-4f ? blends[i].Weight / landTotal : blends[i].Weight;
            if ((blends[i].Weight > 0.2f || share >= 0.2f)
                && string.Equals(blends[i].Biome?.Name, targetBiome, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static bool TrySampleLandmarkSlopeNormal(PlanetTerrain terrain, PlanetConfig config, SN.Vector3 dir, out SN.Vector3 normal)
    {
        normal = dir;
        dir = SN.Vector3.Normalize(dir);
        var t = SN.Vector3.Cross(MathF.Abs(dir.Y) > 0.95f ? SN.Vector3.UnitX : SN.Vector3.UnitY, dir);
        if (t.LengthSquared() < 1e-8f) t = SN.Vector3.UnitX;
        t = SN.Vector3.Normalize(t);
        var b = SN.Vector3.Normalize(SN.Vector3.Cross(dir, t));
        // Sample exact heightfield/cubemap with a meter-scaled ~4 m step rather than
        // quantized coarse LOD chunk triangles (which obliterate flattened pads at long range).
        float eps = Math.Clamp(4f / MathF.Max(1f, config.Radius), 0.00025f, 0.004f);
        var p0 = terrain.SampleLocalCrustPoint(dir);
        var pT = terrain.SampleLocalCrustPoint(SN.Vector3.Normalize(dir + t * eps));
        var pB = terrain.SampleLocalCrustPoint(SN.Vector3.Normalize(dir + b * eps));
        var n = SN.Vector3.Cross(pT - p0, pB - p0);
        if (n.LengthSquared() < 1e-8f) return false;
        n = SN.Vector3.Normalize(n);
        if (SN.Vector3.Dot(n, dir) < 0f) n = -n;
        normal = n;
        return true;
    }

    static void AlignLandmarkUp(GameObject go, SN.Vector3 localUp, float yawDeg)
    {
        var up = SN.Vector3.Normalize(localUp);
        var refAxis = MathF.Abs(up.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        var side = SN.Vector3.Cross(refAxis, up);
        if (side.LengthSquared() < 1e-8f)
        {
            refAxis = SN.Vector3.UnitX;
            side = SN.Vector3.Cross(refAxis, up);
        }
        side = SN.Vector3.Normalize(side);
        var fwd = SN.Vector3.Normalize(SN.Vector3.Cross(up, side));
        float yawRad = yawDeg * (MathF.PI / 180f);
        var yawedFwd = SN.Vector3.Normalize(side * MathF.Cos(yawRad) + fwd * MathF.Sin(yawRad));
        TransformUtil.AlignLocalUp(go.Transform, up, yawedFwd);
    }

    /// <summary>
    /// Shift so the mesh's lowest point sits on the crust (handles center-pivoted FBX).
    /// Snaps to <paramref name="crustLocal"/> before measuring so repeated calls during
    /// LOD re-seating are strictly idempotent and never undo prior lift/sink offsets.
    /// </summary>
    internal static void SeatLandmarkOnCrust(GameObject go, SN.Vector3 crustLocal, SN.Vector3 up, float extraSink = 0f)
    {
        up = SN.Vector3.Normalize(up);
        go.Transform.Position = new Vector3(crustLocal.X, crustLocal.Y, crustLocal.Z);
        if (!TryGetHierarchyMinAlongAxis(go, crustLocal, up, out float minAlong))
            return;

        // Put the lowest vertex on the pad with a small bite so the base meets the ground.
        float lift = -minAlong - 0.35f - MathF.Max(0f, extraSink);
        var pos = crustLocal + up * lift;
        go.Transform.Position = new Vector3(pos.X, pos.Y, pos.Z);
    }

    static float MeasureLocalHorizontalRadius(GameObject root, SN.Vector3 localUp)
    {
        var up = SN.Vector3.Normalize(localUp);
        var origin = new SN.Vector3(
            (float)root.Transform.Position.X,
            (float)root.Transform.Position.Y,
            (float)root.Transform.Position.Z);
        float max = 0f;
        void Walk(GameObject node, SN.Matrix4x4 parentW)
        {
            var W = TransformUtil.WorldFromTransform(node.Transform) * parentW;
            foreach (var b in node.Behaviors)
            {
                if (b is not MeshFilter mf || mf.Mesh?.Vertices is not { Length: > 0 } vtx)
                    continue;
                int step = Math.Max(1, vtx.Length / 128);
                for (int i = 0; i < vtx.Length; i += step)
                {
                    var p = SN.Vector3.Transform(vtx[i], W);
                    var d = p - origin;
                    d -= up * SN.Vector3.Dot(d, up);
                    float len = d.Length();
                    if (len > max) max = len;
                }
            }
            foreach (var c in node.Children)
                Walk(c, W);
        }
        Walk(root, SN.Matrix4x4.Identity);
        return max;
    }

    static bool TryGetHierarchyMinAlongAxis(GameObject root, SN.Vector3 origin, SN.Vector3 axis, out float minAlong)
        => TryGetHierarchyBoundsAlongAxis(root, origin, axis, out minAlong, out _);

    static bool TryGetHierarchyBoundsAlongAxis(GameObject root, SN.Vector3 origin, SN.Vector3 axis, out float minAlong, out float maxAlong)
    {
        float bestMin = float.MaxValue;
        float bestMax = float.MinValue;
        axis = SN.Vector3.Normalize(axis);
        bool any = false;
        void Walk(GameObject node, SN.Matrix4x4 parentW)
        {
            var W = TransformUtil.WorldFromTransform(node.Transform) * parentW;
            foreach (var b in node.Behaviors)
            {
                if (b is not MeshFilter mf || mf.Mesh?.Vertices is not { Length: > 0 } vtx)
                    continue;
                float ax = W.M11 * axis.X + W.M12 * axis.Y + W.M13 * axis.Z;
                float ay = W.M21 * axis.X + W.M22 * axis.Y + W.M23 * axis.Z;
                float az = W.M31 * axis.X + W.M32 * axis.Y + W.M33 * axis.Z;
                float lowest = float.MaxValue;
                float highest = float.MinValue;
                for (int i = 0; i < vtx.Length; i++)
                {
                    ref readonly var p = ref vtx[i];
                    float h = p.X * ax + p.Y * ay + p.Z * az;
                    if (h < lowest) lowest = h;
                    if (h > highest) highest = h;
                }
                float shift = (W.M41 - origin.X) * axis.X
                              + (W.M42 - origin.Y) * axis.Y
                              + (W.M43 - origin.Z) * axis.Z;
                lowest += shift;
                highest += shift;
                if (lowest < bestMin) bestMin = lowest;
                if (highest > bestMax) bestMax = highest;
                any = true;
            }
            foreach (var c in node.Children)
                Walk(c, W);
        }
        Walk(root, SN.Matrix4x4.Identity);
        minAlong = bestMin;
        maxAlong = bestMax;
        return any;
    }

    /// <summary>
    /// Same clear used by placed props: a <see cref="VegetationClearZone"/> sized to the
    /// building footprint so grass and streamed trees are removed inside the model.
    /// </summary>
    static void AttachLandmarkClearZone(GameObject go, SN.Vector3 localUp)
    {
        float radius = MeasureWorldHorizontalRadius(go, localUp);
        var zone = go.AddBehavior<VegetationClearZone>();
        zone.Radius = Math.Clamp(MathF.Max(radius * 0.72f, 3f), 2f, 80f);
    }

    static void RegisterRoofShelter(string key, GameObject go, SN.Vector3 localUp)
    {
        var rootW = SceneGraphUtil.AccumulateWorld(go);
        var origin = new SN.Vector3(rootW.M41, rootW.M42, rootW.M43);
        var up = SN.Vector3.TransformNormal(localUp, rootW);
        up = up.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(up) : SN.Vector3.UnitY;

        float minH = float.MaxValue, maxH = float.MinValue, maxR = 0f;
        void Walk(GameObject node)
        {
            var W = SceneGraphUtil.AccumulateWorld(node);
            foreach (var b in node.Behaviors)
            {
                if (b is not MeshFilter mf || mf.Mesh?.Vertices is not { Length: > 0 } vtx)
                    continue;
                for (int i = 0; i < vtx.Length; i += 8)
                {
                    var p = SN.Vector3.Transform(vtx[i], W);
                    var d = p - origin;
                    float h = SN.Vector3.Dot(d, up);
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;
                    var lateral = d - up * h;
                    float r = lateral.Length();
                    if (r > maxR) maxR = r;
                }
            }
            foreach (var c in node.Children)
                Walk(c);
        }
        Walk(go);
        if (maxH <= minH)
            return;
        RemoveRoofShelter(key);
        // Stay inside the walls. A little under the roof so the top face itself is not "indoors".
        float radius = MathF.Max(1.5f, maxR * 0.78f);
        s_roofs.Add(new RoofShelter
        {
            Key = key,
            Owner = go,
            Origin = origin,
            Up = up,
            RadiusSq = radius * radius,
            MinH = minH + 0.4f,
            MaxH = maxH - 0.35f
        });
    }

    static void RemoveRoofShelter(string key)
    {
        for (int i = s_roofs.Count - 1; i >= 0; i--)
        {
            if (s_roofs[i].Key == key)
                s_roofs.RemoveAt(i);
        }
    }

    static float MeasureWorldHorizontalRadius(GameObject root, SN.Vector3 localUp)
    {
        var rootW = SceneGraphUtil.AccumulateWorld(root);
        var origin = new SN.Vector3(rootW.M41, rootW.M42, rootW.M43);
        var up = SN.Vector3.TransformNormal(localUp, rootW);
        up = up.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(up) : SN.Vector3.UnitY;
        float max = 0f;
        void Walk(GameObject node)
        {
            var W = SceneGraphUtil.AccumulateWorld(node);
            foreach (var b in node.Behaviors)
            {
                if (b is not MeshFilter mf || mf.Mesh?.Vertices is not { Length: > 0 } vtx)
                    continue;
                for (int i = 0; i < vtx.Length; i += 6)
                {
                    var p = SN.Vector3.Transform(vtx[i], W);
                    var d = p - origin;
                    d -= up * SN.Vector3.Dot(d, up);
                    float len = d.Length();
                    if (len > max) max = len;
                }
            }
            foreach (var c in node.Children)
                Walk(c);
        }
        Walk(root);
        return max;
    }

    static GameObject? TryInstantiatePoiAsset(string path)
    {
        try
        {
            string normalized = path.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string resolved = normalized;
            if (!Path.IsPathRooted(resolved))
            {
                string? root = ProjectService.Current?.RootPath;
                if (!string.IsNullOrEmpty(root))
                {
                    string candidate = Path.Combine(root, normalized);
                    if (File.Exists(candidate))
                        resolved = candidate;
                }
                if (!File.Exists(resolved))
                {
                    string dataCandidate = Path.Combine(AppContext.BaseDirectory, "Data", normalized);
                    if (File.Exists(dataCandidate))
                        resolved = dataCandidate;
                }
            }
            if (!File.Exists(resolved))
            {
                if (s_warnedPoiPaths.Add(path))
                    Log.Warning($"[LandmarkPOI] Asset not found: '{path}' (resolved='{resolved}')");
                return null;
            }

            string ext = Path.GetExtension(resolved);
            if (ext.Equals(".prefab", StringComparison.OrdinalIgnoreCase))
                return Prefab.Load(resolved)?.Instantiate();
            return ModelImporter.ImportModel(resolved);
        }
        catch (Exception ex)
        {
            if (s_warnedPoiPaths.Add(path))
                Log.Warning($"[LandmarkPOI] Failed to load '{path}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Mesh colliders for every imported layer (walls + glass). Glass panes are thin
    /// but still need collision so the player cannot walk through windows.
    /// </summary>
    static void EnsureLandmarkColliders(GameObject root)
        => EnsureLandmarkCollidersForTokens(root, "door");

    static void EnsureLandmarkCollidersForTokens(GameObject root, string? passThroughTokens)
    {
        string[] skipTokens = string.IsNullOrWhiteSpace(passThroughTokens)
            ? Array.Empty<string>()
            : passThroughTokens.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        bool IsPassThrough(GameObject node)
        {
            for (int i = 0; i < node.Behaviors.Count; i++)
            {
                if (node.Behaviors[i] is TriggerVolume) return true;
                if (node.Behaviors[i] is Collider col && col.IsTrigger) return true;
            }
            if (!string.IsNullOrEmpty(node.Name))
            {
                for (int i = 0; i < skipTokens.Length; i++)
                {
                    if (node.Name.Contains(skipTokens[i], StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        void Walk(GameObject node)
        {
            // With no explicit targets, MeshCollider uses every enabled mesh on its
            // node. Binding only the last filter drops the wall/floor layer of multi-part FBXs.
            if (!IsPassThrough(node)
                && node.Behaviors.Any(b => b is MeshFilter { Mesh: not null })
                && !node.Behaviors.Any(b => b is MeshCollider))
            {
                node.AddBehavior<MeshCollider>();
            }

            for (int i = 0; i < node.Children.Count; i++)
                Walk(node.Children[i]);
        }
        Walk(root);
        bool marked = false;
        var behaviors = root.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] is LandmarkSolid)
            {
                marked = true;
                break;
            }
        }
        if (!marked)
            root.AddBehavior<LandmarkSolid>();
    }

    void ClearStreamedObjects()
    {
        foreach (var se in _activeEmitters.Values)
            DestroyStreamed(se.Go);
        foreach (var sp in _activePois.Values)
            DestroyStreamed(sp.Go);
        _activeEmitters.Clear();
        _activePois.Clear();
        _rejectedPoiCells.Clear();
        s_roofs.Clear();
        GetComponent<PlanetTerrain>()?.ClearRuntimeLandmarkPads();

        _streamSeeds.Clear();
        _streamWaiting.Clear();
        _streamVisited.Clear();
        _plannedFall = null;
        _waterfallSearchTicks = 0;
        _waterfallDryTicks = 0;
        _waterfallRelax = 0;
        _waterfallFaulted = false;

        if (_waterfallRoot != null)
        {
            DestroyStreamed(_waterfallRoot);
            _waterfallRoot = null;
            SceneService.NotifyChanged(markDirty: false);
        }
        else if (gameObject != null)
        {
            for (int i = gameObject.Children.Count - 1; i >= 0; i--)
            {
                var c = gameObject.Children[i];
                if (c != null && c.Name == WaterfallRootName)
                    DestroyStreamed(c);
            }
        }
    }

    public string MakeCellKey(int face, float u, float v)
        => MakeCellKey(face, u, v, Math.Max(1, CellsPerEdge));

    public static string MakeCellKey(int face, float u, float v, int cellsPerEdge)
    {
        int edge = Math.Max(1, cellsPerEdge);
        int cu = Math.Clamp((int)(u * edge), 0, edge - 1);
        int cv = Math.Clamp((int)(v * edge), 0, edge - 1);
        return $"{face}:{cu}:{cv}";
    }

    public static (int cu, int cv) CellCoords(float u, float v, int cellsPerEdge = CellsPerFaceEdge)
    {
        int edge = Math.Max(1, cellsPerEdge);
        return (Math.Clamp((int)(u * edge), 0, edge - 1), Math.Clamp((int)(v * edge), 0, edge - 1));
    }

    /// <summary>Stable hash for clustered patchiness tests inside a cell.</summary>
    public static float PatchNoise01(SN.Vector3 dir, int seed)
    {
        float x = dir.X * 12.9898f + dir.Y * 78.233f + dir.Z * 37.719f + seed * 0.13f;
        float s = MathF.Sin(x) * 43758.5453f;
        return s - MathF.Floor(s);
    }
}
