#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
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
    const int MaxActiveMistEmitters = 6;
    const int MaxActivePois = 8;

    [Persist] public int CellsPerEdge { get; set; } = CellsPerFaceEdge;

    FaunaLayerRecipe[] _fauna = Array.Empty<FaunaLayerRecipe>();
    UnderwaterLifeRecipe[] _underwater = Array.Empty<UnderwaterLifeRecipe>();
    ResourceVeinRecipe[] _veins = Array.Empty<ResourceVeinRecipe>();
    GeyserRecipe[] _geysers = Array.Empty<GeyserRecipe>();
    WaterfallSpringRecipe[] _waterfallSprings = Array.Empty<WaterfallSpringRecipe>();
    LandmarkPoiRecipe[] _landmarkPois = Array.Empty<LandmarkPoiRecipe>();

    public FaunaLayerRecipe[] FaunaLayers => _fauna;
    public UnderwaterLifeRecipe[] UnderwaterLife => _underwater;
    public ResourceVeinRecipe[] ResourceVeins => _veins;
    public GeyserRecipe[] Geysers => _geysers;
    public WaterfallSpringRecipe[] WaterfallSprings => _waterfallSprings;
    public LandmarkPoiRecipe[] LandmarkPois => _landmarkPois;

    sealed class StreamedEmitter
    {
        public string Key = "";
        public GameObject Go = null!;
        public ParticleEmitter Emitter = null!;
        public bool IsGeyser;
        public float EruptionInterval;
        public float BaseRate;
        public float PhaseOffset;
    }

    readonly Dictionary<string, StreamedEmitter> _activeEmitters = new(StringComparer.Ordinal);
    readonly Dictionary<string, GameObject> _activePois = new(StringComparer.Ordinal);
    readonly List<string> _pruneBuf = new();
    float _streamTimer;

    public override void OnEnable()
    {
        base.OnEnable();
        if (gameObject == null) return;
        var behaviors = gameObject.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] is not PlanetLifeStreaming existing) continue;
            if (ReferenceEquals(existing, this)) return;
            gameObject.RemoveBehavior(this);
            return;
        }
    }

    public override void OnDisable()
    {
        base.OnDisable();
        ClearStreamedObjects();
    }

    public override void OnDestroy()
    {
        ClearStreamedObjects();
        base.OnDestroy();
    }

    public void BindRecipe(PlanetRecipe? recipe)
    {
        ClearStreamedObjects();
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

    public override void Update()
    {
        if (gameObject == null) return;
        bool hasEmitters = _geysers.Length > 0 || _waterfallSprings.Length > 0;
        bool hasPois = _landmarkPois.Length > 0;
        if (!hasEmitters && !hasPois) return;

        float dt = MathF.Min(0.1f, Time.deltaTime);
        float now = Time.time;

        // Pulse active geyser emitters every frame (cheap scalar check)
        foreach (var se in _activeEmitters.Values)
        {
            if (!se.IsGeyser || se.EruptionInterval <= 0.5f) continue;
            float phase = ((now + se.PhaseOffset) % se.EruptionInterval) / se.EruptionInterval;
            // Erupt strongly for ~22% of the cycle, simmer gently otherwise
            se.Emitter.EmissionRate = phase < 0.22f ? se.BaseRate : se.BaseRate * 0.14f;
        }

        _streamTimer -= dt;
        if (_streamTimer > 0f) return;
        _streamTimer = 0.65f;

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

        if (hasEmitters)
            UpdateMistEmitters(terrain, config, camDir, maxAng, worldScale);
        if (hasPois)
            UpdateLandmarkPois(terrain, config, camDir, maxAng, worldScale);
    }

    void UpdateMistEmitters(PlanetTerrain terrain, PlanetConfig config, SN.Vector3 camDir, float maxAng, float worldScale)
    {
        float cosCut = MathF.Cos(maxAng);
        float cosDespawn = MathF.Cos(maxAng * 1.35f);

        // Prune far emitters
        _pruneBuf.Clear();
        foreach (var kv in _activeEmitters)
        {
            var localPos = new SN.Vector3((float)kv.Value.Go.Transform.Position.X,
                                          (float)kv.Value.Go.Transform.Position.Y,
                                          (float)kv.Value.Go.Transform.Position.Z);
            float len = localPos.Length();
            if (len < 1e-3f || SN.Vector3.Dot(localPos / len, camDir) < cosDespawn)
                _pruneBuf.Add(kv.Key);
        }
        for (int i = 0; i < _pruneBuf.Count; i++)
        {
            if (_activeEmitters.Remove(_pruneBuf[i], out var se))
                se.Go.RemoveFromParent();
        }

        if (_activeEmitters.Count >= MaxActiveMistEmitters) return;

        // Geysers
        for (int i = 0; i < _geysers.Length && _activeEmitters.Count < MaxActiveMistEmitters; i++)
        {
            var gy = _geysers[i];
            var dirs = PlanetSurfaceUtility.GetGeyserAnchors(config, gy, i);
            for (int k = 0; k < dirs.Length && _activeEmitters.Count < MaxActiveMistEmitters; k++)
            {
                var dir = dirs[k];
                if (SN.Vector3.Dot(dir, camDir) < cosCut) continue;
                string key = $"gy:{i}:{k}";
                if (_activeEmitters.ContainsKey(key)) continue;

                float r = terrain.SampleSurfaceRadius(dir) / worldScale;
                var localPos = dir * (r + 0.4f);
                var go = new GameObject($"GeyserSteam_{i}_{k}");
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
            }
        }

        // Waterfall springs
        for (int i = 0; i < _waterfallSprings.Length && _activeEmitters.Count < MaxActiveMistEmitters; i++)
        {
            var ws = _waterfallSprings[i];
            if (ws.MistIntensity <= 0.02f) continue;
            var dirs = PlanetSurfaceUtility.GetWaterfallSpringAnchors(config, ws, i);
            for (int k = 0; k < dirs.Length && _activeEmitters.Count < MaxActiveMistEmitters; k++)
            {
                var dir = dirs[k];
                if (SN.Vector3.Dot(dir, camDir) < cosCut) continue;
                string key = $"ws:{i}:{k}";
                if (_activeEmitters.ContainsKey(key)) continue;

                float r = terrain.SampleSurfaceRadius(dir) / worldScale;
                var localPos = dir * (r + 0.5f);
                var go = new GameObject($"WaterfallMist_{i}_{k}");
                go.Transform.Position = new Vector3(localPos.X, localPos.Y, localPos.Z);
                float rate = Math.Clamp(18f * ws.MistIntensity, 4f, 45f);
                var pe = new ParticleEmitter
                {
                    EmissionRate = rate,
                    MaxParticles = 100,
                    Shape = EmitterShape.Sphere,
                    ShapeRadius = 1.6f,
                    Lifetime = 2.4f,
                    StartSpeed = 1.8f,
                    StartSize = 1.2f,
                    EndSize = 3.4f,
                    EmissionDirection = dir,
                    StartColor = new SN.Vector4(0.88f, 0.94f, 1.0f, 0.42f * Math.Clamp(ws.MistIntensity, 0.2f, 1.5f)),
                    EndColor = new SN.Vector4(0.88f, 0.94f, 1.0f, 0f),
                    PlayOnAwake = true,
                    Loop = true
                };
                go.AddBehavior(pe);
                gameObject?.AddChild(go);
                _activeEmitters[key] = new StreamedEmitter
                {
                    Key = key,
                    Go = go,
                    Emitter = pe,
                    IsGeyser = false,
                    BaseRate = rate
                };
            }
        }
    }

    void UpdateLandmarkPois(PlanetTerrain terrain, PlanetConfig config, SN.Vector3 camDir, float maxAng, float worldScale)
    {
        float cosCut = MathF.Cos(maxAng * 1.4f);
        float cosDespawn = MathF.Cos(maxAng * 1.85f);

        _pruneBuf.Clear();
        foreach (var kv in _activePois)
        {
            var localPos = new SN.Vector3((float)kv.Value.Transform.Position.X,
                                          (float)kv.Value.Transform.Position.Y,
                                          (float)kv.Value.Transform.Position.Z);
            float len = localPos.Length();
            if (len < 1e-3f || SN.Vector3.Dot(localPos / len, camDir) < cosDespawn)
                _pruneBuf.Add(kv.Key);
        }
        for (int i = 0; i < _pruneBuf.Count; i++)
        {
            if (_activePois.Remove(_pruneBuf[i], out var go))
                go.RemoveFromParent();
        }

        if (_activePois.Count >= MaxActivePois) return;

        for (int i = 0; i < _landmarkPois.Length && _activePois.Count < MaxActivePois; i++)
        {
            var poi = _landmarkPois[i];
            if (string.IsNullOrWhiteSpace(poi.PrefabPath)) continue;
            var dirs = PlanetSurfaceUtility.GetLandmarkPoiAnchors(config, poi, i);
            for (int k = 0; k < dirs.Length && _activePois.Count < MaxActivePois; k++)
            {
                var dir = dirs[k];
                if (SN.Vector3.Dot(dir, camDir) < cosCut) continue;
                string key = $"poi:{i}:{k}";
                if (_activePois.ContainsKey(key)) continue;

                var spawned = TryInstantiatePoiAsset(poi.PrefabPath);
                if (spawned == null) continue;
                spawned.Name = $"{(string.IsNullOrWhiteSpace(poi.PoiId) ? "POI" : poi.PoiId)}_{i}_{k}";

                float r = terrain.SampleSurfaceRadius(dir) / worldScale;
                var localPos = dir * r;
                spawned.Transform.Position = new Vector3(localPos.X, localPos.Y, localPos.Z);
                float sc = MathF.Max(0.05f, poi.Scale);
                spawned.Transform.Scale = new Vector3(sc, sc, sc);

                // Orient Y-up to planet radial direction (or surface normal if AlignToNormal)
                var up = SN.Vector3.Normalize(dir);
                var q = FromToRotation(SN.Vector3.UnitY, up);
                var euler = QuaternionToEulerDeg(q);
                spawned.Transform.Rotation = new Vector3(euler.X, euler.Y, euler.Z);

                gameObject?.AddChild(spawned);
                _activePois[key] = spawned;
            }
        }
    }

    static GameObject? TryInstantiatePoiAsset(string path)
    {
        try
        {
            string resolved = path;
            if (!Path.IsPathRooted(resolved))
            {
                string? root = ProjectService.Current?.RootPath;
                if (!string.IsNullOrEmpty(root))
                    resolved = Path.Combine(root, resolved);
            }
            if (!File.Exists(resolved)) return null;

            string ext = Path.GetExtension(resolved);
            if (ext.Equals(".prefab", StringComparison.OrdinalIgnoreCase))
                return Prefab.Load(resolved)?.Instantiate();
            return ModelImporter.ImportModel(resolved);
        }
        catch
        {
            return null;
        }
    }

    static SN.Quaternion FromToRotation(SN.Vector3 from, SN.Vector3 to)
    {
        float dot = Math.Clamp(SN.Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.9999f) return SN.Quaternion.Identity;
        if (dot < -0.9999f) return SN.Quaternion.CreateFromAxisAngle(SN.Vector3.UnitX, MathF.PI);
        var axis = SN.Vector3.Normalize(SN.Vector3.Cross(from, to));
        return SN.Quaternion.CreateFromAxisAngle(axis, MathF.Acos(dot));
    }

    static SN.Vector3 QuaternionToEulerDeg(SN.Quaternion q)
    {
        const float Rad2Deg = 180f / MathF.PI;
        float sinr = 2f * (q.W * q.X + q.Y * q.Z);
        float cosr = 1f - 2f * (q.X * q.X + q.Y * q.Y);
        float rx = MathF.Atan2(sinr, cosr) * Rad2Deg;
        float sinp = Math.Clamp(2f * (q.W * q.Y - q.Z * q.X), -1f, 1f);
        float ry = MathF.Asin(sinp) * Rad2Deg;
        float siny = 2f * (q.W * q.Z + q.X * q.Y);
        float cosy = 1f - 2f * (q.Y * q.Y + q.Z * q.Z);
        float rz = MathF.Atan2(siny, cosy) * Rad2Deg;
        return new SN.Vector3(rx, ry, rz);
    }

    void ClearStreamedObjects()
    {
        foreach (var se in _activeEmitters.Values)
            se.Go.RemoveFromParent();
        foreach (var go in _activePois.Values)
            go.RemoveFromParent();
        _activeEmitters.Clear();
        _activePois.Clear();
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
