#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game_Engine.Core.AI;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Importers;
using Game_Engine.Core.Physics;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// Places biome-graph fauna on the crust and walks them with the pack's idle/walk clips.
/// Species Id resolves to Assets/Animals/Models/{Species}_Rig.fbx.
/// </summary>
[ComponentCategory("Environment")]
public sealed class PlanetFaunaTableBehavior : Behavior
{
    FaunaLayerRecipe[] _layers = Array.Empty<FaunaLayerRecipe>();
    LayerInfo[] _layerInfo = Array.Empty<LayerInfo>();
    readonly List<HerdAnimal> _herd = new();
    readonly Dictionary<string, SpeciesAssets> _species = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _missing = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, RigTemplate> s_templates = new(StringComparer.OrdinalIgnoreCase);
    static readonly System.Collections.Concurrent.ConcurrentQueue<RigTemplate> s_pendingImports = new();
    static int s_importerRunning;
    readonly List<MeshFilter> _filterScratch = new();
    readonly List<MeshRenderer> _rendererScratch = new();
    readonly Dictionary<string, string[]> _dirFiles = new(StringComparer.OrdinalIgnoreCase);
    PlanetNavGrid? _landNavGrid;
    PlanetNavGrid? _aquaticNavGrid;
    PlanetNavGrid? _bakingGrid;
    PlanetNavGrid? _spareNavGrid;
    bool _bakingAquatic;
    int _navGeneration;
    int _pathSearchesLeft;
    float _navBakeCooldown;
    GameObject? _root;
    float _spawnWait;
    /// <summary>After a kill, block refill spawns so a new animal does not pop next to the player.</summary>
    float _killRespawnLock;
    bool _loggedIdle;
    PlanetTerrain? _terrain;
    PlanetLifeStreaming? _life;
    RigidbodyPlayer? _player;
    float _playerSearchWait;
    /// <summary>Layer the next spawn pass starts on, so one layer with no room does not hold up the rest.</summary>
    int _nextLayer;
    int _spawnPass;
    int _lateFrameSkips;
    readonly List<BiomeDefinition> _homeBiomeScratch = new(4);
    readonly List<BiomeDefinition> _surfaceBiomeScratch = new(4);
    static readonly Random s_rng = new();

    /// <summary>Spot searches run per spawn pass. Kept to 1 so failed searches spread smoothly across passes.</summary>
    const int MaxSpotSearchesPerPass = 1;
    const float FailedSearchRetrySec = 3f;
    const float FailedSearchMoveM = 15f;

#if XBOX_UWP
    [Persist] public int MaxTotalActiveFauna { get; set; } = 12;
    [Persist] public int MaxPerSpecies { get; set; } = 2;
#else
    [Persist] public int MaxTotalActiveFauna { get; set; } = 24;
    [Persist] public int MaxPerSpecies { get; set; } = 3;
#endif
    /// <summary>World distance from the player/camera beyond which active fauna despawn to free slots.</summary>
    [Persist] public float DespawnRadius { get; set; } = 120f;
    /// <summary>Subfolder under Assets/ searched when a FaunaLayer does not specify an explicit ModelPath.</summary>
    [Persist] public string FaunaAssetsFolder { get; set; } = "Animals";
    /// <summary>Drive fauna steering and reactions via composable <see cref="BehaviorTree"/> graphs.</summary>
    [Persist] public bool UseBehaviorTreeAi { get; set; } = true;
    /// <summary>Route fauna around cliffs, water/lava hazards, and solid buildings using a local tangent-plane <see cref="PlanetNavGrid"/>.</summary>
    [Persist] public bool UsePlanetNavGrid { get; set; } = true;
    /// <summary>Cell size in meters for the shared local tangent-plane navigation grid.</summary>
    [Persist] public float NavGridCellSize { get; set; } = 3.0f;
    /// <summary>Grid width and height in cells for the shared local tangent-plane navigation grid.</summary>
    [Persist] public int NavGridCells { get; set; } = 25;

    public FaunaLayerRecipe[] Layers => _layers;
    bool _habitatResolvedFromPlanet;

    public void Bind(FaunaLayerRecipe[]? layers)
    {
        _layers = layers ?? Array.Empty<FaunaLayerRecipe>();
        _layerInfo = new LayerInfo[_layers.Length];
        var planetBiomes = GetComponent<PlanetTerrain>()?.Config?.Biomes;
        _habitatResolvedFromPlanet = planetBiomes is { Length: > 0 };
        for (int i = 0; i < _layers.Length; i++)
        {
            var layer = _layers[i];
            string species = (layer?.SpeciesId ?? "").Trim();
            var mask = string.IsNullOrWhiteSpace(layer?.BiomeMask)
                ? Array.Empty<string>()
                : layer!.BiomeMask.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            _layerInfo[i] = new LayerInfo
            {
                Species = species,
                ModelPath = (layer?.ModelPath ?? "").Trim(),
                Aquatic = ResolveIsAquatic(layer, mask, planetBiomes),
                Mask = mask
            };
        }
        _nextLayer = 0;
        _lateFrameSkips = 0;
        // A new bind looks at the asset folders afresh.
        _dirFiles.Clear();
        _species.Clear();
        _missing.Clear();
        ClearHerd();
#if XBOX_UWP
        // Biome streaming already holds the first frames. A long extra wait
        // left the player standing in an empty biome.
        _spawnWait = 1.5f;
#else
        _spawnWait = 0f;
#endif
        _killRespawnLock = 0f;
        _loggedIdle = false;
        if (_layers.Length > 0)
            Log.Info($"[Fauna] Bound {_layers.Length} layer(s): {string.Join(", ", _layers.Select(l => l?.SpeciesId ?? "?"))}.");
    }

    public float HerdSpacingOrDefault(int index, float fallback = 18f)
    {
        if (index < 0 || index >= _layers.Length) return fallback;
        float s = _layers[index].HerdSpacing;
        return s > 0.5f ? s : fallback;
    }

    public override void OnEnable()
    {
        base.OnEnable();
        if (gameObject == null) return;

        // Graph apply used to add a second copy before the saved component was restored.
        // Keep the earliest one on this object and drop the rest.
        var behaviors = gameObject.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] is not PlanetFaunaTableBehavior existing) continue;
            if (ReferenceEquals(existing, this)) break;
            gameObject.RemoveBehavior(this);
            return;
        }

        var layers = GetComponent<PlanetTerrain>()?.CompiledFaunaLayers;
        if (layers != null)
            Bind(layers);
    }

    public override void OnDisable() => ClearHerd();

    public override void OnDestroy() => ClearHerd();

    public override void Update()
    {
        if (!SceneService.PlayMode || _layers.Length == 0) return;
        if (_terrain == null || _terrain.gameObject != gameObject)
        {
            _terrain = GetComponent<PlanetTerrain>();
            _life = GetComponent<PlanetLifeStreaming>();
        }
        var terrain = _terrain;
        if (terrain == null || terrain.Config == null) return;
        if (terrain.Config.CameraIsFarFromPlanet && _herd.Count == 0) return;
        if (!_habitatResolvedFromPlanet && terrain.Config.Biomes is { Length: > 0 } liveBiomes)
        {
            for (int i = 0; i < _layers.Length && i < _layerInfo.Length; i++)
                _layerInfo[i].Aquatic = ResolveIsAquatic(_layers[i], _layerInfo[i].Mask, liveBiomes);
            _habitatResolvedFromPlanet = true;
        }

        float dt = Math.Max(0f, Time.deltaTime);
#if XBOX_UWP
        // Assimp + GPU uploads while biome maps are still landing reboots Dev Mode.
        if (SceneRenderer.BiomeTexturesStreaming)
            return;
#endif
        SN.Vector3 center = terrain.GetWorldCenter();
        bool haveCam = TryPlayerAnchor(terrain, center, out var anchor);
        SN.Vector3 camDir = haveCam ? SN.Vector3.Normalize(anchor - center) : SN.Vector3.UnitY;
        float despawnR = MathF.Max(25f, DespawnRadius);
        float despawnSq = despawnR * despawnR;
        float worldRadius = MathF.Max(1f, terrain.Config.EffectiveWorldRadius);
        // The camera's cell is the same for the whole herd this frame.
        int edge = StreamingCellsPerEdge();
        var camCell = haveCam ? CellFor(camDir, edge) : default;

        _navBakeCooldown = MathF.Max(0f, _navBakeCooldown - dt);
        _pathSearchesLeft = MaxPathSearchesPerFrame;
        if (UseBehaviorTreeAi && UsePlanetNavGrid && haveCam && _herd.Count > 0 && terrain.HasBakedStandSurface)
            UpdateNavGridsBudgeted(terrain, anchor);

        bool hasSun = false;
        SN.Vector3 sunDir = SN.Vector3.UnitY;
        float timeOfDay01 = 0f;
        if (UseBehaviorTreeAi && _herd.Count > 0)
        {
            ReadAtmosphereDayNight(terrain, out hasSun, out sunDir, out timeOfDay01);
        }

        for (int i = _herd.Count - 1; i >= 0; i--)
        {
            var animal = _herd[i];
            if (animal.Go == null || animal.Go.Parent == null)
            {
                // Combat (or other) destroyed the host — do not instantly refill that slot.
                _herd.RemoveAt(i);
                ArmKillRespawnLock();
                continue;
            }
            if (haveCam && (!CellInCameraRing(animal, camCell, camDir, despawnR, worldRadius)
                || SN.Vector3.DistanceSquared(animal.WorldPos, anchor) > despawnSq))
            {
                DespawnAnimal(animal);
                _herd.RemoveAt(i);
                continue;
            }
            if (!animal.Go.Enabled)
                animal.Go.Enabled = true;
            StepAnimal(terrain, animal, dt, haveCam, anchor, hasSun, sunDir, timeOfDay01);
            // Only a walking animal changes cell.
            if (animal.Cell.Edge != edge || animal.Dir != animal.CellDir)
            {
                animal.Cell = CellFor(animal.Dir, edge);
                animal.CellDir = animal.Dir;
            }
        }

        // If the cap was lowered at runtime, trim the farthest animals first.
        int maxTotal = Math.Max(0, MaxTotalActiveFauna);
        while (_herd.Count > maxTotal)
        {
            int dropIdx = _herd.Count - 1;
            if (haveCam)
            {
                float farSq = -1f;
                for (int i = 0; i < _herd.Count; i++)
                {
                    float dSq = SN.Vector3.DistanceSquared(_herd[i].WorldPos, anchor);
                    if (dSq > farSq) { farSq = dSq; dropIdx = i; }
                }
            }
            DespawnAnimal(_herd[dropIdx]);
            _herd.RemoveAt(dropIdx);
        }

        _playerSearchWait -= dt;
        _spawnWait -= dt;
        _killRespawnLock = Math.Max(0f, _killRespawnLock - dt);
        if (_spawnWait > 0f || _killRespawnLock > 0f) return;
        // Defer spawning on a sudden frame hitch, but never permanently starve fauna when
        // Play Mode runs steadily below 25 FPS (common on large planets with dense foliage).
        if (dt > 0.08f && _lateFrameSkips < 2)
        {
            _lateFrameSkips++;
            return;
        }
        _lateFrameSkips = 0;
#if XBOX_UWP
        _spawnWait = 0.45f;
#else
        _spawnWait = 0.75f;
#endif
        TrySpawnOne(terrain);
    }

    /// <summary>Random lockout after a kill so replacements do not appear on top of the player.</summary>
    void ArmKillRespawnLock()
    {
        // Stack locks if several die quickly; each kill adds ~8–22s, capped.
        float add = 8f + (float)s_rng.NextDouble() * 14f;
        _killRespawnLock = Math.Min(45f, _killRespawnLock + add);
        _spawnWait = Math.Max(_spawnWait, 1.5f);
    }

    void TrySpawnOne(PlanetTerrain terrain)
    {
        // Counting the herd is cheap. The player lookup and spot search are not,
        // so only pay for them when a layer still wants an animal it can load.
        bool any = false;
        bool anchored = false;
        var center = SN.Vector3.Zero;
        var camDir = SN.Vector3.UnitY;
        float failMoveSq = 0f;
        float now = Time.time;
        int searches = 0;
        int count = _layers.Length;
        if (_layerInfo.Length != count) return;
        int maxTotal = Math.Max(0, MaxTotalActiveFauna);
        if (maxTotal == 0 || _herd.Count >= maxTotal) return;
        int maxPerSpecies = Math.Max(1, MaxPerSpecies);

        // The search budget used to be spent on Deer while the player stood in the ocean,
        // or on Crocodile while standing on dry inland hills classified as Ocean at low
        // normalized altitude. Match the player's actual habitat (dry land vs water).
        _homeBiomeScratch.Clear();
        bool homeSubmerged = false;
        var homeCenter = terrain.GetWorldCenter();
        if (TryPlayerAnchor(terrain, homeCenter, out var homeAnchor))
        {
            var homeDir = homeAnchor - homeCenter;
            if (homeDir.LengthSquared() > 1e-6f)
            {
                var homeNorm = SN.Vector3.Normalize(homeDir);
                float homeR = terrain.SampleStandWorldRadius(homeNorm);
                homeSubmerged = IsSubmerged(terrain, homeNorm, 0.8f, homeR);
                TryReadSurfaceBiomes(terrain, homeNorm, false, homeSubmerged, _homeBiomeScratch, out _, out _);
            }
        }
        bool homeOnly = _homeBiomeScratch.Count > 0 && (_spawnPass++ % 3) != 2;

        for (int step = 0; step < count; step++)
        {
            int li = (_nextLayer + step) % count;
            var layer = _layers[li];
            if (layer == null || layer.Density <= 0.001f) continue;
            var info = _layerInfo[li];
            string species = info.Species;
            if (species.Length == 0) continue;
            any = true;
            if (_missing.Contains(species)) continue;
            if (homeOnly)
            {
                if (info.Aquatic != homeSubmerged) continue;
                if (!AllowsAnyBiome(layer, info.Mask, _homeBiomeScratch)) continue;
            }

            float fish = info.Aquatic ? AquaticFishScale(terrain) : 1f;
            float scaledDensity = layer.Density * fish;
            if (scaledDensity <= 0.001f) continue;
            int want = Math.Clamp((int)MathF.Ceiling(scaledDensity * 12f), 1, maxPerSpecies);
            int have = 0;
            for (int i = 0; i < _herd.Count; i++)
                if (string.Equals(_herd[i].Species, species, StringComparison.OrdinalIgnoreCase))
                    have++;
            if (have >= want) continue;
            var assets = ResolveSpecies(species, info.ModelPath);
            if (assets == null) continue;

            // The rig imports on a worker. Until it lands there is nothing to place.
            var rig = PeekTemplate(assets.ModelPath);
            if (rig != null && rig.Failed)
            {
                Log.Warning($"[Fauna] {species} import failed: {rig.Error}");
                _missing.Add(species);
                // Not kept as failed for good: the next play session gets a fresh try.
                lock (s_templates)
                    s_templates.Remove(assets.ModelPath);
                continue;
            }
            if (rig != null && !rig.Loaded) continue;

            // A landed rig still has to be turned into something animals are copied from.
            // That is two steps of game-thread work, taken one per pass so neither shares
            // a frame with a spawn.
            if (rig != null && !rig.Ready)
            {
                PrepareRig(rig, assets, species);
                _nextLayer = li;
                return;
            }

            if (!anchored)
            {
                center = terrain.GetWorldCenter();
                if (!TryPlayerAnchor(terrain, center, out var anchor))
                {
                    LogIdle("no player position yet");
                    return;
                }
                camDir = SN.Vector3.Normalize(anchor - center);
                float worldR = Math.Max(1f, (anchor - center).Length());
                failMoveSq = (FailedSearchMoveM / worldR) * (FailedSearchMoveM / worldR);
                anchored = true;
            }

            // The candidate spots come from the species, the herd size and where the player
            // stands. Until one of those changes, a search that found no ground finds none again.
            // (A wait longer than the retry window means the play clock restarted.)
            if (now < info.RetryAt
                && info.RetryAt - now <= FailedSearchRetrySec
                && info.FailedHerd == _herd.Count
                && (camDir - info.FailedDir).LengthSquared() < failMoveSq)
                continue;
            if (searches >= MaxSpotSearchesPerPass)
            {
                _nextLayer = li;
                return;
            }
            searches++;

            float spacing = layer.HerdSpacing > 0.5f ? layer.HerdSpacing : 18f;
            if (!TryPickSpot(terrain, camDir, center, info, spacing, layer, out var dir, out var pos, out var biomeName))
            {
                info.RetryAt = now + FailedSearchRetrySec;
                info.FailedHerd = _herd.Count;
                info.FailedDir = camDir;
                continue;
            }

            // Import only species that have somewhere to stand near the player.
            if (rig == null)
            {
#if XBOX_UWP
                // One file at a time. Queuing the rest of the table is what froze the run.
                if (System.Threading.Volatile.Read(ref s_importerRunning) != 0 || !s_pendingImports.IsEmpty)
                {
                    _nextLayer = li;
                    return;
                }
#endif
                RequestTemplate(assets, species);
#if XBOX_UWP
                _nextLayer = li;
                return;
#else
                continue;
#endif
            }

            if (!TrySpawn(terrain, layer, info, assets, rig, dir, pos))
                continue;
            Log.Info($"[Fauna] {species} on {biomeName}.");
            _nextLayer = (li + 1) % count;
            return;
        }
        if (!any)
            LogIdle("graph has no fauna layers");
    }

    bool TryPlayerAnchor(PlanetTerrain terrain, SN.Vector3 center, out SN.Vector3 anchor)
    {
        anchor = default;
        // A scene-wide behavior search walks every rig bone up to the root.
        // Keep the player we found and only look again if it goes away.
        if (_player == null || _player.gameObject == null || !_player.IsActiveAndEnabled)
        {
            _player = null;
            if (_playerSearchWait <= 0f)
            {
                _playerSearchWait = 2f;
                _player = SceneQuery.FindBehaviors<RigidbodyPlayer>().FirstOrDefault(p => p?.gameObject != null);
            }
        }
        if (_player?.gameObject != null)
        {
            var pos = SceneGraphUtil.AccumulateWorld(_player.gameObject).Translation;
            if ((pos - center).LengthSquared() > 16f)
            {
                anchor = pos;
                return true;
            }
        }
        anchor = terrain.LastCameraPosition;
        return (anchor - center).LengthSquared() > 16f;
    }

    bool TryPickSpot(PlanetTerrain terrain, SN.Vector3 camDir, SN.Vector3 center, LayerInfo info,
        float spacing, FaunaLayerRecipe layer, out SN.Vector3 dir, out SN.Vector3 pos, out string biomeName)
    {
        dir = camDir;
        pos = default;
        biomeName = "";
        float stand = terrain.SampleStandWorldRadius(camDir);
        if (stand < 1f)
        {
            LogIdle("heightfield unavailable");
            return false;
        }

        string species = info.Species;
        string last = "";
        bool wantNote = !_loggedIdle && _herd.Count == 0;
        bool aquatic = info.Aquatic;
        int edge = StreamingCellsPerEdge();
        for (int attempt = 0; attempt < 4; attempt++)
        {
            float ang = (Hash01(species, _herd.Count * 17 + attempt * 13) * 2f - 1f) * MathF.PI;
            // Keep replacements off the player's toes (was ~8 m on land — felt like instant respawn).
            float reach = aquatic ? 90f : 70f;
            float dist = attempt == 0
                ? (aquatic ? 32f : 28f)
                : Math.Clamp(22f + Hash01(species, 90 + attempt) * reach, 22f, reach);
            var tangent = Tangent(camDir, ang);
            dir = SN.Vector3.Normalize(camDir + tangent * (dist / stand));
            if (!TryReadSurfaceBiomes(terrain, dir, wantNote, aquatic, _surfaceBiomeScratch, out float ground, out last))
                continue;
            BiomeDefinition? matched = FindAllowedBiome(layer, info.Mask, _surfaceBiomeScratch);
            if (matched == null)
                continue;
            biomeName = matched.Name ?? "land";
            // Biome name "Ocean" still covers dry shore. Swimmers need real water.
            if (aquatic)
            {
                if (!IsSubmerged(terrain, dir, 1.2f, ground)) continue;
            }
            else if (IsSubmerged(terrain, dir, 0.35f, ground))
                continue;
            if (ground < 1f) continue;
            pos = center + dir * ground;
            if (TooClose(species, pos, Math.Clamp(spacing, 4f, 36f))) continue;
            var cell = CellFor(dir, edge);
            if (cell.IsSet && SpeciesOccupiesCell(species, cell)) continue;
            return true;
        }
        LogIdle($"no {(aquatic ? "water" : "land")} spot for {species} ({last})");
        return false;
    }

    static bool AllowsAnyBiome(FaunaLayerRecipe layer, string[] mask, List<BiomeDefinition> biomes)
        => FindAllowedBiome(layer, mask, biomes) != null;

    static BiomeDefinition? FindAllowedBiome(FaunaLayerRecipe layer, string[] mask, List<BiomeDefinition> biomes)
    {
        for (int i = 0; i < biomes.Count; i++)
        {
            if (AllowsBiome(layer, mask, biomes[i]))
                return biomes[i];
        }
        return null;
    }

    /// <summary>
    /// Collect candidate biomes at <paramref name="dir"/> for fauna placement.
    /// On dry land (<paramref name="allowUnderwater"/> false), <see cref="BiomeDefinition.SpawnWater"/>
    /// biomes are excluded so low normalized altitude on large planets (with tall boosted mountains)
    /// never turns dry inland plains into "Ocean" and starves land fauna.
    /// </summary>
    internal static bool TryReadSurfaceBiomes(
        PlanetTerrain terrain,
        SN.Vector3 dir,
        bool wantNote,
        bool allowUnderwater,
        List<BiomeDefinition> dst,
        out float worldR,
        out string note)
    {
        dst.Clear();
        note = "";
        worldR = terrain.SampleStandWorldRadius(dir);
        if (terrain.Config == null)
        {
            note = "no planet config";
            return false;
        }
        float localR = terrain.WorldToLocalLength(worldR);
        float sea = terrain.Config.SeaLevel;
        if (!allowUnderwater && localR < sea + 0.15f)
        {
            if (wantNote) note = $"below sea {localR:F1} < {sea:F1}";
            return false;
        }
        float height = localR - terrain.Config.Radius;
        CollectSurfaceBiomes(terrain, dir, height, allowUnderwater, dst);
        if (wantNote)
        {
            float alt = terrain.Map?.NormalizeAltitude(height) ?? -1f;
            string top = dst.Count > 0 ? dst[0].Name : "none";
            note = $"{top} h={height:F1} alt={alt:F2}";
        }
        return dst.Count > 0;
    }

    /// <summary>
    /// Resolve the active biomes at (<paramref name="dir"/>, <paramref name="height"/>).
    /// Prefers the memoized <see cref="BiomeMap.GetBiomes(SN.Vector3, float)"/> blend so planets
    /// with more than 8 biomes do not collapse indices 7..N into slot 7, and filters out
    /// <see cref="BiomeDefinition.SpawnWater"/> biomes when sampling dry land.
    /// </summary>
    internal static void CollectSurfaceBiomes(
        PlanetTerrain terrain,
        SN.Vector3 dir,
        float height,
        bool allowUnderwater,
        List<BiomeDefinition> dst)
    {
        dst.Clear();
        var map = terrain.Map;
        if (map != null)
        {
            float alt = map.NormalizeAltitude(height);
            var blends = map.GetBiomes(dir, alt);
            if (blends != null && blends.Length > 0)
            {
                CollectFilteredBlends(blends, allowUnderwater, dst);
                if (dst.Count > 0) return;
            }
        }

        var cubemap = terrain.SurfaceCubemap;
        var biomes = terrain.Config?.Biomes;
        if (cubemap != null && terrain.HasBakedStandSurface && biomes != null && biomes.Length > 0)
        {
            Span<float> w = stackalloc float[PlanetSurfaceCubemap.SplatLayerCount];
            cubemap.SampleSplatWeights(dir, w);
            float total = 0f;
            for (int i = 0; i < w.Length; i++)
            {
                if (w[i] <= 0.01f) continue;
                var b = MatchBiomeForSplatSlot(biomes, i, allowUnderwater);
                if (b != null) total += w[i];
            }
            if (total > 1e-4f)
            {
                // Order strongest-first without allocating.
                for (int pass = 0; pass < 4; pass++)
                {
                    int bestSlot = -1;
                    float bestW = 0.01f;
                    BiomeDefinition? bestBiome = null;
                    for (int i = 0; i < w.Length; i++)
                    {
                        if (w[i] <= bestW) continue;
                        var b = MatchBiomeForSplatSlot(biomes, i, allowUnderwater);
                        if (b == null || dst.Contains(b)) continue;
                        bestW = w[i];
                        bestSlot = i;
                        bestBiome = b;
                    }
                    if (bestSlot < 0 || bestBiome == null) break;
                    if (dst.Count > 0 && bestW / total < 0.12f) break;
                    dst.Add(bestBiome);
                }
            }
        }
    }

    internal static void CollectFilteredBlends(BiomeBlend[] blends, bool allowUnderwater, List<BiomeDefinition> dst)
    {
        dst.Clear();
        float keptTotal = 0f;
        for (int i = 0; i < blends.Length; i++)
        {
            var b = blends[i].Biome;
            if (b == null || blends[i].Weight <= 0.001f) continue;
            if (!allowUnderwater && b.SpawnWater) continue;
            keptTotal += blends[i].Weight;
        }
        if (keptTotal <= 1e-4f) return;

        for (int i = 0; i < blends.Length; i++)
        {
            var b = blends[i].Biome;
            if (b == null || blends[i].Weight <= 0.001f) continue;
            if (!allowUnderwater && b.SpawnWater) continue;
            // Always keep the strongest eligible biome, plus meaningful secondary biomes
            // (>= 12% of eligible weight) so land animals spawn across transition meadows.
            if (dst.Count == 0 || blends[i].Weight / keptTotal >= 0.12f)
                dst.Add(b);
        }
    }

    static BiomeDefinition? MatchBiomeForSplatSlot(BiomeDefinition[] biomes, int slot, bool allowUnderwater)
    {
        BiomeDefinition? fallback = null;
        for (int i = 0; i < biomes.Length; i++)
        {
            var b = biomes[i];
            if (b == null) continue;
            if (!allowUnderwater && b.SpawnWater) continue;
            if (b.BiomeIndex == slot) return b;
            if (fallback == null && Math.Clamp((int)b.BiomeIndex, 0, PlanetSurfaceCubemap.SplatLayerCount - 1) == slot)
                fallback = b;
        }
        return fallback;
    }

    void LogIdle(string reason)
    {
        if (_loggedIdle || _herd.Count > 0) return;
        _loggedIdle = true;
        Log.Info($"[Fauna] Not spawned yet: {reason}. Layers={_layers.Length}.");
    }

    bool TrySpawn(PlanetTerrain terrain, FaunaLayerRecipe layer, LayerInfo info, SpeciesAssets assets,
        RigTemplate rig, SN.Vector3 dir, SN.Vector3 pos)
    {
        string species = info.Species;
        bool usedPrototype = rig.Prototype != null;
        GameObject model;
        try
        {
            model = NewAnimal(rig, assets.ModelPath);
        }
        catch (Exception ex)
        {
            Log.Warning($"[Fauna] {species} import failed: {ex.Message}");
            _missing.Add(species);
            return false;
        }

        var host = new GameObject(species);
        EnsureRoot();
        _root!.AddChild(host);
        host.AddChild(model);
        float scale = layer.Scale > 0f ? layer.Scale : 1f;
        model.Transform.Scale = new Vector3(scale, scale, scale);
        model.Transform.Position = new Vector3(0, 0, 0);
        PlantFeet(model);
        MeasureModelCapsule(model, out float capRadius, out float capHeight, out float capCenterY);
        // The prototype already has the species maps, and the copy shares that material.
        // Applying them again re-reads the images on the game thread.
        if (!usedPrototype)
        try
        {
            ApplySpeciesTextures(model, assets);
        }
        catch (Exception ex)
        {
            // A bad map used to escape after the animal was already in the scene, so the
            // next frame imported it again. That pile is what froze the load.
            Log.Warning($"[Fauna] {species} textures failed: {ex.Message}");
            host.RemoveFromParent();
            _missing.Add(species);
            return false;
        }

        var anim = model.Behaviors.OfType<Animator>().FirstOrDefault()
            ?? model.Children.SelectMany(c => c.Behaviors.OfType<Animator>()).FirstOrDefault();
        bool aquatic = info.Aquatic;
        if (anim != null)
        {
            anim.EnsureBuilt();
            if (string.IsNullOrWhiteSpace(layer.Habitat)
                && anim.States.ContainsKey("Swim")
                && !anim.States.ContainsKey("Walk"))
            {
                aquatic = true;
            }
            if (anim.States.ContainsKey("Idle")) anim.Play("Idle");
            else if (anim.States.ContainsKey("Walk")) anim.Play("Walk");
            else if (anim.States.ContainsKey("Swim")) anim.Play("Swim");
        }

        var animal = new HerdAnimal
        {
            Go = host,
            Model = model,
            Anim = anim,
            Species = species,
            Aquatic = aquatic,
            Dir = dir,
            Heading = Hash01(species, _herd.Count + 3) * MathF.Tau,
            Spacing = layer.HerdSpacing,
            Diurnal = layer.Diurnal,
            IdleLeft = 1.5f + Hash01(species, 4) * 3f,
            Cell = CellFor(dir, StreamingCellsPerEdge()),
            CellDir = dir,
            CapsuleRadius = capRadius,
            CapsuleHeight = capHeight,
            CapsuleCenterHeight = capCenterY,
            HasMeasuredCapsule = true,
            HomePos = pos,
            Hunger01 = Hash01(species, _herd.Count + 19) * 0.35f,
            Stamina01 = 1f,
            AiTickTimer = Hash01(species, _herd.Count + 31) * 0.25f,
            RepathTimer = Hash01(species, _herd.Count + 47) * 0.5f,
        };
        animal.ArchetypeSetting = PlanetFaunaBehaviors.ParseArchetype(layer.Archetype);
        SetupAnimalAi(animal);
        Seat(terrain, animal, SN.Vector3.Zero);
        _herd.Add(animal);
        return true;
    }

    static void SetupAnimalAi(HerdAnimal animal)
    {
        bool canAttack = HasCombatAttack(animal);
        animal.Archetype = PlanetFaunaBehaviors.ResolveArchetype(
            animal.Aquatic,
            archetypeSetting: null,
            explicitOverride: animal.ArchetypeSetting,
            isDiurnal: animal.Diurnal,
            hasCombatAttack: canAttack);
        // Auto keeps the existing combat rule. An authored non-predator never attacks.
        animal.Hostile = canAttack && animal.ArchetypeSetting is null or FaunaArchetype.Predator;
        animal.AiTree = PlanetFaunaBehaviors.BuildTree(animal.Archetype);
        animal.AiBlackboard = new Blackboard();
        animal.AiBlackboard.Set(FaunaBlackboardKeys.WanderSeed, animal.Heading);
        // Close enough that players can still approach and hunt animals.
        animal.AiBlackboard.Set(FaunaBlackboardKeys.FleeRadius, 8f);
        if (animal.Hostile)
            animal.AiBlackboard.Set(FaunaBlackboardKeys.ChaseRadius, animal.Aquatic ? 22f : 16f);
    }

    /// <summary>Main-thread time per frame spent baking navigation cells.</summary>
    internal const double NavBakeBudgetMs = 0.5;
    /// <summary>A* searches allowed per frame across the whole herd.</summary>
    internal const int MaxPathSearchesPerFrame = 2;

    void UpdateNavGridsBudgeted(PlanetTerrain terrain, SN.Vector3 anchor)
    {
        // Finish the bake in progress on the back buffer; animals keep using the front grid meanwhile.
        if (_bakingGrid != null)
        {
            if (!_bakingGrid.ContinueBake(NavBakeBudgetMs)) return;
            if (_bakingAquatic) (_aquaticNavGrid, _spareNavGrid) = (_bakingGrid, _aquaticNavGrid);
            else (_landNavGrid, _spareNavGrid) = (_bakingGrid, _landNavGrid);
            _bakingGrid = null;
            _navBakeCooldown = 1.0f;
            _navGeneration++;
            return;
        }
        if (_navBakeCooldown > 0f) return;

        bool needLand = false;
        bool needAquatic = false;
        for (int i = 0; i < _herd.Count; i++)
        {
            if (_herd[i].Aquatic) needAquatic = true;
            else needLand = true;
        }

        int cells = Math.Clamp(NavGridCells, 7, 65);
        float cellSize = MathF.Max(0.5f, NavGridCellSize);

        bool Stale(PlanetNavGrid? g)
        {
            if (g == null) return true;
            g.GridSize = cells;
            g.CellSizeMeters = cellSize;
            return g.NeedsRecenter(anchor);
        }

        bool aquatic;
        if (needLand && Stale(_landNavGrid)) aquatic = false;
        else if (needAquatic && Stale(_aquaticNavGrid)) aquatic = true;
        else return;

        var grid = _spareNavGrid ?? new PlanetNavGrid();
        _spareNavGrid = null;
        grid.GridSize = cells;
        grid.CellSizeMeters = cellSize;
        grid.AllowWater = aquatic;
        grid.WaterOnly = aquatic;
        grid.AvoidLava = true;
        grid.BeginBakeFromPlanet(terrain, anchor, checkPhysicsObstacles: !aquatic);
        _bakingGrid = grid;
        _bakingAquatic = aquatic;
    }

    internal void ShiftCachedWorld(SN.Vector3 delta)
    {
        _landNavGrid?.Translate(delta);
        _aquaticNavGrid?.Translate(delta);
        _bakingGrid?.Translate(delta);
        for (int i = 0; i < _herd.Count; i++)
        {
            var a = _herd[i];
            a.WorldPos += delta;
            a.HomePos += delta;
            a.LastWaterHint += delta;
            a.AiMoveTarget += delta;
            for (int w = 0; w < a.NavWaypoints.Count; w++)
                a.NavWaypoints[w] += delta;
        }
    }

    static void ReadAtmosphereDayNight(PlanetTerrain terrain, out bool hasSun, out SN.Vector3 sunDir, out float timeOfDay01)
    {
        var atmo = terrain.Atmosphere;
        if (atmo != null && atmo.EnableDayNightCycle && atmo.SunDirectionOverride.LengthSquared() > 0.5f)
        {
            hasSun = true;
            sunDir = atmo.SunDirectionOverride;
            timeOfDay01 = atmo.TimeOfDay;
            return;
        }
        hasSun = false;
        sunDir = SN.Vector3.UnitY;
        timeOfDay01 = 0f;
    }

    void TickAnimalAi(
        HerdAnimal animal,
        float dt,
        bool haveCam,
        SN.Vector3 playerPos,
        bool hasSun,
        SN.Vector3 sunDir,
        float timeOfDay01)
    {
        bool sprinting = animal.DesiredSpeedScale >= 1.3f;
        bool resting = animal.DesiredSpeedScale <= 0.05f;
        if (sprinting)
            animal.Stamina01 = MathF.Max(0f, animal.Stamina01 - dt * 0.08f);
        else
            animal.Stamina01 = MathF.Min(1f, animal.Stamina01 + dt * (resting ? 0.2f : 0.08f));
        // Hold the rest until recovered so predators don't flicker between resting and chasing.
        if (animal.Stamina01 < 0.2f) animal.Exhausted = true;
        else if (animal.Stamina01 > 0.7f) animal.Exhausted = false;

        if (!animal.Aquatic && animal.HasWaterHint)
        {
            bool seeking = animal.CurrentAiAction == FaunaActions.SeekWater;
            if (seeking && (animal.BlockedTime > 0.5f || animal.SeekWaterTime > 20f
                || SN.Vector3.DistanceSquared(animal.WorldPos, animal.LastWaterHint) < 36f))
            {
                // Arrived at the shore or gave up; don't stay stuck walking into the waterline.
                animal.Hunger01 = 0f;
                animal.SeekWaterTime = 0f;
                animal.AiTickTimer = 0f;
            }
            else if (seeking)
                animal.SeekWaterTime += dt;
        }
        animal.Hunger01 = MathF.Min(1f, animal.Hunger01 + dt * 0.008f);

        animal.AiTickTimer -= dt;
        if (animal.AiTickTimer > 0f && animal.HasAiMoveTarget)
            return;
        animal.AiTickTimer = 0.25f;

        if (animal.AiTree == null || animal.AiBlackboard == null)
            SetupAnimalAi(animal);

        var bb = animal.AiBlackboard!;
        bb.Set(FaunaBlackboardKeys.SelfPosition, animal.WorldPos);
        bb.Set(FaunaBlackboardKeys.SurfaceUp, animal.Dir);
        bb.Set(FaunaBlackboardKeys.TimeOfDay01, timeOfDay01);
        bool isNight = hasSun
            ? SN.Vector3.Dot(animal.Dir, sunDir) < -0.05f
            : animal.Archetype == FaunaArchetype.Nocturnal; // no day/night cycle: stay active
        bb.Set(FaunaBlackboardKeys.IsNight, isNight);
        bb.Set(FaunaBlackboardKeys.Hunger01, animal.Hunger01);
        bb.Set(FaunaBlackboardKeys.Stamina01, animal.Exhausted ? 0.1f : animal.Stamina01);
        bb.Set(FaunaBlackboardKeys.ShelterPosition, animal.HomePos);

        if (haveCam)
        {
            bb.Set(FaunaBlackboardKeys.ThreatPosition, playerPos);
            bb.Set(FaunaBlackboardKeys.ThreatDistance, SN.Vector3.Distance(animal.WorldPos, playerPos));
        }
        else
        {
            bb.Remove(FaunaBlackboardKeys.ThreatPosition);
            bb.Remove(FaunaBlackboardKeys.ThreatDistance);
        }

        // Only nearby members count; same-species animals spawned far apart don't cross the map to meet.
        float spacing = MathF.Max(10f, animal.Spacing);
        float herdRange = spacing * 2.5f;
        var sum = animal.WorldPos;
        int members = 1;
        for (int i = 0; i < _herd.Count; i++)
        {
            var o = _herd[i];
            if (ReferenceEquals(o, animal) || !o.Seated
                || !string.Equals(o.Species, animal.Species, StringComparison.OrdinalIgnoreCase)
                || SN.Vector3.DistanceSquared(o.WorldPos, animal.WorldPos) > herdRange * herdRange)
                continue;
            sum += o.WorldPos;
            members++;
        }
        if (members > 1)
        {
            bb.Set(FaunaBlackboardKeys.HerdCenter, sum / members);
            bb.Set(FaunaBlackboardKeys.HerdCohesionRadius, spacing * 1.1f);
        }
        else
            bb.Remove(FaunaBlackboardKeys.HerdCenter);

        if (animal.Aquatic)
        {
            animal.LastWaterHint = animal.HomePos;
            animal.HasWaterHint = true;
        }
        else if (animal.Hunger01 >= 0.6f && animal.WaterSearchGeneration != _navGeneration)
        {
            animal.WaterSearchGeneration = _navGeneration;
            var grid = _landNavGrid;
            animal.HasWaterHint = UsePlanetNavGrid && grid != null && grid.IsBaked
                && grid.TryWorldToGrid(animal.WorldPos, out _, out _)
                && grid.TryFindNearestWater(animal.WorldPos, out animal.LastWaterHint);
        }

        if (animal.HasWaterHint)
            bb.Set(FaunaBlackboardKeys.WaterPosition, animal.LastWaterHint);
        else
            bb.Remove(FaunaBlackboardKeys.WaterPosition);

        var status = animal.AiTree!.Tick(bb, 0.25f);
        if (status != BTStatus.Running)
            animal.AiTree.Reset();

        string action = bb.GetString(FaunaBlackboardKeys.CurrentAction, FaunaActions.Graze);
        if (!string.Equals(action, animal.CurrentAiAction, StringComparison.Ordinal))
        {
            animal.RepathTimer = 0f;
            animal.BlockedTime = 0f;
        }
        animal.CurrentAiAction = action;
        animal.DesiredSpeedScale = Math.Clamp(bb.GetFloat(FaunaBlackboardKeys.DesiredSpeedScale, 0.6f), 0f, 2f);
        if (bb.Has(FaunaBlackboardKeys.MoveTarget))
        {
            animal.AiMoveTarget = bb.GetVector3(FaunaBlackboardKeys.MoveTarget);
            animal.HasAiMoveTarget = true;
        }
    }

    static bool IsRoamAction(string action)
        => action is FaunaActions.Graze or FaunaActions.Patrol or FaunaActions.SwimPatrol or FaunaActions.Forage;

    bool TryComputeNavSteeringTangent(HerdAnimal animal, float dt, out SN.Vector3 tangent)
    {
        tangent = SN.Vector3.Zero;
        if (!animal.HasAiMoveTarget) return false;

        var targetPos = animal.AiMoveTarget;
        var navGrid = animal.Aquatic ? _aquaticNavGrid : _landNavGrid;
        animal.RepathTimer -= dt;
        if (UsePlanetNavGrid && navGrid != null && navGrid.IsBaked)
        {
            if (animal.RepathTimer <= 0f && _pathSearchesLeft > 0)
            {
                animal.RepathTimer = 0.75f;
                animal.NavWaypoints.Clear();
                animal.NavWaypointIndex = 0;

                // Animals outside the local grid steer directly; clamping would drag them toward the player.
                if (navGrid.TryWorldToGrid(animal.WorldPos, out _, out _)
                    && navGrid.TryFindNearestWalkable(animal.WorldPos, 2, out var start)
                    && navGrid.TryFindNearestWalkable(targetPos, 2, out var goal))
                {
                    _pathSearchesLeft--;
                    if (navGrid.TryFindPath(start, goal, animal.NavWaypoints, maxNodes: 768))
                    {
                        // A direct route needs no detour through cell centers.
                        if (animal.NavWaypoints.Count <= 2) animal.NavWaypoints.Clear();
                        else animal.NavWaypointIndex = 1;
                    }
                }
            }

            float arriveSq = MathF.Max(1.2f, NavGridCellSize * 0.75f);
            arriveSq *= arriveSq;
            while (animal.NavWaypointIndex < animal.NavWaypoints.Count)
            {
                var d = animal.NavWaypoints[animal.NavWaypointIndex] - animal.WorldPos;
                d -= animal.Dir * SN.Vector3.Dot(d, animal.Dir);
                if (d.LengthSquared() > arriveSq) break;
                animal.NavWaypointIndex++;
            }

            if (animal.NavWaypointIndex < animal.NavWaypoints.Count)
                targetPos = animal.NavWaypoints[animal.NavWaypointIndex];
        }

        var delta = targetPos - animal.WorldPos;
        delta -= animal.Dir * SN.Vector3.Dot(delta, animal.Dir);
        if (delta.LengthSquared() < 1f) return false;
        return PlanetSurfaceFrame.TryProject(delta, animal.Dir, out tangent);
    }

    void StepAnimal(
        PlanetTerrain terrain,
        HerdAnimal animal,
        float dt,
        bool haveCam,
        SN.Vector3 camAnchor,
        bool hasSun,
        SN.Vector3 sunDir,
        float timeOfDay01)
    {
        bool aquatic = animal.Aquatic;
        if (aquatic && !IsSubmerged(terrain, animal.Dir, 0.6f))
        {
            DespawnAnimal(animal);
            return;
        }

        // Death lock — SurvivalAnimal / combat plays Die; keep seated until the GO is destroyed.
        if (IsDeathPose(animal.Pose) || IsDeathPose(animal.Anim?.CurrentStateName))
        {
            animal.Pose = "Die";
            Seat(terrain, animal, SN.Vector3.Zero, animal.LastRadius);
            return;
        }

        // Predators chase, strike from a hold band, then back off — never glue to the player.
        bool predator = animal.Hostile;
        bool chasing = false;
        bool inStrike = false;
        SN.Vector3 travel = SN.Vector3.Zero;
        float knownRadius = 0f;
        animal.CombatCd = Math.Max(0f, animal.CombatCd - dt);

        var playerPos = camAnchor;
        if (predator && haveCam)
        {
            float aggro = aquatic ? 22f : 16f;
            float strike = aquatic ? 3.4f : 2.6f;
            float hold = strike + 1.4f;      // preferred fighting distance
            float tooClose = strike * 0.75f; // back up if closer than this
            float dSq = SN.Vector3.DistanceSquared(animal.WorldPos, playerPos);
            if (dSq <= aggro * aggro)
            {
                chasing = true;
                float dist = MathF.Sqrt(Math.Max(1e-6f, dSq));
                var center = terrain.GetWorldCenter();
                float radius = animal.LastRadius > 1f ? animal.LastRadius : Math.Max(1f, terrain.SampleStandWorldRadius(animal.Dir));
                var toPlayerFlat = playerPos - animal.WorldPos;
                toPlayerFlat -= animal.Dir * SN.Vector3.Dot(toPlayerFlat, animal.Dir);
                SN.Vector3 side = SN.Vector3.Zero;
                if (toPlayerFlat.LengthSquared() > 1e-8f)
                    side = SN.Vector3.Normalize(toPlayerFlat);

                float speed = 0f;
                if (animal.CombatCd > 0f || dist < tooClose)
                {
                    // Retreat / give space after a bite (or if overlapping the player).
                    speed = -2.8f;
                }
                else if (dist > hold)
                {
                    speed = 3.2f; // close the gap
                }
                else
                {
                    // In the strike band — stand still and face the player.
                    inStrike = true;
                    speed = 0f;
                }

                if (speed != 0f && side.LengthSquared() > 1e-8f)
                {
                    var tangent = speed > 0f ? side : -side;
                    if (animal.AvoidTime > 0f)
                    {
                        var around = SN.Vector3.Cross(animal.Dir, tangent) * animal.AvoidSign;
                        if (around.LengthSquared() > 1e-8f)
                            tangent = SN.Vector3.Normalize(tangent + around * 1.35f);
                    }
                    float step = MathF.Abs(speed) * dt / Math.Max(radius, 1f);
                    var next = SN.Vector3.Normalize(animal.Dir + tangent * step);
                    float nextWorldR = terrain.SampleStandWorldRadius(next);
                    bool nextWet = IsSubmerged(terrain, next, aquatic ? 0.8f : 0.35f, nextWorldR);
                    bool blocked = aquatic ? !nextWet : nextWet;
                    bool landmarkBlocked = !blocked && LandmarkBlocksAnimalMove(terrain, animal, next, nextWorldR);
                    if (!blocked && !landmarkBlocked)
                    {
                        animal.Dir = next;
                        travel = tangent;
                        knownRadius = nextWorldR;
                    }
                    else if (landmarkBlocked)
                    {
                        if (animal.AvoidTime <= 0f)
                            animal.AvoidSign = Hash01(animal.Species, (int)(animal.Heading * 97f)) < 0.5f ? -1f : 1f;
                        animal.AvoidTime = 1.4f;
                    }
                }
                else if (inStrike && side.LengthSquared() > 1e-8f)
                    travel = side; // face the player without sliding into them

                // Face the player while engaged.
                if (side.LengthSquared() > 1e-8f)
                    animal.Facing = side;
            }
        }

        if (inStrike)
        {
            var anim = animal.Anim;
            bool attacking = IsAttackPose(animal.Pose) || IsAttackPose(anim?.CurrentStateName);
            if (!attacking)
                PlayCombat(animal, PreferAttackState(animal));
            else if (anim != null && anim.NormalizedTime >= 0.92f)
            {
                animal.Pose = "";
                animal.CombatCd = 1.55f; // step back before the next lunge
            }
            Seat(terrain, animal, SN.Vector3.Zero, knownRadius > 1f ? knownRadius : animal.LastRadius);
            return;
        }

        if (IsAttackPose(animal.Pose) || IsAttackPose(animal.Anim?.CurrentStateName))
        {
            var anim = animal.Anim;
            if (anim != null && anim.NormalizedTime < 0.98f)
            {
                Seat(terrain, animal, SN.Vector3.Zero, animal.LastRadius);
                return;
            }
            animal.Pose = "";
            animal.CombatCd = Math.Max(animal.CombatCd, 1.1f);
        }

        animal.IdleLeft -= dt;
        animal.AvoidTime = Math.Max(0f, animal.AvoidTime - dt);

        if (UseBehaviorTreeAi && !chasing)
        {
            TickAnimalAi(animal, dt, haveCam, camAnchor, hasSun, sunDir, timeOfDay01);
            // Keep the walk/pause rhythm while roaming.
            bool roaming = IsRoamAction(animal.CurrentAiAction);
            if (roaming && !aquatic && animal.IdleLeft < -4.5f)
                animal.IdleLeft = 2f + Hash01(animal.Species, (int)(animal.Heading * 8f) & 255) * 4f;
            if (animal.Seated && (animal.DesiredSpeedScale <= 0.01f || (roaming && !aquatic && animal.IdleLeft > 0f)))
            {
                PlayLocomotion(animal, walking: false);
                return;
            }

            float radius = animal.LastRadius > 1f ? animal.LastRadius : Math.Max(1f, terrain.SampleStandWorldRadius(animal.Dir));
            if (!TryComputeNavSteeringTangent(animal, dt, out var tangent))
            {
                if (animal.Seated)
                {
                    animal.BlockedTime += dt;
                    PlayLocomotion(animal, walking: false);
                    return;
                }
                tangent = Tangent(animal.Dir, animal.Heading);
            }

            if (animal.AvoidTime > 0f)
            {
                var around = SN.Vector3.Cross(animal.Dir, tangent) * animal.AvoidSign;
                if (around.LengthSquared() > 1e-8f)
                    tangent = SN.Vector3.Normalize(tangent + around * 1.25f);
            }

            float speed = 2.6f * Math.Clamp(animal.DesiredSpeedScale, 0.2f, 2.0f);
            float step = speed * dt / radius;
            var next = SN.Vector3.Normalize(animal.Dir + tangent * step);
            float nextWorldR = terrain.SampleStandWorldRadius(next);
            bool nextWet = IsSubmerged(terrain, next, aquatic ? 0.8f : 0.35f, nextWorldR);
            bool blocked = aquatic ? !nextWet : nextWet;
            bool landmarkBlocked = !blocked && LandmarkBlocksAnimalMove(terrain, animal, next, nextWorldR);
            if (blocked || landmarkBlocked)
            {
                animal.BlockedTime += dt;
                animal.Heading += dt * 1.2f;
                if (animal.AvoidTime <= 0f)
                {
                    animal.AvoidSign = Hash01(animal.Species, (int)(animal.Heading * 97f)) < 0.5f ? -1f : 1f;
                    animal.AvoidTime = 0.8f;
                }
                // Slide the roam target along the obstacle instead of pushing into it.
                if (roaming && animal.AiBlackboard is { } bb)
                    bb.Set(FaunaBlackboardKeys.WanderSeed,
                        (bb.GetFloat(FaunaBlackboardKeys.WanderSeed, 0f) + dt * 2f) % MathF.Tau);
            }
            else
            {
                animal.BlockedTime = MathF.Max(0f, animal.BlockedTime - dt);
                animal.Dir = next;
                animal.Heading += dt * 0.08f;
                travel = tangent;
                knownRadius = nextWorldR;
            }

            Seat(terrain, animal, travel, knownRadius);
            PlayLocomotion(animal, walking: travel.LengthSquared() > 1e-8f, running: animal.DesiredSpeedScale >= 1.35f);
            return;
        }

        bool walking = chasing || animal.IdleLeft <= 0f;
        if (!chasing && animal.IdleLeft < -4.5f)
            animal.IdleLeft = 2f + Hash01(animal.Species, (int)(animal.Heading * 8f) & 255) * 4f;

        if (!walking && animal.Seated)
        {
            PlayLocomotion(animal, walking: false);
            return;
        }

        if (walking && !chasing)
        {
            float radius = animal.LastRadius > 1f ? animal.LastRadius : Math.Max(1f, terrain.SampleStandWorldRadius(animal.Dir));
            var tangent = Tangent(animal.Dir, animal.Heading);
            float step = 2.6f * dt / radius;
            var next = SN.Vector3.Normalize(animal.Dir + tangent * step);
            float nextWorldR = terrain.SampleStandWorldRadius(next);
            bool nextWet = IsSubmerged(terrain, next, aquatic ? 0.8f : 0.35f, nextWorldR);
            bool blocked = aquatic ? !nextWet : nextWet;
            bool landmarkBlocked = !blocked && LandmarkBlocksAnimalMove(terrain, animal, next, nextWorldR);
            if (blocked || landmarkBlocked)
            {
                if (blocked)
                    animal.Heading += dt * 1.2f;
                if (landmarkBlocked)
                {
                    if (animal.AvoidTime <= 0f)
                    {
                        animal.AvoidSign = Hash01(animal.Species, (int)(animal.Heading * 97f)) < 0.5f ? -1f : 1f;
                        animal.AvoidTime = 0.8f;
                    }
                    animal.Heading += animal.AvoidSign * dt * 2.4f;
                }
            }
            else
            {
                animal.Dir = next;
                animal.Heading += dt * 0.12f;
                travel = tangent;
                knownRadius = nextWorldR;
            }
        }

        Seat(terrain, animal, travel, knownRadius);
        PlayLocomotion(animal, walking || chasing);
    }

    static bool LandmarkBlocksAnimalMove(
        PlanetTerrain terrain,
        HerdAnimal animal,
        SN.Vector3 nextDir,
        float nextWorldRadius)
    {
        var center = terrain.GetWorldCenter();
        var from = animal.WorldPos;
        if (from.LengthSquared() < 1e-8f)
        {
            float currentRadius = animal.LastRadius > 1f
                ? animal.LastRadius
                : terrain.SampleStandWorldRadius(animal.Dir);
            from = center + animal.Dir * currentRadius;
        }
        var to = center + nextDir * nextWorldRadius;
        ResolveAnimalCapsule(animal, out float radius, out float height, out float centerHeight);
        var up = animal.Dir + nextDir;
        if (up.LengthSquared() < 1e-8f) up = animal.Dir;
        up = SN.Vector3.Normalize(up);
        return LandmarkBlocksMove(from, to, up, radius, height, centerHeight);
    }

    static bool LandmarkBlocksMove(
        SN.Vector3 fromFeet,
        SN.Vector3 toFeet,
        SN.Vector3 up,
        float radius,
        float height,
        float centerHeight)
    {
        var move = toFeet - fromFeet;
        float distance = move.Length();
        if (distance < 1e-5f) return false;

        radius = Math.Clamp(radius, 0.12f, 1.6f);
        height = Math.Clamp(height, radius * 2f, 4.5f);
        centerHeight = Math.Clamp(centerHeight, radius * 0.65f, height);
        float halfLine = MathF.Max(0f, height * 0.5f - radius);
        var capsuleCenter = fromFeet + up * centerHeight;
        var p0 = capsuleCenter + up * halfLine;
        var p1 = capsuleCenter - up * halfLine;
        return CollisionWorld.CapsuleCast(
            p0, p1, radius,
            move / distance, distance + 0.03f,
            out _,
            queryTriggers: QueryTriggerInteraction.Ignore,
            skip: static c => !LandmarkSolid.IsOn(c.gameObject));
    }

    static void ResolveAnimalCapsule(HerdAnimal animal, out float radius, out float height, out float centerHeight)
    {
        radius = 0.4f;
        height = 1.1f;
        centerHeight = 0.5f;

        if (TryReadColliderCapsule(animal.Go, out radius, out height, out centerHeight)
            || TryReadColliderCapsule(animal.Model, out radius, out height, out centerHeight))
            return;

        if (animal.HasMeasuredCapsule)
        {
            radius = animal.CapsuleRadius;
            height = animal.CapsuleHeight;
            centerHeight = animal.CapsuleCenterHeight;
            return;
        }

        if (animal.Model != null && MeasureModelCapsule(animal.Model, out radius, out height, out centerHeight))
        {
            animal.CapsuleRadius = radius;
            animal.CapsuleHeight = height;
            animal.CapsuleCenterHeight = centerHeight;
            animal.HasMeasuredCapsule = true;
        }
    }

    static bool TryReadColliderCapsule(GameObject? go, out float radius, out float height, out float centerHeight)
    {
        radius = 0.4f;
        height = 1.1f;
        centerHeight = 0.5f;
        var behaviors = go?.Behaviors;
        if (behaviors == null) return false;
        for (int i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] is CapsuleCollider cap && cap.Enabled)
            {
                radius = MathF.Max(0.12f, cap.Radius);
                height = MathF.Max(radius * 2f, cap.Height);
                centerHeight = (float)cap.Center.Y;
                return true;
            }
            if (behaviors[i] is BoxCollider box && box.Enabled)
            {
                float sx = MathF.Abs((float)box.Size.X);
                float sy = MathF.Abs((float)box.Size.Y);
                float sz = MathF.Abs((float)box.Size.Z);
                radius = Math.Clamp(MathF.Min(sx, sz) * 0.42f + MathF.Max(sx, sz) * 0.12f, 0.12f, 1.6f);
                height = Math.Clamp(sy, radius * 2f, 4.5f);
                centerHeight = Math.Clamp((float)box.Center.Y, radius * 0.65f, height);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Dynamically fit a collision capsule from the spawned animal's transformed mesh bounds
    /// in host space (no hardcoded species-name size tables).
    /// </summary>
    internal static bool MeasureModelCapsule(GameObject model, out float radius, out float height, out float centerHeight)
    {
        var min = new SN.Vector3(float.PositiveInfinity);
        var max = new SN.Vector3(float.NegativeInfinity);
        bool any = false;
        ScanBounds(model, SN.Matrix4x4.Identity, ref min, ref max, ref any);
        if (!any || !float.IsFinite(min.X) || !float.IsFinite(max.X))
        {
            radius = 0.4f;
            height = 1.1f;
            centerHeight = 0.5f;
            return false;
        }
        float sx = MathF.Max(0f, max.X - min.X);
        float sy = MathF.Max(0f, max.Y - min.Y);
        float sz = MathF.Max(0f, max.Z - min.Z);
        float horizMin = MathF.Min(sx, sz);
        float horizMax = MathF.Max(sx, sz);
        radius = Math.Clamp(horizMin * 0.42f + horizMax * 0.12f, 0.12f, 1.6f);
        height = Math.Clamp(sy, radius * 2f, 4.5f);
        centerHeight = Math.Clamp(MathF.Max(0f, min.Y) + height * 0.5f, radius * 0.65f, height);
        return true;
    }

    static void ScanBounds(GameObject go, SN.Matrix4x4 parentToHost, ref SN.Vector3 min, ref SN.Vector3 max, ref bool any)
    {
        var toHost = TransformUtil.WorldFromTransform(go.Transform) * parentToHost;
        var behaviors = go.Behaviors;
        if (behaviors != null)
        {
            for (int b = 0; b < behaviors.Count; b++)
            {
                if (behaviors[b] is not MeshFilter mf || mf.Mesh == null) continue;
                mf.Mesh.GetLocalBounds(out var bmin, out var bmax);
                for (int i = 0; i < 8; i++)
                {
                    var corner = new SN.Vector3(
                        (i & 1) == 0 ? bmin.X : bmax.X,
                        (i & 2) == 0 ? bmin.Y : bmax.Y,
                        (i & 4) == 0 ? bmin.Z : bmax.Z);
                    var p = SN.Vector3.Transform(corner, toHost);
                    min = SN.Vector3.Min(min, p);
                    max = SN.Vector3.Max(max, p);
                    any = true;
                }
            }
        }
        if (go.Children == null) return;
        for (int i = 0; i < go.Children.Count; i++)
        {
            var child = go.Children[i];
            if (child != null) ScanBounds(child, toHost, ref min, ref max, ref any);
        }
    }

    static bool HasCombatAttack(HerdAnimal animal)
    {
        var anim = animal.Anim;
        if (anim == null) return false;
        anim.EnsureBuilt();
        return anim.States.ContainsKey("Attack") || anim.States.ContainsKey("Bite");
    }

    static string PreferAttackState(HerdAnimal animal)
    {
        var anim = animal.Anim;
        if (anim == null) return "Attack";
        anim.EnsureBuilt();
        if (anim.States.ContainsKey("Attack")) return "Attack";
        if (anim.States.ContainsKey("Bite")) return "Bite";
        return "Attack";
    }

    static bool IsAttackPose(string? pose)
        => !string.IsNullOrEmpty(pose)
           && (pose.Equals("Attack", StringComparison.OrdinalIgnoreCase)
               || pose.Equals("Bite", StringComparison.OrdinalIgnoreCase));

    static bool IsDeathPose(string? pose)
        => !string.IsNullOrEmpty(pose)
           && (pose.Equals("Die", StringComparison.OrdinalIgnoreCase)
               || pose.Equals("Death", StringComparison.OrdinalIgnoreCase));

    static void PlayCombat(HerdAnimal animal, string state)
    {
        var anim = animal.Anim;
        if (anim == null) return;
        anim.EnsureBuilt();
        if (!anim.States.ContainsKey(state)) return;
        if (string.Equals(animal.Pose, state, StringComparison.OrdinalIgnoreCase)
            && string.Equals(anim.CurrentStateName, state, StringComparison.OrdinalIgnoreCase))
            return;
        animal.Pose = state;
        anim.Play(state, 0.12f);
    }

    void Seat(PlanetTerrain terrain, HerdAnimal animal, SN.Vector3 travel, float knownWorldRadius = 0f)
    {
        if (animal.Go == null) return;
        var center = terrain.GetWorldCenter();
        float r = knownWorldRadius > 1f ? knownWorldRadius : terrain.SampleStandWorldRadius(animal.Dir);
        animal.LastRadius = r;
        // Radial up plants the chest and leaves the downhill feet in the air.
        // Tilt onto the slope so the whole body stays on the hill.
        // Four shell samples per animal per frame was a visible hitch once a herd was up.
        SN.Vector3 up;
        bool reuseNormal = animal.HasNormal
            && SN.Vector3.Dot(animal.Dir, animal.NormalDir) > 0.9995f;
        if (reuseNormal)
            up = animal.Normal;
        else
        {
            up = GroundNormal(terrain, animal.Dir, r);
            animal.Normal = up;
            animal.NormalDir = animal.Dir;
            animal.HasNormal = true;
        }
        var pos = center + animal.Dir * r;
        SceneGraphUtil.SetPositionWorld(animal.Go, pos);
        animal.WorldPos = pos;
        animal.Seated = true;
        var fwd = travel.LengthSquared() > 1e-6f ? travel : Tangent(animal.Dir, animal.Heading);
        if (fwd.LengthSquared() > 1e-8f)
            animal.Facing = fwd;
        // Pack meshes face +Z. AlignLocalUp aims local -Z along the hint.
        var face = animal.Facing.LengthSquared() > 1e-8f ? animal.Facing : fwd;
        TransformUtil.AlignLocalUp(animal.Go.Transform, up, -face);
    }

    static void PlayLocomotion(HerdAnimal animal, bool walking, bool running = false)
    {
        var anim = animal.Anim;
        if (anim == null) return;
        // Never stomp combat / death clips — SurvivalAnimal and strike AI own those poses.
        if (IsAttackPose(animal.Pose) || IsDeathPose(animal.Pose)
            || IsAttackPose(anim.CurrentStateName) || IsDeathPose(anim.CurrentStateName))
            return;
        string want;
        if (!walking)
            want = "Idle";
        else if (animal.Aquatic && anim.States.ContainsKey("Swim"))
            want = "Swim";
        else if (running && anim.States.ContainsKey("Run"))
            want = "Run";
        else
            want = "Walk";
        if (!anim.States.ContainsKey(want))
            want = walking ? "Run" : "Idle";
        if (!anim.States.ContainsKey(want)) return;
        if (string.Equals(animal.Pose, want, StringComparison.OrdinalIgnoreCase)) return;
        animal.Pose = want;
        anim.Play(want, 0.2f);
    }

    bool AllowsAnyLayer(string species, BiomeDefinition biome)
    {
        for (int i = 0; i < _layers.Length; i++)
        {
            var layer = _layers[i];
            if (layer == null) continue;
            if (!string.Equals(layer.SpeciesId, species, StringComparison.OrdinalIgnoreCase)) continue;
            if (AllowsBiome(layer, biome)) return true;
        }
        return false;
    }

    static bool AllowsBiome(FaunaLayerRecipe layer, BiomeDefinition biome)
    {
        string name = biome.Name ?? "";
        if (name.Length == 0) return false;
        bool listed = false;
        if (NameHit(name, layer.TargetBiome)) listed = true;
        if (!listed && !string.IsNullOrWhiteSpace(layer.BiomeMask))
        {
            var parts = layer.BiomeMask.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 0; i < parts.Length; i++)
                if (NameHit(name, parts[i])) { listed = true; break; }
        }
        if (!listed && string.IsNullOrWhiteSpace(layer.TargetBiome) && string.IsNullOrWhiteSpace(layer.BiomeMask))
            listed = !biome.SpawnWater;
        if (!listed) return false;
        if (biome.SpawnWater && !NameHit(name, layer.TargetBiome) && !MaskHas(layer.BiomeMask, name))
            return false;
        return true;
    }

    static bool MaskHas(string? mask, string biomeName)
    {
        if (string.IsNullOrWhiteSpace(mask)) return false;
        var parts = mask.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < parts.Length; i++)
            if (NameHit(biomeName, parts[i])) return true;
        return false;
    }

    /// <summary>Same rule as the overload above, with the layer's biome mask already split.</summary>
    static bool AllowsBiome(FaunaLayerRecipe layer, string[] mask, BiomeDefinition biome)
    {
        string name = biome.Name ?? "";
        if (name.Length == 0) return false;
        bool target = NameHit(name, layer.TargetBiome);
        bool inMask = false;
        for (int i = 0; i < mask.Length; i++)
            if (NameHit(name, mask[i])) { inMask = true; break; }
        bool listed = target || inMask;
        if (!listed && string.IsNullOrWhiteSpace(layer.TargetBiome) && string.IsNullOrWhiteSpace(layer.BiomeMask))
            listed = !biome.SpawnWater;
        if (!listed) return false;
        if (biome.SpawnWater && !target && !inMask)
            return false;
        return true;
    }

    PlanetLifeStreaming? LifeStreaming()
    {
        // Added when the graph is applied, which can be after this component.
        if (_life == null || _life.gameObject != gameObject)
            _life = GetComponent<PlanetLifeStreaming>();
        return _life;
    }

    /// <summary>
    /// Aquatic herd size multiplier from underwater recipes. 1 keeps the fauna-layer count.
    /// 0 skips swimmers. No underwater recipe leaves the fauna layer unchanged.
    /// </summary>
    float AquaticFishScale(PlanetTerrain terrain)
    {
        var layers = LifeStreaming()?.UnderwaterLife;
        if (layers == null || layers.Length == 0) return 1f;
        float best = 0f;
        bool any = false;
        bool water = terrain.EnableWater;
        for (int i = 0; i < layers.Length; i++)
        {
            var layer = layers[i];
            if (layer == null) continue;
            if (layer.RequireWaterPlanet && !water) continue;
            any = true;
            if (layer.FishDensity > best) best = layer.FishDensity;
        }
        return any ? Math.Max(0f, best) : 1f;
    }

    int StreamingCellsPerEdge()
    {
        int baseEdge = LifeStreaming()?.CellsPerEdge ?? PlanetLifeStreaming.CellsPerFaceEdge;
        float radius = _terrain?.Config?.EffectiveWorldRadius ?? PlanetConfig.ReferenceRadius;
        return ResolveStreamingCellsPerEdge(baseEdge, radius);
    }

    /// <summary>
    /// Keep fauna streaming cells near the ~85 m reference size on larger planets so a
    /// 10 km world does not collapse the entire spawn ring into one 873 m cell.
    /// </summary>
    internal static int ResolveStreamingCellsPerEdge(int baseEdge, float worldRadius)
    {
        int clampedBase = Math.Max(1, baseEdge);
        float scale = Math.Clamp(MathF.Max(1f, worldRadius) / PlanetConfig.ReferenceRadius, 1f, 16f);
        return Math.Clamp((int)MathF.Round(clampedBase * scale), clampedBase, 512);
    }

    /// <summary>
    /// Cube-face cell of the streaming grid, the same cell <see cref="PlanetLifeStreaming.MakeCellKey(int, float, float, int)"/>
    /// names. Kept as numbers: the herd is checked against the camera cell every frame, and
    /// building and re-parsing a key string per animal per frame was most of that check.
    /// </summary>
    readonly record struct FaunaCell(int Face, int U, int V, int Edge)
    {
        /// <summary>False for a degenerate direction, which has no cell.</summary>
        public bool IsSet => Edge > 0;
    }

    static FaunaCell CellFor(SN.Vector3 dir, int edge)
    {
        if (dir.LengthSquared() < 1e-8f) return default;
        var uv = CubeSphereMath.SphereToCubeExact(SN.Vector3.Normalize(dir));
        var (cu, cv) = PlanetLifeStreaming.CellCoords(uv.U, uv.V, edge);
        return new FaunaCell(uv.Face, cu, cv, Math.Max(1, edge));
    }

    bool SpeciesOccupiesCell(string species, FaunaCell cell)
    {
        for (int i = 0; i < _herd.Count; i++)
        {
            var other = _herd[i];
            if (!string.Equals(other.Species, species, StringComparison.OrdinalIgnoreCase)) continue;
            if (other.Cell == cell) return true;
        }
        return false;
    }

    /// <summary>True when the cell is on the camera face within the despawn ring, or still close on a neighbor face.</summary>
    static bool CellInCameraRing(HerdAnimal animal, FaunaCell camCell, SN.Vector3 camDir, float despawnRadius, float worldRadius)
    {
        var cell = animal.Cell;
        if (!cell.IsSet || !camCell.IsSet) return true;
        // A cell from an older grid size is refreshed after this frame's step.
        if (cell.Edge != camCell.Edge) return true;
        float cellMeters = (MathF.PI * 0.5f * MathF.Max(1f, worldRadius)) / Math.Max(1, camCell.Edge);
        int ring = Math.Max(2, (int)MathF.Ceiling(despawnRadius / MathF.Max(1f, cellMeters)) + 1);
        if (cell.Face == camCell.Face)
            return Math.Abs(cell.U - camCell.U) <= ring && Math.Abs(cell.V - camCell.V) <= ring;
        float d = animal.Dir.LengthSquared() > 1e-8f ? SN.Vector3.Dot(SN.Vector3.Normalize(animal.Dir), camDir) : 0f;
        float minDot = MathF.Min(0.92f, MathF.Cos(Math.Clamp((despawnRadius * 1.5f) / MathF.Max(1f, worldRadius), 0.02f, 0.5f)));
        return d > minDot;
    }

    /// <summary>
    /// Dynamically determine whether a fauna layer is aquatic from its explicit Habitat setting
    /// or from the planet's compiled biome definitions (every allowed biome has <c>SpawnWater</c>).
    /// </summary>
    internal static bool ResolveIsAquatic(FaunaLayerRecipe? layer, string[] mask, BiomeDefinition[]? planetBiomes)
    {
        if (layer == null) return false;
        string habitat = (layer.Habitat ?? "").Trim();
        if (habitat.Equals("Aquatic", StringComparison.OrdinalIgnoreCase)
            || habitat.Equals("Water", StringComparison.OrdinalIgnoreCase))
            return true;
        if (habitat.Equals("Land", StringComparison.OrdinalIgnoreCase)
            || habitat.Equals("Terrestrial", StringComparison.OrdinalIgnoreCase))
            return false;

        var biomes = planetBiomes is { Length: > 0 } ? planetBiomes : BiomeDefinition.AllPresets;
        int matched = 0;
        int matchedWater = 0;
        for (int i = 0; i < biomes.Length; i++)
        {
            var b = biomes[i];
            if (b == null) continue;
            if (!AllowsBiome(layer, mask, b)) continue;
            matched++;
            if (b.SpawnWater) matchedWater++;
        }
        return matched > 0 && matchedWater == matched;
    }

    /// <summary>True when the crust at <paramref name="dir"/> is at least <paramref name="minDepth"/> under the water surface.</summary>
    static bool IsSubmerged(PlanetTerrain terrain, SN.Vector3 dir, float minDepth, float knownWorldRadius = 0f)
    {
        if (terrain.Config == null || !terrain.EnableWater) return false;
        // Fast quadtree check: dry chunks with no water patch never need river/lake noise evaluation.
        if (!terrain.HasWaterChunkAt(dir)) return false;
        var water = terrain.SampleWaterSurfaceCached(dir);
        if (water.Mask < 0.18f || water.Kind == PlanetWaterKind.Lava) return false;
        float worldR = knownWorldRadius > 1f ? knownWorldRadius : terrain.SampleStandWorldRadius(dir);
        float crust = terrain.WorldToLocalLength(worldR);
        return water.Radius - crust >= minDepth;
    }

    static bool NameHit(string biome, string? token)
    {
        if (string.IsNullOrWhiteSpace(biome) || string.IsNullOrWhiteSpace(token)) return false;
        biome = biome.Trim();
        token = token.Trim();
        return biome.Contains(token, StringComparison.OrdinalIgnoreCase)
            || token.Contains(biome, StringComparison.OrdinalIgnoreCase);
    }

    bool TooClose(string species, SN.Vector3 pos, float spacing)
    {
        float sameMinSq = spacing * spacing;
        float crossSpacing = MathF.Min(spacing * 0.5f, 6f);
        float crossMinSq = crossSpacing * crossSpacing;
        for (int i = 0; i < _herd.Count; i++)
        {
            var other = _herd[i];
            if (other.Go == null) continue;
            bool same = string.Equals(other.Species, species, StringComparison.OrdinalIgnoreCase);
            // Where Seat last put it, which is its world position.
            float dSq = SN.Vector3.DistanceSquared(other.WorldPos, pos);
            if (dSq < (same ? sameMinSq : crossMinSq)) return true;
        }
        return false;
    }

    SpeciesAssets? ResolveSpecies(string species, string? explicitModelPath = null)
    {
        string cacheKey = string.IsNullOrWhiteSpace(explicitModelPath) ? species : $"{species}|{explicitModelPath}";
        if (_species.TryGetValue(cacheKey, out var cached)) return cached;
        if (_missing.Contains(cacheKey)) return null;

        string? projectRoot = ProjectService.Current?.RootPath;
        string? assetsRoot = ProjectService.Current?.AssetsPath;
        string dataAssetsRoot = Path.Combine(AppContext.BaseDirectory, "Data", "Assets");
        string? resolvedAssets = !string.IsNullOrWhiteSpace(assetsRoot) && Directory.Exists(assetsRoot)
            ? assetsRoot
            : (Directory.Exists(dataAssetsRoot) ? dataAssetsRoot : null);

        string? model = null;
        if (!string.IsNullOrWhiteSpace(explicitModelPath))
        {
            string norm = explicitModelPath.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(norm) && File.Exists(norm))
                model = norm;
            else if (!string.IsNullOrWhiteSpace(projectRoot) && File.Exists(Path.Combine(projectRoot, norm)))
                model = Path.Combine(projectRoot, norm);
            else if (File.Exists(Path.Combine(AppContext.BaseDirectory, "Data", norm)))
                model = Path.Combine(AppContext.BaseDirectory, "Data", norm);
        }

        string folder = string.IsNullOrWhiteSpace(FaunaAssetsFolder) ? "Animals" : FaunaAssetsFolder.Trim();
        string? faunaRoot = resolvedAssets != null ? Path.Combine(resolvedAssets, folder) : null;
        if (model == null && faunaRoot != null)
        {
            string modelsDir = Path.Combine(faunaRoot, "Models");
            model = FindFile(modelsDir, species, "_Rig", ".fbx")
                ?? FindFile(modelsDir, species, "", ".fbx")
                ?? FindFile(modelsDir, species, "", ".prefab")
                ?? FindFile(faunaRoot, species, "_Rig", ".fbx")
                ?? FindFile(faunaRoot, species, "", ".fbx")
                ?? FindFile(faunaRoot, species, "", ".prefab");
        }

        if (model == null)
        {
            _missing.Add(cacheKey);
            Log.Warning($"[Fauna] No model for species '{species}' (ModelPath='{explicitModelPath ?? ""}', folder='{folder}').");
            return null;
        }

        // Look for sibling Animations / Textures folders relative to the model first, then the configured fauna folder.
        string? modelParent = Path.GetDirectoryName(model);
        string? modelGrandparent = modelParent != null ? Path.GetDirectoryName(modelParent) : null;
        string animDir = modelGrandparent != null && Directory.Exists(Path.Combine(modelGrandparent, "Animations"))
            ? Path.Combine(modelGrandparent, "Animations")
            : (faunaRoot != null ? Path.Combine(faunaRoot, "Animations") : "");
        string texDir = modelGrandparent != null && Directory.Exists(Path.Combine(modelGrandparent, "Textures"))
            ? Path.Combine(modelGrandparent, "Textures")
            : (faunaRoot != null ? Path.Combine(faunaRoot, "Textures") : "");

        var assets = new SpeciesAssets
        {
            ModelPath = model,
            IdlePath = string.IsNullOrEmpty(animDir) ? null : FindFile(animDir, species, "_Idle", ".fbx"),
            WalkPath = string.IsNullOrEmpty(animDir) ? null : FindFile(animDir, species, "_Walk", ".fbx"),
            RunPath = string.IsNullOrEmpty(animDir) ? null : FindFile(animDir, species, "_Run", ".fbx"),
            // Looked up once. Every spawn used to list the texture folder three times.
            AlbedoPath = string.IsNullOrEmpty(texDir) ? null : FindSpeciesMap(texDir, species, "col", "albedo", "diffuse"),
            NormalPath = string.IsNullOrEmpty(texDir) ? null : FindSpeciesMap(texDir, species, "nrm", "normal"),
            AoPath = string.IsNullOrEmpty(texDir) ? null : FindSpeciesMap(texDir, species, "ao", "occl")
        };
        _species[cacheKey] = assets;
        return assets;
    }

    /// <summary>
    /// The files of one asset folder, listed once per bind. Resolving a species looks
    /// through the model, clip and texture folders seven times between them, and every
    /// layer resolves on the first spawn pass.
    /// </summary>
    string[] FilesIn(string dir)
    {
        if (_dirFiles.TryGetValue(dir, out var files))
            return files;
        try { files = Directory.Exists(dir) ? Directory.GetFiles(dir) : Array.Empty<string>(); }
        catch { files = Array.Empty<string>(); }
        _dirFiles[dir] = files;
        return files;
    }

    string? FindFile(string dir, string species, string suffix, string ext)
    {
        var files = FilesIn(dir);
        if (files.Length == 0) return null;
        // The exact name first, with either case of the extension.
        string exactName = species + suffix + ext;
        for (int i = 0; i < files.Length; i++)
        {
            if (string.Equals(Path.GetFileName(files[i]), exactName, StringComparison.OrdinalIgnoreCase))
                return files[i];
        }
        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Contains(species, StringComparison.OrdinalIgnoreCase)
                && (suffix.Length == 0 || name.Contains(suffix.TrimStart('_'), StringComparison.OrdinalIgnoreCase))
                && file.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return file;
        }
        return null;
    }

    static void ApplySpeciesTextures(GameObject model, SpeciesAssets assets)
    {
        var proj = ProjectService.Current;
        if (proj == null || string.IsNullOrWhiteSpace(proj.AssetsPath)) return;
        string? albedo = assets.AlbedoPath;
        if (albedo == null) return;
        string? normal = assets.NormalPath;
        string? ao = assets.AoPath;

        void Walk(GameObject go)
        {
            foreach (var mr in go.Behaviors.OfType<MeshRenderer>())
            {
                var mat = mr.Material ?? new Material();
                if (!HasMap(mat, "albedo") && !HasMap(mat, "diffuse"))
                {
                    AddMap(mat, albedo, "Albedo", proj.RootPath);
                    if (normal != null && !HasMap(mat, "normal"))
                        AddMap(mat, normal, "Normal", proj.RootPath);
                    if (ao != null && !HasMap(mat, "ambient") && !HasMap(mat, "occl"))
                        AddMap(mat, ao, "AmbientOcclusion", proj.RootPath);
                    mat.BaseColor = Avalonia.Media.Color.FromArgb(255, 255, 255, 255);
                }
                // These color maps are not leaf cards. A cutoff discards the body.
                mat.AlphaCutoff = 0f;
                mat.LumaClip = 0f;
                mat.Transparent = false;
                mr.Material = mat;
                // The saved .material often has only the normal. Reloading it
                // replaces this color map and the deer draws white.
                mr.MaterialPaths.Clear();
            }
            foreach (var child in go.Children)
                Walk(child);
        }
        Walk(model);
    }

    static bool HasMap(Material mat, string token)
    {
        foreach (var slot in mat.Textures)
        {
            if (slot is not RuntimeTexSlot rts) continue;
            var usage = rts.Usage ?? "";
            if (usage.Contains(token, StringComparison.OrdinalIgnoreCase) && rts.Texture != null)
                return true;
        }
        return false;
    }

    static RigTemplate? PeekTemplate(string modelPath)
    {
        lock (s_templates)
            return s_templates.TryGetValue(modelPath, out var rig) ? rig : null;
    }

    /// <summary>Queue the species' rig, clips and maps to load off the game thread.</summary>
    static void RequestTemplate(SpeciesAssets assets, string species)
    {
        RigTemplate rig;
        lock (s_templates)
        {
            if (s_templates.ContainsKey(assets.ModelPath))
                return;
            rig = new RigTemplate
            {
                ModelPath = assets.ModelPath,
                Species = species,
                WarmTextures = new[] { assets.AlbedoPath, assets.NormalPath, assets.AoPath }
            };
            s_templates[assets.ModelPath] = rig;
        }
        s_pendingImports.Enqueue(rig);
        if (System.Threading.Interlocked.CompareExchange(ref s_importerRunning, 1, 0) == 0)
            System.Threading.Tasks.Task.Run(ImportLoop);
    }

    /// <summary>One rig at a time, so a planet's worth of species queues up instead of all parsing at once.</summary>
    static void ImportLoop()
    {
        try
        {
            while (s_pendingImports.TryDequeue(out var rig))
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var imported = ImportFaunaAsset(rig.ModelPath);
                    PruneEmptyRigNodes(imported);
                    // First use of a clip or map decodes it. Do that here, not on the first spawn.
                    WarmClips(imported);
                    for (int i = 0; i < rig.WarmTextures.Length; i++)
                    {
                        var path = rig.WarmTextures[i];
                        if (path == null) continue;
                        try { Texture2D.FromFile(path); }
                        catch { /* AddMap reports a bad map when the animal spawns */ }
                    }
                    rig.Imported = imported;
                    Log.Info($"[Fauna] {rig.Species} rig loaded in {clock.ElapsedMilliseconds} ms (background).");
                }
                catch (Exception ex)
                {
                    rig.Error = ex.Message;
                    rig.Failed = true;
                }
            }
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref s_importerRunning, 0);
            // A request can land between the last dequeue and the flag reset.
            if (!s_pendingImports.IsEmpty
                && System.Threading.Interlocked.CompareExchange(ref s_importerRunning, 1, 0) == 0)
                System.Threading.Tasks.Task.Run(ImportLoop);
        }
    }

    /// <summary>Decode each clip once on the prototype so the first copied animal does not hitch.</summary>
    static void WarmPrototypeClips(GameObject node)
    {
        foreach (var b in node.Behaviors)
        {
            if (b is Animator anim)
                anim.EnsureBuilt();
        }
        foreach (var child in node.Children)
            WarmPrototypeClips(child);
    }

    static void WarmClips(GameObject node)
    {
        foreach (var b in node.Behaviors)
        {
            if (b is not Animator anim) continue;
            foreach (var state in anim.StateList)
            {
                if (!string.IsNullOrWhiteSpace(state.BoneClipPath))
                    BoneAnimationClipAsset.Load(state.BoneClipPath);
            }
        }
        foreach (var child in node.Children)
            WarmClips(child);
    }

    static void CollectMeshFilters(GameObject node, List<MeshFilter> filters)
    {
        foreach (var b in node.Behaviors)
        {
            if (b is MeshFilter mf)
                filters.Add(mf);
        }
        foreach (var child in node.Children)
            CollectMeshFilters(child, filters);
    }

    /// <summary>
    /// One step of making a landed rig ready: first the JSON, then the animal that is
    /// restored from it once and copied from after that.
    /// </summary>
    void PrepareRig(RigTemplate rig, SpeciesAssets assets, string species)
    {
        // Use the worker-imported rig directly as the in-memory prototype on both desktop and console.
        // Round-tripping through JSON on the game thread caused ~95 ms spikes and multi-MB GC allocs per species.
        if (rig.Imported != null)
        {
            try
            {
                ApplySpeciesTextures(rig.Imported, assets);
                WarmPrototypeClips(rig.Imported);
                rig.Prototype = rig.Imported;
                rig.Imported = null;
            }
            catch (Exception ex)
            {
                Log.Warning($"[Fauna] {species} textures failed: {ex.Message}");
                _missing.Add(species);
                lock (s_templates)
                    s_templates.Remove(assets.ModelPath);
            }
            return;
        }

        if (rig.Json.Length == 0)
        {
            try
            {
                FinishTemplate(rig);
            }
            catch (Exception ex)
            {
                Log.Warning($"[Fauna] {species} rig could not be saved for reuse: {ex.Message}");
            }
            // With no JSON every animal of this species is imported on its own, as before.
            if (rig.Json.Length == 0)
                rig.NoPrototype = true;
            return;
        }

        try
        {
            var prototype = RestoreRig(rig);
            if (prototype == null)
            {
                rig.NoPrototype = true;
                return;
            }
            // The maps are the same for every animal of the species. They go on once here.
            ApplySpeciesTextures(prototype, assets);
            rig.Prototype = prototype;
        }
        catch (Exception ex)
        {
            Log.Warning($"[Fauna] {species} textures failed: {ex.Message}");
            _missing.Add(species);
            lock (s_templates)
                s_templates.Remove(assets.ModelPath);
        }
    }

    /// <summary>
    /// Turn the worker's import into the JSON the rig is restored from. Two things are
    /// kept aside and handed back after each restore instead of going through the JSON.
    /// The mesh and model path: with a model path in the JSON the scene loader imports
    /// the FBX again for each mesh part. And each renderer's material with its list of
    /// material files: the importer's material carries the maps the FBX names, which the
    /// saved file often lacks, and writing a material out searches the asset folders for
    /// a file of its name.
    /// </summary>
    void FinishTemplate(RigTemplate rig)
    {
        var root = rig.Imported;
        if (root == null) return;
        _filterScratch.Clear();
        CollectMeshFilters(root, _filterScratch);
        int n = _filterScratch.Count;
        rig.Meshes = new Mesh?[n];
        rig.ModelPaths = new string[n];
        rig.PartIndices = new string[n];
        for (int i = 0; i < n; i++)
        {
            var mf = _filterScratch[i];
            rig.Meshes[i] = mf.Mesh;
            rig.ModelPaths[i] = mf.ModelPath;
            rig.PartIndices[i] = mf.ModelPartIndex;
            mf.Mesh = null;
            mf.ModelPath = "";
        }
        _filterScratch.Clear();

        _rendererScratch.Clear();
        CollectRenderers(root, _rendererScratch);
        int r = _rendererScratch.Count;
        rig.Materials = new Material?[r];
        rig.MaterialFiles = new string[r][];
        for (int i = 0; i < r; i++)
        {
            var mr = _rendererScratch[i];
            rig.Materials[i] = mr.Material;
            rig.MaterialFiles[i] = mr.MaterialPaths.ToArray();
            mr.Material = null;
            mr.MaterialPaths.Clear();
        }
        _rendererScratch.Clear();

        rig.Json = SceneSerialization.SerializeGameObjectToJson(root);
        rig.Imported = null;
    }

    static void CollectRenderers(GameObject node, List<MeshRenderer> renderers)
    {
        foreach (var b in node.Behaviors)
        {
            if (b is MeshRenderer mr)
                renderers.Add(mr);
        }
        foreach (var child in node.Children)
            CollectRenderers(child, renderers);
    }

    /// <summary>
    /// The rig as the scene loader restores it, with the rig's meshes and the importer's
    /// materials handed back, so it stands as the import itself did.
    /// </summary>
    GameObject? RestoreRig(RigTemplate rig)
    {
        if (rig.Json.Length == 0)
            return null;
        var restored = SceneSerialization.DeserializeGameObjectFromJson(rig.Json);
        if (restored == null)
            return null;
        _filterScratch.Clear();
        _rendererScratch.Clear();
        CollectMeshFilters(restored, _filterScratch);
        CollectRenderers(restored, _rendererScratch);
        bool lined = _filterScratch.Count == rig.Meshes.Length
            && _rendererScratch.Count == rig.Materials.Length;
        if (lined)
        {
            for (int i = 0; i < _filterScratch.Count; i++)
            {
                var mf = _filterScratch[i];
                mf.Mesh = rig.Meshes[i];
                mf.ModelPath = rig.ModelPaths[i];
                mf.ModelPartIndex = rig.PartIndices[i];
            }
            for (int i = 0; i < _rendererScratch.Count; i++)
            {
                var mr = _rendererScratch[i];
                mr.Material = rig.Materials[i];
                mr.MaterialPaths.Clear();
                mr.MaterialPaths.AddRange(rig.MaterialFiles[i]);
            }
            RebindSkinned(restored);
        }
        _filterScratch.Clear();
        _rendererScratch.Clear();
        return lined ? restored : null;
    }

    /// <summary>A new animal: a copy of the rig's prototype, or the slower routes when there is none.</summary>
    GameObject NewAnimal(RigTemplate rig, string modelPath)
    {
        if (rig.Prototype != null)
        {
            var copy = CopyRig(rig.Prototype);
            if (copy != null)
            {
                RebindSkinned(copy);
                return copy;
            }
            // A component the copy does not know. Restore each animal from JSON instead.
            rig.Prototype = null;
            rig.NoPrototype = true;
        }

        var restored = RestoreRig(rig);
        if (restored != null)
            return restored;

#if XBOX_UWP
        // Importing an FBX on the game thread is the freeze. Skip this species.
        throw new InvalidOperationException("rig was not ready to copy");
#else
        // The restore did not line up with the rig. Import it the slow way so the animal still appears.
        var imported = ImportFaunaAsset(modelPath);
        PruneEmptyRigNodes(imported);
        return imported;
#endif
    }

    static GameObject ImportFaunaAsset(string path)
    {
        if (Path.GetExtension(path).Equals(".prefab", StringComparison.OrdinalIgnoreCase))
        {
            var inst = Prefab.Load(path)?.Instantiate();
            if (inst == null)
                throw new InvalidDataException($"Could not instantiate fauna prefab '{path}'.");
            return inst;
        }
        return ModelImporter.ImportModel(path);
    }

    /// <summary>
    /// Copy of a restored rig for one more animal. A rig is a few objects holding a mesh
    /// filter, a renderer and an animator, so each is copied by hand: the same mesh and
    /// material, and the animator's state table. Nothing is read from disk. Null when the
    /// rig holds a component this does not know how to copy.
    /// </summary>
    static GameObject? CopyRig(GameObject source)
    {
        var copy = new GameObject(source.Name) { Tag = source.Tag, Layer = source.Layer };
        if (!source.Enabled)
            copy.Enabled = false;
        copy.Transform.Position = source.Transform.Position;
        copy.Transform.Rotation = source.Transform.Rotation;
        copy.Transform.Scale = source.Transform.Scale;

        foreach (var b in source.Behaviors)
        {
            Behavior made;
            List<string>? materialPaths = null;
            switch (b)
            {
                case MeshFilter mf:
                {
                    var filter = new MeshFilter
                    {
                        Mesh = mf.Mesh,
                        ModelPath = mf.ModelPath,
                        ModelPartIndex = mf.ModelPartIndex
                    };
                    if (mf.TargetPaths != null)
                        filter.TargetPaths.AddRange(mf.TargetPaths);
                    made = filter;
                    break;
                }
                case MeshRenderer mr when mr.GetType() == typeof(MeshRenderer) || mr.GetType() == typeof(SkinnedMeshRenderer):
                {
                    MeshRenderer renderer = mr is SkinnedMeshRenderer ? new SkinnedMeshRenderer() : new MeshRenderer();
                    renderer.Color = mr.Color;
                    renderer.Wireframe = mr.Wireframe;
                    renderer.LineWidth = mr.LineWidth;
                    renderer.CastShadows = mr.CastShadows;
                    renderer.ReceiveShadows = mr.ReceiveShadows;
                    renderer.DoubleSided = mr.DoubleSided;
                    renderer.InvertFrontFace = mr.InvertFrontFace;
                    renderer.Material = mr.Material;
                    materialPaths = mr.MaterialPaths;
                    made = renderer;
                    break;
                }
                case Animator anim:
                {
                    var animator = new Animator
                    {
                        PlayOnAwake = anim.PlayOnAwake,
                        Speed = anim.Speed,
                        DefaultStateName = anim.DefaultStateName,
                        ApplyRootMotion = anim.ApplyRootMotion,
                        RootBoneName = anim.RootBoneName,
                        RootMotionScale = anim.RootMotionScale,
                        RootMotionIncludeY = anim.RootMotionIncludeY,
                        LayersJson = anim.LayersJson,
                        ParametersJson = anim.ParametersJson
                    };
                    foreach (var s in anim.StateList)
                    {
                        animator.StateList.Add(new Animator.AnimStateDTO
                        {
                            Name = s.Name,
                            ClipPath = s.ClipPath,
                            BoneClipPath = s.BoneClipPath,
                            Speed = s.Speed,
                            EditorX = s.EditorX,
                            EditorY = s.EditorY,
                            Layer = s.Layer,
                            BlendTree = s.BlendTree
                        });
                    }
                    foreach (var t in anim.TransitionList)
                    {
                        animator.TransitionList.Add(new Animator.AnimTransitionDTO
                        {
                            FromState = t.FromState,
                            ToState = t.ToState,
                            Condition = t.Condition,
                            ConditionValue = t.ConditionValue,
                            BoolCondition = t.BoolCondition,
                            TransitionDuration = t.TransitionDuration,
                            HasExitTime = t.HasExitTime,
                            ExitTime = t.ExitTime,
                            Version = t.Version,
                            Layer = t.Layer,
                            Conditions = t.Conditions == null ? null : new List<Animator.AnimConditionDTO>(t.Conditions)
                        });
                    }
                    made = animator;
                    break;
                }
                default:
                    // An extra FBX component must not abort the copy. Aborting is what
                    // reimported the whole model on the game thread (~40 ms per animal).
                    continue;
            }

            made.LogLifecycle = b.LogLifecycle;
            made.SetEnabledSilent(b.Enabled);
            // Same order the scene loader uses: attach, then enable. The renderer is enabled
            // with no material files listed so it keeps the material it was given instead
            // of reading the files again. The list goes on afterwards.
            copy.AddBehaviorForDeserialization(made);
            made.PostDeserialize();
            made.__RefreshEnableState();
            if (materialPaths != null && made is MeshRenderer listed)
                listed.MaterialPaths.AddRange(materialPaths);
        }

        foreach (var child in source.Children)
        {
            var childCopy = CopyRig(child);
            if (childCopy == null)
                return null;
            copy.AddChild(childCopy);
        }
        return copy;
    }

    /// <summary>The skeleton comes from the mesh, which was not there yet when the JSON was restored.</summary>
    static void RebindSkinned(GameObject node)
    {
        foreach (var b in node.Behaviors)
        {
            if (b is SkinnedMeshRenderer smr && smr.Enabled)
            {
                try { smr.EnsureBoneMatrices(); }
                catch { /* the renderer binds again before it draws */ }
            }
        }
        foreach (var child in node.Children)
            RebindSkinned(child);
    }

    static void AddMap(Material mat, string absPath, string usage, string? projectRoot)
    {
        Texture2D tex;
        try { tex = Texture2D.FromFile(absPath); }
        catch (Exception ex)
        {
            Log.Warning($"[Fauna] Skip {usage} map {Path.GetFileName(absPath)}: {ex.Message}");
            return;
        }
        string rel = absPath;
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            try
            {
                rel = Path.GetRelativePath(projectRoot, absPath);
                if (rel.StartsWith("..", StringComparison.Ordinal)) rel = absPath;
            }
            catch { rel = absPath; }
        }
        mat.Textures.Add(new RuntimeTexSlot
        {
            Usage = usage,
            Texture = tex,
            SourcePath = rel.Replace('\\', '/'),
            FaceMask = -1
        });
    }

    /// <summary>Letters and digits only, so a species id still matches a texture name that has underscores.</summary>
    static string CompactName(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    string? FindSpeciesMap(string dir, string species, params string[] tokens)
    {
        string? best = null;
        foreach (var file in FilesIn(dir))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!CompactName(name).Contains(CompactName(species), StringComparison.Ordinal)) continue;
            bool hit = false;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (name.Contains(tokens[i], StringComparison.OrdinalIgnoreCase))
                {
                    hit = true;
                    break;
                }
            }
            if (!hit) continue;
            if (best == null)
                best = file;
        }
        return best;
    }

    /// <summary>
    /// Remove rig branches with nothing to draw. Skinning reads the Skeleton, not these
    /// nodes, and every FBX joint imports as 3-4 pivot objects that the renderer, the
    /// shadow pass and each behavior tick walked every frame for every animal.
    /// </summary>
    static void PruneEmptyRigNodes(GameObject root)
    {
        bool KeepBranch(GameObject go)
        {
            bool keep = go.Behaviors.Count > 0;
            for (int i = go.Children.Count - 1; i >= 0; i--)
            {
                var child = go.Children[i];
                if (child == null) continue;
                if (KeepBranch(child))
                    keep = true;
                else
                    child.RemoveFromParent();
            }
            return keep;
        }
        KeepBranch(root);
    }

    /// <summary>
    /// Drop the model so its lowest vertex sits on the host origin. The rig pivot
    /// is in the body, which left models floating or sunk depending on the slope.
    /// </summary>
    static void PlantFeet(GameObject model)
    {
        float minY = float.PositiveInfinity;
        ScanFeet(model, SN.Matrix4x4.Identity, ref minY);
        if (float.IsPositiveInfinity(minY) || MathF.Abs(minY) < 1e-4f)
            return;
        var p = model.Transform.Position;
        model.Transform.Position = new Vector3(p.X, p.Y - minY, p.Z);
    }

    static void ScanFeet(GameObject go, SN.Matrix4x4 parentToHost, ref float minY)
    {
        var toHost = TransformUtil.WorldFromTransform(go.Transform) * parentToHost;
        var mesh = go.Behaviors?.OfType<MeshFilter>().FirstOrDefault()?.Mesh;
        if (mesh != null)
        {
            mesh.GetLocalBounds(out var bmin, out var bmax);
            for (int i = 0; i < 8; i++)
            {
                var corner = new SN.Vector3(
                    (i & 1) == 0 ? bmin.X : bmax.X,
                    (i & 2) == 0 ? bmin.Y : bmax.Y,
                    (i & 4) == 0 ? bmin.Z : bmax.Z);
                float y = corner.X * toHost.M12 + corner.Y * toHost.M22 + corner.Z * toHost.M32 + toHost.M42;
                if (y < minY) minY = y;
            }
        }
        if (go.Children == null) return;
        for (int i = 0; i < go.Children.Count; i++)
        {
            var child = go.Children[i];
            if (child != null) ScanFeet(child, toHost, ref minY);
        }
    }

    /// <summary>Outward normal of the stand surface, so fauna lie on a hill instead of the planet radius.</summary>
    static SN.Vector3 GroundNormal(PlanetTerrain terrain, SN.Vector3 dir, float radius)
    {
        if (dir.LengthSquared() < 1e-8f) return SN.Vector3.UnitY;
        dir = SN.Vector3.Normalize(dir);
        float ang = 2.4f / MathF.Max(radius, 1f);
        var axis = MathF.Abs(dir.Y) < 0.92f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        var east = SN.Vector3.Normalize(SN.Vector3.Cross(dir, axis));
        var north = SN.Vector3.Cross(east, dir);
        SN.Vector3 At(SN.Vector3 tangent)
        {
            var d = SN.Vector3.Normalize(dir + tangent * ang);
            return d * terrain.SampleStandWorldRadius(d);
        }
        var n = SN.Vector3.Cross(At(east) - At(-east), At(north) - At(-north));
        if (n.LengthSquared() < 1e-8f) return dir;
        n = SN.Vector3.Normalize(n);
        if (SN.Vector3.Dot(n, dir) < 0f) n = -n;
        return n;
    }

    static SN.Vector3 Tangent(SN.Vector3 up, float heading)
    {
        var axis = MathF.Abs(up.Y) < 0.92f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        var east = SN.Vector3.Normalize(SN.Vector3.Cross(up, axis));
        var north = SN.Vector3.Cross(east, up);
        return north * MathF.Cos(heading) + east * MathF.Sin(heading);
    }

    static float Hash01(string salt, int n)
    {
        unchecked
        {
            int h = 17;
            for (int i = 0; i < salt.Length; i++)
                h = h * 31 + salt[i];
            h = h * 31 + n * 73856093;
            h &= 0x7fffffff;
            return (h % 10000) / 10000f;
        }
    }

    void EnsureRoot()
    {
        if (_root != null && _root.Parent != null) return;
        _root = new GameObject("PlanetFauna") { IsRuntimeGenerated = true };
        if (gameObject != null) gameObject.AddChild(_root);
        else SceneService.Add(_root);
    }

    static void DespawnAnimal(HerdAnimal animal)
    {
        var go = animal.Go;
        if (go == null) return;
        try { SceneService.Destroy(go); }
        catch { try { go.RemoveFromParent(); } catch { } }
    }

    void ClearHerd()
    {
        for (int i = 0; i < _herd.Count; i++)
            DespawnAnimal(_herd[i]);
        _herd.Clear();
        _landNavGrid = _aquaticNavGrid = _bakingGrid = _spareNavGrid = null;
        _navBakeCooldown = 0f;
        if (_root != null)
        {
            try { SceneService.Destroy(_root); }
            catch { try { _root.RemoveFromParent(); } catch { } }
            _root = null;
        }
    }

    sealed class HerdAnimal
    {
        public GameObject? Go;
        public GameObject? Model;
        public Animator? Anim;
        public string Species = "";
        public bool Aquatic;
        public SN.Vector3 Dir;
        public SN.Vector3 Facing;
        public SN.Vector3 Normal;
        public SN.Vector3 NormalDir;
        public bool HasNormal;
        public float Heading;
        public float Spacing;
        public float IdleLeft;
        public bool Diurnal;
        public string Pose = "";
        public FaunaCell Cell;
        /// <summary>Direction <see cref="Cell"/> was worked out for.</summary>
        public SN.Vector3 CellDir;
        /// <summary>World position from the last seat.</summary>
        public SN.Vector3 WorldPos;
        public float LastRadius;
        public bool Seated;
        /// <summary>Seconds to keep distance after a strike so predators do not glue to the player.</summary>
        public float CombatCd;
        public float AvoidTime;
        public float AvoidSign = 1f;
        public float CapsuleRadius;
        public float CapsuleHeight;
        public float CapsuleCenterHeight;
        public bool HasMeasuredCapsule;
        public FaunaArchetype Archetype;
        public FaunaArchetype? ArchetypeSetting;
        public bool Hostile;
        public bool Exhausted;
        public float BlockedTime;
        public float SeekWaterTime;
        public int WaterSearchGeneration = -1;
        public BehaviorTree? AiTree;
        public Blackboard? AiBlackboard;
        public float AiTickTimer;
        public float RepathTimer;
        public readonly List<SN.Vector3> NavWaypoints = new();
        public int NavWaypointIndex;
        public SN.Vector3 HomePos;
        public SN.Vector3 LastWaterHint;
        public bool HasWaterHint;
        public float Hunger01;
        public float Stamina01 = 1f;
        public string CurrentAiAction = "";
        public float DesiredSpeedScale = 1f;
        public SN.Vector3 AiMoveTarget;
        public bool HasAiMoveTarget;
    }

    sealed class SpeciesAssets
    {
        public string ModelPath = "";
        public string? IdlePath;
        public string? WalkPath;
        public string? RunPath;
        public string? AlbedoPath;
        public string? NormalPath;
        public string? AoPath;
    }

    /// <summary>What a fauna layer needs on every spawn pass, worked out once when the table is bound.</summary>
    sealed class LayerInfo
    {
        public string Species = "";
        public string ModelPath = "";
        public bool Aquatic;
        public string[] Mask = Array.Empty<string>();
        /// <summary>A spot search failed. These say when the same search is worth running again.</summary>
        public float RetryAt;
        public int FailedHerd = -1;
        public SN.Vector3 FailedDir;
    }

    /// <summary>
    /// One imported rig that animals are stamped from. The FBX, its clips and its maps
    /// load once on a worker. The rig is then restored from JSON once, the way the scene
    /// loader would, and every animal is an in-memory copy of that. It used to be a full
    /// FBX import per mesh part, per animal, on the game thread.
    /// </summary>
    sealed class RigTemplate
    {
        public string ModelPath = "";
        public string Species = "";
        public string?[] WarmTextures = Array.Empty<string?>();
        /// <summary>Set by the worker when the import is done. Cleared once <see cref="Json"/> is built.</summary>
        public volatile GameObject? Imported;
        public volatile bool Failed;
        public volatile string? Error;
        public string Json = "";
        public Mesh?[] Meshes = Array.Empty<Mesh?>();
        public string[] ModelPaths = Array.Empty<string>();
        public string[] PartIndices = Array.Empty<string>();
        /// <summary>Each renderer's material as the importer made it, and the material files it listed.</summary>
        public Material?[] Materials = Array.Empty<Material?>();
        public string[][] MaterialFiles = Array.Empty<string[]>();
        /// <summary>The restored rig animals are copied from. Never added to the scene.</summary>
        public GameObject? Prototype;
        /// <summary>The rig cannot be copied. Each animal is restored (or imported) on its own.</summary>
        public bool NoPrototype;

        public bool Loaded => Imported != null || Prototype != null || Json.Length > 0 || NoPrototype;
        public bool Ready => Prototype != null || NoPrototype;
    }
}
