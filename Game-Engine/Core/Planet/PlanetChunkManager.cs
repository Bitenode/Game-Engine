using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Game_Engine.Core.Biome;
using Game_Engine.Core;
using Game_Engine.Core.Rendering.GPU;
using Game_Engine.Core.Voxel;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Manages the 6 face quadtrees, queues async mesh generation for dirty
/// leaf nodes, and applies finished meshes to runtime chunk data on the main thread.
/// </summary>
public sealed class PlanetChunkManager
{
    public FaceQuadtree[] Faces { get; } = new FaceQuadtree[6];
    public PlanetConfig Config { get; }
    public BiomeMap BiomeMap { get; }

    readonly PlanetMeshGenerator _meshGen;
    readonly PlanetVoxelEditStore? _editStore;
    readonly PlanetChunkMeshCache _meshCache = new(256);
    PlanetClimateAtlas? _climateAtlas;
    PlanetSurfaceCubemap? _surfaceCubemap;
    bool _clientStreaming;
    Action<QuadNode>? _clientMeshRequested;
    readonly ConcurrentQueue<MeshJob> _completed = new();
    readonly ConcurrentQueue<EditCommand> _pendingEditCommands = new();
    static int s_globalActiveJobs;
    int _activeJobs;
    int _disposed;
    const int BaselineConcurrentJobs = 6;
    int _lastAppliedEditCommands;
    int _lastDirtyLeavesFromEdits;
    SN.Vector3 _lastLocalCamera = new(float.NaN);
    int _forceShellRebuildFrames = 4;
    int _shellSealPass;
    readonly List<QuadNode> _leafScratch = new(256);
    readonly List<QuadNode> _coverageScratch = new(256);
    readonly List<QuadNode> _prefetchScratch = new(256);
    readonly List<QuadNode> _renderableCache = new(256);
    readonly List<QuadNode> _playRenderableScratch = new(64);
    readonly List<QuadNode> _refreshScratch = new(64);
    readonly HashSet<QuadNode> _mergedParents = new();
    bool _renderableDirty = true;

    // Generation timing diagnostics (play mode): summarised every few seconds so
    // slow refinement under the player can be attributed to gen cost vs scheduling.
    long _genJobs, _genTotalMs, _genMaxMs, _genCacheHits;
    int _genMaxLod, _genMaxSuffix;
    double _genNextReport;

    public int ActiveJobs => Volatile.Read(ref _activeJobs);
    public int PendingCompletedJobs => _completed.Count;
    public int PendingEditCommands => _pendingEditCommands.Count;
    public int LastAppliedEditCommands => _lastAppliedEditCommands;
    public int LastDirtyLeavesFromEdits => _lastDirtyLeavesFromEdits;

    public PlanetChunkManager(PlanetConfig config, BiomeMap biomeMap, PlanetVoxelEditStore? editStore = null)
    {
        Config = config;
        BiomeMap = biomeMap;
        _editStore = editStore;
        _meshGen = new PlanetMeshGenerator(config, biomeMap, editStore);

        for (int f = 0; f < 6; f++)
            Faces[f] = new FaceQuadtree(f);
    }

    public void SetClimateAtlas(PlanetClimateAtlas? atlas)
    {
        _climateAtlas = atlas;
        _meshGen.SetClimateAtlas(atlas);
    }

    public void SetSurfaceCubemap(PlanetSurfaceCubemap? surface)
    {
        _surfaceCubemap = surface;
        _meshGen.SetSurfaceCubemap(surface);
    }

    public void ClearMeshCache() => _meshCache.Clear();

    /// <summary>
    /// Drop in-flight remesh jobs so they cannot overwrite a live sculpt preview
    /// with a mesh generated from pre-dig (graph) heights.
    /// </summary>
    public void InvalidateOverlappingGenerations()
    {
        for (int f = 0; f < 6; f++)
        {
            var leaves = Faces[f].GetLeafNodes();
            for (int i = 0; i < leaves.Count; i++)
                InvalidateNodeChain(leaves[i]);
            Faces[f].Root.InvalidateGeneration();
        }
    }

    static void InvalidateNodeChain(QuadNode node)
    {
        for (var cur = node; cur != null; cur = cur.Parent)
            cur.InvalidateGeneration();
    }

    /// <summary>
    /// Bump generation tokens on shells overlapping a brush so in-flight graph meshes
    /// cannot overwrite a live sculpt preview.
    /// </summary>
    public void InvalidateGenerationsNear(SN.Vector3 localCenter, float sphereRadius)
    {
        DensityGenerator.ComputeCrustBounds(Config, _editStore, out _, out float radialSpan);
        float crustPad = radialSpan * 0.35f;

        var nodes = new List<QuadNode>(128);
        for (int f = 0; f < 6; f++)
        {
            Faces[f].CollectRenderableNodes(nodes);
            nodes.AddRange(Faces[f].GetLeafNodes());
        }

        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (!IntersectsLeaf(node, localCenter, sphereRadius, crustPad))
                continue;
            InvalidateNodeChain(node);
        }
    }

    /// <summary>
    /// When enabled, <see cref="ScheduleGeneration"/> does not run local jobs; it invokes <paramref name="onMeshRequested"/> instead (network client streaming).
    /// </summary>
    public void SetClientStreamingMode(bool enabled, Action<QuadNode>? onMeshRequested)
    {
        _clientStreaming = enabled;
        _clientMeshRequested = onMeshRequested;
    }

    /// <summary>Server-only: generate mesh data for the given face/UV bounds (same resolution as <see cref="PlanetConfig.ChunkSize"/>).</summary>
    public TransvoxelMeshData? ServerGenerateMeshForBounds(int face, float u0, float v0, float u1, float v1, byte transitionMask = 0, int lodLevel = 0)
    {
        try
        {
            return _meshGen.Generate(face, u0, v0, u1, v1, Config.ChunkSize, transitionMask, lodLevel).Mesh;
        }
        catch (Exception ex)
        {
            Log.Info($"[PlanetChunkManager] ServerGenerateMeshForBounds failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Apply mesh from the network and clear <see cref="QuadNode.IsGenerating"/>.</summary>
    public void ApplyNetworkMesh(QuadNode node, TransvoxelMeshData meshData)
    {
        var water = _meshGen.GenerateWaterPatch(
            node.Face, node.U0, node.V0, node.U1, node.V1, Config.ChunkSize,
            node.TransitionMask, node.TransitionStride);
        var stand = QuadNode.BuildStandRadiusGrid(
            node.Face, node.U0, node.V0, node.U1, node.V1, meshData.Positions);
        ApplyMesh(node, meshData, null, water, stand);
        node.IsGenerating = false;
    }

    struct MeshJob
    {
        public QuadNode Node;
        public int GenerationToken;
        public TransvoxelMeshData MeshData;
        public TransvoxelMeshData? WaterData;
        public TransvoxelMeshData? CaveData;
        public VoxelChunk? Chunk;
        public float[]? StandGrid;
    }

    sealed class CachedMeshPayload
    {
        public TransvoxelMeshData MeshData = null!;
        public TransvoxelMeshData? WaterData;
        public TransvoxelMeshData? CaveData;
        public VoxelChunk? Chunk;
        public float[]? StandGrid;
    }

    readonly struct EditCommand
    {
        public SN.Vector3 Center { get; init; }
        public float Radius { get; init; }
        public float DensityDelta { get; init; }
        public float Falloff { get; init; }
    }

    public void RequestFullShellRebuild(int frames = 8)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        _meshCache.Clear();
        _forceShellRebuildFrames = Math.Max(_forceShellRebuildFrames, Math.Max(1, frames));
        for (int f = 0; f < Faces.Length; f++)
        {
            DiscardShellTree(Faces[f].Root);
            Faces[f].Root.InvalidateGeneration();
            Faces[f].Root.NeedsMeshRebuild = true;
        }
    }

    /// <summary>
    /// The height source was swapped for one that describes the same land: the baked map
    /// took over from the live graph it was baked from. Every shell is rebuilt in place,
    /// nearest first and under the normal per-frame budget, and the mesh on screen stays
    /// until its replacement lands. <see cref="RequestFullShellRebuild"/> throws every
    /// mesh away at once, which blanked the planet and rebuilt all of it in one burst.
    /// </summary>
    public void RequestShellRefresh()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        _meshCache.Clear();
        for (int f = 0; f < Faces.Length; f++)
            MarkShellStale(Faces[f].Root);
        _renderableDirty = true;
    }

    static void MarkShellStale(QuadNode node)
    {
        // A job already running was started against the old source. It is left to land
        // so there is no hole, and the node is rebuilt once more after it.
        if (node.GeneratedMesh != null || node.IsGenerating)
            node.RefreshPending = true;
        if (node.Children == null)
            return;
        for (int i = 0; i < 4; i++)
        {
            var child = node.Children[i];
            if (child != null)
                MarkShellStale(child);
        }
    }

    /// <summary>
    /// Drop every cached shell in the subtree. LOD parents kept for coverage must
    /// not survive a change of terrain recipe — that old silhouette is what pops hills.
    /// </summary>
    static void DiscardShellTree(QuadNode node)
    {
        node.InvalidateGeneration();
        GpuMeshReleaseQueue.Enqueue(node.GeneratedMesh);
        GpuMeshReleaseQueue.Enqueue(node.GeneratedWaterMesh);
        GpuMeshReleaseQueue.Enqueue(node.GeneratedCaveMesh);
        node.GeneratedMesh = null;
        node.GeneratedWaterMesh = null;
        node.GeneratedCaveMesh = null;
        node.StandRadiusGrid = null;
        node.Chunk = null;
        node.NeedsMeshRebuild = true;
        if (node.Children == null)
            return;
        for (int i = 0; i < 4; i++)
        {
            var child = node.Children[i];
            if (child != null)
                DiscardShellTree(child);
        }
    }

    /// <summary>
    /// After loading <c>.planetvox</c> or clearing edits: drop stale async meshes,
    /// reset the quadtree, and schedule a full crust rebuild.
    /// </summary>
    public void ResetAfterVoxelEditsLoaded()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        while (_completed.TryDequeue(out _)) { }

        for (int f = 0; f < Faces.Length; f++)
            DisposeNodeRecursive(Faces[f].Root);

        for (int f = 0; f < Faces.Length; f++)
            Faces[f] = new FaceQuadtree(f);

        RequestFullShellRebuild(16);
        _renderableDirty = true;
        _lastLocalCamera = new SN.Vector3(float.NaN);
        _lastUpdateFrame = -1;
    }

    static void DisposeNodeRecursive(QuadNode node)
    {
        node.InvalidateGeneration();
        GpuMeshReleaseQueue.Enqueue(node.GeneratedMesh);
        GpuMeshReleaseQueue.Enqueue(node.GeneratedWaterMesh);
        GpuMeshReleaseQueue.Enqueue(node.GeneratedCaveMesh);
        node.GeneratedMesh = null;
        node.GeneratedWaterMesh = null;
        node.GeneratedCaveMesh = null;
        node.Chunk = null;
        if (node.Children == null)
            return;
        for (int i = 0; i < 4; i++)
        {
            var child = node.Children[i];
            if (child != null)
                DisposeNodeRecursive(child);
        }
    }

    /// <param name="center">Brush center in planet-local unscaled space (<see cref="PlanetSpace"/>).</param>
    public void EnqueueSphereEdit(SN.Vector3 center, float radius, float densityDelta, float falloff)
    {
        if (Volatile.Read(ref _disposed) != 0
            || radius <= 0.001f || Math.Abs(densityDelta) <= 1e-6f)
            return;

        _pendingEditCommands.Enqueue(new EditCommand
        {
            Center = center,
            Radius = radius,
            DensityDelta = densityDelta,
            Falloff = Math.Clamp(falloff, 0f, 1f),
        });
    }

    int _lastUpdateFrame = -1;

    public int ApplyCompletedMeshJobs(int maxApplies = -1, double maxBudgetMs = 0.0)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return 0;
        if (maxApplies <= 0)
            maxApplies = Math.Max(1, Config.MaxMeshAppliesPerUpdate);
#if XBOX_UWP
        maxApplies = Math.Min(maxApplies, 4);
#endif

        StreamingUploadBudget? budget = maxBudgetMs > 0.0
            ? new StreamingUploadBudget(maxBudgetMs, maxApplies)
            : null;

        int applied = 0;
        while (applied < maxApplies
            && (budget == null || budget.CanContinue())
            && _completed.TryDequeue(out var job))
        {
            if (!TryApplyCompletedJob(job))
                continue;
            applied++;
            budget?.RecordItem();
        }

        if (applied > 0)
            _renderableDirty = true;
        return applied;
    }

    public void Update(SN.Vector3 cameraPos, SN.Vector3 planetCenter, bool allowLodChanges = true)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        // Play advances Time.frameCount, so one LOD pass per game frame is enough.
        // Scene View while stopped does not: frameCount stays frozen, and skipping every
        // later call left finished terrain meshes on the queue. Clouds and the water
        // sphere drew, and the ground never appeared until Play.
        int frame = Time.frameCount;
        if (SceneService.PlayMode)
        {
            if (_lastUpdateFrame == frame)
                return;
            _lastUpdateFrame = frame;
        }

        _lastAppliedEditCommands = 0;
        _lastDirtyLeavesFromEdits = 0;
        var localCameraPos = cameraPos - planetCenter;
        float dt = Math.Max(0f, (float)Time.deltaTime);
        float approachSpeed = 0f;
        if (dt > 1e-4f && !float.IsNaN(_lastLocalCamera.X))
            approachSpeed = SN.Vector3.Distance(localCameraPos, _lastLocalCamera) / dt;
        _lastLocalCamera = localCameraPos;

        int maxLeaves = ResolveMaxLeaves();
        // Play lets the leaf count sit this far above the budget before merging, so that is the real limit.
        int leafLimit = maxLeaves > 0 && SceneService.PlayMode ? maxLeaves + PlayMergeBudgetHysteresis : maxLeaves;
        int remainingSplits = int.MaxValue;
        if (leafLimit > 0)
        {
            int committed = 0;
            for (int f = 0; f < 6; f++)
                committed += Faces[f].CountCommittedLeaves();
            remainingSplits = leafLimit - committed;
        }

        if (allowLodChanges)
        {
            Span<int> faceOrder = stackalloc int[6];
            NearestFacesFirst(localCameraPos, faceOrder);
            for (int f = 0; f < 6; f++)
                Faces[faceOrder[f]].Update(localCameraPos, Config, approachSpeed, ref remainingSplits, _reclaimedForRatio);
            _reclaimedForRatio = float.PositiveInfinity;
            if (remainingSplits < 3)
                ReclaimBudgetForNearPatches(localCameraPos);

            if (remainingSplits >= 3)
            {
                for (int pass = 0; pass < 4; pass++)
                {
                    for (int f = 0; f < 6; f++)
                        Faces[f].ConstrainNeighborLod(Faces, ref remainingSplits);
                }
            }

            EnforceLeafBudget(localCameraPos, maxLeaves);
            CancelPrefetchIfOverBudget(maxLeaves);
        }
        else
        {
            float worldRCommit = Config.EffectiveWorldRadius;
            for (int f = 0; f < 6; f++)
                Faces[f].CommitReadySplits(ref remainingSplits, localCameraPos, worldRCommit);
        }
        // The splits above are paid for, so only a lowered budget (leaving a cave, a setting) exceeds it.

        _renderableDirty = true;

        for (int f = 0; f < 6; f++)
            Faces[f].UpdateTransitionMasks(Faces);
        ProcessEditCommands();

        double applyStart = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        if (SceneService.PlayMode)
        {
            var frameBudget = StreamingUploadBudget.ForPlanetFrame(
                Config.MaxMeshAppliesPerUpdate,
                approachSpeed,
                StreamingUploadBudget.DefaultFrameBudgetMs,
                isInitialBootstrap: _forceShellRebuildFrames > 0);
            ApplyCompletedMeshJobs(frameBudget.MaxItems, frameBudget.BudgetMs);
        }
        else
        {
            ApplyCompletedMeshJobs();
        }
        double applyEnd = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        _frameApplyMs += (applyEnd - applyStart) * 1000.0;
        if (_frameLastUpdate > 0)
        {
            double frameMs = (applyStart - _frameLastUpdate) * 1000.0;
            if (frameMs > _frameMaxMs) _frameMaxMs = frameMs;
            // Play LOD runs every ~0.1 s; a gap well past that is a main-thread stall.
            if (frameMs > 250.0) _frameHitches++;
            _frameCount++;
        }
        _frameLastUpdate = applyEnd;
        ReportGenerationStats(localCameraPos);

        // Prioritize nearest leaves first so chunks around the player refine first.
        CollectLeavesInto(_leafScratch);
        var leaves = _leafScratch;

        if (_forceShellRebuildFrames > 0)
            _forceShellRebuildFrames--;

        // Skirts were off while caves were on, which left sky slits down the cliffs.
        // Rebuild each leaf once so the sealed shell replaces those meshes.
        if (_shellSealPass != 5)
        {
            _shellSealPass = 5;
            _meshCache.Clear();
            for (int i = 0; i < leaves.Count; i++)
            {
                if (!leaves[i].IsGenerating)
                    leaves[i].NeedsMeshRebuild = true;
            }
        }

        float worldRadius = Config.EffectiveWorldRadius;
        // Leaves that already have a shell but no cave mesh must rebuild once the
        // cell-size budget includes them. This used to run only under the crust, so
        // Scene view from above never grew caves into the chunks on screen.
        if (Config.EnableCaves)
        {
            float caveCell = PlanetMeshGenerator.CaveCellLimit(Config);
            int res = Math.Max(1, Config.ChunkSize);
            float planetR = Config.Radius;
            for (int i = 0; i < leaves.Count; i++)
            {
                var leaf = leaves[i];
                if (leaf.IsGenerating)
                    continue;
                float leafCell = leaf.WorldSize(planetR) / res;
                if (leafCell > caveCell)
                    continue;
                // Already attempted crust caves for this leaf (chunk filled even if empty mesh).
                if (leaf.Chunk != null)
                    continue;
                if (leaf.GeneratedCaveMesh != null)
                    continue;
                leaf.NeedsMeshRebuild = true;
            }
        }
        int CompareByCamera(QuadNode a, QuadNode b)
        {
            int lod = a.LodLevel.CompareTo(b.LodLevel);
            if (lod != 0) return lod;
            float da = a.CameraPriorityDistance(localCameraPos, worldRadius);
            float db = b.CameraPriorityDistance(localCameraPos, worldRadius);
            return da.CompareTo(db);
        }

        int scheduleBudget = ResolveScheduleBudget(approachSpeed);
        int scheduled = 0;

        if (SceneService.PlayMode)
        {
            _playRenderableScratch.Clear();
            float worldRPlay = Config.EffectiveWorldRadius;
            for (int f = 0; f < 6; f++)
                Faces[f].CollectRenderableNodes(
                    _playRenderableScratch, localCameraPos, worldRPlay, FaceQuadtree.PlaySplitLockDistance);
            var renderable = _playRenderableScratch;
            // Quadtree order put a dirty root ahead of the dug leaf under the player.
            // Finest (and nearest) dirty shells first: that is what the body stands on.
            _refreshScratch.Clear();
            for (int i = 0; i < renderable.Count; i++)
            {
                var node = renderable[i];
                if (node.NeedsMeshRebuild && !node.IsGenerating)
                    _refreshScratch.Add(node);
            }
            if (_refreshScratch.Count > 1)
            {
                _refreshScratch.Sort((a, b) =>
                {
                    int lod = b.LodLevel.CompareTo(a.LodLevel);
                    if (lod != 0) return lod;
                    return a.CameraPriorityDistance(localCameraPos, worldRPlay)
                        .CompareTo(b.CameraPriorityDistance(localCameraPos, worldRPlay));
                });
            }
            for (int i = 0; i < _refreshScratch.Count; i++)
            {
                if (scheduled >= scheduleBudget || !CanScheduleMoreJobs())
                    break;
                var node = _refreshScratch[i];
                node.NeedsMeshRebuild = false;
                node.IsGenerating = true;
                ScheduleGeneration(node);
                scheduled++;
            }
            _refreshScratch.Clear();
        }

        bool TrySchedule(QuadNode node)
        {
            if (scheduled >= scheduleBudget || !CanScheduleMoreJobs())
                return false;
            if (node.IsGenerating)
                return false;
            if (node.GeneratedMesh != null && !node.NeedsMeshRebuild)
                return false;
            node.NeedsMeshRebuild = false;
            node.IsGenerating = true;
            ScheduleGeneration(node);
            scheduled++;
            return true;
        }

        // Coverage first: every face, coarsest patches first. Near-camera LOD5
        // used to consume the whole job budget, so the next cube face stayed a
        // hole (water/atmosphere) until you orbited over it.
        _coverageScratch.Clear();
        for (int i = 0; i < leaves.Count; i++)
        {
            if (leaves[i].GeneratedMesh == null && !leaves[i].IsGenerating)
                _coverageScratch.Add(leaves[i]);
        }
        _prefetchScratch.Clear();
        for (int f = 0; f < 6; f++)
            Faces[f].CollectPrefetchNodes(_prefetchScratch);
        var coverage = _coverageScratch;
        var prefetch = _prefetchScratch;
        for (int i = 0; i < prefetch.Count; i++)
        {
            if (prefetch[i].GeneratedMesh == null && !prefetch[i].IsGenerating)
                coverage.Add(prefetch[i]);
        }
        coverage.Sort(CompareByCamera);
        // Play: build the hill pieces already in progress before filling far holes,
        // otherwise a slope sits half-generated until the camera reaches that edge.
        if (SceneService.PlayMode)
        {
            // Distance in patch sizes, then coarse first. The column under the player and
            // the siblings each level needs to commit are all within one patch size at
            // their own level, so they go first (coarse to fine); the ring of small
            // patches around the player, metres away but several sizes out, follows.
            // Plain distance put that ring ahead of the coarse siblings and stalled the
            // commit chain; plain LOD order put every LOD4 ring patch ahead of LOD5 underfoot.
            prefetch.Sort((a, b) =>
            {
                float da = a.CameraPriorityDistance(localCameraPos, worldRadius);
                float db = b.CameraPriorityDistance(localCameraPos, worldRadius);
                int ringA = da < a.WorldSize(worldRadius) ? 0 : 1;
                int ringB = db < b.WorldSize(worldRadius) ? 0 : 1;
                if (ringA != ringB) return ringA.CompareTo(ringB);
                int lod = a.LodLevel.CompareTo(b.LodLevel);
                return lod != 0 ? lod : da.CompareTo(db);
            });
            for (int i = 0; i < prefetch.Count; i++)
            {
                if (prefetch[i].CameraPriorityDistance(localCameraPos, worldRadius) > 220f)
                    continue;
                TrySchedule(prefetch[i]);
            }
        }
        for (int i = 0; i < coverage.Count; i++)
            TrySchedule(coverage[i]);

        prefetch.Sort((a, b) =>
        {
            float da = a.CameraPriorityDistance(localCameraPos, worldRadius);
            float db = b.CameraPriorityDistance(localCameraPos, worldRadius);
            return da.CompareTo(db);
        });
        for (int i = 0; i < prefetch.Count; i++)
            TrySchedule(prefetch[i]);

        leaves.Sort((a, b) =>
        {
            float da = a.CameraPriorityDistance(localCameraPos, worldRadius);
            float db = b.CameraPriorityDistance(localCameraPos, worldRadius);
            return da.CompareTo(db);
        });
        for (int i = 0; i < leaves.Count; i++)
            TrySchedule(leaves[i]);

        // Shells waiting on a refresh (see RequestShellRefresh) take whatever budget the
        // real work above left over, nearest first. Only what is drawn is refreshed; a
        // hidden shell keeps its flag until it is shown again.
        if (scheduled < scheduleBudget && CanScheduleMoreJobs())
        {
            var drawn = SceneService.PlayMode ? _playRenderableScratch : leaves;
            _refreshScratch.Clear();
            for (int i = 0; i < drawn.Count; i++)
            {
                var node = drawn[i];
                if (node.RefreshPending && !node.IsGenerating && node.GeneratedMesh != null)
                    _refreshScratch.Add(node);
            }
            if (_refreshScratch.Count > 1)
            {
                _refreshScratch.Sort((a, b) =>
                    a.CameraPriorityDistance(localCameraPos, worldRadius)
                        .CompareTo(b.CameraPriorityDistance(localCameraPos, worldRadius)));
            }
            for (int i = 0; i < _refreshScratch.Count; i++)
            {
                if (scheduled >= scheduleBudget || !CanScheduleMoreJobs())
                    break;
                var node = _refreshScratch[i];
                node.IsGenerating = true;
                ScheduleGeneration(node);
                scheduled++;
            }
            _refreshScratch.Clear();
        }
    }

    void ReportGenerationStats(SN.Vector3 localCameraPos)
    {
        double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        if (now < _genNextReport)
            return;
        _genNextReport = now + 5.0;

        long jobs = Interlocked.Exchange(ref _genJobs, 0);
        long total = Interlocked.Exchange(ref _genTotalMs, 0);
        long hits = Interlocked.Exchange(ref _genCacheHits, 0);
        long max; int maxLod, maxCave;
        lock (_completed)
        {
            max = _genMaxMs; maxLod = _genMaxLod; maxCave = _genMaxSuffix;
            _genMaxMs = 0;
        }
        double frameMax = _frameMaxMs, applyMs = _frameApplyMs;
        int hitches = _frameHitches, frames = _frameCount;
        _frameMaxMs = 0; _frameApplyMs = 0; _frameHitches = 0; _frameCount = 0;
        if (jobs == 0 && hits == 0 && hitches == 0)
            return;

        // LOD of the shell currently drawn under the camera.
        int lodUnderCam = -1;
        float camLen = localCameraPos.Length();
        if (camLen > 1e-3f)
        {
            var node = FindRenderableAtDirection(localCameraPos / camLen);
            if (node != null) lodUnderCam = node.LodLevel;
        }
        Log.Info($"[PlanetChunkManager] meshgen 5s: jobs={jobs} avg={(jobs > 0 ? total / jobs : 0)}ms max={max}ms(lod{maxLod}{(maxCave == 1 ? ",cave" : "")}) cacheHits={hits} active={ActiveJobs} queued={_completed.Count} leaves={_leafScratch.Count} lodUnderCam={lodUnderCam} frames={frames} frameMax={frameMax:0}ms hitches={hitches} apply={applyMs:0}ms phases[{PlanetMeshGenerator.TakePhaseSummary()}]");
    }

    double _frameLastUpdate, _frameMaxMs, _frameApplyMs;
    int _frameHitches, _frameCount;

    public void UpdateNoLod(SN.Vector3 planetCenter)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _ = planetCenter;
        _lastAppliedEditCommands = 0;
        _lastDirtyLeavesFromEdits = 0;

        // Force a non-LOD representation for editor scene view:
        // one root chunk per face, always visible.
        for (int f = 0; f < 6; f++)
        {
            var root = Faces[f].Root;
            if (!root.IsLeaf)
                root.Merge();
            else
                root.CancelPrefetch();
            root.NeedsMeshRebuild = true;
            Faces[f].UpdateTransitionMasks();
        }

        ProcessEditCommands();

        int applyBudget = Math.Max(6, Config.MaxMeshAppliesPerUpdate);
        int applied = 0;
        while (applied < applyBudget && _completed.TryDequeue(out var job))
        {
            if (!TryApplyCompletedJob(job))
                continue;
            applied++;
        }

        // Schedule all root chunks so full planet appears quickly.
        for (int f = 0; f < 6; f++)
        {
            var root = Faces[f].Root;
            if (!CanScheduleMoreJobs()) break;
            if ((root.NeedsMeshRebuild || root.GeneratedMesh == null) && !root.IsGenerating)
            {
                root.NeedsMeshRebuild = false;
                root.IsGenerating = true;
                ScheduleGeneration(root);
            }
        }
    }

    /// <summary>Drain all queued sphere edits into the store (call before .planetvox save).</summary>
    public void FlushPendingEditCommands()
    {
        if (_pendingEditCommands.IsEmpty || _editStore == null)
            return;
        int prevCmd = Config.MaxEditCommandsPerUpdate;
        int prevDirty = Config.MaxEditDirtyLeavesPerUpdate;
        Config.MaxEditCommandsPerUpdate = Math.Max(prevCmd, 10_000);
        Config.MaxEditDirtyLeavesPerUpdate = Math.Max(prevDirty, 10_000);
        try
        {
            ProcessEditCommands();
        }
        finally
        {
            Config.MaxEditCommandsPerUpdate = prevCmd;
            Config.MaxEditDirtyLeavesPerUpdate = prevDirty;
        }
    }

    void ProcessEditCommands()
    {
        int cmdBudget = Math.Max(1, Config.MaxEditCommandsPerUpdate);
        int dirtyBudget = Math.Max(1, Config.MaxEditDirtyLeavesPerUpdate);
        if (_pendingEditCommands.IsEmpty || _editStore == null)
            return;

        var leaves = new List<QuadNode>(1024);
        for (int f = 0; f < 6; f++)
        {
            leaves.AddRange(Faces[f].GetLeafNodes());
            Faces[f].CollectPrefetchNodes(leaves);
        }

        int processed = 0;
        int dirtied = 0;
        DensityGenerator.ComputeCrustBounds(Config, _editStore, out _, out float radialSpan);
        float crustPad = radialSpan * 0.35f;
        while (processed < cmdBudget && _pendingEditCommands.TryDequeue(out var cmd))
        {
            _editStore.AddSphere(cmd.Center, cmd.Radius, cmd.DensityDelta, cmd.Falloff);
            processed++;

            float sphereRadius = cmd.Radius + Math.Max(2f, MathF.Abs(cmd.DensityDelta));
            for (int i = 0; i < leaves.Count; i++)
            {
                if (dirtied >= dirtyBudget)
                    break;

                var leaf = leaves[i];
                if (!IntersectsLeaf(leaf, cmd.Center, sphereRadius, crustPad))
                    continue;

                MarkNodeAndAncestorsDirty(leaf, ref dirtied, dirtyBudget);
            }

            if (SceneService.PlayMode)
                ApplyPlayModeEditVisual(cmd.Center, sphereRadius);
        }

        _lastAppliedEditCommands = processed;
        _lastDirtyLeavesFromEdits = dirtied;
        if (processed > 0)
            _renderableDirty = true;
    }

    void MarkNodeAndAncestorsDirty(QuadNode node, ref int dirtied, int dirtyBudget)
    {
        for (var cur = node; cur != null; cur = cur.Parent)
        {
            cur.InvalidateGeneration();
            if (cur.NeedsMeshRebuild)
                continue;
            if (dirtied >= dirtyBudget)
                return;
            if (cur != node && SceneService.PlayMode)
            {
                // Fallback shells above the dug leaf: refresh when there is spare
                // budget. A full root rebuild for a 4 m dig held a job slot for
                // seconds while the leaf under the player waited.
                cur.RefreshPending = true;
                continue;
            }
            cur.NeedsMeshRebuild = true;
            dirtied++;
        }
    }

    /// <summary>
    /// Play-mode: remesh overlapping leaves (editor dirty/schedule path) with a
    /// small budget. Coarse heightfield shells may get a one-frame in-place preview.
    /// </summary>
    public void ApplyPlayModeEditVisual(SN.Vector3 localCenter, float sphereRadius)
        => ApplyPlayModeEditVisual(localCenter, sphereRadius, punchDigMouth: false);

    /// <summary>
    /// Move the shells on screen to the dig immediately. Does not scan every leaf
    /// or queue a burst of remesh jobs — that hitch let the body fall through
    /// before the hole existed.
    /// </summary>
    public void ApplyPlayDigPreview(SN.Vector3 localCenter, float sphereRadius)
    {
        long t0 = Stopwatch.GetTimestamp();
        InvalidateGenerationsNear(localCenter, sphereRadius);
        ApplyCompletedMeshJobs();
        double tInv = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (TryPreviewDeformCoarseShells(localCenter, sphereRadius))
            _renderableDirty = true;
        double tDeform = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        RefreshStandGridsFromCubemap(localCenter, sphereRadius);
        double tStand = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        // The cave mesh under this spot was built against the old, higher surface.
        // Until the remesh lands its stale skin would poke up through the new floor.
        DropCaveMeshesNear(localCenter, sphereRadius);
        // Every overlapping leaf must remesh eventually, not just the nearest one:
        // the preview deform leaves seams at neighbours that were never rebuilt.
        DirtyOverlappingLeaves(localCenter, sphereRadius);
        double tDirty = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        ScheduleRenderablesNearEdit(localCenter, sphereRadius, maxNodes: 2);
        double tAll = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        LastPreviewTiming = $"inv={tInv:F1} deform={tDeform - tInv:F1} stand={tStand - tDeform:F1} dirty={tDirty - tStand:F1} sched={tAll - tDirty:F1}";
    }

    /// <summary>Breakdown (ms) of the last <see cref="ApplyPlayDigPreview"/> call. Diagnostic.</summary>
    public string LastPreviewTiming { get; private set; } = "";

    void DropCaveMeshesNear(SN.Vector3 localCenter, float sphereRadius)
    {
        DensityGenerator.ComputeCrustBounds(Config, _editStore, out _, out float radialSpan);
        float crustPad = radialSpan * 0.35f;
        var renderable = new List<QuadNode>(64);
        for (int f = 0; f < 6; f++)
            Faces[f].CollectRenderableNodes(renderable);
        for (int i = 0; i < renderable.Count; i++)
        {
            var node = renderable[i];
            if (node.GeneratedCaveMesh == null || !IntersectsLeaf(node, localCenter, sphereRadius, crustPad))
                continue;
            GpuMeshReleaseQueue.Enqueue(node.GeneratedCaveMesh);
            node.GeneratedCaveMesh = null;
            node.ShellCovered = null;
            _renderableDirty = true;
        }
    }

    /// <summary>
    /// Rebuild the leaves under these directions first (dig sites loaded from disk).
    /// A whole-planet refresh reaches them only after every closer undug chunk.
    /// </summary>
    public void DirtyLeavesAtDirections(IReadOnlyList<SN.Vector3> sphereDirs)
    {
        if (Volatile.Read(ref _disposed) != 0 || sphereDirs.Count == 0)
            return;
        var seen = new HashSet<QuadNode>();
        for (int i = 0; i < sphereDirs.Count; i++)
        {
            var leaf = FindLeafAtDirection(sphereDirs[i]);
            if (leaf == null || !seen.Add(leaf))
                continue;
            for (var cur = leaf; cur != null; cur = cur.Parent)
            {
                cur.InvalidateGeneration();
                cur.NeedsMeshRebuild = true;
                cur.RefreshPending = false;
            }
        }
        if (seen.Count > 0)
            _renderableDirty = true;
    }

    /// <summary>
    /// Open the wall in front of the pick and carve behind it. One remesh, no
    /// heightfield drop, so the floor under the player stays put.
    /// </summary>
    public void ApplyPlayWallDig(SN.Vector3 mouthCenter, float mouthRadius, SN.Vector3 carveCenter, float carveRadius)
    {
        InvalidateGenerationsNear(carveCenter, carveRadius);
        ApplyCompletedMeshJobs();
        if (TryPunchDigMouths(mouthCenter, mouthRadius))
            _renderableDirty = true;
        DirtyOverlappingLeaves(carveCenter, carveRadius);
        ScheduleRenderablesNearEdit(mouthCenter, MathF.Max(mouthRadius, carveRadius), maxNodes: 2);
    }

    /// <param name="punchDigMouth">
    /// When true, open shell triangles at the dig sphere so occupancy tunnels are
    /// enterable without heightfield trenches to the sky.
    /// </param>
    public void ApplyPlayModeEditVisual(SN.Vector3 localCenter, float sphereRadius, bool punchDigMouth)
    {
        // Kill stale remesh jobs first — they were the "crater then snap back to graph" bug.
        InvalidateGenerationsNear(localCenter, sphereRadius);
        ApplyCompletedMeshJobs();

        if (punchDigMouth && TryPunchDigMouths(localCenter, sphereRadius))
            _renderableDirty = true;
        // Always deform shells from the live height cubemap — punching alone left
        // surface digs looking like vegetation-only resets.
        if (TryPreviewDeformCoarseShells(localCenter, sphereRadius))
            _renderableDirty = true;

        RefreshStandGridsFromCubemap(localCenter, sphereRadius);
        DirtyOverlappingLeaves(localCenter, sphereRadius);

        int playBudget = Math.Clamp(MaxConcurrentJobs, 4, 8);
        ScheduleRenderablesNearEdit(localCenter, sphereRadius, maxNodes: playBudget);
    }

    bool TryPunchDigMouths(SN.Vector3 localCenter, float sphereRadius)
    {
        DensityGenerator.ComputeCrustBounds(Config, _editStore, out _, out float radialSpan);
        float crustPad = radialSpan * 0.35f;
        var renderable = new List<QuadNode>(64);
        for (int f = 0; f < 6; f++)
            Faces[f].CollectRenderableNodes(renderable);

        bool any = false;
        int touched = 0;
        for (int i = 0; i < renderable.Count && touched < 16; i++)
        {
            var node = renderable[i];
            if (!IntersectsLeaf(node, localCenter, sphereRadius, crustPad))
                continue;
            var mesh = node.GeneratedMesh;
            if (mesh == null) continue;
            float spacing = PlanetShellDeformer.EstimateVertexSpacing(node, Config.Radius, Config.ChunkSize);
            if (!PlanetShellDeformer.TryPunchDigMouth(mesh, localCenter, sphereRadius, spacing))
                continue;
            node.ShellCovered = null;
            any = true;
            touched++;
        }
        return any;
    }

    bool TryPreviewDeformCoarseShells(SN.Vector3 localCenter, float sphereRadius)
    {
        DensityGenerator.ComputeCrustBounds(Config, _editStore, out _, out float radialSpan);
        float crustPad = radialSpan * 0.35f;

        var renderable = new List<QuadNode>(64);
        for (int f = 0; f < 6; f++)
            Faces[f].CollectRenderableNodes(renderable);

        renderable.Sort((a, b) =>
        {
            float da = SN.Vector3.DistanceSquared(localCenter, a.WorldCentre(Config.Radius));
            float db = SN.Vector3.DistanceSquared(localCenter, b.WorldCentre(Config.Radius));
            return da.CompareTo(db);
        });

        var sampler = _meshGen.Sampler;
        bool any = false;
        int touched = 0;
        for (int i = 0; i < renderable.Count && touched < 32; i++)
        {
            var node = renderable[i];
            if (!IntersectsLeaf(node, localCenter, sphereRadius, crustPad))
                continue;

            var mesh = node.GeneratedMesh;
            if (mesh == null)
                continue;

            float spacing = PlanetShellDeformer.EstimateVertexSpacing(node, Config.Radius, Config.ChunkSize);
            if (sampler != null && PlanetShellDeformer.TryDeformMesh(
                    mesh, sampler, localCenter, sphereRadius, spacing,
                    Math.Max(2, Config.ChunkSize + 1), node.TransitionMask, node.TransitionStride))
            {
                // Keep stand grid in sync with deformed verts so digs stay walkable.
                if (mesh.Vertices != null && mesh.Vertices.Length > 0)
                {
                    node.StandRadiusGrid = QuadNode.BuildStandRadiusGrid(
                        node.Face, node.U0, node.V0, node.U1, node.V1, mesh.Vertices);
                    QuadNode.EnsureStandRadiusGrid(node.StandRadiusGrid);
                }
                any = true;
                touched++;
            }
        }

        return any;
    }

    /// <summary>
    /// Rebuild stand grids near an edit from the live height cubemap (digs included).
    /// </summary>
    public void RefreshStandGridsFromCubemap(SN.Vector3 localCenter, float sphereRadius)
    {
        var sampler = _meshGen.Sampler;
        if (sampler?.SurfaceCubemap == null)
            return;

        DensityGenerator.ComputeCrustBounds(Config, _editStore, out _, out float radialSpan);
        float crustPad = radialSpan * 0.35f;
        var renderable = new List<QuadNode>(64);
        for (int f = 0; f < 6; f++)
            Faces[f].CollectRenderableNodes(renderable);

        var digDir = localCenter.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(localCenter) : SN.Vector3.UnitY;
        float cubeR = sampler.SampleMeshSurfaceRadius(digDir);
        int touched = 0;
        for (int i = 0; i < renderable.Count && touched < 8; i++)
        {
            var node = renderable[i];
            if (!IntersectsLeaf(node, localCenter, sphereRadius, crustPad))
                continue;
            // A coarse shell drawn while the fine LOD is still building can sit tens of
            // metres off the cubemap. Its stand grid must follow what is drawn (the dig
            // preview already deformed both), not the cubemap: the sampler grid dropped the
            // body through the shell into an invisible hole, head poking out of the ground.
            if (node.TrySampleShellLocalRadius(digDir, Config.ChunkSize + 1, out float shellR)
                && MathF.Abs(shellR - cubeR) > 4f)
                continue;
            node.StandRadiusGrid = QuadNode.BuildStandRadiusGridFromSampler(
                node.Face, node.U0, node.V0, node.U1, node.V1, sampler);
            QuadNode.EnsureStandRadiusGrid(node.StandRadiusGrid);
            touched++;
        }
    }

    /// <summary>Mark overlapping leaves dirty so height-cubemap digs remesh.</summary>
    public void DirtyLeavesNear(SN.Vector3 localCenter, float sphereRadius)
    {
        DirtyOverlappingLeaves(localCenter, sphereRadius);
        _renderableDirty = true;
    }

    void DirtyOverlappingLeaves(SN.Vector3 localCenter, float sphereRadius)
    {
        DensityGenerator.ComputeCrustBounds(Config, _editStore, out _, out float radialSpan);
        float crustPad = radialSpan * 0.35f;
        var leaves = new List<QuadNode>(1024);
        for (int f = 0; f < 6; f++)
        {
            leaves.AddRange(Faces[f].GetLeafNodes());
            Faces[f].CollectPrefetchNodes(leaves);
        }

        int dirtied = 0;
        int dirtyBudget = Math.Max(1, Config.MaxEditDirtyLeavesPerUpdate);
        for (int i = 0; i < leaves.Count && dirtied < dirtyBudget; i++)
        {
            if (!IntersectsLeaf(leaves[i], localCenter, sphereRadius, crustPad))
                continue;
            MarkNodeAndAncestorsDirty(leaves[i], ref dirtied, dirtyBudget);
        }
        _lastDirtyLeavesFromEdits = Math.Max(_lastDirtyLeavesFromEdits, dirtied);
    }

    /// <summary>
    /// Queue async remesh for the visible chunk(s) overlapping a play-mode edit.
    /// </summary>
    public void ScheduleRenderablesNearEdit(SN.Vector3 localCenter, float sphereRadius, int maxNodes = 1)
    {
        if (maxNodes <= 0)
            return;

        DensityGenerator.ComputeCrustBounds(Config, _editStore, out _, out float radialSpan);
        float crustPad = radialSpan * 0.35f;

        var renderable = new List<QuadNode>(64);
        for (int f = 0; f < 6; f++)
            Faces[f].CollectRenderableNodes(renderable);

        renderable.Sort((a, b) =>
        {
            float da = SN.Vector3.DistanceSquared(localCenter, a.WorldCentre(Config.Radius));
            float db = SN.Vector3.DistanceSquared(localCenter, b.WorldCentre(Config.Radius));
            return da.CompareTo(db);
        });

        int queued = 0;
        for (int i = 0; i < renderable.Count && queued < maxNodes; i++)
        {
            var node = renderable[i];
            if (!IntersectsLeaf(node, localCenter, sphereRadius, crustPad))
                continue;

            node.InvalidateGeneration();
            node.NeedsMeshRebuild = true;
            for (var cur = node.Parent; cur != null; cur = cur.Parent)
            {
                cur.InvalidateGeneration();
                // See MarkNodeAndAncestorsDirty: coarse fallback shells refresh later.
                if (SceneService.PlayMode)
                    cur.RefreshPending = true;
                else
                    cur.NeedsMeshRebuild = true;
            }

            if (!CanScheduleMoreJobs() || node.IsGenerating)
                continue;

            node.NeedsMeshRebuild = false;
            node.IsGenerating = true;
            ScheduleGeneration(node);
            queued++;
        }

        if (queued > 0)
            _renderableDirty = true;
    }

    /// <summary>Marks leaves overlapping a world-space edit region so clients can re-request streamed meshes after server edits.</summary>
    public void MarkLeavesDirtyNearWorldEdit(SN.Vector3 worldCenter, SN.Vector3 planetCenter, float worldSphereRadius)
    {
        var localCenter = PlanetSpace.WorldToLocal(worldCenter, planetCenter, Config.WorldRadiusScale);
        float localRadius = PlanetSpace.WorldToLocalLength(worldSphereRadius, Config.WorldRadiusScale);
        DensityGenerator.ComputeCrustBounds(Config, _editStore, out _, out float radialSpan);
        float crustPad = radialSpan * 0.35f;
        var leaves = new List<QuadNode>(1024);
        for (int f = 0; f < 6; f++)
        {
            leaves.AddRange(Faces[f].GetLeafNodes());
            Faces[f].CollectPrefetchNodes(leaves);
        }

        foreach (var leaf in leaves)
        {
            if (!IntersectsLeaf(leaf, localCenter, localRadius, crustPad))
                continue;
            leaf.NeedsMeshRebuild = true;
            leaf.IsGenerating = false;
            if (leaf.Parent != null)
                leaf.Parent.NeedsMeshRebuild = true;
        }
    }

    bool IntersectsLeaf(QuadNode leaf, SN.Vector3 localCenter, float sphereRadius, float crustPad)
    {
        float planetR = Config.Radius;
        // Leaf centres are stored at base radius; dig centres sit on the heightfield —
        // use a generous radial pad so surface digs still hit the leaf.
        float surfacePad = MathF.Max(crustPad, MathF.Abs(localCenter.Length() - planetR) + 8f);
        var leafCenter = leaf.WorldCentre(planetR);
        float leafRadius = Math.Max(leaf.WorldSize(planetR) * 0.85f, planetR * 0.015f);
        float maxDist = leafRadius + sphereRadius + surfacePad;
        return SN.Vector3.DistanceSquared(localCenter, leafCenter) <= maxDist * maxDist;
    }

    int MaxConcurrentJobs => ResolveMaxConcurrentJobs();

    static int GlobalMaxConcurrentJobs
    {
        get
        {
#if XBOX_UWP
            return 3;
#else
            return SceneService.PlayMode
                ? Math.Clamp(Environment.ProcessorCount / 2, 2, 4)
                : Math.Clamp(Environment.ProcessorCount - 2, 2, 6);
#endif
        }
    }

    bool CanScheduleMoreJobs()
        => Volatile.Read(ref _activeJobs) < MaxConcurrentJobs
           && Volatile.Read(ref s_globalActiveJobs) < GlobalMaxConcurrentJobs;

    int ResolveMaxConcurrentJobs()
    {
#if XBOX_UWP
        return Config.CameraIsFarFromPlanet ? 1 : 3;
#else
        // Distant planets in a multi-planet solar system use at most 1 background slot so the
        // planet under the camera always gets priority and never starves the main thread.
        if (Config.CameraIsFarFromPlanet)
            return 1;
        // In Play Mode leave most CPU cores free for the game loop, rendering, and audio so
        // background chunk builds cannot starve the main thread or trigger constant GC pauses.
        if (SceneService.PlayMode)
            return Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        if (!Config.EnableAdaptiveScheduling)
            return BaselineConcurrentJobs;
        int scheduleCap = Math.Max(BaselineConcurrentJobs, Config.MaxGenerationSchedulesPerUpdate);
        return Math.Clamp(scheduleCap / 2, 2, 6);
#endif
    }

    int ResolveScheduleBudget(float approachSpeed)
    {
#if XBOX_UWP
        return 4;
#else
        int configured = Math.Max(1, Config.MaxGenerationSchedulesPerUpdate);
        if (!Config.EnableAdaptiveScheduling)
            return configured;

        float t = Math.Clamp(approachSpeed / 80f, 0f, 1f) * Math.Max(0f, Config.AdaptiveMotionBoost);
        if (Config.CameraBelowCrust)
            t += Math.Max(0f, Config.AdaptiveAltitudeBoost);
        int maxLeaves = ResolveMaxLeaves();
        if (maxLeaves > 0)
            t += Math.Clamp(_leafScratch.Count / (float)maxLeaves, 0f, 1f) * Math.Max(0f, Config.AdaptiveActiveChunkBoost);
        t = Math.Clamp(t, 0f, 1f);

        int min = Math.Min(configured, Math.Max(1, Config.AdaptiveMinScheduleBudget));
        int max = Math.Min(configured, Math.Max(min, Config.AdaptiveMaxScheduleBudget));
        return min + (int)MathF.Round((max - min) * t);
#endif
    }

    int ResolveMaxLeaves()
    {
        int maxLeaves = Config.MaxLeafNodes;
        if (Config.MaxActiveChunks > 0)
            maxLeaves = maxLeaves <= 0 ? Config.MaxActiveChunks : Math.Min(maxLeaves, Config.MaxActiveChunks);
        return maxLeaves;
    }

    int CollectLeavesInto(List<QuadNode> dest)
    {
        dest.Clear();
        for (int f = 0; f < 6; f++)
            Faces[f].Root.CollectLeaves(dest);
        return dest.Count;
    }

    void CancelPrefetchIfOverBudget(int maxLeaves)
    {
        if (maxLeaves <= 0) return;
        int limit = SceneService.PlayMode ? maxLeaves + PlayMergeBudgetHysteresis : maxLeaves;
        if (CollectLeavesInto(_leafScratch) <= limit) return;
        float worldRadius = Config.EffectiveWorldRadius;
        var cam = _lastLocalCamera;
        // Only dump far prefetches. Cancelling near the camera discarded cliff
        // children that were about to cover a biome-merge face.
        for (int i = 0; i < _leafScratch.Count; i++)
        {
            var leaf = _leafScratch[i];
            if (!leaf.HasPrefetchChildren)
                continue;
            if (SceneService.PlayMode
                && !float.IsNaN(cam.X)
                && leaf.CameraPriorityDistance(cam, worldRadius) <= FaceQuadtree.PlayMergeLockDistance)
                continue;
            leaf.CancelPrefetch();
        }
    }

    // Keep in sync with FaceQuadtree.PlayMergeLockDistance — budget merges must not
    // eat cliff leaves the distance-based merge lock is protecting.
    const int PlayMergeBudgetHysteresis = 12;

    void EnforceLeafBudget(SN.Vector3 cameraPos, int maxLeaves)
    {
        if (maxLeaves <= 0) return;

        float worldRadius = Config.EffectiveWorldRadius;
        float playSafeDist = SceneService.PlayMode ? FaceQuadtree.PlayMergeLockDistance : 0f;
        int mergeHysteresis = SceneService.PlayMode ? PlayMergeBudgetHysteresis : 0;
        for (int pass = 0; pass < 24; pass++)
        {
            CollectLeavesInto(_leafScratch);
            int extra = _leafScratch.Count - maxLeaves;
            if (extra <= mergeHysteresis)
                return;

            _leafScratch.Sort((a, b) =>
            {
                float da = a.CameraPriorityDistance(cameraPos, worldRadius);
                float db = b.CameraPriorityDistance(cameraPos, worldRadius);
                return db.CompareTo(da);
            });

            _mergedParents.Clear();
            bool mergedAny = false;
            for (int i = 0; i < _leafScratch.Count && extra > mergeHysteresis; i++)
            {
                var parent = _leafScratch[i].Parent;
                if (parent == null || _mergedParents.Contains(parent))
                    continue;
                if (!TryMergeParent(_leafScratch[i], cameraPos, worldRadius, playSafeDist, EditorMinDepth()))
                    continue;
                _mergedParents.Add(parent);
                extra -= 3;
                mergedAny = true;
            }

            if (!mergedAny)
                break;
        }
    }

    void NearestFacesFirst(SN.Vector3 localCameraPos, Span<int> order)
    {
        float worldRadius = Config.EffectiveWorldRadius;
        Span<float> dist = stackalloc float[6];
        for (int f = 0; f < 6; f++)
        {
            float d = Faces[f].Root.CameraPriorityDistance(localCameraPos, worldRadius);
            int at = f;
            while (at > 0 && dist[at - 1] > d)
            {
                dist[at] = dist[at - 1];
                order[at] = order[at - 1];
                at--;
            }
            dist[at] = d;
            order[at] = f;
        }
    }

    // A patch gives up its leaves only when it needs them this much less than the one asking. The gap keeps
    // two patches from trading the same leaves back and forth.
    const float ReclaimUrgencyGap = 1.6f;
    const float ReclaimMinRatio = 0.35f;
    // Camera movement between two updates may raise the asking patch's ratio a little.
    const float ReclaimClaimSlack = 1.2f;

    // Set for the update after a merge: the freed leaves belong to the patch they were freed for. Patches are
    // visited nearest first, so the merged one could come up earlier, split again and leave the asking patch
    // blocked. That repeated every frame, rebuilding four meshes each time.
    float _reclaimedForRatio = float.PositiveInfinity;

    /// <summary>
    /// With the leaf budget spent, a patch near the camera could never refine until something far away left
    /// its merge distance. Merge the least needed refined patch instead; the freed leaves are used next update.
    /// </summary>
    void ReclaimBudgetForNearPatches(SN.Vector3 localCameraPos)
    {
        float blocked = float.PositiveInfinity;
        for (int f = 0; f < 6; f++)
            blocked = MathF.Min(blocked, Faces[f].BlockedSplitRatio);
        if (float.IsPositiveInfinity(blocked))
            return;

        float worldRadius = Config.EffectiveWorldRadius;
        QuadNode? victim = null;
        float victimRatio = MathF.Max(ReclaimMinRatio, blocked * ReclaimUrgencyGap);
        for (int f = 0; f < 6; f++)
            FindLeastNeededParent(Faces[f].Root, localCameraPos, worldRadius, ref victim, ref victimRatio);
        if (victim == null)
            return;
        victim.Merge();
        _reclaimedForRatio = blocked * ReclaimClaimSlack;
    }

    static void FindLeastNeededParent(QuadNode node, SN.Vector3 cam, float worldRadius, ref QuadNode? best, ref float bestRatio)
    {
        if (node.IsLeaf || node.Children == null)
            return;
        bool leafParent = true;
        for (int i = 0; i < 4; i++)
        {
            var child = node.Children[i];
            if (child == null) continue;
            if (!child.IsLeaf)
            {
                leafParent = false;
                FindLeastNeededParent(child, cam, worldRadius, ref best, ref bestRatio);
            }
            else if (child.HasPrefetchChildren)
            {
                leafParent = false;
            }
        }
        if (!leafParent || node.GeneratedMesh == null)
            return; // without its own shell the merge would open a hole until it is rebuilt
        float ratio = node.SplitUrgency(cam, worldRadius);
        if (ratio <= bestRatio)
            return;
        if (SceneService.PlayMode && node.CameraPriorityDistance(cam, worldRadius) <= FaceQuadtree.PlayMergeLockDistance)
            return;
        best = node;
        bestRatio = ratio;
    }

    int EditorMinDepth()
        => Config.EditorCoverWholePlanet ? Config.EditorMinLodDepth : 0;

    static bool TryMergeParent(QuadNode leaf, SN.Vector3 cameraPos, float worldRadius, float playSafeDist, int minDepth)
    {
        var parent = leaf.Parent;
        if (parent == null || parent.IsLeaf || parent.Children == null) return false;
        if (minDepth > 0 && parent.LodLevel < minDepth)
            return false;

        for (int i = 0; i < 4; i++)
        {
            var c = parent.Children[i];
            if (c == null || !c.IsLeaf)
                return false;
        }

        if (playSafeDist > 0f && ParentTouchesCamera(parent, cameraPos, worldRadius, playSafeDist))
            return false;

        parent.Merge();
        return true;
    }

    static bool ParentTouchesCamera(QuadNode parent, SN.Vector3 cameraPos, float worldRadius, float safeDist)
    {
        var children = parent.Children;
        if (children == null) return false;
        for (int i = 0; i < 4; i++)
        {
            var child = children[i];
            if (child == null) continue;
            if (child.CameraPriorityDistance(cameraPos, worldRadius) <= safeDist)
                return true;
        }
        return false;
    }

    void ScheduleGeneration(QuadNode node)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            node.IsGenerating = false;
            return;
        }
        if (_clientStreaming && _clientMeshRequested != null)
        {
            try
            {
                _clientMeshRequested(node);
            }
            catch (Exception ex)
            {
                Log.Warning($"[PlanetChunkManager] Client streaming request failed: {ex.Message}");
                node.IsGenerating = false;
                node.NeedsMeshRebuild = true;
            }
            return;
        }

        Interlocked.Increment(ref _activeJobs);
        Interlocked.Increment(ref s_globalActiveJobs);
        // This job reads the height source as it is now.
        node.RefreshPending = false;

        int face = node.Face;
        float u0 = node.U0, v0 = node.V0, u1 = node.U1, v1 = node.V1;
        int resolution = Config.ChunkSize;
        byte transitionMask = node.TransitionMask;
        int transitionStride = node.TransitionStride;
        int lodLevel = node.LodLevel;

        int token = node.GenerationToken;
        ulong editStamp = (ulong)(_editStore?.SphereEditCount ?? 0)
            + (ulong)(_editStore?.BakedCellCount ?? 0) * 1000003UL
            + (ulong)(_surfaceCubemap?.Version ?? 0) * 10000019UL
            + (ulong)Config.RuntimeLandmarkPadVersion * 100000007UL;
        // Below-crust raises VolumetricMaxCellSize and must not reuse orbit-time
        // shell-only cache entries (those punched no mouths / built no cave walls).
        if (Config.CameraBelowCrust)
            editStamp += 7919UL;
        // Cave tunnels are ridged valleys (not a hollow crust).
        // Cell-size budget is part of the key so a shell-only leaf is not reused
        // after caves start generating on coarser chunks.
        if (Config.EnableCaves)
            editStamp += 1001303UL + (ulong)MathF.Round(PlanetMeshGenerator.CaveCellLimit(Config)) * 9176UL;
        var cacheKey = new PlanetChunkMeshCache.Key(
            face, lodLevel, u0, v0, u1, v1, Config.Seed, Config.RecipeHash, editStamp);

        if (_meshCache.TryGet(cacheKey, out var cachedObj) && cachedObj is CachedMeshPayload payload)
        {
            _completed.Enqueue(new MeshJob
            {
                Node = node,
                GenerationToken = token,
                MeshData = payload.MeshData,
                WaterData = payload.WaterData,
                CaveData = payload.CaveData,
                Chunk = payload.Chunk,
                StandGrid = payload.StandGrid,
            });
            Interlocked.Decrement(ref _activeJobs);
            Interlocked.Decrement(ref s_globalActiveJobs);
            Interlocked.Increment(ref _genCacheHits);
            return;
        }

        Task.Run(() =>
        {
            // Below the frame, above a surface bake (PlanetCubemapBaker).
            var thread = Thread.CurrentThread;
            var previousPriority = thread.Priority;
            thread.Priority = ThreadPriority.BelowNormal;
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                long t0 = Stopwatch.GetTimestamp();
                var result = _meshGen.Generate(face, u0, v0, u1, v1, resolution, transitionMask, lodLevel, transitionStride);
                var standGrid = QuadNode.BuildStandRadiusGrid(face, u0, v0, u1, v1, result.Mesh.Positions);
                long ms = (long)Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                Interlocked.Increment(ref _genJobs);
                Interlocked.Add(ref _genTotalMs, ms);
                lock (_completed)
                {
                    if (ms > _genMaxMs) { _genMaxMs = ms; _genMaxLod = lodLevel; _genMaxSuffix = result.Cave != null && !result.Cave.IsEmpty ? 1 : 0; }
                }
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                _meshCache.Put(cacheKey, new CachedMeshPayload
                {
                    MeshData = result.Mesh,
                    WaterData = result.Water,
                    CaveData = result.Cave,
                    Chunk = result.Chunk,
                    StandGrid = standGrid,
                });
                _completed.Enqueue(new MeshJob
                {
                    Node = node,
                    GenerationToken = token,
                    MeshData = result.Mesh,
                    WaterData = result.Water,
                    CaveData = result.Cave,
                    Chunk = result.Chunk,
                    StandGrid = standGrid,
                });
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    Log.Info($"[PlanetChunkManager] Mesh generation failed for face={face} lod={node.LodLevel}: {ex.Message}");
                    node.IsGenerating = false;
                    node.NeedsMeshRebuild = true;
                }
            }
            finally
            {
                thread.Priority = previousPriority;
                Interlocked.Decrement(ref _activeJobs);
                Interlocked.Decrement(ref s_globalActiveJobs);
            }
        });
    }

    bool TryApplyCompletedJob(MeshJob job)
    {
        if (job.GenerationToken != job.Node.GenerationToken)
        {
            // A newer generate owns this node. Do not clear IsGenerating or the
            // in-flight remesh is treated as idle and a second job can share the token.
            return false;
        }

        ApplyMesh(job.Node, job.MeshData, job.Chunk, job.WaterData, job.StandGrid, job.CaveData);
        job.Node.IsGenerating = false;
        return true;
    }

    void ApplyMesh(
        QuadNode node,
        TransvoxelMeshData meshData,
        VoxelChunk? chunk = null,
        TransvoxelMeshData? waterData = null,
        float[]? standGrid = null,
        TransvoxelMeshData? caveData = null)
    {
        if (meshData.IsEmpty)
        {
            // Keep existing mesh to avoid visual holes; retry later.
            node.NeedsMeshRebuild = true;
            node.IsGenerating = false;
            return;
        }

        GpuMeshReleaseQueue.Enqueue(node.GeneratedMesh);
        GpuMeshReleaseQueue.Enqueue(node.GeneratedWaterMesh);
        GpuMeshReleaseQueue.Enqueue(node.GeneratedCaveMesh);
        node.GeneratedMesh = meshData.ToEngineMesh();
        node.RebuildShellCoverage(Math.Max(2, Config.ChunkSize + 1));
        QuadNode.NoteVisibleChange(node);
        node.StandRadiusGrid = standGrid
            ?? QuadNode.BuildStandRadiusGrid(node.Face, node.U0, node.V0, node.U1, node.V1, meshData.Positions);
        QuadNode.EnsureStandRadiusGrid(node.StandRadiusGrid);
        node.GeneratedWaterMesh = waterData != null && !waterData.IsEmpty
            ? waterData.ToEngineMesh()
            : null;
        node.GeneratedCaveMesh = caveData != null && !caveData.IsEmpty
            ? caveData.ToEngineMesh()
            : null;
        if (chunk != null)
            node.Chunk = chunk;
        // Do not re-punch every deep dig after remesh — that shredded the shell into
        // floating backfaces. Live wall digs open a small mouth; remesh restores shell.
        _renderableDirty = true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        for (int f = 0; f < 6; f++)
            DisposeNodeRecursive(Faces[f].Root);

        while (_completed.TryDequeue(out _)) { }
        while (_pendingEditCommands.TryDequeue(out _)) { }
        _meshCache.Clear();
        _leafScratch.Clear();
        _coverageScratch.Clear();
        _prefetchScratch.Clear();
        _renderableCache.Clear();
        _playRenderableScratch.Clear();
        _mergedParents.Clear();
        _clientMeshRequested = null;
    }

    /// <summary>
    /// Local mesh radius under <paramref name="sphereDir"/> on the chunk the
    /// player can see (not a finer prefetch leaf or a coarser neighbor peak).
    /// </summary>
    public float SampleCollisionLocalRadius(SN.Vector3 sphereDir)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);

        var node = FindRenderableAtDirection(sphereDir);
        if (node != null && node.TrySampleStandLocalRadius(sphereDir, out float r))
            return r;
        return 0f;
    }

    /// <summary>
    /// Visible shell surface radius (exact mesh vertex grid), falling back to the
    /// coarser stand grid. Use for seating props; collision keeps the stand grid.
    /// </summary>
    public float SampleVisibleLocalRadius(SN.Vector3 sphereDir)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);

        var node = FindRenderableAtDirectionExact(sphereDir);
        if (node != null && node.TrySampleShellLocalRadius(sphereDir, Config.ChunkSize + 1, out float shellR))
            return shellR;
        if (node != null && node.TrySampleStandLocalRadius(sphereDir, out float r))
            return r;
        return 0f;
    }

    /// <summary>
    /// Node lookup in generation UV (exact inverse of the cube→sphere warp). Node bounds,
    /// vertex grids and stand grids all live in that space.
    /// </summary>
    QuadNode? FindRenderableAtDirectionExact(SN.Vector3 sphereDir)
    {
        var (face, u, v) = CubeSphereMath.SphereToCubeExact(sphereDir);
        if ((uint)face >= 6)
            return null;
        return Faces[face].Root.FindRenderableAtUv(Math.Clamp(u, 0f, 1f), Math.Clamp(v, 0f, 1f));
    }

    /// <summary>
    /// Shell radius from a renderable node whose mesh is current (not dirty, not
    /// regenerating). False near pending digs / LOD swaps so callers keep the cubemap.
    /// </summary>
    public bool TrySampleShellMissing(SN.Vector3 sphereDir, int gridN)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            return false;
        sphereDir = SN.Vector3.Normalize(sphereDir);
        var node = FindRenderableAtDirectionExact(sphereDir);
        return node != null && node.ShellCellMissing(sphereDir, gridN);
    }

    public bool TrySampleFreshShellLocalRadius(SN.Vector3 sphereDir, out float localR)
    {
        localR = 0f;
        if (sphereDir.LengthSquared() < 1e-12f)
            return false;
        sphereDir = SN.Vector3.Normalize(sphereDir);
        var node = FindRenderableAtDirectionExact(sphereDir);
        // Dig preview deforms GeneratedMesh in place while NeedsMeshRebuild is set.
        // Rejecting dirty leaves forced stand onto the cubemap under an undug GPU
        // mesh and dropped the body into the hollow shell.
        if (node?.GeneratedMesh == null || node.IsGenerating)
            return false;
        return node.TrySampleShellLocalRadius(sphereDir, Config.ChunkSize + 1, out localR);
    }

    /// <summary>
    /// False only when the visible chunk under <paramref name="sphereDir"/> generated no
    /// water patch. Unknown (no mesh yet) counts as wet so callers run the full test.
    /// </summary>
    public bool HasWaterMeshAt(SN.Vector3 sphereDir)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            return true;
        var node = FindRenderableAtDirectionExact(SN.Vector3.Normalize(sphereDir));
        if (node?.GeneratedMesh == null)
            return true;
        return node.GeneratedWaterMesh != null;
    }

    /// <summary>
    /// True when the chunk drawn under <paramref name="sphereDir"/> has a mesh grass can sit on.
    /// Finer LOD still cooking in prefetch must not block planting: standing inside the split
    /// radius keeps <see cref="QuadNode.HasPrefetchChildren"/> set until every child mesh lands,
    /// which left the carpet empty. A committed split records a visible-surface change and the
    /// carpet reseats onto the new mesh.
    /// </summary>
    public bool IsSettledForVegetation(SN.Vector3 sphereDir, float distToCamWorld)
    {
        _ = distToCamWorld;
        if (sphereDir.LengthSquared() < 1e-12f)
            return false;
        var node = FindRenderableAtDirectionExact(SN.Vector3.Normalize(sphereDir));
        return node?.GeneratedMesh != null && !node.IsGenerating;
    }

    /// <summary>
    /// True when the drawn chunk will not be replaced by a finer LOD. A coarse mesh can
    /// report the wrong slope or biome; callers must not permanently reject grass there.
    /// </summary>
    public bool IsFinalForVegetation(SN.Vector3 sphereDir)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            return false;
        var node = FindRenderableAtDirectionExact(SN.Vector3.Normalize(sphereDir));
        return node?.GeneratedMesh != null
            && node.IsLeaf
            && !node.IsGenerating
            && !node.NeedsMeshRebuild
            && !node.HasPrefetchChildren;
    }

    /// <summary>
    /// Biome blend of the visible chunk under <paramref name="sphereDir"/>. False only while
    /// that chunk has no mesh yet; a mesh without blend data reports an unknown biome (-1).
    /// </summary>
    public bool TrySampleBiomeBlend(SN.Vector3 sphereDir, out SN.Vector4 indices, out SN.Vector4 weights)
    {
        indices = default;
        weights = default;
        if (sphereDir.LengthSquared() < 1e-12f)
            return false;
        sphereDir = SN.Vector3.Normalize(sphereDir);
        var node = FindRenderableAtDirectionExact(sphereDir);
        if (node?.GeneratedMesh == null)
            return false;
        if (!node.TrySampleBiomeBlend(sphereDir, Config.ChunkSize + 1, out indices, out weights))
        {
            indices = new SN.Vector4(-1f);
            weights = new SN.Vector4(1f, 0f, 0f, 0f);
        }
        return true;
    }

    public QuadNode? FindRenderableAtDirection(SN.Vector3 sphereDir)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);
        return FindRenderableAtDirectionExact(sphereDir);
    }

    /// <summary>
    /// The leaf whose bounds contain <paramref name="sphereDir"/>. Bounds are in generation
    /// UV; the central projection returned a leaf up to 100 m (1 km planet) to the side.
    /// </summary>
    public QuadNode? FindLeafAtDirection(SN.Vector3 sphereDir)
    {
        if (sphereDir.LengthSquared() < 1e-12f)
            sphereDir = SN.Vector3.UnitY;
        else
            sphereDir = SN.Vector3.Normalize(sphereDir);
        var (face, u, v) = CubeSphereMath.SphereToCubeExact(sphereDir);
        if ((uint)face >= 6)
            return null;
        return Faces[face].FindLeafAtUv(Math.Clamp(u, 0f, 1f), Math.Clamp(v, 0f, 1f));
    }

    public List<QuadNode> GetRenderableLeaves()
    {
        // Play: rebuild every query so the underfoot visual lock tracks the camera
        // (children may already be committed farther out).
        bool rebuild = _renderableDirty || SceneService.PlayMode;
        if (rebuild)
        {
            _renderableCache.Clear();
            float worldR = Config.EffectiveWorldRadius;
            var cam = _lastLocalCamera;
            float lockDist = SceneService.PlayMode && !float.IsNaN(cam.X)
                ? FaceQuadtree.PlaySplitLockDistance
                : 0f;
            for (int f = 0; f < 6; f++)
                Faces[f].CollectRenderableNodes(_renderableCache, cam, worldR, lockDist);
            _renderableDirty = false;
        }
        return _renderableCache;
    }
}
