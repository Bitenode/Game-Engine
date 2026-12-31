#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Building;
using Game_Engine.Core.Input;
using Game_Engine.Core.Physics;
using Game_Engine.Core.Planet;
using GEInput = Game_Engine.Core.Input.Input;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// Play-mode modular base building component backed by <see cref="PrimitiveLibrary"/>.
/// Supports planet radial-up alignment, socket-to-socket snapping, live Block Studio library sync,
/// and JSON persistence across play sessions.
/// Default Play-mode keys: 'V' toggles build mode; in build mode ',' / '.' cycle block, 'T' rotate 90°,
/// 'B' place block, 'X' demolish block.
/// </summary>
[ComponentCategory("Gameplay")]
public sealed class StructureBuilderBehavior : Behavior
{
    [Persist] public float BuildRange { get; set; } = 15f;
    /// <summary>Grid spacing for free (non socket-snapped) placement. 0 disables grid snapping.</summary>
    [Persist] public float GridStep { get; set; } = 1f;
    [Persist] public bool EnableSocketSnapping { get; set; } = true;
    [Persist] public bool AlignToPlanetUp { get; set; } = true;
    [Persist] public bool AutoSave { get; set; } = true;
    [Persist] public string SaveKey { get; set; } = "default";
    [Persist] public string SelectedPrimitiveId { get; set; } = "";
    [Persist] public bool InputEnabled { get; set; } = true;
    /// <summary>When on, building keys and the placement preview are active. Toggled with V in Play.</summary>
    [Persist] public bool BuildMode { get; set; } = false;
    [Persist] public bool ShowPreview { get; set; } = true;

    readonly List<PlacedBlockRecord> _unresolved = new();
    GameObject? _preview;
    PrimitiveDefinition? _previewDef;
    float _previewTimer;

    sealed class PlacedEntry
    {
        public required GameObject GameObject;
        public required PlacedBlockRecord Record;
        public required PrimitiveDefinition Definition;
        public PlanetTerrain? Planet;
    }

    readonly List<PlacedEntry> _placed = new();
    readonly List<CollisionWorld.RaycastHit> _hits = new();
    PrimitiveLibrary? _library;
    string? _projectRootOverride;
    string? _activeSavePath;
    Camera? _camera;
    int _yawQuarterTurns;

    /// <summary>Raised after a block is placed or restored.</summary>
    public event Action<GameObject>? BlockPlaced;
    /// <summary>Raised just before a placed block is removed.</summary>
    public event Action<GameObject>? BlockRemoving;

    [HideInInspector] public PrimitiveLibrary? Library => _library;
    [HideInInspector] public int PlacedCount => _placed.Count;
    [HideInInspector]
    public int YawQuarterTurns
    {
        get => _yawQuarterTurns;
        set => _yawQuarterTurns = value & 3;
    }

    [HideInInspector]
    public PrimitiveDefinition? SelectedPrimitive
        => _library?.FindById(SelectedPrimitiveId) ?? _library?.Primitives.FirstOrDefault();

    public IReadOnlyList<PlacedBlockRecord> GetPlacedRecords()
    {
        var list = new List<PlacedBlockRecord>(_placed.Count);
        for (int i = 0; i < _placed.Count; i++)
        {
            SyncRecordFromObject(_placed[i]);
            list.Add(_placed[i].Record.Clone());
        }
        // Blocks whose planet or definition is missing right now must survive the next auto-save.
        foreach (var r in _unresolved) list.Add(r.Clone());
        return list;
    }

    public IReadOnlyList<GameObject> GetPlacedObjects() => _placed.Select(e => e.GameObject).ToList();

    public override void OnEnable()
    {
        base.OnEnable();
        PrimitiveLibrary.LibraryChanged -= OnLibraryChanged;
        PrimitiveLibrary.LibraryChanged += OnLibraryChanged;
    }

    public override void OnDisable()
    {
        PrimitiveLibrary.LibraryChanged -= OnLibraryChanged;
        ClearPreview();
        base.OnDisable();
    }

    public override void OnDestroy() => ClearPreview();

    public override void Start()
    {
        ResolveCamera();
        if (_library == null) LoadLibrary(_projectRootOverride);
        if (AutoSave && _placed.Count == 0)
        {
            string? path = ResolveAutoSavePath();
            if (path != null && File.Exists(path))
                RestorePlacements(path);
        }
        if (InputEnabled)
            LogInfo("StructureBuilder ready — 'V' build mode, ',' / '.' cycle block, 'T' rotate, 'B' place, 'X' demolish.");
    }

    public override void Update()
    {
        if (!SceneService.PlayMode)
            return;
        if (!InputEnabled)
        {
            ClearPreview();
            return;
        }

        if (_library == null)
            LoadLibrary(_projectRootOverride);

        if (GEInput.WorldInputEnabled)
        {
            if (GEInput.GetKeyDown(KeyCode.V))
            {
                BuildMode = !BuildMode;
                _previewTimer = 0f;
                LogInfo(BuildMode ? $"Build mode on ('{SelectedPrimitive?.Name}')." : "Build mode off.");
            }

            if (BuildMode)
            {
                int cycle = GEInput.GetKeyDown(KeyCode.OemComma) ? -1 : GEInput.GetKeyDown(KeyCode.OemPeriod) ? 1 : 0;
                if (cycle != 0 && CyclePrimitive(cycle) is { } chosen)
                {
                    _previewTimer = 0f;
                    LogInfo($"StructureBuilder: selected '{chosen.Name}'.");
                }

                if (GEInput.GetKeyDown(KeyCode.T))
                {
                    RotateQuarterTurn(1);
                    _previewTimer = 0f;
                }

                if (GEInput.GetKeyDown(KeyCode.B) && TryGetLookRay(out var o, out var d))
                {
                    if (TryPlaceAlongRay(o, d) == null)
                        LogInfo("StructureBuilder: no surface in range.");
                    _previewTimer = 0f;
                }

                if (GEInput.GetKeyDown(KeyCode.X) && TryGetLookRay(out var o2, out var d2))
                {
                    TryDemolishAlongRay(o2, d2);
                    _previewTimer = 0f;
                }
            }
        }

        if (!BuildMode || !ShowPreview)
        {
            ClearPreview();
            return;
        }
        // Planet raycasts are costly; 15 Hz is enough for a preview.
        _previewTimer -= Time.deltaTime;
        if (_previewTimer > 0f) return;
        _previewTimer = 1f / 15f;
        if (TryGetLookRay(out var po, out var pd))
            UpdatePreview(po, pd);
    }

    /// <summary>The collider-free preview block, or null when none is shown.</summary>
    [HideInInspector] public GameObject? PreviewObject => _preview is { Enabled: true } ? _preview : null;

    /// <summary>Move the preview to where a block placed along this ray would go.</summary>
    public bool UpdatePreview(SN.Vector3 origin, SN.Vector3 direction)
    {
        var def = SelectedPrimitive;
        if (def == null || !TryFindSurface(origin, direction, out var point, out var normal, out var planet))
        {
            if (_preview != null) _preview.Enabled = false;
            return false;
        }
        if (_preview == null || !ReferenceEquals(_previewDef, def) || !_preview.IsInScene)
        {
            ClearPreview();
            _preview = PrimitiveMeshBuilder.BuildPrimitiveGameObject(def, "Build Preview", _projectRootOverride);
            _preview.IsRuntimeGenerated = true;
            StripForPreview(_preview);
            _previewDef = def;
            SceneService.Add(_preview);
        }
        var pose = ComputePlacementPose(point, normal, planet, _yawQuarterTurns, def);
        _preview.Transform.LocalPosition = pose.Position;
        _preview.Transform.SetRotationQuaternion(pose.Rotation);
        _preview.Enabled = true;
        return true;
    }

    static void StripForPreview(GameObject go)
    {
        foreach (var b in go.Behaviors.ToArray())
        {
            if (b is Collider or PrimitiveInstanceTag) go.RemoveBehavior(b);
            else if (b is MeshRenderer mr) mr.CastShadows = false;
        }
        foreach (var c in go.Children) StripForPreview(c);
    }

    void ClearPreview()
    {
        if (_preview != null) DestroyObject(_preview);
        _preview = null;
        _previewDef = null;
    }

    /// <summary>Loads the project's <see cref="PrimitiveLibrary"/> and ensures a valid selection.</summary>
    public PrimitiveLibrary LoadLibrary(string? projectRootOverride = null)
    {
        _projectRootOverride = projectRootOverride;
        _library = PrimitiveLibrary.LoadForProject(projectRootOverride);
        EnsureSelection();
        return _library;
    }

    void EnsureSelection()
    {
        if (_library != null && _library.FindById(SelectedPrimitiveId) == null)
            SelectedPrimitiveId = _library.Primitives.FirstOrDefault()?.Id ?? "";
    }

    /// <summary>Cycles the active primitive brush forward or backward through the loaded library.</summary>
    public PrimitiveDefinition? CyclePrimitive(int delta = 1)
    {
        var lib = _library ?? LoadLibrary(_projectRootOverride);
        int count = lib.Primitives.Count;
        if (count == 0) return null;

        int idx = lib.Primitives.FindIndex(p => string.Equals(p.Id, SelectedPrimitiveId, StringComparison.OrdinalIgnoreCase));
        int next = idx < 0 ? 0 : (((idx + delta) % count) + count) % count;
        var chosen = lib.Primitives[next];
        SelectedPrimitiveId = chosen.Id;
        return chosen;
    }

    /// <summary>Rotates the pending block placement by 90-degree increments around local +Y.</summary>
    public int RotateQuarterTurn(int delta = 1)
    {
        _yawQuarterTurns = (_yawQuarterTurns + delta) & 3;
        return _yawQuarterTurns;
    }

    /// <summary>
    /// Computes the world-space placement pose for <paramref name="def"/> at a ray hit point.
    /// Local +Y follows the planet's radial up (when <see cref="AlignToPlanetUp"/> is set) or world up;
    /// <paramref name="yawQuarterTurns"/> spins the block around that axis. Nearby compatible sockets win,
    /// otherwise the pose is snapped to <see cref="GridStep"/>.
    /// </summary>
    public (SN.Vector3 Position, SN.Quaternion Rotation, bool Snapped) ComputePlacementPose(
        SN.Vector3 hitPoint,
        SN.Vector3 hitNormal,
        PlanetTerrain? planet,
        int yawQuarterTurns,
        PrimitiveDefinition def)
    {
        bool onPlanet = planet != null && AlignToPlanetUp;
        var origin = onPlanet ? planet!.GetWorldCenter() : FloatingOrigin.AbsoluteToWorld(0, 0, 0);
        var up = onPlanet ? PlanetSurfaceFrame.NormalizeOr(hitPoint - origin, SN.Vector3.UnitY) : SN.Vector3.UnitY;
        var normal = PlanetSurfaceFrame.NormalizeOr(hitNormal, up);

        var baseForward = BaseForward(up);
        var forward = PlanetSurfaceFrame.RotateYaw(baseForward, up, (yawQuarterTurns & 3) * 90f);
        var targetRot = TransformUtil.LookRotation(forward, up);

        float sx = MathF.Max(0.05f, def?.SizeX ?? 1f);
        float sy = MathF.Max(0.05f, def?.SizeY ?? 1f);
        float sz = MathF.Max(0.05f, def?.SizeZ ?? 1f);
        float extent = MathF.Max(sx, MathF.Max(sy, sz));

        // Geometry bottom is anchored at local y = -0.5. Push out of side faces and ceilings.
        var targetPos = hitPoint + up * 0.5f;
        float facing = SN.Vector3.Dot(normal, up);
        if (facing < -0.7f)
        {
            targetPos = hitPoint - up * (sy - 0.5f);
        }
        else if (facing < 0.5f && PlanetSurfaceFrame.TryProject(normal, up, out var side))
        {
            var right = SN.Vector3.Transform(SN.Vector3.UnitX, targetRot);
            var back = SN.Vector3.Transform(SN.Vector3.UnitZ, targetRot);
            float push = 0.5f * (MathF.Abs(SN.Vector3.Dot(side, right)) * sx + MathF.Abs(SN.Vector3.Dot(side, back)) * sz);
            targetPos = hitPoint + side * push - up * (sy * 0.5f - 0.5f);
        }

        if (EnableSocketSnapping && def != null)
        {
            float maxSnapDist = MathF.Max(0.75f, MathF.Max(GridStep, extent) * 0.85f);
            var nearby = CollectNearbyBlocks(targetPos, maxSnapDist + extent * 2f + 2f);

            bool IsFree(SN.Vector3 p, SN.Quaternion _)
            {
                for (int i = 0; i < nearby.Count; i++)
                    if (SN.Vector3.DistanceSquared(nearby[i].Pos, p) < 0.01f * 0.01f) return false;
                return true;
            }

            bool snapped = false;
            float bestDist = maxSnapDist;
            var bestPos = targetPos;
            var bestRot = targetRot;
            foreach (var n in nearby)
            {
                var nUp = SN.Vector3.Transform(SN.Vector3.UnitY, n.Rot);
                if (SN.Vector3.Dot(nUp, up) < 0.7f) continue;

                // Express the requested heading as quarter turns inside the neighbor's frame.
                int rel = RelativeQuarterTurns(targetRot, n.Rot);
                if (PrimitiveMeshBuilder.TryComputeSocketSnap(
                        def, rel, targetPos, targetRot, n.Def, n.Pos, n.Rot, bestDist, IsFree,
                        out var candPos, out var candRot))
                {
                    bestDist = SN.Vector3.Distance(targetPos, candPos);
                    bestPos = candPos;
                    bestRot = candRot;
                    snapped = true;
                }
            }
            if (snapped) return (bestPos, bestRot, true);
        }

        if (GridStep > 1e-4f)
        {
            var gridRight = SN.Vector3.Normalize(SN.Vector3.Cross(baseForward, up));
            var rel = targetPos - origin;
            float a = SN.Vector3.Dot(rel, gridRight);
            float b = SN.Vector3.Dot(rel, baseForward);
            targetPos += gridRight * (MathF.Round(a / GridStep) * GridStep - a)
                       + baseForward * (MathF.Round(b / GridStep) * GridStep - b);
        }
        return (targetPos, targetRot, false);
    }

    /// <summary>
    /// Stable heading for a given up: -Z carried from +Y by the shortest arc, so the frame is continuous
    /// everywhere except the south pole.
    /// </summary>
    static SN.Vector3 BaseForward(SN.Vector3 up)
    {
        var seed = PlanetSurfaceFrame.WorldYawForward(0f);
        float d = SN.Vector3.Dot(SN.Vector3.UnitY, up);
        if (d < -0.999f) return PlanetSurfaceFrame.Transport(seed, up);
        var axis = SN.Vector3.Cross(SN.Vector3.UnitY, up);
        var q = SN.Quaternion.Normalize(new SN.Quaternion(axis, 1f + d));
        return PlanetSurfaceFrame.Transport(SN.Vector3.Transform(seed, q), up);
    }

    static int RelativeQuarterTurns(SN.Quaternion target, SN.Quaternion frame)
    {
        var f = SN.Vector3.Transform(SN.Vector3.Transform(-SN.Vector3.UnitZ, target), SN.Quaternion.Inverse(frame));
        // Positive yaw around +Y turns -Z toward -X.
        float angle = MathF.Atan2(-f.X, -f.Z);
        return (int)MathF.Round(angle / (MathF.PI * 0.5f)) & 3;
    }

    List<(PrimitiveDefinition Def, SN.Vector3 Pos, SN.Quaternion Rot)> CollectNearbyBlocks(SN.Vector3 center, float radius)
    {
        var result = new List<(PrimitiveDefinition, SN.Vector3, SN.Quaternion)>();
        var seen = new HashSet<GameObject>();
        float r2 = radius * radius;

        void Consider(GameObject go, PrimitiveDefinition def)
        {
            var p = go.Transform.WorldPosition;
            if (SN.Vector3.DistanceSquared(p, center) <= r2 && seen.Add(go))
                result.Add((def, p, go.Transform.WorldRotation));
        }

        foreach (var e in _placed)
            if (e.GameObject.IsInScene) Consider(e.GameObject, e.Definition);

        if (_library != null)
        {
            var stack = new Stack<GameObject>(SceneService.Root);
            while (stack.Count > 0)
            {
                var go = stack.Pop();
                if (!go.Enabled || go.IsRuntimeGenerated) continue;
                var tag = go.GetComponent<PrimitiveInstanceTag>();
                if (tag != null && !seen.Contains(go) && _library.FindById(tag.PrimitiveId) is { } def)
                    Consider(go, def);
                foreach (var c in go.Children) stack.Push(c);
            }
        }
        return result;
    }

    /// <summary>
    /// Instantiates a primitive block with collider and <see cref="PrimitiveInstanceTag"/>,
    /// adds it to the active scene, records it for persistence, and auto-saves when enabled.
    /// </summary>
    public GameObject? PlaceBlock(string primitiveId, SN.Vector3 hitPoint, SN.Vector3 hitNormal, PlanetTerrain? planet = null)
    {
        var lib = _library ?? LoadLibrary(_projectRootOverride);
        var def = lib.FindById(string.IsNullOrWhiteSpace(primitiveId) ? SelectedPrimitiveId : primitiveId);
        if (def == null)
            return null;

        var pose = ComputePlacementPose(hitPoint, hitNormal, planet, _yawQuarterTurns, def);
        var rec = new PlacedBlockRecord
        {
            PrimitiveId = def.Id,
            PlanetName = planet?.gameObject?.Name ?? "",
            IsLocalToPlanet = planet != null,
            YawQuarterTurns = _yawQuarterTurns & 3
        };
        var go = Spawn(def, rec, planet, pose.Position, pose.Rotation, SN.Vector3.One);
        TryAutoSave();
        return go;
    }

    GameObject Spawn(PrimitiveDefinition def, PlacedBlockRecord rec, PlanetTerrain? planet,
        SN.Vector3 pos, SN.Quaternion rot, SN.Vector3 scale)
    {
        var go = PrimitiveMeshBuilder.BuildPrimitiveGameObject(def, null, _projectRootOverride);
        go.Transform.LocalPosition = pos;
        go.Transform.LocalRotation = rot;          // Euler copy for scene serialization
        go.Transform.SetRotationQuaternion(rot);   // exact runtime orientation
        go.Transform.LocalScale = scale;

        var tag = go.GetComponent<PrimitiveInstanceTag>() ?? go.AddBehavior<PrimitiveInstanceTag>();
        tag.PrimitiveId = def.Id;
        tag.PlacementId = rec.PlacementId;
        tag.LibraryRevision = _library?.Revision ?? 0;

        SceneService.Add(go);
        var entry = new PlacedEntry { GameObject = go, Record = rec, Definition = def, Planet = planet };
        SyncRecordFromObject(entry);
        _placed.Add(entry);
        BlockPlaced?.Invoke(go);
        return go;
    }

    /// <summary>Cleanly removes a placed block from the scene, unregisters its collider, and updates persistence.</summary>
    public bool RemoveBlock(GameObject blockGo)
    {
        if (blockGo == null)
            return false;

        int idx = _placed.FindIndex(e => ReferenceEquals(e.GameObject, blockGo));
        if (idx < 0)
            return false;

        BlockRemoving?.Invoke(blockGo);
        _placed.RemoveAll(e => ReferenceEquals(e.GameObject, blockGo));
        DestroyObject(blockGo);
        TryAutoSave();
        return true;
    }

    static void DestroyObject(GameObject go)
    {
        if (!SceneService.Destroy(go))
            SceneService.DestroyDetached(go);
    }

    /// <summary>Saves all currently placed blocks to <paramref name="filePath"/>.</summary>
    public void SavePlacements(string filePath)
    {
        StructurePersistence.Save(filePath, GetPlacedRecords(), SaveKey);
        _activeSavePath = filePath;
    }

    /// <summary>Replaces this builder's placed blocks with those saved in <paramref name="filePath"/>.</summary>
    public int RestorePlacements(string filePath, string? projectRootOverride = null)
    {
        var lib = _library == null || projectRootOverride != null
            ? LoadLibrary(projectRootOverride ?? _projectRootOverride)
            : _library;
        _activeSavePath = filePath;

        var records = StructurePersistence.Load(filePath);
        foreach (var old in _placed) DestroyObject(old.GameObject);
        _placed.Clear();
        _unresolved.Clear();

        int restored = 0;
        foreach (var rec in records)
        {
            if (rec == null) continue;
            var def = lib.FindById(rec.PrimitiveId);
            var planet = rec.IsLocalToPlanet ? ResolvePlanetByName(rec.PlanetName) : null;
            if (def == null || (rec.IsLocalToPlanet && planet == null))
            {
                _unresolved.Add(rec.Clone());
                continue;
            }

            var rot = rec.Rotation;
            // Planet space is axis-aligned; free positions are stored in authored coordinates.
            var pos = planet != null
                ? PlanetCenter(planet) + rec.Position
                : FloatingOrigin.AbsoluteToWorld(rec.PosX, rec.PosY, rec.PosZ);
            var scale = rec.Scale.LengthSquared() > 1e-8f ? rec.Scale : SN.Vector3.One;
            Spawn(def, rec.Clone(), rec.IsLocalToPlanet ? planet : null, pos, rot, scale);
            restored++;
        }
        return restored;
    }

    void OnLibraryChanged(PrimitiveLibrary lib)
    {
        if (_library == null || lib == null) return;
        _library = lib;
        EnsureSelection();
        foreach (var e in _placed)
            if (lib.FindById(e.Record.PrimitiveId) is { } updated) e.Definition = updated;
        PrimitiveMeshBuilder.SyncLibraryToScene(lib, _projectRootOverride);
    }

    string? ResolveAutoSavePath()
    {
        if (!string.IsNullOrWhiteSpace(_activeSavePath)) return _activeSavePath;
#if !PLAYER
        if (string.IsNullOrWhiteSpace(_projectRootOverride) && ProjectService.Current == null) return null;
#endif
        return StructurePersistence.GetDefaultFilePath(SaveKey, _projectRootOverride);
    }

    void TryAutoSave()
    {
        if (!AutoSave) return;
        string? path = ResolveAutoSavePath();
        if (path == null) return;
        try { StructurePersistence.Save(path, GetPlacedRecords(), SaveKey); }
        catch (Exception ex) { Log.Warning($"[StructureBuilder] Auto-save failed: {ex.Message}"); }
    }

    static void SyncRecordFromObject(PlacedEntry entry)
    {
        var t = entry.GameObject.Transform;
        var pos = t.WorldPosition;
        var rot = t.WorldRotation;
        if (entry.Planet != null)
        {
            pos -= PlanetCenter(entry.Planet);
            entry.Record.IsLocalToPlanet = true;
        }
        else
        {
            entry.Record.IsLocalToPlanet = false;
            var abs = FloatingOrigin.WorldToAbsolute(pos);
            pos = new SN.Vector3((float)abs.X, (float)abs.Y, (float)abs.Z);
        }
        entry.Record.Position = pos;
        entry.Record.Rotation = rot;
        entry.Record.Scale = t.LocalScale;
    }

    static SN.Vector3 PlanetCenter(PlanetTerrain planet)
        => planet.gameObject?.Transform.WorldPosition ?? planet.GetWorldCenter();

    static PlanetTerrain? ResolvePlanetByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        bool Match(PlanetTerrain p) => string.Equals(p.gameObject?.Name, name, StringComparison.OrdinalIgnoreCase);
        var found = PlanetTerrain.ActivePlanets.FirstOrDefault(Match);
        if (found != null) return found;
        var stack = new Stack<GameObject>(SceneService.Root);
        while (stack.Count > 0)
        {
            var go = stack.Pop();
            if (go.GetComponent<PlanetTerrain>() is { } p && Match(p)) return p;
            foreach (var c in go.Children) stack.Push(c);
        }
        return null;
    }

    /// <summary>Places the selected block on the first surface hit by the ray within <see cref="BuildRange"/>.</summary>
    public GameObject? TryPlaceAlongRay(SN.Vector3 origin, SN.Vector3 direction)
        => TryFindSurface(origin, direction, out var point, out var normal, out var planet)
            ? PlaceBlock(SelectedPrimitiveId, point, normal, planet)
            : null;

    bool TryFindSurface(SN.Vector3 origin, SN.Vector3 direction, out SN.Vector3 point, out SN.Vector3 normal, out PlanetTerrain? planet)
    {
        float range = MathF.Max(0.5f, BuildRange);
        planet = PlanetManipulationApi.FindNearestPlanet(origin);
        bool hitPhys = TryRaycast(origin, direction, range, out var physHit);

        if (planet != null && planet.Raycast(origin, direction, hitPhys ? physHit.Distance : range, out var planetHit)
            && (!hitPhys || planetHit.Distance < physHit.Distance))
        {
            point = planetHit.Point;
            normal = planetHit.Normal;
            return true;
        }
        point = physHit.Point;
        normal = physHit.Normal;
        return hitPhys;
    }

    /// <summary>Demolishes the placed block hit by the ray within <see cref="BuildRange"/>.</summary>
    public bool TryDemolishAlongRay(SN.Vector3 origin, SN.Vector3 direction)
    {
        if (!TryRaycast(origin, direction, MathF.Max(0.5f, BuildRange), out var hit))
            return false;
        for (var cur = hit.GameObject; cur != null; cur = cur.Parent)
            if (RemoveBlock(cur)) return true;
        return false;
    }

    bool TryRaycast(SN.Vector3 origin, SN.Vector3 dir, float range, out CollisionWorld.RaycastHit hit)
    {
        hit = default;
        int n = CollisionWorld.RaycastNonAlloc(origin, dir, _hits, range, -1, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < n; i++)
        {
            var go = _hits[i].GameObject;
            // Ignore the builder's own body (player capsule) and its children.
            if (go != null && gameObject != null && (ReferenceEquals(go, gameObject) || gameObject.IsAncestorOf(go)))
                continue;
            hit = _hits[i];
            return true;
        }
        return false;
    }

    void ResolveCamera()
    {
        _camera = null;
        if (gameObject != null)
        {
            foreach (var child in gameObject.Children)
            {
                var cam = child.Behaviors?.OfType<Camera>().FirstOrDefault(c => c.Enabled);
                if (cam != null) { _camera = cam; return; }
            }
            _camera = gameObject.Behaviors.OfType<Camera>().FirstOrDefault(c => c.Enabled);
        }
        _camera ??= CameraService.MainOrFirst();
        _camera ??= SceneQuery.FindBehaviors<Camera>().FirstOrDefault(c => c.Enabled);
    }

    bool TryGetLookRay(out SN.Vector3 origin, out SN.Vector3 direction)
    {
        origin = default;
        direction = default;
        if (_camera == null || !_camera.Enabled)
            ResolveCamera();
        if (_camera != null && _camera.TryGetWorldLookRay(out origin, out direction))
            return true;
        if (gameObject?.Transform == null)
            return false;

        origin = gameObject.Transform.WorldPosition;
        direction = PlanetSurfaceFrame.NormalizeOr(gameObject.Transform.Forward, -SN.Vector3.UnitZ);
        return true;
    }
}
