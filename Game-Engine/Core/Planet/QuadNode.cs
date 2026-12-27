using System;
using System.Collections.Generic;
using Game_Engine.Core.Rendering.GPU;
using Game_Engine.Core.Voxel;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// One node in a per-face quadtree. Leaf nodes own a VoxelChunk and a generated Mesh.
/// Rendering is runtime-managed from GeneratedMesh (no per-leaf GameObjects).
/// </summary>
public sealed class QuadNode
{
    public int Face { get; }
    public int LodLevel { get; }
    public float U0 { get; }
    public float V0 { get; }
    public float U1 { get; }
    public float V1 { get; }

    public QuadNode? Parent { get; }
    public QuadNode?[]? Children { get; private set; }

    /// <summary>
    /// True until a split is committed. Prefetch may allocate <see cref="Children"/>
    /// while this node remains the visible leaf.
    /// </summary>
    bool _splitCommitted;

    public bool IsLeaf => !_splitCommitted;
    public bool HasPrefetchChildren => Children != null && !_splitCommitted;

    public VoxelChunk? Chunk { get; set; }
    public Mesh? GeneratedMesh { get; set; }
    public Mesh? GeneratedWaterMesh { get; set; }
    /// <summary>Optional crust-band cave mesh under the heightfield shell.</summary>
    public Mesh? GeneratedCaveMesh { get; set; }

    /// <summary>
    /// One byte per shell cell. 1 = a triangle still covers it. 0 = punched
    /// (cave mouth). Null until <see cref="RebuildShellCoverage"/> runs.
    /// </summary>
    public byte[]? ShellCovered { get; set; }

    /// <summary>
    /// Max mesh radius per leaf UV cell. Built once from the generated mesh
    /// so LOD join ramps / T-junction snaps are in the player collider
    /// without walking verts every frame.
    /// </summary>
    public const int StandGridSize = 16;
    public float[]? StandRadiusGrid { get; set; }

    /// <summary>
    /// 4 bits for the 4 edges of this quad (±U, ±V), set when the neighbor across
    /// that edge is at a coarser LOD, meaning we need transition cells on that side.
    /// Bit 0 = -U, 1 = +U, 2 = -V, 3 = +V.
    /// </summary>
    public byte TransitionMask { get; set; }

    /// <summary>
    /// Per-edge vertex stride for T-junction snaps (2^LOD delta).
    /// Byte 0 = -U, 1 = +U, 2 = -V, 3 = +V.
    /// </summary>
    public int TransitionStride { get; set; }

    public bool NeedsMeshRebuild { get; set; } = true;

    /// <summary>
    /// The mesh is still the right shape but was built from a height source that has since
    /// been replaced by an equivalent one. It is rebuilt when there is spare budget and
    /// stays on screen until then. Unlike <see cref="NeedsMeshRebuild"/> this does not make
    /// the node count as unfinished for split, prefetch or merge decisions.
    /// </summary>
    public bool RefreshPending { get; set; }

    /// <summary>A patch of one cube face whose visible shell changed (new mesh, split, or merge).</summary>
    public readonly record struct VisibleChange(int Epoch, int Face, float U0, float V0, float U1, float V1);

    const int VisibleChangeCapacity = 256;
    static readonly VisibleChange[] s_visibleChanges = new VisibleChange[VisibleChangeCapacity];

    static int s_visibleEpoch;

    /// <summary>Count of visible-shell changes so far. Plants compare it to know when to look.</summary>
    public static int VisibleEpoch => System.Threading.Volatile.Read(ref s_visibleEpoch);

    /// <summary>
    /// Record that the shell drawn over <paramref name="node"/> changed. The patch is kept
    /// with the count so vegetation re-checks only what stands on it, not every plant.
    /// </summary>
    public static void NoteVisibleChange(QuadNode node)
    {
        int epoch = System.Threading.Interlocked.Increment(ref s_visibleEpoch);
        s_visibleChanges[epoch & (VisibleChangeCapacity - 1)] =
            new VisibleChange(epoch, node.Face, node.U0, node.V0, node.U1, node.V1);
    }

    /// <summary>
    /// Changes after <paramref name="sinceEpoch"/>. False when some were already overwritten
    /// (or one is still being written), in which case the caller should treat everything
    /// as changed.
    /// </summary>
    public static bool TryReadVisibleChanges(int sinceEpoch, System.Collections.Generic.List<VisibleChange> into)
    {
        int now = VisibleEpoch;
        if (sinceEpoch < 0 || sinceEpoch > now || now - sinceEpoch > VisibleChangeCapacity)
            return false;
        for (int e = sinceEpoch + 1; e <= now; e++)
        {
            var change = s_visibleChanges[e & (VisibleChangeCapacity - 1)];
            if (change.Epoch != e)
                return false;
            into.Add(change);
        }
        return true;
    }

    public volatile bool IsGenerating;

    /// <summary>Incremented when this node is merged/cancelled so stale async jobs are ignored.</summary>
    public int GenerationToken { get; private set; }

    public void InvalidateGeneration()
    {
        GenerationToken++;
        IsGenerating = false;
    }

    public QuadNode(int face, int lod, float u0, float v0, float u1, float v1, QuadNode? parent = null)
    {
        Face = face;
        LodLevel = lod;
        U0 = u0;
        V0 = v0;
        U1 = u1;
        V1 = v1;
        Parent = parent;
    }

    public float UCentre => (U0 + U1) * 0.5f;
    public float VCentre => (V0 + V1) * 0.5f;

    public SN.Vector3 CentreDirection => CubeSphereMath.FaceUVToDirection(Face, UCentre, VCentre);

    public SN.Vector3 WorldCentre(float radius) => CentreDirection * radius;

    public float WorldSize(float radius)
    {
        var a = CubeSphereMath.FaceUVToDirection(Face, U0, V0) * radius;
        var b = CubeSphereMath.FaceUVToDirection(Face, U1, V1) * radius;
        return SN.Vector3.Distance(a, b);
    }

    public bool ShouldSplit(SN.Vector3 cameraPos, float worldRadius, float splitMultiplier, int maxDepth, int minDepth = 0)
    {
        if (LodLevel >= maxDepth) return false;
        // Editor full-planet cover: distance must not leave the far side as the coarse root shell.
        if (minDepth > 0 && LodLevel < minDepth) return true;
        float size = WorldSize(worldRadius);
        float dist = CameraPriorityDistance(cameraPos, worldRadius);
        float threshold = size * splitMultiplier;
        // Finished shell: only refine when the camera is clearly closer. Stops
        // already-good hills from keeping split/merge thrash.
        if (GeneratedMesh != null && !NeedsMeshRebuild && !IsGenerating)
            threshold *= 0.65f;
        return dist < threshold;
    }

    /// <summary>Camera distance in patch sizes: 0 under the camera, larger for patches that need detail less.</summary>
    public float SplitUrgency(SN.Vector3 cameraPos, float worldRadius)
        => CameraPriorityDistance(cameraPos, worldRadius) / MathF.Max(1e-3f, WorldSize(worldRadius));

    public bool ShouldPrefetch(SN.Vector3 cameraPos, float worldRadius, float prefetchMultiplier, int maxDepth, int minDepth = 0)
    {
        if (LodLevel >= maxDepth) return false;
        if (minDepth > 0 && LodLevel < minDepth) return true;
        // Finished leaf: no speculative child builds. FaceQuadtree still ensures
        // children when ShouldSplit actually trips.
        if (GeneratedMesh != null && !NeedsMeshRebuild && !IsGenerating)
            return false;
        return ShouldSplit(cameraPos, worldRadius, prefetchMultiplier, maxDepth);
    }

    public bool ShouldMerge(SN.Vector3 cameraPos, float worldRadius, float mergeMultiplier, int minDepth = 0)
    {
        // This node is the parent. Children at or below the editor minimum stay split.
        if (minDepth > 0 && LodLevel < minDepth) return false;
        float size = WorldSize(worldRadius);
        float dist = CameraPriorityDistance(cameraPos, worldRadius);
        return dist > size * mergeMultiplier;
    }

    /// <summary>
    /// Distance used for split/merge/scheduling. From orbit this is the nearest
    /// outer-surface corner. Inside or just under the crust it is the distance to
    /// this patch's spherical sector at the camera radius, so looking around in
    /// fly-cam still refines cave walls without orbiting onto them.
    /// </summary>
    public float CameraPriorityDistance(SN.Vector3 cameraPos, float worldRadius)
    {
        float camLenSq = cameraPos.LengthSquared();
        if (camLenSq < 1e-8f)
            return worldRadius * 0.5f;

        float camR = MathF.Sqrt(camLenSq);
        float shellR = worldRadius + PlanetConfig.SurfaceShellMeters(worldRadius);
        bool nearCrust = camR < shellR;
        if (!nearCrust)
            return MathF.Sqrt(MinSampleDistanceSq(cameraPos, worldRadius));

        var dir = cameraPos / camR;
        // Node bounds are in generation UV, so the camera has to be placed in that same
        // space. With the central projection the camera was ranked as if it stood up to
        // ~6% of a face (100 m on a 1 km planet) nearer the face centre than it does, so
        // the finest chunks formed beside the player instead of under them.
        var (face, u, v) = CameraFaceUv(dir);
        float innerR = worldRadius * 0.08f;
        float outerR = shellR;
        float sampleR = Math.Clamp(camR, innerR, outerR);

        if (face == Face)
        {
            float cu = Math.Clamp(u, U0, U1);
            float cv = Math.Clamp(v, V0, V1);
            var closest = CubeSphereMath.FaceUVToDirection(Face, cu, cv) * sampleR;
            return SN.Vector3.Distance(cameraPos, closest);
        }

        return MathF.Sqrt(MinSampleDistanceSq(cameraPos, sampleR));
    }

    [ThreadStatic] static SN.Vector3 t_camUvDir;
    [ThreadStatic] static (int Face, float U, float V) t_camUv;
    [ThreadStatic] static bool t_camUvSet;

    /// <summary>
    /// Generation UV of the camera direction. Every node is ranked against the same
    /// camera many times a frame, so the last answer is kept per thread.
    /// </summary>
    static (int Face, float U, float V) CameraFaceUv(SN.Vector3 dir)
    {
        if (t_camUvSet && dir == t_camUvDir)
            return t_camUv;
        var uv = CubeSphereMath.SphereToCubeExact(dir);
        t_camUvDir = dir;
        t_camUv = uv;
        t_camUvSet = true;
        return uv;
    }

    float MinSampleDistanceSq(SN.Vector3 cameraPos, float sampleRadius)
    {
        float d = SN.Vector3.DistanceSquared(cameraPos, CubeSphereMath.FaceUVToDirection(Face, UCentre, VCentre) * sampleRadius);
        d = MathF.Min(d, SN.Vector3.DistanceSquared(cameraPos, CubeSphereMath.FaceUVToDirection(Face, U0, V0) * sampleRadius));
        d = MathF.Min(d, SN.Vector3.DistanceSquared(cameraPos, CubeSphereMath.FaceUVToDirection(Face, U1, V0) * sampleRadius));
        d = MathF.Min(d, SN.Vector3.DistanceSquared(cameraPos, CubeSphereMath.FaceUVToDirection(Face, U0, V1) * sampleRadius));
        d = MathF.Min(d, SN.Vector3.DistanceSquared(cameraPos, CubeSphereMath.FaceUVToDirection(Face, U1, V1) * sampleRadius));
        return d;
    }

    /// <summary>Allocate child nodes for mesh generation without hiding this node's mesh.</summary>
    public void EnsurePrefetchChildren()
    {
        if (_splitCommitted || Children != null) return;
        AllocateChildren();
    }

    /// <summary>Make children the visible leaves only when all four already have meshes.</summary>
    public bool TryCommitSplit()
    {
        if (_splitCommitted || Children == null || !ChildrenReadyForCommit())
            return false;
        _splitCommitted = true;
        // Editor: free the parent immediately. Play: keep it as a fallback shell so a
        // coastal commit cannot drop land under the player; CollectRenderable still
        // draws the children (cliff/slope detail) once they are ready.
        if (!SceneService.PlayMode)
            ReleaseHiddenShell();
        NoteVisibleChange(this);
        return true;
    }

    public bool ChildrenHaveMeshes()
    {
        if (Children == null) return false;
        for (int i = 0; i < 4; i++)
        {
            var c = Children[i];
            if (c == null || c.GeneratedMesh == null)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Play builds several LOD levels under the player at once (see
    /// FaceQuadtree.UpdateRecursive), so a child whose own shell is still in the job
    /// queue counts as ready when everything under it is drawn instead. The editor
    /// keeps the strict rule: every child has its own mesh.
    /// </summary>
    bool ChildrenReadyForCommit()
        => SceneService.PlayMode ? ChildrenHaveCoverage() : ChildrenHaveMeshes();

    /// <summary>This patch is drawn by its own shell or, recursively, by its children.</summary>
    public bool HasCoverage() => GeneratedMesh != null || ChildrenHaveCoverage();

    public bool ChildrenHaveCoverage()
    {
        if (Children == null) return false;
        for (int i = 0; i < 4; i++)
        {
            var c = Children[i];
            if (c == null || !c.HasCoverage())
                return false;
        }
        return true;
    }

    public void CancelPrefetch()
    {
        if (_splitCommitted || Children == null) return;
        for (int i = 0; i < 4; i++)
        {
            var child = Children[i];
            if (child == null) continue;
            // A deep-prefetched child may already have committed its own split.
            if (child._splitCommitted)
                child.Merge();
            else
                child.CancelPrefetch();
            DisposeChunkData(child);
        }
        Children = null;
    }

    public void Split()
    {
        if (_splitCommitted) return;
        EnsurePrefetchChildren();
        if (ChildrenReadyForCommit())
        {
            _splitCommitted = true;
            // Play: keep the parent shell. CollectRenderable draws the children, but
            // dropping the land mesh beside the player is what dumped them in water
            // on coastal hills. Editor can free it immediately.
            if (!SceneService.PlayMode)
                ReleaseHiddenShell();
            NoteVisibleChange(this);
        }
    }

    void ReleaseHiddenShell()
    {
        GpuMeshReleaseQueue.Enqueue(GeneratedMesh);
        GpuMeshReleaseQueue.Enqueue(GeneratedWaterMesh);
        GpuMeshReleaseQueue.Enqueue(GeneratedCaveMesh);
        GeneratedMesh = null;
        GeneratedWaterMesh = null;
        GeneratedCaveMesh = null;
        StandRadiusGrid = null;
        ShellCovered = null;
    }

    public void Merge()
    {
        if (Children == null)
        {
            _splitCommitted = false;
            if (GeneratedMesh == null)
                NeedsMeshRebuild = true;
            return;
        }

        bool childrenDirty = false;
        for (int i = 0; i < 4; i++)
        {
            var child = Children[i];
            if (child == null) continue;
            if (SubtreeNeedsRebuild(child))
                childrenDirty = true;
            child.Merge();
            DisposeChunkData(child);
        }
        Children = null;
        _splitCommitted = false;
        NoteVisibleChange(this);

        // Play keeps the parent shell across splits. Reusing it on merge avoids a
        // multi-frame hole where the whole cliff side is gone while remesh queues.
        // Only force a rebuild when the shell is missing or children carried edits.
        if (GeneratedMesh != null && !childrenDirty)
            return;

        ReleaseHiddenShell();
        NeedsMeshRebuild = true;
    }

    static bool SubtreeNeedsRebuild(QuadNode node)
    {
        if (node.NeedsMeshRebuild)
            return true;
        if (node.Children == null)
            return false;
        for (int i = 0; i < 4; i++)
        {
            var child = node.Children[i];
            if (child != null && SubtreeNeedsRebuild(child))
                return true;
        }
        return false;
    }

    void AllocateChildren()
    {
        float uMid = UCentre;
        float vMid = VCentre;
        int childLod = LodLevel + 1;

        Children = new QuadNode[4];
        Children[0] = new QuadNode(Face, childLod, U0, V0, uMid, vMid, this);
        Children[1] = new QuadNode(Face, childLod, uMid, V0, U1, vMid, this);
        Children[2] = new QuadNode(Face, childLod, U0, vMid, uMid, V1, this);
        Children[3] = new QuadNode(Face, childLod, uMid, vMid, U1, V1, this);
    }

    static void DisposeChunkData(QuadNode node)
    {
        GpuMeshReleaseQueue.Enqueue(node.GeneratedMesh);
        GpuMeshReleaseQueue.Enqueue(node.GeneratedWaterMesh);
        GpuMeshReleaseQueue.Enqueue(node.GeneratedCaveMesh);
        node.Chunk = null;
        node.GeneratedMesh = null;
        node.GeneratedWaterMesh = null;
        node.GeneratedCaveMesh = null;
        node.StandRadiusGrid = null;
        node.ShellCovered = null;
        node.InvalidateGeneration();
    }

    public void CollectLeaves(System.Collections.Generic.List<QuadNode> leaves)
    {
        if (IsLeaf)
        {
            leaves.Add(this);
            return;
        }
        for (int i = 0; i < 4; i++)
            Children![i]?.CollectLeaves(leaves);
    }

    public void CollectPrefetchChildren(System.Collections.Generic.List<QuadNode> nodes)
    {
        if (Children == null) return;

        if (!_splitCommitted)
        {
            for (int i = 0; i < 4; i++)
            {
                var c = Children[i];
                if (c == null)
                    continue;
                nodes.Add(c);
                // Play prefetches whole columns, so a prefetch child can hold its own
                // prefetch children; those need generation jobs too.
                if (SceneService.PlayMode)
                    c.CollectPrefetchChildren(nodes);
            }
            return;
        }

        for (int i = 0; i < 4; i++)
            Children[i]?.CollectPrefetchChildren(nodes);
    }

    public void CollectRenderable(
        System.Collections.Generic.List<QuadNode> nodes,
        SN.Vector3 playCamLocal = default,
        float worldRadius = 0f,
        float playLockDist = 0f)
    {
        _ = playCamLocal;
        _ = worldRadius;
        _ = playLockDist;

        if (IsLeaf)
        {
            if (GeneratedMesh != null)
                nodes.Add(this);
            else if (Children != null && ChildrenHaveCoverage())
            {
                // Deep prefetch: the parent committed on this child's coverage before
                // the child's own shell landed. Draw what covers it, not a hole.
                for (int i = 0; i < 4; i++)
                    Children[i]?.CollectRenderable(nodes, playCamLocal, worldRadius, playLockDist);
            }
            return;
        }

        // Always prefer children once ready — parent shells miss biome-merge
        // cliffs/slopes that only exist at the finer LOD.
        if (ChildrenHaveCoverage())
        {
            for (int i = 0; i < 4; i++)
                Children![i]?.CollectRenderable(nodes, playCamLocal, worldRadius, playLockDist);
            return;
        }

        if (GeneratedMesh != null)
        {
            nodes.Add(this);
            return;
        }

        // Split in progress and parent mesh already dropped: draw any ready children
        // instead of an empty patch (sky hole).
        if (Children != null)
        {
            for (int i = 0; i < 4; i++)
                Children[i]?.CollectRenderable(nodes, playCamLocal, worldRadius, playLockDist);
        }
    }

    public static float[]? BuildStandRadiusGrid(
        int face, float u0, float v0, float u1, float v1,
        List<SN.Vector3> positions)
    {
        if (positions == null || positions.Count == 0)
            return null;
        return FillStandRadiusGrid(face, u0, v0, u1, v1, positions.Count, i => positions[i]);
    }

    public static float[]? BuildStandRadiusGrid(
        int face, float u0, float v0, float u1, float v1,
        SN.Vector3[] positions)
    {
        if (positions == null || positions.Length == 0)
            return null;
        var grid = new float[StandGridSize * StandGridSize];
        FillStandRadiusGrid(face, u0, v0, u1, v1, positions.Length, i => positions[i], grid);
        return grid;
    }

    /// <summary>
    /// Build stand radii by sampling the height cubemap (includes digs) across the leaf UV.
    /// Prefer this after surface sculpt so collision matches the edited heightfield.
    /// </summary>
    public static float[] BuildStandRadiusGridFromSampler(
        int face, float u0, float v0, float u1, float v1,
        PlanetDensitySampler sampler)
    {
        int n = StandGridSize;
        var grid = new float[n * n];
        float inv = 1f / MathF.Max(1, n - 1);
        for (int y = 0; y < n; y++)
        {
            float tv = y * inv;
            float v = v0 + (v1 - v0) * tv;
            for (int x = 0; x < n; x++)
            {
                float tu = x * inv;
                float u = u0 + (u1 - u0) * tu;
                var dir = CubeSphereMath.FaceUVToDirection(face, u, v);
                // Same source as the shell mesh (cubemap + digs). The carved radius ran
                // the river/biome stack per cell, which made every dig stroke stall.
                grid[y * n + x] = MathF.Max(1f, sampler.SampleMeshSurfaceRadius(dir));
            }
        }
        return grid;
    }

    static float[] FillStandRadiusGrid(
        int face, float u0, float v0, float u1, float v1,
        int count, Func<int, SN.Vector3> at, float[]? grid = null)
    {
        int n = StandGridSize;
        grid ??= new float[n * n];
        float du = MathF.Max(1e-6f, u1 - u0);
        float dv = MathF.Max(1e-6f, v1 - v0);

        for (int i = 0; i < count; i++)
        {
            var p = at(i);
            float r = p.Length();
            if (r < 1e-5f)
                continue;
            var dir = p / r;
            // The grid covers the node's bounds, which are in generation UV.
            var (f, u, v) = CubeSphereMath.SphereToCubeExact(dir);
            if (f != face)
                continue;
            float tu = (u - u0) / du;
            float tv = (v - v0) / dv;
            if (tu < -0.02f || tu > 1.02f || tv < -0.02f || tv > 1.02f)
                continue;
            int ix = Math.Clamp((int)(tu * n), 0, n - 1);
            int iy = Math.Clamp((int)(tv * n), 0, n - 1);
            int idx = iy * n + ix;
            if (r > grid[idx])
                grid[idx] = r;
        }

        InpaintStandHoles(grid, n);
        return grid;
    }

    public static void EnsureStandRadiusGrid(float[]? grid)
    {
        if (grid == null || grid.Length != StandGridSize * StandGridSize)
            return;
        InpaintStandHoles(grid, StandGridSize);
    }

    /// <summary>
    /// Empty bins borrow a neighbor radius so bilinear stand never interpolates toward 0.
    /// Does NOT raise intentional dig dips (those are real heightfield edits).
    /// </summary>
    static void InpaintStandHoles(float[] grid, int n)
    {
        var tmp = new float[grid.Length];
        for (int pass = 0; pass < n; pass++)
        {
            int filled = 0;
            Array.Copy(grid, tmp, grid.Length);
            for (int y = 0; y < n; y++)
            {
                for (int x = 0; x < n; x++)
                {
                    int i = y * n + x;
                    if (tmp[i] > 1e-4f)
                        continue;
                    float best = 0f;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0)
                                continue;
                            int nx = x + dx, ny = y + dy;
                            if ((uint)nx >= (uint)n || (uint)ny >= (uint)n)
                                continue;
                            float v = tmp[ny * n + nx];
                            if (v > best)
                                best = v;
                        }
                    }
                    if (best > 1e-4f)
                    {
                        grid[i] = best;
                        filled++;
                    }
                }
            }
            if (filled == 0)
                break;
        }
    }

    /// <summary>
    /// Exact visible-surface radius from the shell vertex grid (first gridN² verts of
    /// <see cref="GeneratedMesh"/>, row-major over UV). The 16×16 stand grid is a
    /// max-binned collision approximation and sits up to a metre off on hills.
    /// </summary>
    /// <summary>True when this direction falls in a shell cell whose triangles were removed.</summary>
    public bool ShellCellMissing(SN.Vector3 sphereDir, int gridN)
    {
        if (ShellCovered == null && GeneratedMesh != null)
            RebuildShellCoverage(gridN);
        var covered = ShellCovered;
        if (covered == null || GeneratedCaveMesh == null || gridN < 2)
            return false;
        if (sphereDir.LengthSquared() < 1e-12f)
            return false;

        var (face, u, v) = CubeSphereMath.SphereToCubeExact(SN.Vector3.Normalize(sphereDir));
        if (face != Face)
            return false;

        float tu = (u - U0) / MathF.Max(1e-6f, U1 - U0);
        float tv = (v - V0) / MathF.Max(1e-6f, V1 - V0);
        if (tu < 0f || tu > 1f || tv < 0f || tv > 1f)
            return false;

        int size = gridN - 1;
        int x = Math.Min(size - 1, (int)MathF.Floor(tu * size));
        int y = Math.Min(size - 1, (int)MathF.Floor(tv * size));
        int cell = y * size + x;
        return (uint)cell < (uint)covered.Length && covered[cell] == 0;
    }

    public void RebuildShellCoverage(int gridN)
    {
        int size = gridN - 1;
        var idx = GeneratedMesh?.TriIndices;
        if (size < 1 || idx == null)
        {
            ShellCovered = null;
            return;
        }

        var covered = new byte[size * size];
        int limit = gridN * gridN;
        for (int i = 0; i + 2 < idx.Length; i += 3)
        {
            int a = idx[i], b = idx[i + 1], c = idx[i + 2];
            if ((uint)a >= (uint)limit || (uint)b >= (uint)limit || (uint)c >= (uint)limit)
                continue;
            int xa = a % gridN, ya = a / gridN;
            int xb = b % gridN, yb = b / gridN;
            int xc = c % gridN, yc = c / gridN;
            int minX = Math.Min(xa, Math.Min(xb, xc));
            int minY = Math.Min(ya, Math.Min(yb, yc));
            int maxX = Math.Max(xa, Math.Max(xb, xc));
            int maxY = Math.Max(ya, Math.Max(yb, yc));
            if (maxX == minX + 1 && maxY == minY + 1
                && (uint)minX < (uint)size && (uint)minY < (uint)size)
                covered[minY * size + minX] = 1;
        }
        ShellCovered = covered;
    }

    public bool TrySampleShellLocalRadius(SN.Vector3 sphereDir, int gridN, out float localR)
    {
        localR = 0f;
        var verts = GeneratedMesh?.Vertices;
        if (verts == null || gridN < 2 || verts.Length < gridN * gridN)
            return false;
        if (sphereDir.LengthSquared() < 1e-12f)
            return false;

        // Vertex (ix,iy) was generated at FaceUVToDirection(U0 + ix/size·(U1-U0), ...),
        // so index it with the exact inverse. SphereToCube (central projection) is off
        // by many cells and read hillside heights from the wrong spot.
        var (face, u, v) = CubeSphereMath.SphereToCubeExact(SN.Vector3.Normalize(sphereDir));
        if (face != Face)
            return false;

        float tu = (u - U0) / MathF.Max(1e-6f, U1 - U0);
        float tv = (v - V0) / MathF.Max(1e-6f, V1 - V0);
        if (tu < -0.01f || tu > 1.01f || tv < -0.01f || tv > 1.01f)
            return false;
        tu = Math.Clamp(tu, 0f, 1f);
        tv = Math.Clamp(tv, 0f, 1f);

        float fx = tu * (gridN - 1);
        float fy = tv * (gridN - 1);
        int x0 = Math.Min(gridN - 2, (int)MathF.Floor(fx));
        int y0 = Math.Min(gridN - 2, (int)MathF.Floor(fy));
        float ax = fx - x0;
        float ay = fy - y0;

        float r00 = verts[y0 * gridN + x0].Length();
        float r10 = verts[y0 * gridN + x0 + 1].Length();
        float r01 = verts[(y0 + 1) * gridN + x0].Length();
        float r11 = verts[(y0 + 1) * gridN + x0 + 1].Length();
        if (r00 <= 1e-4f || r10 <= 1e-4f || r01 <= 1e-4f || r11 <= 1e-4f)
            return false;

        // Shell cells are split along one diagonal; interpolate on the matching triangle
        // so the result lies on the rasterized surface rather than the bilinear patch.
        float r;
        if (ax + ay <= 1f)
            r = r00 + (r10 - r00) * ax + (r01 - r00) * ay;
        else
            r = r11 + (r01 - r11) * (1f - ax) + (r10 - r11) * (1f - ay);
        if (r <= 1e-4f)
            return false;
        localR = r;
        return true;
    }

    /// <summary>Biome indices/weights baked into the shell vertex nearest <paramref name="sphereDir"/>.</summary>
    public bool TrySampleBiomeBlend(SN.Vector3 sphereDir, int gridN, out SN.Vector4 indices, out SN.Vector4 weights)
    {
        indices = default;
        weights = default;
        var mesh = GeneratedMesh;
        var idx = mesh?.PlanetBlendIndices;
        var wt = mesh?.PlanetBlendWeights;
        if (idx == null || wt == null || gridN < 2 || idx.Length < gridN * gridN || wt.Length < gridN * gridN)
            return false;
        if (sphereDir.LengthSquared() < 1e-12f)
            return false;

        var (face, u, v) = CubeSphereMath.SphereToCubeExact(SN.Vector3.Normalize(sphereDir));
        if (face != Face)
            return false;
        float tu = Math.Clamp((u - U0) / MathF.Max(1e-6f, U1 - U0), 0f, 1f);
        float tv = Math.Clamp((v - V0) / MathF.Max(1e-6f, V1 - V0), 0f, 1f);
        int ix = Math.Clamp((int)MathF.Round(tu * (gridN - 1)), 0, gridN - 1);
        int iy = Math.Clamp((int)MathF.Round(tv * (gridN - 1)), 0, gridN - 1);
        int i = iy * gridN + ix;
        indices = idx[i];
        weights = wt[i];
        return true;
    }

    public bool TrySampleStandLocalRadius(SN.Vector3 sphereDir, out float localR)
    {
        localR = 0f;
        var grid = StandRadiusGrid;
        if (grid == null)
            return false;
        if (sphereDir.LengthSquared() < 1e-12f)
            return false;

        var (face, u, v) = CubeSphereMath.SphereToCubeExact(SN.Vector3.Normalize(sphereDir));
        if (face != Face)
            return false;

        float tu = (u - U0) / MathF.Max(1e-6f, U1 - U0);
        float tv = (v - V0) / MathF.Max(1e-6f, V1 - V0);
        tu = Math.Clamp(tu, 0f, 1f);
        tv = Math.Clamp(tv, 0f, 1f);

        int n = StandGridSize;
        float fx = tu * (n - 1);
        float fy = tv * (n - 1);
        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        int x1 = Math.Min(n - 1, x0 + 1);
        int y1 = Math.Min(n - 1, y0 + 1);

        float s00 = grid[y0 * n + x0];
        float s10 = grid[y0 * n + x1];
        float s01 = grid[y1 * n + x0];
        float s11 = grid[y1 * n + x1];
        float sampled = BilinearStand(s00, s10, s01, s11, fx - x0, fy - y0);
        if (sampled <= 1e-4f)
            return false;

        localR = sampled;
        return true;
    }

    static float BilinearStand(float s00, float s10, float s01, float s11, float tx, float ty)
    {
        const float eps = 1e-4f;
        bool a = s00 > eps, b = s10 > eps, c = s01 > eps, d = s11 > eps;
        if (!a && !b && !c && !d)
            return 0f;

        float fill = a ? s00 : b ? s10 : c ? s01 : s11;
        if (!a) s00 = fill;
        if (!b) s10 = fill;
        if (!c) s01 = fill;
        if (!d) s11 = fill;

        float invTx = 1f - tx;
        float invTy = 1f - ty;
        return s00 * invTx * invTy + s10 * tx * invTy + s01 * invTx * ty + s11 * tx * ty;
    }

    /// <summary>
    /// Node actually drawn under this UV — parent coarse mesh while children
    /// are still generating, otherwise the finest ready leaf.
    /// </summary>
    public QuadNode? FindRenderableAtUv(float u, float v)
    {
        if (IsLeaf)
        {
            if (HasStandSurface)
                return this;
            if (Children != null && ChildrenHaveCoverage())
            {
                // Mirrors CollectRenderable: a deep-prefetched leaf drawn by its children.
                int cidx = (u < UCentre ? 0 : 1) + (v < VCentre ? 0 : 2);
                return Children[cidx]!.FindRenderableAtUv(u, v);
            }
            return Parent;
        }

        if (ChildrenHaveCoverage())
        {
            int idx = (u < UCentre ? 0 : 1) + (v < VCentre ? 0 : 2);
            return Children![idx]!.FindRenderableAtUv(u, v);
        }

        if (HasStandSurface)
            return this;

        if (Children != null)
        {
            int idx = (u < UCentre ? 0 : 1) + (v < VCentre ? 0 : 2);
            var child = Children[idx];
            if (child != null)
            {
                var found = child.FindRenderableAtUv(u, v);
                if (found != null)
                    return found;
            }
        }

        return HasStandSurface ? this : Parent;
    }

    bool HasStandSurface => StandRadiusGrid != null || GeneratedMesh != null;
}
