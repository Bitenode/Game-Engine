using System;
using System.Collections.Generic;
using Game_Engine.Core;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Manages the quadtree for one face of the cube-sphere planet.
/// Handles split/merge decisions and neighbor lookup for transition masks.
/// </summary>
public sealed class FaceQuadtree
{
    public int Face { get; }
    public QuadNode Root { get; }

    /// <summary>How far beyond split distance to start generating child meshes.</summary>
    public const float PrefetchDistanceScale = 1.4f;

    /// <summary>
    /// Play mode: do not commit a split under the player's feet. Keep this tight so
    /// nearby biome-merge cliffs can still refine.
    /// </summary>
    public const float PlaySplitLockDistance = 55f;

    /// <summary>
    /// Play mode: do not collapse a refined hill the player is still on. Farther
    /// leaves can merge; the parent shell is kept so that is not a hole.
    /// </summary>
    public const float PlayMergeLockDistance = 140f;

    public FaceQuadtree(int face)
    {
        Face = face;
        Root = new QuadNode(face, 0, 0f, 0f, 1f, 1f);
    }

    /// <summary>
    /// Distance divided by patch size of the most urgent patch that wanted to split in the last
    /// <see cref="Update"/> but found no leaf budget. <see cref="float.PositiveInfinity"/> when none was refused.
    /// </summary>
    public float BlockedSplitRatio { get; private set; } = float.PositiveInfinity;

    float _splitRatioLimit = float.PositiveInfinity;

    /// <summary>Leaves this face will have once every split being prefetched has committed.</summary>
    public int CountCommittedLeaves() => CountCommittedLeaves(Root);

    static int CountCommittedLeaves(QuadNode node)
    {
        // Prefetch children count already: they become the leaves as soon as their meshes land.
        if (node.Children == null) return 1;
        int count = 0;
        for (int i = 0; i < 4; i++)
            count += node.Children[i] is { } child ? CountCommittedLeaves(child) : 1;
        return count;
    }

    /// <param name="remainingSplitBudget">
    /// Leaves that may still be added. A split takes its three when its children are allocated, not when they
    /// are committed: committing first and paying later put the planet over budget, which cancelled every
    /// prefetch, which freed the budget again, and so on every frame.
    /// </param>
    /// <param name="splitRatioLimit">
    /// Only patches at least this urgent (<see cref="QuadNode.SplitUrgency"/>) may start a split. Finite right after a
    /// patch was merged to make room for a more urgent one.
    /// </param>
    public void Update(SN.Vector3 cameraPos, PlanetConfig config, float approachSpeed, ref int remainingSplitBudget,
        float splitRatioLimit = float.PositiveInfinity)
    {
        _splitRatioLimit = splitRatioLimit;
        BlockedSplitRatio = float.PositiveInfinity;
        UpdateRecursive(Root, cameraPos, config, approachSpeed, ref remainingSplitBudget);
    }

    /// <summary>Promote prefetch children to visible leaves when all four meshes are ready (no new splits/merges).</summary>
    public void CommitReadySplits(
        ref int remainingSplitBudget,
        SN.Vector3 cameraPos = default,
        float worldRadius = 0f)
    {
        CommitReadySplitsRecursive(Root, ref remainingSplitBudget, cameraPos, worldRadius);
    }

    void CommitReadySplitsRecursive(
        QuadNode node,
        ref int remainingSplitBudget,
        SN.Vector3 cameraPos,
        float worldRadius)
    {
        _ = cameraPos;
        _ = worldRadius;
        if (node.IsLeaf && node.HasPrefetchChildren)
        {
            // Finish a ready hill even underfoot. Parent shell stays in play, so
            // committing no longer drops the ground; holding it left the slope
            // half-built until the player walked onto the next chunk.
            node.TryCommitSplit();
        }

        if (!node.IsLeaf)
        {
            for (int i = 0; i < 4; i++)
                CommitReadySplitsRecursive(node.Children![i]!, ref remainingSplitBudget, cameraPos, worldRadius);
        }
    }

    void UpdateRecursive(QuadNode node, SN.Vector3 cameraPos, PlanetConfig config, float approachSpeed, ref int remainingSplitBudget)
        => UpdateRecursive(node, cameraPos, config, approachSpeed, ref remainingSplitBudget, viaPrefetch: false);

    void UpdateRecursive(QuadNode node, SN.Vector3 cameraPos, PlanetConfig config, float approachSpeed, ref int remainingSplitBudget, bool viaPrefetch)
    {
        float worldRadius = Math.Max(0.001f, config.EffectiveWorldRadius);
        float splitMult = Math.Max(0.05f, config.LodDistanceMultiplier * Math.Max(0.05f, config.SplitDistanceScale));
        float mergeMult = splitMult * Math.Max(1.01f, config.MergeDistanceScale);
        float speedBoost = 1f + Math.Clamp(approachSpeed / 80f, 0f, 1f) * 0.6f;
        float prefetchMult = splitMult * PrefetchDistanceScale * speedBoost;

        // Inside the crust, refine a wide neighborhood so cave walls exist before
        // you walk up to them (otherwise heightfield parents pop to transvoxel late).
        if (config.EnableCaves && config.CameraBelowCrust)
        {
            splitMult *= 2.3f;
            prefetchMult *= 2.0f;
            mergeMult = splitMult * Math.Max(1.15f, config.MergeDistanceScale);
        }

        // Children already allocated have their leaves reserved.
        bool allowSplit = node.HasPrefetchChildren
            || (remainingSplitBudget >= 3
                && (float.IsPositiveInfinity(_splitRatioLimit) || node.SplitUrgency(cameraPos, worldRadius) <= _splitRatioLimit));
        int minDepth = config.EditorCoverWholePlanet ? config.EditorMinLodDepth : 0;
        bool wantsSplit = node.IsLeaf && node.ShouldSplit(cameraPos, worldRadius, splitMult, config.MaxLodDepth, minDepth);
        bool shouldSplit = allowSplit && wantsSplit;
        if (wantsSplit && !allowSplit)
            BlockedSplitRatio = MathF.Min(BlockedSplitRatio, node.SplitUrgency(cameraPos, worldRadius));
        bool shouldPrefetch = allowSplit && node.ShouldPrefetch(cameraPos, worldRadius, prefetchMult, config.MaxLodDepth, minDepth);

        // Keep an in-progress hill. Cancelling it because the leaf budget is full
        // (or the player is standing on the parent) is what stalled the slope
        // until they walked to the edge.
        bool keepPrefetch = SceneService.PlayMode
            && node.HasPrefetchChildren
            && node.CameraPriorityDistance(cameraPos, worldRadius) <= PlayMergeLockDistance;

        if (node.IsLeaf)
        {
            // A node reached through an uncommitted ancestor only grows children it
            // will certainly split into (split distance, not the speculative prefetch
            // ring), otherwise the whole ring at every level is built before the
            // column under the player can commit.
            // Only the patch the camera is on (or touching) descends early; its three
            // siblings just need their own shells. Letting every child within split
            // distance descend allocated 4^depth patches before the first commit.
            bool nearColumn = SceneService.PlayMode
                && node.CameraPriorityDistance(cameraPos, worldRadius) < node.WorldSize(worldRadius) * 0.75f;
            bool growChildren = viaPrefetch ? (shouldSplit && nearColumn) : (shouldPrefetch || shouldSplit || keepPrefetch);
            if (growChildren)
            {
                if (node.Children == null)
                {
                    node.EnsurePrefetchChildren();
                    remainingSplitBudget -= 3;
                }
            }
            else if (node.HasPrefetchChildren && node.ShouldMerge(cameraPos, worldRadius, mergeMult, minDepth))
            {
                remainingSplitBudget += CountCommittedLeaves(node) - 1;
                node.CancelPrefetch();
            }

            // Play: refine the whole column under the camera at once. Waiting for each
            // level's four shells before even allocating the next made a spawn take one
            // build round per LOD level (~5 s standing 40 m above the real ground).
            // Prefetch children get their own prefetch children while this node stays
            // the drawn leaf; commits run bottom-up so coverage is in place first.
            if (shouldSplit && nearColumn && node.HasPrefetchChildren && node.LodLevel + 1 < config.MaxLodDepth)
            {
                Span<int> order = stackalloc int[4];
                NearestFirst(node, cameraPos, worldRadius, order);
                for (int i = 0; i < 4; i++)
                {
                    var child = node.Children![order[i]];
                    if (child != null)
                        UpdateRecursive(child, cameraPos, config, approachSpeed, ref remainingSplitBudget, viaPrefetch: true);
                }
            }

            // TryCommitSplit checks readiness itself (meshes, or coverage in play).
            if (node.HasPrefetchChildren)
                node.TryCommitSplit();
        }
        else if (node.ShouldMerge(cameraPos, worldRadius, mergeMult, minDepth))
        {
            bool allChildrenLeaves = true;
            for (int i = 0; i < 4; i++)
            {
                if (node.Children![i] != null && !node.Children[i]!.IsLeaf)
                {
                    allChildrenLeaves = false;
                    break;
                }
            }
            // Wide merge lock: collapsing nearby refined cliffs unloaded whole faces.
            bool mergeTouchesPlayer = SceneService.PlayMode
                && node.CameraPriorityDistance(cameraPos, worldRadius) <= PlayMergeLockDistance;
            if (allChildrenLeaves && !mergeTouchesPlayer)
            {
                remainingSplitBudget += CountCommittedLeaves(node) - 1;
                node.Merge();
            }
        }

        if (!node.IsLeaf)
        {
            // The budget goes to the patches nearest the camera first. In tree order, far patches
            // could use it up and leave the ground under the player several levels too coarse.
            Span<int> order = stackalloc int[4];
            NearestFirst(node, cameraPos, worldRadius, order);
            for (int i = 0; i < 4; i++)
                UpdateRecursive(node.Children![order[i]]!, cameraPos, config, approachSpeed, ref remainingSplitBudget, viaPrefetch);
        }
    }

    static void NearestFirst(QuadNode node, SN.Vector3 cameraPos, float worldRadius, Span<int> order)
    {
        Span<float> dist = stackalloc float[4];
        for (int i = 0; i < 4; i++)
        {
            float d = node.Children![i]?.CameraPriorityDistance(cameraPos, worldRadius) ?? float.MaxValue;
            int at = i;
            while (at > 0 && dist[at - 1] > d)
            {
                dist[at] = dist[at - 1];
                order[at] = order[at - 1];
                at--;
            }
            dist[at] = d;
            order[at] = i;
        }
    }

    public List<QuadNode> GetLeafNodes()
    {
        var leaves = new List<QuadNode>();
        Root.CollectLeaves(leaves);
        return leaves;
    }

    public void CollectPrefetchNodes(List<QuadNode> nodes)
    {
        Root.CollectPrefetchChildren(nodes);
    }

    public void CollectRenderableNodes(
        List<QuadNode> nodes,
        SN.Vector3 playCamLocal = default,
        float worldRadius = 0f,
        float playLockDist = 0f)
    {
        Root.CollectRenderable(nodes, playCamLocal, worldRadius, playLockDist);
    }

    /// <summary>
    /// Find the leaf neighbor of a node. Direction: 0=-U, 1=+U, 2=-V, 3=+V.
    /// UV probes that leave this cube face wrap onto the adjacent face.
    /// </summary>
    public QuadNode? FindNeighbor(QuadNode node, int direction, FaceQuadtree[]? allFaces = null)
    {
        float epsilon = (node.U1 - node.U0) * 0.01f;
        float probeU, probeV;

        switch (direction)
        {
            case 0: probeU = node.U0 - epsilon; probeV = node.VCentre; break;
            case 1: probeU = node.U1 + epsilon; probeV = node.VCentre; break;
            case 2: probeU = node.UCentre; probeV = node.V0 - epsilon; break;
            case 3: probeU = node.UCentre; probeV = node.V1 + epsilon; break;
            default: return null;
        }

        if (probeU >= 0f && probeU <= 1f && probeV >= 0f && probeV <= 1f)
            return FindLeafAt(Root, probeU, probeV);

        var (nf, nu, nv) = CubeSphereMath.WrapFaceUV(node.Face, probeU, probeV);
        if (allFaces == null || nf < 0 || nf >= allFaces.Length)
            return null;
        return allFaces[nf].FindLeafAtUv(Math.Clamp(nu, 0f, 1f), Math.Clamp(nv, 0f, 1f));
    }

    public QuadNode? FindLeafAtUv(float u, float v)
        => FindLeafAt(Root, u, v);

    static QuadNode? FindLeafAt(QuadNode node, float u, float v)
    {
        if (node.IsLeaf) return node;

        float uMid = node.UCentre;
        float vMid = node.VCentre;

        int idx = (u < uMid ? 0 : 1) + (v < vMid ? 0 : 2);
        return FindLeafAt(node.Children![idx]!, u, v);
    }

    public void UpdateTransitionMasks(FaceQuadtree[]? allFaces = null)
    {
        var leaves = GetLeafNodes();
        foreach (var leaf in leaves)
        {
            byte mask = 0;
            int strides = 0;
            for (int dir = 0; dir < 4; dir++)
            {
                var neighbor = FindNeighbor(leaf, dir, allFaces);
                if (neighbor == null || neighbor.LodLevel >= leaf.LodLevel)
                    continue;
                mask |= (byte)(1 << dir);
                int delta = Math.Clamp(leaf.LodLevel - neighbor.LodLevel, 1, 5);
                strides |= (1 << delta) << (dir * 8);
            }
            if (leaf.TransitionMask != mask || leaf.TransitionStride != strides)
            {
                leaf.TransitionMask = mask;
                leaf.TransitionStride = strides;
                // Play mode: record the new stitch mask for the next natural rebuild only.
                // Forcing a live remesh while standing still was collapsing slopes/peaks under the player.
                if (!SceneService.PlayMode)
                    leaf.NeedsMeshRebuild = true;
            }
        }
    }

    /// <summary>Keep neighboring leaves within one LOD so T-junctions stay stitchable.</summary>
    public void ConstrainNeighborLod(FaceQuadtree[]? allFaces, ref int remainingSplitBudget)
    {
        if (remainingSplitBudget < 3) return;

        var leaves = GetLeafNodes();
        for (int i = 0; i < leaves.Count; i++)
        {
            var leaf = leaves[i];
            for (int dir = 0; dir < 4; dir++)
            {
                var neighbor = FindNeighbor(leaf, dir, allFaces);
                if (neighbor == null) continue;
                if (leaf.LodLevel <= neighbor.LodLevel + 1) continue;
                if (neighbor.Children == null)
                {
                    if (remainingSplitBudget < 3) return;
                    neighbor.EnsurePrefetchChildren();
                    remainingSplitBudget -= 3;
                }
                if (neighbor.Children != null)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        var child = neighbor.Children[c];
                        if (child != null && child.GeneratedMesh == null)
                            child.NeedsMeshRebuild = true;
                    }
                    // Play mode: only prepare children here. Committing under the player
                    // is what split coastal hills into water; Update owns the lock check.
                    if (SceneService.PlayMode
                        && neighbor.GeneratedMesh != null
                        && !neighbor.NeedsMeshRebuild)
                        continue;
                    neighbor.TryCommitSplit();
                }
            }
        }
    }
}
