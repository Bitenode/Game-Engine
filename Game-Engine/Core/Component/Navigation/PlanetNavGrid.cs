#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Physics;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// Per-cell classification flags stored in a baked <see cref="PlanetNavGrid"/>.
/// </summary>
[Flags]
public enum NavCellFlags : byte
{
    None = 0,
    Walkable = 1 << 0,
    Water = 1 << 1,
    Lava = 1 << 2,
    Steep = 1 << 3,
    Obstacle = 1 << 4,
}

/// <summary>
/// Surface sample returned by a custom delegate passed to <see cref="PlanetNavGrid.BakeFromSampler"/>.
/// </summary>
public readonly struct NavCellSample
{
    public NavCellSample(
        float worldRadius,
        bool isWater = false,
        bool isLava = false,
        bool isBlocked = false,
        float slopeDegrees = -1f)
    {
        WorldRadius = worldRadius;
        IsWater = isWater;
        IsLava = isLava;
        IsBlocked = isBlocked;
        SlopeDegrees = slopeDegrees;
    }

    /// <summary>Distance from planet center to the standable surface along the sampled radial direction.</summary>
    public float WorldRadius { get; init; }

    /// <summary>True when the cell is submerged in liquid water (non-lava).</summary>
    public bool IsWater { get; init; }

    /// <summary>True when the cell contains lava.</summary>
    public bool IsLava { get; init; }

    /// <summary>True when the cell is blocked by a solid obstacle or impassable feature.</summary>
    public bool IsBlocked { get; init; }

    /// <summary>
    /// Optional explicit slope in degrees. Negative values defer slope calculation to neighbor height differences.
    /// </summary>
    public float SlopeDegrees { get; init; }
}

/// <summary>
/// Baked navigation cell projected onto a spherical planet surface.
/// </summary>
public struct NavCell
{
    public SN.Vector3 WorldPos;
    public SN.Vector3 Dir;
    public float WorldRadius;
    public float SlopeDegrees;
    public NavCellFlags Flags;

    public readonly bool IsWalkable => (Flags & NavCellFlags.Walkable) != 0;
    public readonly bool IsWater => (Flags & NavCellFlags.Water) != 0;
    public readonly bool IsLava => (Flags & NavCellFlags.Lava) != 0;
    public readonly bool IsObstacle => (Flags & NavCellFlags.Obstacle) != 0;
    public readonly bool IsSteep => (Flags & NavCellFlags.Steep) != 0;
}

/// <summary>
/// Local tangent-plane navigation grid anchored on a spherical planet surface.
/// Projects a square tangent grid onto the sphere via an orthonormal frame from <see cref="PlanetSurfaceFrame"/>
/// and runs 8-directional A* with corner-cutting protection and spherical waypoint projection.
/// </summary>
public sealed class PlanetNavGrid
{
    const float Sqrt2 = 1.41421356f;
    const float RadToDeg = 180f / MathF.PI;
    const float WaterMinDepthMeters = 0.35f;

    static readonly int[] s_dirX = { 1, -1, 0, 0, 1, 1, -1, -1 };
    static readonly int[] s_dirZ = { 0, 0, 1, -1, 1, -1, 1, -1 };
    static readonly float[] s_dirCost = { 1f, 1f, 1f, 1f, Sqrt2, Sqrt2, Sqrt2, Sqrt2 };

    int _gridSize = 33;
    float _cellSizeMeters = 2.5f;
    float _maxWalkableSlopeDeg = 38f;

    NavCell[] _cells = Array.Empty<NavCell>();
    float[] _gScore = Array.Empty<float>();
    int[] _parent = Array.Empty<int>();
    int[] _visitStamp = Array.Empty<int>();
    int[] _closedStamp = Array.Empty<int>();
    int _searchStamp;
    readonly PriorityQueue<int, float> _open = new();
    readonly List<int> _rawPath = new(64);
    readonly List<int> _prunedPath = new(64);
    readonly List<Collider> _overlapScratch = new(16);

    /// <summary>Number of cells along each tangent axis (GridSize x GridSize).</summary>
    public int GridSize
    {
        get => _gridSize;
        set => _gridSize = Math.Clamp(value, 3, 129);
    }

    /// <summary>World-space width of one tangent cell in meters.</summary>
    public float CellSizeMeters
    {
        get => _cellSizeMeters;
        set => _cellSizeMeters = MathF.Max(0.25f, value);
    }

    /// <summary>Maximum walkable terrain slope in degrees.</summary>
    public float MaxWalkableSlopeDeg
    {
        get => _maxWalkableSlopeDeg;
        set => _maxWalkableSlopeDeg = Math.Clamp(value, 1f, 89f);
    }

    /// <summary>When true, water cells are treated as walkable (e.g. for aquatic or amphibious fauna).</summary>
    public bool AllowWater { get; set; }

    /// <summary>When true, only water cells are passable and seabed slope is ignored (swimmers).</summary>
    public bool WaterOnly { get; set; }

    /// <summary>When true, cells containing lava are marked unwalkable.</summary>
    public bool AvoidLava { get; set; } = true;

    /// <summary>
    /// Distance an anchor/agent must move from <see cref="AnchorWorldPos"/> before <see cref="NeedsRecenter"/> returns true.
    /// Values &lt;= 0 derive a default (~28% of the baked grid width).
    /// </summary>
    public float RecenterDistanceMeters { get; set; } = 0f;

    /// <summary>Radius of the physics overlap sphere used when checking obstacle colliders per cell.</summary>
    public float ObstacleProbeRadius { get; set; } = 0.75f;

    /// <summary>Radial height offset above the sampled surface for the physics obstacle probe.</summary>
    public float ObstacleProbeHeight { get; set; } = 0.9f;

    public bool IsBaked { get; private set; }
    public SN.Vector3 PlanetCenter { get; private set; }
    public SN.Vector3 AnchorUp { get; private set; } = SN.Vector3.UnitY;
    public SN.Vector3 AnchorEast { get; private set; } = SN.Vector3.UnitX;
    public SN.Vector3 AnchorNorth { get; private set; } = SN.Vector3.UnitZ;
    public SN.Vector3 AnchorWorldPos { get; private set; }
    public float BaseRadius { get; private set; }
    public int BakedSize { get; private set; }
    public float BakedCellSize { get; private set; }

    /// <summary>Effective recenter threshold in meters for the current baked grid.</summary>
    public float EffectiveRecenterDistanceMeters
    {
        get
        {
            if (RecenterDistanceMeters > 0.01f)
                return RecenterDistanceMeters;
            int sz = BakedSize > 0 ? BakedSize : GridSize;
            float cs = BakedCellSize > 0f ? BakedCellSize : CellSizeMeters;
            return MathF.Max(cs * 3f, sz * cs * 0.28f);
        }
    }

    /// <summary>Returns true when the grid has not been baked yet or the position has drifted beyond the recenter distance.</summary>
    public bool NeedsRecenter(SN.Vector3 worldPos)
    {
        if (!IsBaked || BakedSize != GridSize || MathF.Abs(BakedCellSize - CellSizeMeters) > 1e-3f)
            return true;
        float threshold = EffectiveRecenterDistanceMeters;
        return SN.Vector3.DistanceSquared(worldPos, AnchorWorldPos) > threshold * threshold;
    }

    /// <summary>Read a baked cell by grid coordinates.</summary>
    public NavCell GetCell(int gx, int gz)
    {
        if (!IsBaked || gx < 0 || gz < 0 || gx >= BakedSize || gz >= BakedSize)
            return default;
        return _cells[gz * BakedSize + gx];
    }

    /// <summary>
    /// Bake the local tangent grid directly from a live <see cref="PlanetTerrain"/> and optionally query
    /// <see cref="CollisionWorld"/> for POI / Block Studio building obstacles.
    /// </summary>
    public void BakeFromPlanet(PlanetTerrain planet, SN.Vector3 anchorWorldPos, bool checkPhysicsObstacles = true)
    {
        if (planet == null) throw new ArgumentNullException(nameof(planet));

        var center = planet.GetWorldCenter();
        var anchorDir = PlanetSurfaceFrame.NormalizeOr(anchorWorldPos - center, SN.Vector3.UnitY);
        float baseRadius = planet.SampleStandWorldRadius(anchorDir);
        if (baseRadius < 1f)
            baseRadius = MathF.Max(1f, (anchorWorldPos - center).Length());

        BakeInternal(
            center,
            anchorDir,
            baseRadius,
            dir => SamplePlanetCell(planet, dir),
            checkPhysicsObstacles,
            planet.gameObject);
    }

    /// <summary>Start a bake that <see cref="ContinueBake"/> finishes over several frames. The grid is unusable until done.</summary>
    public void BeginBakeFromPlanet(PlanetTerrain planet, SN.Vector3 anchorWorldPos, bool checkPhysicsObstacles = true)
    {
        if (planet == null) throw new ArgumentNullException(nameof(planet));
        var center = planet.GetWorldCenter();
        var anchorDir = PlanetSurfaceFrame.NormalizeOr(anchorWorldPos - center, SN.Vector3.UnitY);
        float baseRadius = planet.SampleStandWorldRadius(anchorDir);
        if (baseRadius < 1f)
            baseRadius = MathF.Max(1f, (anchorWorldPos - center).Length());
        BeginBake(center, anchorDir, baseRadius, dir => SamplePlanetCell(planet, dir), checkPhysicsObstacles, planet.gameObject);
    }

    public void BeginBakeFromSampler(SN.Vector3 planetCenter, SN.Vector3 anchorUp, float baseRadius,
        Func<SN.Vector3, NavCellSample> sampler, bool checkPhysicsObstacles = false)
        => BeginBake(planetCenter, anchorUp, MathF.Max(1f, baseRadius),
            sampler ?? throw new ArgumentNullException(nameof(sampler)), checkPhysicsObstacles, null);

    public bool IsBaking => _bakeSampler != null;

    /// <summary>Sample more cells until the time or cell limit is reached (at least one cell). True once baked.</summary>
    public bool ContinueBake(double budgetMs, int maxCells = int.MaxValue)
    {
        if (_bakeSampler == null) return IsBaked;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        long limit = (long)(budgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
        int total = BakedSize * BakedSize;
        int done = 0;
        while (_bakeCursor < total)
        {
            SampleCell(_bakeCursor++);
            if (++done >= maxCells || System.Diagnostics.Stopwatch.GetTimestamp() - start >= limit) break;
        }
        if (_bakeCursor < total) return false;
        FinishBake();
        return true;
    }

    /// <summary>Follow a moved planet (floating origin or orbit) without rebaking.</summary>
    public void Translate(SN.Vector3 delta)
    {
        if (!IsBaked && !IsBaking) return;
        PlanetCenter += delta;
        AnchorWorldPos += delta;
        int count = IsBaked ? BakedSize * BakedSize : _bakeCursor;
        for (int i = 0; i < count; i++)
            _cells[i].WorldPos += delta;
    }

    /// <summary>
    /// Bake the local tangent grid using a caller-supplied surface sampler delegate (ideal for deterministic unit tests and custom worlds).
    /// </summary>
    public void BakeFromSampler(
        SN.Vector3 planetCenter,
        SN.Vector3 anchorUp,
        float baseRadius,
        Func<SN.Vector3, NavCellSample> sampler,
        bool checkPhysicsObstacles = false)
    {
        if (sampler == null) throw new ArgumentNullException(nameof(sampler));
        baseRadius = MathF.Max(1f, baseRadius);
        BakeInternal(planetCenter, anchorUp, baseRadius, sampler, checkPhysicsObstacles, ignoreRoot: null);
    }

    static NavCellSample SamplePlanetCell(PlanetTerrain planet, SN.Vector3 dir)
    {
        float worldR = planet.SampleStandWorldRadius(dir);
        bool isWater = false;
        bool isLava = false;

        if (planet.TryGetWaterColumn(dir, worldR + 0.5f, out float waterWorldR, out float crustWorldR, out var colSample))
        {
            if (colSample.Kind == PlanetWaterKind.Lava)
                isLava = true;
            else if (waterWorldR - crustWorldR >= WaterMinDepthMeters)
                isWater = true;
        }

        if (!isWater && !isLava && planet.EnableWater && planet.HasWaterChunkAt(dir))
        {
            var surf = planet.SampleWaterSurfaceCached(dir);
            if (surf.Mask >= 0.18f && surf.Kind != PlanetWaterKind.None)
            {
                float localCrust = planet.WorldToLocalLength(worldR);
                float depth = surf.Radius - localCrust;
                if (surf.Kind == PlanetWaterKind.Lava)
                {
                    if (depth >= 0.05f) isLava = true;
                }
                else if (depth >= WaterMinDepthMeters)
                {
                    isWater = true;
                }
            }
        }

        return new NavCellSample(worldR, isWater, isLava, isBlocked: false, slopeDegrees: -1f);
    }

    void BakeInternal(
        SN.Vector3 planetCenter,
        SN.Vector3 anchorUp,
        float baseRadius,
        Func<SN.Vector3, NavCellSample> sampler,
        bool checkPhysicsObstacles,
        GameObject? ignoreRoot)
    {
        BeginBake(planetCenter, anchorUp, baseRadius, sampler, checkPhysicsObstacles, ignoreRoot);
        int total = BakedSize * BakedSize;
        // Pass 1: sample spherical surface positions, water/lava, and physics obstacles.
        while (_bakeCursor < total) SampleCell(_bakeCursor++);
        FinishBake();
    }

    Func<SN.Vector3, NavCellSample>? _bakeSampler;
    GameObject? _bakeIgnoreRoot;
    bool _bakeCheckPhysics;
    int _bakeCursor;

    void BeginBake(SN.Vector3 planetCenter, SN.Vector3 anchorUp, float baseRadius,
        Func<SN.Vector3, NavCellSample> sampler, bool checkPhysicsObstacles, GameObject? ignoreRoot)
    {
        IsBaked = false;
        _bakeSampler = sampler;
        _bakeIgnoreRoot = ignoreRoot;
        _bakeCheckPhysics = checkPhysicsObstacles;
        _bakeCursor = 0;
        int size = GridSize;
        float cellSize = CellSizeMeters;
        int total = size * size;
        EnsureCapacity(total);

        var up = PlanetSurfaceFrame.NormalizeOr(anchorUp, SN.Vector3.UnitY);
        var north = PlanetSurfaceFrame.SeedForward(up);
        var east = PlanetSurfaceFrame.NormalizeOr(SN.Vector3.Cross(north, up), SN.Vector3.UnitX);
        north = PlanetSurfaceFrame.NormalizeOr(SN.Vector3.Cross(up, east), north);

        PlanetCenter = planetCenter;
        AnchorUp = up;
        AnchorEast = east;
        AnchorNorth = north;
        BaseRadius = baseRadius;
        BakedSize = size;
        BakedCellSize = cellSize;
        AnchorWorldPos = planetCenter + up * baseRadius;
    }

    void SampleCell(int index)
    {
        int size = BakedSize;
        float cellSize = BakedCellSize;
        float half = (size - 1) * 0.5f;
        float tx = (index % size - half) * cellSize;
        float tz = (index / size - half) * cellSize;
        var dir = PlanetSurfaceFrame.NormalizeOr(AnchorUp * BaseRadius + AnchorEast * tx + AnchorNorth * tz, AnchorUp);
        var sample = _bakeSampler!(dir);
        float worldR = sample.WorldRadius > 1e-3f ? sample.WorldRadius : BaseRadius;
        var worldPos = PlanetCenter + dir * worldR;

        NavCellFlags flags = NavCellFlags.None;
        if (sample.IsWater) flags |= NavCellFlags.Water;
        if (sample.IsLava) flags |= NavCellFlags.Lava;
        if (sample.IsBlocked) flags |= NavCellFlags.Obstacle;

        if (_bakeCheckPhysics && (flags & NavCellFlags.Obstacle) == 0)
        {
            float probeRadius = MathF.Max(0.2f, MathF.Min(ObstacleProbeRadius, cellSize * 0.45f));
            float probeHeight = MathF.Max(0.25f, ObstacleProbeHeight);
            if (HasPhysicsObstacle(worldPos + dir * probeHeight, probeRadius, _bakeIgnoreRoot))
                flags |= NavCellFlags.Obstacle;
        }

        _cells[index] = new NavCell
        {
            WorldPos = worldPos,
            Dir = dir,
            WorldRadius = worldR,
            SlopeDegrees = sample.SlopeDegrees,
            Flags = flags
        };
    }

    void FinishBake()
    {
        _bakeSampler = null;
        _bakeIgnoreRoot = null;
        int size = BakedSize;
        float cellSize = BakedCellSize;
        // Pass 2: derive slope from neighbor radii and finalize walkability flags.
        float maxSlopeDeg = MaxWalkableSlopeDeg;
        bool allowWater = AllowWater;
        bool avoidLava = AvoidLava;

        for (int gz = 0; gz < size; gz++)
        {
            for (int gx = 0; gx < size; gx++)
            {
                int idx = gz * size + gx;
                ref var cell = ref _cells[idx];
                float r = cell.WorldRadius;

                float dRx = ComputeAxisSlopeDelta(gx, gz, 1, 0, size, r);
                float dRz = ComputeAxisSlopeDelta(gx, gz, 0, 1, size, r);
                float grad = MathF.Sqrt(dRx * dRx + dRz * dRz) / cellSize;
                float computedSlopeDeg = MathF.Atan(grad) * RadToDeg;
                float effectiveSlope = cell.SlopeDegrees >= 0f
                    ? MathF.Max(cell.SlopeDegrees, computedSlopeDeg)
                    : computedSlopeDeg;
                cell.SlopeDegrees = effectiveSlope;

                if (effectiveSlope > maxSlopeDeg)
                    cell.Flags |= NavCellFlags.Steep;

                bool water = (cell.Flags & NavCellFlags.Water) != 0;
                // Swimmers cross the surface, so seabed slope does not stop them.
                bool steep = (cell.Flags & NavCellFlags.Steep) != 0 && !(WaterOnly && water);
                bool blocked = (cell.Flags & NavCellFlags.Obstacle) != 0 || steep
                    || (avoidLava && (cell.Flags & NavCellFlags.Lava) != 0)
                    || (WaterOnly ? !water : (!allowWater && water));

                if (!blocked)
                    cell.Flags |= NavCellFlags.Walkable;
            }
        }

        int centerIdx = (size / 2) * size + (size / 2);
        AnchorWorldPos = _cells[centerIdx].WorldPos;
        IsBaked = true;
    }

    float ComputeAxisSlopeDelta(int gx, int gz, int stepX, int stepZ, int size, float rCenter)
    {
        int ax = gx - stepX;
        int az = gz - stepZ;
        int bx = gx + stepX;
        int bz = gz + stepZ;
        bool hasA = ax >= 0 && az >= 0 && ax < size && az < size;
        bool hasB = bx >= 0 && bz >= 0 && bx < size && bz < size;

        if (hasA && hasB)
        {
            float dA = MathF.Abs(rCenter - _cells[az * size + ax].WorldRadius);
            float dB = MathF.Abs(_cells[bz * size + bx].WorldRadius - rCenter);
            return MathF.Min(dA, dB);
        }
        if (hasA)
            return MathF.Abs(rCenter - _cells[az * size + ax].WorldRadius);
        if (hasB)
            return MathF.Abs(_cells[bz * size + bx].WorldRadius - rCenter);
        return 0f;
    }

    bool HasPhysicsObstacle(SN.Vector3 probeCenter, float probeRadius, GameObject? ignoreRoot)
    {
        _overlapScratch.Clear();
        int count = CollisionWorld.OverlapSphereNonAlloc(
            probeCenter,
            probeRadius,
            _overlapScratch,
            layerMask: -1,
            queryTriggers: QueryTriggerInteraction.Ignore);
        for (int i = 0; i < count; i++)
        {
            var c = _overlapScratch[i];
            if (c == null || !c.IsActiveAndEnabled || c.IsTrigger) continue;
            if (c is PlanetCollider) continue;
            var go = c.gameObject;
            if (go == null) continue;
            if (ignoreRoot != null && ReferenceEquals(go, ignoreRoot)) continue;
            if (PhysicsCache.IsPlanetFaunaAssociated(go)) continue;
            if (c is MeshCollider
                && PhysicsCache.IsTerrainAssociated(go)
                && !LandmarkSolid.IsOn(go)
                && !TreeTrunk.IsOn(go))
                continue;
            if (IsDynamicCharacter(go)) continue;
            return true;
        }
        return false;
    }

    static bool IsDynamicCharacter(GameObject go)
    {
        var behaviors = go.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            var b = behaviors[i];
            if (b is RigidbodyPlayer || b is CharacterController || b is SpacecraftController)
                return true;
        }
        return false;
    }

    /// <summary>Project a world position onto tangent-plane grid cell coordinates.</summary>
    public bool TryWorldToGrid(SN.Vector3 worldPos, out int gx, out int gz)
    {
        gx = 0;
        gz = 0;
        if (!IsBaked) return false;

        var rel = worldPos - PlanetCenter;
        float uDot = SN.Vector3.Dot(rel, AnchorUp);
        if (uDot <= 1e-4f) return false;

        float scale = BaseRadius / uDot;
        float tx = SN.Vector3.Dot(rel, AnchorEast) * scale;
        float tz = SN.Vector3.Dot(rel, AnchorNorth) * scale;
        float half = (BakedSize - 1) * 0.5f;

        gx = (int)MathF.Round(tx / BakedCellSize + half);
        gz = (int)MathF.Round(tz / BakedCellSize + half);
        return gx >= 0 && gz >= 0 && gx < BakedSize && gz < BakedSize;
    }

    /// <summary>
    /// Project a world position onto the grid, clamping coordinates to the grid border if the point lies outside
    /// the local window (still returns false if on the opposite hemisphere).
    /// </summary>
    public bool TryWorldToClampedGrid(SN.Vector3 worldPos, out int gx, out int gz)
    {
        gx = 0;
        gz = 0;
        if (!IsBaked) return false;

        var rel = worldPos - PlanetCenter;
        float uDot = SN.Vector3.Dot(rel, AnchorUp);
        if (uDot <= 1e-4f) return false;

        float scale = BaseRadius / uDot;
        float tx = SN.Vector3.Dot(rel, AnchorEast) * scale;
        float tz = SN.Vector3.Dot(rel, AnchorNorth) * scale;
        float half = (BakedSize - 1) * 0.5f;

        gx = Math.Clamp((int)MathF.Round(tx / BakedCellSize + half), 0, BakedSize - 1);
        gz = Math.Clamp((int)MathF.Round(tz / BakedCellSize + half), 0, BakedSize - 1);
        return true;
    }

    /// <summary>Find the closest walkable cell around <paramref name="worldPos"/> within <paramref name="searchRadiusCells"/>.</summary>
    public bool TryFindNearestWalkable(SN.Vector3 worldPos, int searchRadiusCells, out SN.Vector3 walkableWorldPos)
    {
        walkableWorldPos = worldPos;
        if (!TryWorldToClampedGrid(worldPos, out int cx, out int cz))
            return false;

        int size = BakedSize;
        if (_cells[cz * size + cx].IsWalkable)
        {
            walkableWorldPos = _cells[cz * size + cx].WorldPos;
            return true;
        }

        int maxR = Math.Clamp(searchRadiusCells, 1, size);
        float bestSq = float.PositiveInfinity;
        int bestIdx = -1;
        for (int r = 1; r <= maxR; r++)
        {
            int x0 = Math.Max(0, cx - r);
            int x1 = Math.Min(size - 1, cx + r);
            int z0 = Math.Max(0, cz - r);
            int z1 = Math.Min(size - 1, cz + r);
            for (int gz = z0; gz <= z1; gz++)
            {
                for (int gx = x0; gx <= x1; gx++)
                {
                    if (gx != x0 && gx != x1 && gz != z0 && gz != z1) continue;
                    int idx = gz * size + gx;
                    if (!_cells[idx].IsWalkable) continue;
                    float dSq = SN.Vector3.DistanceSquared(_cells[idx].WorldPos, worldPos);
                    if (dSq < bestSq)
                    {
                        bestSq = dSq;
                        bestIdx = idx;
                    }
                }
            }
            if (bestIdx >= 0)
            {
                walkableWorldPos = _cells[bestIdx].WorldPos;
                return true;
            }
        }
        return false;
    }

    /// <summary>Find the closest cell flagged as water (non-lava) to <paramref name="worldPos"/>.</summary>
    public bool TryFindNearestWater(SN.Vector3 worldPos, out SN.Vector3 waterWorldPos)
    {
        waterWorldPos = default;
        if (!IsBaked) return false;
        float bestSq = float.PositiveInfinity;
        int bestIdx = -1;
        int count = BakedSize * BakedSize;
        for (int i = 0; i < count; i++)
        {
            var flags = _cells[i].Flags;
            if ((flags & NavCellFlags.Water) == 0 || (flags & NavCellFlags.Lava) != 0) continue;
            float dSq = SN.Vector3.DistanceSquared(_cells[i].WorldPos, worldPos);
            if (dSq < bestSq)
            {
                bestSq = dSq;
                bestIdx = i;
            }
        }
        if (bestIdx < 0) return false;
        waterWorldPos = _cells[bestIdx].WorldPos;
        return true;
    }

    /// <summary>
    /// Run 8-directional A* from <paramref name="startWorld"/> to <paramref name="goalWorld"/> on the baked spherical grid.
    /// Emits pruned surface waypoints into <paramref name="outWaypoints"/>.
    /// </summary>
    public bool TryFindPath(
        SN.Vector3 startWorld,
        SN.Vector3 goalWorld,
        List<SN.Vector3> outWaypoints,
        int maxNodes = 2048)
    {
        if (outWaypoints == null) throw new ArgumentNullException(nameof(outWaypoints));
        outWaypoints.Clear();
        if (!IsBaked || maxNodes <= 0) return false;

        if (!TryWorldToClampedGrid(startWorld, out int sx, out int sz)) return false;
        if (!TryWorldToClampedGrid(goalWorld, out int gx, out int gz)) return false;

        int size = BakedSize;
        int startIdx = sz * size + sx;
        int goalIdx = gz * size + gx;
        if (!_cells[startIdx].IsWalkable || !_cells[goalIdx].IsWalkable)
            return false;

        if (startIdx == goalIdx)
        {
            outWaypoints.Add(_cells[goalIdx].WorldPos);
            return true;
        }

        int stamp = NextSearchStamp();
        _open.Clear();
        _visitStamp[startIdx] = stamp;
        _gScore[startIdx] = 0f;
        _parent[startIdx] = -1;
        _open.Enqueue(startIdx, Octile(sx, sz, gx, gz));

        float maxSlopeTan = WaterOnly ? 1e6f : MathF.Tan(MaxWalkableSlopeDeg * (MathF.PI / 180f));
        float cellSize = BakedCellSize;
        int expanded = 0;
        bool found = false;

        while (_open.Count > 0 && expanded < maxNodes)
        {
            int cur = _open.Dequeue();
            if (_closedStamp[cur] == stamp) continue;
            _closedStamp[cur] = stamp;
            expanded++;

            if (cur == goalIdx)
            {
                found = true;
                break;
            }

            int cx = cur % size;
            int cz = cur / size;
            float curG = _gScore[cur];
            float curR = _cells[cur].WorldRadius;

            for (int d = 0; d < 8; d++)
            {
                int dx = s_dirX[d];
                int dz = s_dirZ[d];
                int nx = cx + dx;
                int nz = cz + dz;
                if (nx < 0 || nz < 0 || nx >= size || nz >= size) continue;

                int nIdx = nz * size + nx;
                if (_closedStamp[nIdx] == stamp) continue;
                if (!_cells[nIdx].IsWalkable) continue;

                float stepDist = s_dirCost[d] * cellSize;
                if (!CanStepBetween(curR, _cells[nIdx].WorldRadius, stepDist, maxSlopeTan))
                    continue;

                // Diagonal corner-cutting guard: both adjacent cardinal cells and edges must be passable.
                if (dx != 0 && dz != 0)
                {
                    int c1 = cz * size + (cx + dx);
                    int c2 = (cz + dz) * size + cx;
                    if (!_cells[c1].IsWalkable || !_cells[c2].IsWalkable) continue;
                    if (!CanStepBetween(curR, _cells[c1].WorldRadius, cellSize, maxSlopeTan)) continue;
                    if (!CanStepBetween(curR, _cells[c2].WorldRadius, cellSize, maxSlopeTan)) continue;
                    if (!CanStepBetween(_cells[c1].WorldRadius, _cells[nIdx].WorldRadius, cellSize, maxSlopeTan)) continue;
                    if (!CanStepBetween(_cells[c2].WorldRadius, _cells[nIdx].WorldRadius, cellSize, maxSlopeTan)) continue;
                }

                float tentativeG = curG + s_dirCost[d];
                if (_visitStamp[nIdx] == stamp && tentativeG >= _gScore[nIdx])
                    continue;

                _visitStamp[nIdx] = stamp;
                _gScore[nIdx] = tentativeG;
                _parent[nIdx] = cur;
                float f = tentativeG + Octile(nx, nz, gx, gz);
                _open.Enqueue(nIdx, f);
            }
        }

        if (!found) return false;

        _rawPath.Clear();
        for (int idx = goalIdx; idx >= 0; idx = _parent[idx])
            _rawPath.Add(idx);
        _rawPath.Reverse();

        PruneAndSmoothPath(_rawPath, _prunedPath, size, maxSlopeTan);
        for (int i = 0; i < _prunedPath.Count; i++)
            outWaypoints.Add(_cells[_prunedPath[i]].WorldPos);

        return outWaypoints.Count > 0;
    }

    static bool CanStepBetween(float rA, float rB, float horizontalDist, float maxSlopeTan)
        => MathF.Abs(rB - rA) <= horizontalDist * maxSlopeTan + 1e-4f;

    static float Octile(int ax, int az, int bx, int bz)
    {
        int dx = Math.Abs(ax - bx);
        int dz = Math.Abs(az - bz);
        return (dx + dz) + (Sqrt2 - 2f) * Math.Min(dx, dz);
    }

    void PruneAndSmoothPath(List<int> raw, List<int> pruned, int size, float maxSlopeTan)
    {
        pruned.Clear();
        if (raw.Count <= 2)
        {
            pruned.AddRange(raw);
            return;
        }

        // 1. Remove strictly collinear intermediate grid cells.
        pruned.Add(raw[0]);
        for (int i = 1; i < raw.Count - 1; i++)
        {
            int prev = pruned[^1];
            int cur = raw[i];
            int next = raw[i + 1];

            int dx1 = (cur % size) - (prev % size);
            int dz1 = (cur / size) - (prev / size);
            int dx2 = (next % size) - (cur % size);
            int dz2 = (next / size) - (cur / size);
            if (dx1 == dx2 && dz1 == dz2)
                continue;

            pruned.Add(cur);
        }
        pruned.Add(raw[^1]);

        if (pruned.Count <= 2) return;

        // 2. Conservative grid line-of-sight string-pulling (never cuts across blocked/steep cells).
        int anchor = 0;
        int write = 1;
        while (anchor < pruned.Count - 1)
        {
            int furthest = anchor + 1;
            int maxLookahead = Math.Min(pruned.Count - 1, anchor + 6);
            for (int cand = maxLookahead; cand > anchor + 1; cand--)
            {
                if (HasClearGridLine(pruned[anchor], pruned[cand], size, maxSlopeTan))
                {
                    furthest = cand;
                    break;
                }
            }
            pruned[write++] = pruned[furthest];
            anchor = furthest;
        }
        if (write < pruned.Count)
            pruned.RemoveRange(write, pruned.Count - write);
    }

    /// <summary>Supercover grid line check verifying every touched cell and step edge is walkable.</summary>
    bool HasClearGridLine(int idxA, int idxB, int size, float maxSlopeTan)
    {
        int x0 = idxA % size, z0 = idxA / size;
        int x1 = idxB % size, z1 = idxB / size;
        int dx = Math.Abs(x1 - x0);
        int dz = Math.Abs(z1 - z0);
        int sx = x0 < x1 ? 1 : -1;
        int sz = z0 < z1 ? 1 : -1;
        int err = dx - dz;
        float cellSize = BakedCellSize;

        int x = x0, z = z0;
        int prevIdx = idxA;

        while (x != x1 || z != z1)
        {
            int e2 = err * 2;
            bool stepX = e2 > -dz;
            bool stepZ = e2 < dx;

            int nx = stepX ? x + sx : x;
            int nz = stepZ ? z + sz : z;

            if (stepX && stepZ)
            {
                int c1 = z * size + nx;
                int c2 = nz * size + x;
                if (!_cells[c1].IsWalkable || !_cells[c2].IsWalkable) return false;
                if (!CanStepBetween(_cells[prevIdx].WorldRadius, _cells[c1].WorldRadius, cellSize, maxSlopeTan)) return false;
                if (!CanStepBetween(_cells[prevIdx].WorldRadius, _cells[c2].WorldRadius, cellSize, maxSlopeTan)) return false;
            }

            int nextIdx = nz * size + nx;
            if (!_cells[nextIdx].IsWalkable) return false;
            float dist = (stepX && stepZ ? Sqrt2 : 1f) * cellSize;
            if (!CanStepBetween(_cells[prevIdx].WorldRadius, _cells[nextIdx].WorldRadius, dist, maxSlopeTan))
                return false;

            if (stepX) { err -= dz; x = nx; }
            if (stepZ) { err += dx; z = nz; }
            prevIdx = nextIdx;
        }
        return true;
    }

    void EnsureCapacity(int total)
    {
        if (_cells.Length < total)
        {
            _cells = new NavCell[total];
            _gScore = new float[total];
            _parent = new int[total];
            _visitStamp = new int[total];
            _closedStamp = new int[total];
            _searchStamp = 0;
        }
    }

    int NextSearchStamp()
    {
        if (++_searchStamp == int.MaxValue)
        {
            Array.Clear(_visitStamp);
            Array.Clear(_closedStamp);
            _searchStamp = 1;
        }
        return _searchStamp;
    }
}

/// <summary>
/// Optional Behavior wrapper exposing a <see cref="PlanetNavGrid"/> in the Inspector for planetary AI navigation.
/// Attach to a planet or navigation anchor GameObject.
/// </summary>
[ComponentCategory("Navigation")]
public sealed class PlanetNavRegion : Behavior
{
    readonly PlanetNavGrid _grid = new();

    [Persist] public int GridSize { get; set; } = 33;
    [Persist] public float CellSizeMeters { get; set; } = 2.5f;
    [Persist] public float MaxWalkableSlopeDeg { get; set; } = 38f;
    [Persist] public bool AllowWater { get; set; } = false;
    [Persist] public bool AvoidLava { get; set; } = true;
    [Persist] public float RecenterDistanceMeters { get; set; } = 0f;
    [Persist] public bool CheckPhysicsObstacles { get; set; } = true;

    public PlanetNavGrid Grid => _grid;

    public void SyncConfig()
    {
        _grid.GridSize = GridSize;
        _grid.CellSizeMeters = CellSizeMeters;
        _grid.MaxWalkableSlopeDeg = MaxWalkableSlopeDeg;
        _grid.AllowWater = AllowWater;
        _grid.AvoidLava = AvoidLava;
        _grid.RecenterDistanceMeters = RecenterDistanceMeters;
    }

    public bool BakeAround(SN.Vector3 anchorWorldPos)
    {
        var planet = GetComponent<PlanetTerrain>();
        if (planet == null || planet.Config == null) return false;
        SyncConfig();
        _grid.BakeFromPlanet(planet, anchorWorldPos, CheckPhysicsObstacles);
        return _grid.IsBaked;
    }

    public bool TryFindPath(SN.Vector3 startWorld, SN.Vector3 goalWorld, List<SN.Vector3> outWaypoints, int maxNodes = 2048)
        => _grid.TryFindPath(startWorld, goalWorld, outWaypoints, maxNodes);
}
