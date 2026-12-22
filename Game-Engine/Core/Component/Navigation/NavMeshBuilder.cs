#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    // ════════════════════════════════════════════════════════════════
    //  NavMeshData — immutable baked result (swapped atomically)
    // ════════════════════════════════════════════════════════════════

    internal sealed class NavMeshData
    {
        public SN.Vector3[] Vertices = Array.Empty<SN.Vector3>();
        public int[] Triangles = Array.Empty<int>();
        public SN.Vector3[] Centroids = Array.Empty<SN.Vector3>();

        // CSR adjacency: neighbours of triangle t are LinkTri[LinkStart[t] .. LinkStart[t + 1]),
        // crossing the portal segment LinkA[i]..LinkB[i].
        public int[] LinkStart = new int[1];
        public int[] LinkTri = Array.Empty<int>();
        public SN.Vector3[] LinkA = Array.Empty<SN.Vector3>();
        public SN.Vector3[] LinkB = Array.Empty<SN.Vector3>();

        public NavMeshGrid Grid = NavMeshGrid.Build(Array.Empty<SN.Vector4>(), 1f);

        public float AgentHeight;
        public float AgentRadius;
        public int LeafTriangles;
        public int ClearanceRejected;
        public int ErodedLeaves;
        public bool ErosionSkipped;

        public int TriangleCount => Centroids.Length;
    }

    // ════════════════════════════════════════════════════════════════
    //  NavMeshGrid — uniform XZ bucket grid (CSR layout)
    // ════════════════════════════════════════════════════════════════

    internal sealed class NavMeshGrid
    {
        const int MaxDim = 512;

        public readonly float MinX, MinZ, CellSize;
        public readonly int Width, Depth;
        readonly int[] _cellStart;
        readonly int[] _items;

        NavMeshGrid(float minX, float minZ, float cell, int w, int d, int[] cellStart, int[] items)
        {
            MinX = minX; MinZ = minZ; CellSize = cell; Width = w; Depth = d;
            _cellStart = cellStart; _items = items;
        }

        /// <summary>Build from per-item XZ bounds packed as (minX, minZ, maxX, maxZ).</summary>
        public static NavMeshGrid Build(SN.Vector4[] bounds, float cellSize)
        {
            float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
            for (int i = 0; i < bounds.Length; i++)
            {
                var b = bounds[i];
                if (b.X < minX) minX = b.X;
                if (b.Y < minZ) minZ = b.Y;
                if (b.Z > maxX) maxX = b.Z;
                if (b.W > maxZ) maxZ = b.W;
            }
            if (bounds.Length == 0) { minX = minZ = maxX = maxZ = 0f; }

            float spanX = maxX - minX, spanZ = maxZ - minZ;
            float cell = MathF.Max(cellSize, 1e-3f);
            cell = MathF.Max(cell, MathF.Max(spanX, spanZ) / MaxDim);
            int w = Math.Clamp((int)(spanX / cell) + 1, 1, MaxDim + 1);
            int d = Math.Clamp((int)(spanZ / cell) + 1, 1, MaxDim + 1);

            var start = new int[w * d + 1];
            var tmp = new NavMeshGrid(minX, minZ, cell, w, d, start, Array.Empty<int>());
            for (int i = 0; i < bounds.Length; i++)
            {
                var b = bounds[i];
                tmp.CellRange(b.X, b.Y, b.Z, b.W, out int x0, out int z0, out int x1, out int z1);
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                        start[z * w + x + 1]++;
            }
            for (int i = 1; i < start.Length; i++) start[i] += start[i - 1];

            var items = new int[start[^1]];
            var fill = new int[w * d];
            Array.Copy(start, fill, fill.Length);
            for (int i = 0; i < bounds.Length; i++)
            {
                var b = bounds[i];
                tmp.CellRange(b.X, b.Y, b.Z, b.W, out int x0, out int z0, out int x1, out int z1);
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                        items[fill[z * w + x]++] = i;
            }
            return new NavMeshGrid(minX, minZ, cell, w, d, start, items);
        }

        public void CellOf(float x, float z, out int cx, out int cz)
        {
            float fx = (x - MinX) / CellSize, fz = (z - MinZ) / CellSize;
            cx = fx <= 0f ? 0 : fx >= Width - 1 ? Width - 1 : (int)fx;
            cz = fz <= 0f ? 0 : fz >= Depth - 1 ? Depth - 1 : (int)fz;
        }

        public void CellRange(float minX, float minZ, float maxX, float maxZ,
            out int x0, out int z0, out int x1, out int z1)
        {
            CellOf(minX, minZ, out x0, out z0);
            CellOf(maxX, maxZ, out x1, out z1);
        }

        public bool ContainsXZ(float x, float z)
            => x >= MinX && z >= MinZ && x <= MinX + Width * CellSize && z <= MinZ + Depth * CellSize;

        public ReadOnlySpan<int> Items(int cx, int cz)
        {
            int c = cz * Width + cx;
            return new ReadOnlySpan<int>(_items, _cellStart[c], _cellStart[c + 1] - _cellStart[c]);
        }
    }

    // ════════════════════════════════════════════════════════════════
    //  Bake input — gathered on the main thread (scene + physics)
    // ════════════════════════════════════════════════════════════════

    internal sealed class NavMeshBakeInput
    {
        public float AgentHeight, AgentRadius, MaxSlope, WeldEpsilon;

        /// <summary>Walkable source triangles, 3 positions each.</summary>
        public readonly List<SN.Vector3> RawTriangles = new();
        /// <summary>Subdivision depth per source triangle (4^depth leaves).</summary>
        public readonly List<int> RawDepth = new();
        /// <summary>Leaf triangles in depth-first order per source triangle, 3 positions each.</summary>
        public readonly List<SN.Vector3> Leaves = new();
        /// <summary>Leaf passed the ceiling-clearance probe.</summary>
        public readonly List<bool> LeafClear = new();
        /// <summary>Edges of steep (non-walkable) source triangles, 2 positions each; used for wall erosion.</summary>
        public readonly List<SN.Vector3> BlockerSegments = new();

        public int ClearanceRejected;
        public int RawTriangleCount => RawDepth.Count;
    }

    // ════════════════════════════════════════════════════════════════
    //  NavMeshBuilder — gather (main thread) + process (any thread)
    // ════════════════════════════════════════════════════════════════

    internal static class NavMeshBuilder
    {
        /// <summary>Upper bound on clearance/erosion leaf triangles per bake (raises the leaf size when exceeded).</summary>
        internal const int MaxLeaves = 1 << 18;
        const int MaxDepth = 9;
        const float MinLeafSize = 0.1f;
        const float ClearanceStartOffset = 0.1f;
        const float MaxMergedEdge = 2f;

        static int _adjacencyBuilds;

        /// <summary>Number of adjacency builds performed (bake-time only; queries never rebuild).</summary>
        internal static int AdjacencyBuildCount => Volatile.Read(ref _adjacencyBuilds);

        // ─────────────────────────────────────────────────────────
        //  Gather (main thread: touches scene graph and physics)
        // ─────────────────────────────────────────────────────────

        internal static NavMeshBakeInput Gather(float agentHeight, float agentRadius, float maxSlope)
        {
            var input = new NavMeshBakeInput
            {
                AgentHeight = MathF.Max(0f, agentHeight),
                AgentRadius = MathF.Max(0f, agentRadius),
                MaxSlope = maxSlope,
                WeldEpsilon = NavMesh.WeldEpsilon,
            };

            var sources = new List<GameObject?>();
            foreach (var root in SceneService.Root)
                CollectGeometry(root, SN.Matrix4x4.Identity, input, sources);

            int rawCount = input.RawTriangleCount;
            if (rawCount == 0) return input;

            var longest = new float[rawCount];
            for (int t = 0; t < rawCount; t++)
            {
                var a = input.RawTriangles[t * 3];
                var b = input.RawTriangles[t * 3 + 1];
                var c = input.RawTriangles[t * 3 + 2];
                longest[t] = MathF.Max(SN.Vector3.Distance(a, b), MathF.Max(SN.Vector3.Distance(b, c), SN.Vector3.Distance(c, a)));
            }

            float leaf = input.AgentRadius > 0f ? MathF.Max(input.AgentRadius * 0.5f, MinLeafSize) : 1f;
            for (int guard = 0; guard < 64; guard++)
            {
                long total = 0;
                for (int t = 0; t < rawCount && total <= MaxLeaves; t++)
                    total += 1L << (2 * DepthFor(longest[t], leaf));
                if (total <= MaxLeaves) break;
                leaf *= 1.5f;
            }

            var probe = new ClearanceProbe(input.AgentHeight);
            for (int t = 0; t < rawCount; t++)
            {
                int depth = DepthFor(longest[t], leaf);
                input.RawDepth[t] = depth;
                int first = input.Leaves.Count;
                Subdivide(input.RawTriangles[t * 3], input.RawTriangles[t * 3 + 1], input.RawTriangles[t * 3 + 2], depth, input.Leaves);
                var src = sources[t];
                for (int i = first; i < input.Leaves.Count; i += 3)
                {
                    var centroid = (input.Leaves[i] + input.Leaves[i + 1] + input.Leaves[i + 2]) / 3f;
                    bool clear = probe.IsClear(centroid, src);
                    if (!clear) input.ClearanceRejected++;
                    input.LeafClear.Add(clear);
                }
            }
            return input;
        }

        static int DepthFor(float longest, float leaf)
        {
            if (longest <= leaf) return 0;
            return Math.Clamp((int)MathF.Ceiling(MathF.Log2(longest / leaf)), 0, MaxDepth);
        }

        /// <summary>Midpoint subdivision; leaves are emitted depth-first so every subtree is a contiguous range.</summary>
        static void Subdivide(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, int depth, List<SN.Vector3> output)
        {
            if (depth == 0)
            {
                output.Add(a); output.Add(b); output.Add(c);
                return;
            }
            var ab = (a + b) * 0.5f;
            var bc = (b + c) * 0.5f;
            var ca = (c + a) * 0.5f;
            Subdivide(a, ab, ca, depth - 1, output);
            Subdivide(ab, b, bc, depth - 1, output);
            Subdivide(ca, bc, c, depth - 1, output);
            Subdivide(ab, bc, ca, depth - 1, output);
        }

        static void CollectGeometry(GameObject go, SN.Matrix4x4 parentWorld, NavMeshBakeInput input, List<GameObject?> sources)
        {
            var world = TransformUtil.WorldFromTransform(go.Transform) * parentWorld;
            bool is2D = false;
            bool planet = false;
            MeshFilter? meshFilter = null;
            MeshCollider? meshCollider = null;

            foreach (var b in go.Behaviors)
            {
                // Agents and carving obstacles move; they never contribute baked geometry.
                if (b is NavMeshAgent || b is NavMeshObstacle) return;
            }

            foreach (var b in go.Behaviors)
            {
                if (b is SpriteRenderer || b is Tilemap) is2D = true;
                if (b is PlanetTerrain) planet = true;
                if (b is MeshFilter mf) meshFilter = mf;
                if (b is MeshCollider mc) meshCollider = mc;
                if (b is Terrain terrain && terrain.Enabled && terrain.Heights != null)
                    CollectTerrainGeometry(terrain, world, input, sources, go);
            }

            if (planet)
            {
                Log.Info("[NavMesh] Skipping PlanetTerrain whole-planet bake. Add local Terrain or MeshCollider walkables for planet scenes.");
            }
            else if (!is2D)
            {
                bool collected = false;
                if (meshCollider != null && meshCollider.Enabled)
                {
                    if (meshCollider.Mesh != null)
                    {
                        CollectMeshGeometry(meshCollider.Mesh, world, input, sources, go);
                        collected = true;
                    }
                    else if (meshFilter?.Mesh != null && meshFilter.Enabled)
                    {
                        CollectMeshGeometry(meshFilter.Mesh, world, input, sources, go);
                        collected = true;
                    }
                }
                if (!collected && meshFilter != null && meshFilter.Enabled && meshFilter.Mesh != null)
                    CollectMeshGeometry(meshFilter.Mesh, world, input, sources, go);
            }

            foreach (var child in go.Children)
                CollectGeometry(child, world, input, sources);
        }

        static void CollectMeshGeometry(Mesh mesh, SN.Matrix4x4 world, NavMeshBakeInput input, List<GameObject?> sources, GameObject src)
        {
            if (mesh.Vertices == null || mesh.TriIndices == null) return;

            var verts = new SN.Vector3[mesh.Vertices.Length];
            for (int i = 0; i < verts.Length; i++)
                verts[i] = SN.Vector3.Transform(mesh.Vertices[i], world);

            float minEdge = MathF.Max(0.01f, input.AgentRadius * 0.35f);
            var tri = mesh.TriIndices;
            for (int i = 0; i + 2 < tri.Length; i += 3)
            {
                if ((uint)tri[i] >= (uint)verts.Length || (uint)tri[i + 1] >= (uint)verts.Length || (uint)tri[i + 2] >= (uint)verts.Length)
                    continue;
                var v0 = verts[tri[i]];
                var v1 = verts[tri[i + 1]];
                var v2 = verts[tri[i + 2]];

                if (!TrySlope(v0, v1, v2, out float slope)) continue;
                if (slope > input.MaxSlope)
                {
                    AddBlocker(input, v0, v1, v2);
                    continue;
                }
                float longest = MathF.Max(SN.Vector3.Distance(v0, v1), MathF.Max(SN.Vector3.Distance(v1, v2), SN.Vector3.Distance(v2, v0)));
                if (longest < minEdge) continue;
                AddRaw(input, sources, v0, v1, v2, src);
            }
        }

        static void CollectTerrainGeometry(Terrain terrain, SN.Matrix4x4 world, NavMeshBakeInput input, List<GameObject?> sources, GameObject src)
        {
            int rx = terrain.ResX, rz = terrain.ResZ;
            float sx = terrain.SizeX, sz = terrain.SizeZ, hs = terrain.HeightScale;
            // Terrain mesh is centered: X in [-SizeX/2, +SizeX/2], Z in [-SizeZ/2, +SizeZ/2]
            float hx = sx * 0.5f, hz = sz * 0.5f;
            if (rx <= 0 || rz <= 0 || terrain.Heights!.Length < rx * rz) return;

            var verts = new SN.Vector3[rx * rz];
            for (int z = 0; z < rz; z++)
            {
                float tz = (rz == 1) ? 0f : (float)z / (rz - 1);
                for (int x = 0; x < rx; x++)
                {
                    float tx = (rx == 1) ? 0f : (float)x / (rx - 1);
                    float py = terrain.Heights![z * rx + x] * hs;
                    verts[z * rx + x] = SN.Vector3.Transform(new SN.Vector3(-hx + tx * sx, py, -hz + tz * sz), world);
                }
            }

            for (int z = 0; z < rz - 1; z++)
            {
                for (int x = 0; x < rx - 1; x++)
                {
                    int a = z * rx + x;
                    int b = a + 1;
                    int c = a + rx;
                    int d = c + 1;
                    AddTerrainTri(input, sources, verts[a], verts[c], verts[b], src);
                    AddTerrainTri(input, sources, verts[b], verts[c], verts[d], src);
                }
            }
        }

        static void AddTerrainTri(NavMeshBakeInput input, List<GameObject?> sources, SN.Vector3 v0, SN.Vector3 v1, SN.Vector3 v2, GameObject src)
        {
            if (!TrySlope(v0, v1, v2, out float slope)) return;
            if (slope <= input.MaxSlope) AddRaw(input, sources, v0, v1, v2, src);
            else AddBlocker(input, v0, v1, v2);
        }

        static bool TrySlope(SN.Vector3 v0, SN.Vector3 v1, SN.Vector3 v2, out float slopeDeg)
        {
            slopeDeg = 90f;
            var normal = SN.Vector3.Cross(v1 - v0, v2 - v0);
            if (normal.LengthSquared() < 0.0001f) return false;
            normal = SN.Vector3.Normalize(normal);
            slopeDeg = MathF.Acos(Math.Clamp(MathF.Abs(SN.Vector3.Dot(normal, SN.Vector3.UnitY)), 0f, 1f)) * (180f / MathF.PI);
            return true;
        }

        static void AddRaw(NavMeshBakeInput input, List<GameObject?> sources, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, GameObject src)
        {
            input.RawTriangles.Add(a);
            input.RawTriangles.Add(b);
            input.RawTriangles.Add(c);
            input.RawDepth.Add(0);
            sources.Add(src);
        }

        static void AddBlocker(NavMeshBakeInput input, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            input.BlockerSegments.Add(a); input.BlockerSegments.Add(b);
            input.BlockerSegments.Add(b); input.BlockerSegments.Add(c);
            input.BlockerSegments.Add(c); input.BlockerSegments.Add(a);
        }

        /// <summary>
        /// Ceiling clearance over the vertical column [surface, surface + agent height]. Box-like colliders block
        /// when their world AABB overlaps the column (a physics raycast starting inside a box only reports the far
        /// face); mesh and capsule colliders are tested with upward physics raycasts. Colliders on moving actors
        /// (agents, obstacles, non-kinematic rigidbodies, character controllers) are ignored, as are the source
        /// object's own non-mesh colliders (a floor's box collider usually encloses or touches its surface).
        /// </summary>
        sealed class ClearanceProbe
        {
            readonly float _height;
            readonly HashSet<Collider> _ignored = new();
            readonly List<Collider> _overlap = new();
            readonly bool _any;
            readonly SN.Vector3 _min, _max;

            public ClearanceProbe(float height)
            {
                _height = height;
                _min = new SN.Vector3(float.MaxValue);
                _max = new SN.Vector3(float.MinValue);
                if (height <= 0f) return;

                foreach (var c in CollisionWorld.All)
                {
                    if (c == null || !c.IsActiveAndEnabled || c.IsTrigger || c is PlanetCollider) continue;
                    if (IsMovingActor(c.gameObject)) { _ignored.Add(c); continue; }
                    var aabb = c.GetWorldAABB();
                    _min = SN.Vector3.Min(_min, aabb.Min);
                    _max = SN.Vector3.Max(_max, aabb.Max);
                    _any = true;
                }
            }

            static bool IsMovingActor(GameObject? go)
            {
                if (go == null) return false;
                foreach (var b in go.Behaviors)
                {
                    if (b is NavMeshAgent || b is NavMeshObstacle || b is CharacterController) return true;
                    if (b is Rigidbody rb && !rb.IsKinematic) return true;
                }
                return false;
            }

            public bool IsClear(SN.Vector3 p, GameObject? src)
            {
                if (!_any) return true;
                float offset = MathF.Min(ClearanceStartOffset, _height * 0.5f);
                var origin = p + SN.Vector3.UnitY * offset;
                float remaining = _height - offset;
                if (origin.X < _min.X || origin.X > _max.X || origin.Z < _min.Z || origin.Z > _max.Z
                    || origin.Y > _max.Y || origin.Y + remaining < _min.Y)
                    return true;

                _overlap.Clear();
                var pad = new SN.Vector3(0.01f, 0f, 0.01f);
                CollisionWorld.QueryAABB(origin - pad, origin + pad + SN.Vector3.UnitY * remaining, _overlap);
                bool needRay = false;
                foreach (var c in _overlap)
                {
                    if (Skip(c, src)) continue;
                    if (NeedsRay(c)) { needRay = true; continue; }
                    return false;
                }
                if (!needRay) return true;

                for (int iter = 0; iter < 8 && remaining > 0f; iter++)
                {
                    if (!CollisionWorld.Raycast(origin, SN.Vector3.UnitY, remaining, out var hit))
                        return true;
                    var col = hit.Collider;
                    if (col != null && !Skip(col, src) && NeedsRay(col)) return false;
                    float advance = MathF.Max(hit.Distance, 0f) + 0.01f;
                    origin.Y += advance;
                    remaining -= advance;
                }
                return true;
            }

            static bool NeedsRay(Collider c) => c is MeshCollider || c is CapsuleCollider;

            bool Skip(Collider? c, GameObject? src)
                => c == null
                   || c.IsTrigger
                   || _ignored.Contains(c)
                   || (src != null && ReferenceEquals(c.gameObject, src) && c is not MeshCollider);
        }

        // ─────────────────────────────────────────────────────────
        //  Process (worker-safe: pure data, no scene/physics access)
        // ─────────────────────────────────────────────────────────

        internal static NavMeshData Build(NavMeshBakeInput input, CancellationToken ct = default)
        {
            float eps = MathF.Max(input.WeldEpsilon, 1e-5f);
            int leafCount = input.LeafClear.Count;
            var keep = new bool[leafCount];
            for (int i = 0; i < leafCount; i++) keep[i] = input.LeafClear[i];

            int eroded = 0;
            bool erosionSkipped = false;
            if (input.AgentRadius > 0f)
            {
                eroded = ErodeLeaves(input, keep, eps, ct, out erosionSkipped);
                if (erosionSkipped)
                    for (int i = 0; i < leafCount; i++) keep[i] = input.LeafClear[i];
            }
            ct.ThrowIfCancellationRequested();

            // Coalesce fully-kept subtrees back into their parent triangle, up to a size that keeps
            // obstacle carving (which blocks whole triangles) reasonably fine-grained.
            var merged = new List<SN.Vector3>();
            float maxMergedEdge = MathF.Max(MaxMergedEdge, input.AgentRadius * 4f);
            int leafBase = 0;
            for (int t = 0; t < input.RawTriangleCount; t++)
            {
                int depth = input.RawDepth[t];
                Merge(input.RawTriangles[t * 3], input.RawTriangles[t * 3 + 1], input.RawTriangles[t * 3 + 2],
                    depth, keep, leafBase, maxMergedEdge, merged);
                leafBase += 1 << (2 * depth);
            }
            ct.ThrowIfCancellationRequested();

            var verts = new List<SN.Vector3>();
            var tris = new List<int>();
            Weld(merged, eps, verts, tris);
            ct.ThrowIfCancellationRequested();

            var pairs = new List<Portal>();
            BuildAdjacency(verts, tris, eps, pairs, null, ct);

            var data = new NavMeshData
            {
                Vertices = verts.ToArray(),
                Triangles = tris.ToArray(),
                AgentHeight = input.AgentHeight,
                AgentRadius = input.AgentRadius,
                LeafTriangles = leafCount,
                ClearanceRejected = input.ClearanceRejected,
                ErodedLeaves = eroded,
                ErosionSkipped = erosionSkipped,
            };
            FinishData(data, pairs);
            return data;
        }

        /// <summary>
        /// Approximate agent-radius erosion: a leaf is dropped when its centroid lies within the radius of a
        /// boundary edge of the clear leaf mesh or of a steep source triangle edge.
        /// </summary>
        static int ErodeLeaves(NavMeshBakeInput input, bool[] keep, float eps, CancellationToken ct, out bool skipped)
        {
            skipped = false;
            float r = input.AgentRadius;
            int leafCount = keep.Length;

            var soup = new List<SN.Vector3>(leafCount * 3);
            var soupLeaf = new List<int>(leafCount);
            for (int i = 0; i < leafCount; i++)
            {
                if (!keep[i]) continue;
                soup.Add(input.Leaves[i * 3]); soup.Add(input.Leaves[i * 3 + 1]); soup.Add(input.Leaves[i * 3 + 2]);
                soupLeaf.Add(i);
            }
            if (soupLeaf.Count == 0) return 0;

            var verts = new List<SN.Vector3>();
            var tris = new List<int>();
            var triLeaf = new List<int>();
            Weld(soup, eps, verts, tris, soupLeaf, triLeaf);
            ct.ThrowIfCancellationRequested();

            var segments = new List<SN.Vector3>();
            BuildAdjacency(verts, tris, eps, null, segments, ct);
            segments.AddRange(input.BlockerSegments);
            if (segments.Count == 0) return 0;

            int segCount = segments.Count / 2;
            var bounds = new SN.Vector4[segCount];
            for (int s = 0; s < segCount; s++)
            {
                var a = segments[s * 2]; var b = segments[s * 2 + 1];
                bounds[s] = new SN.Vector4(MathF.Min(a.X, b.X), MathF.Min(a.Z, b.Z), MathF.Max(a.X, b.X), MathF.Max(a.Z, b.Z));
            }
            var grid = NavMeshGrid.Build(bounds, MathF.Max(r * 2f, 0.25f));
            var stamp = new int[segCount];
            float r2 = r * r;
            int eroded = 0;
            int keptAfter = 0;
            var drop = new bool[leafCount];

            int triCount = tris.Count / 3;
            for (int t = 0; t < triCount; t++)
            {
                if ((t & 4095) == 0) ct.ThrowIfCancellationRequested();
                var c = (verts[tris[t * 3]] + verts[tris[t * 3 + 1]] + verts[tris[t * 3 + 2]]) / 3f;
                grid.CellRange(c.X - r, c.Z - r, c.X + r, c.Z + r, out int x0, out int z0, out int x1, out int z1);
                bool near = false;
                for (int z = z0; z <= z1 && !near; z++)
                    for (int x = x0; x <= x1 && !near; x++)
                        foreach (int s in grid.Items(x, z))
                        {
                            if (stamp[s] == t + 1) continue;
                            stamp[s] = t + 1;
                            if (DistSqPointSegment(c, segments[s * 2], segments[s * 2 + 1]) < r2) { near = true; break; }
                        }
                if (near) { drop[triLeaf[t]] = true; eroded++; }
                else keptAfter++;
            }

            if (keptAfter == 0)
            {
                skipped = true;
                return 0;
            }
            for (int i = 0; i < leafCount; i++)
                if (drop[i]) keep[i] = false;
            return eroded;
        }

        static void Merge(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, int depth, bool[] keep, int leafStart,
            float maxEdge, List<SN.Vector3> output)
        {
            int count = 1 << (2 * depth);
            bool all = true, none = true;
            for (int i = 0; i < count; i++)
            {
                if (keep[leafStart + i]) none = false;
                else all = false;
            }
            if (none) return;
            if (all && (depth == 0 || LongestEdge(a, b, c) <= maxEdge))
            {
                output.Add(a); output.Add(b); output.Add(c);
                return;
            }
            var ab = (a + b) * 0.5f;
            var bc = (b + c) * 0.5f;
            var ca = (c + a) * 0.5f;
            int q = count / 4;
            Merge(a, ab, ca, depth - 1, keep, leafStart, maxEdge, output);
            Merge(ab, b, bc, depth - 1, keep, leafStart + q, maxEdge, output);
            Merge(ca, bc, c, depth - 1, keep, leafStart + 2 * q, maxEdge, output);
            Merge(ab, bc, ca, depth - 1, keep, leafStart + 3 * q, maxEdge, output);
        }

        static float LongestEdge(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
            => MathF.Max(SN.Vector3.Distance(a, b), MathF.Max(SN.Vector3.Distance(b, c), SN.Vector3.Distance(c, a)));

        static void FinishData(NavMeshData data, List<Portal> pairs)
        {
            int triCount = data.Triangles.Length / 3;
            var verts = data.Vertices;
            var tris = data.Triangles;

            var centroids = new SN.Vector3[triCount];
            var bounds = new SN.Vector4[triCount];
            float extentSum = 0f;
            for (int t = 0; t < triCount; t++)
            {
                var a = verts[tris[t * 3]]; var b = verts[tris[t * 3 + 1]]; var c = verts[tris[t * 3 + 2]];
                centroids[t] = (a + b + c) / 3f;
                float minX = MathF.Min(a.X, MathF.Min(b.X, c.X)), maxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                float minZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z)), maxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
                bounds[t] = new SN.Vector4(minX, minZ, maxX, maxZ);
                extentSum += MathF.Max(maxX - minX, maxZ - minZ);
            }

            var start = new int[triCount + 1];
            foreach (var p in pairs) { start[p.A + 1]++; start[p.B + 1]++; }
            for (int i = 1; i < start.Length; i++) start[i] += start[i - 1];
            int linkCount = start[^1];
            var linkTri = new int[linkCount];
            var linkA = new SN.Vector3[linkCount];
            var linkB = new SN.Vector3[linkCount];
            var fill = new int[triCount];
            Array.Copy(start, fill, triCount);
            foreach (var p in pairs)
            {
                int i = fill[p.A]++;
                linkTri[i] = p.B; linkA[i] = p.P0; linkB[i] = p.P1;
                int j = fill[p.B]++;
                linkTri[j] = p.A; linkA[j] = p.P0; linkB[j] = p.P1;
            }

            data.Centroids = centroids;
            data.LinkStart = start;
            data.LinkTri = linkTri;
            data.LinkA = linkA;
            data.LinkB = linkB;
            data.Grid = NavMeshGrid.Build(bounds, triCount > 0 ? MathF.Max(extentSum / triCount, 0.05f) : 1f);
        }

        // ─────────────────────────────────────────────────────────
        //  Welding (spatial hash)
        // ─────────────────────────────────────────────────────────

        internal static void Weld(List<SN.Vector3> soup, float eps, List<SN.Vector3> verts, List<int> tris,
            List<int>? soupTag = null, List<int>? triTag = null)
        {
            var cells = new Dictionary<long, int>(soup.Count / 2 + 1);
            var next = new List<int>(soup.Count / 2 + 1);
            float inv = 1f / eps;
            float eps2 = eps * eps;

            int WeldOne(SN.Vector3 p)
            {
                long cx = (long)MathF.Floor(p.X * inv), cy = (long)MathF.Floor(p.Y * inv), cz = (long)MathF.Floor(p.Z * inv);
                for (long dz = -1; dz <= 1; dz++)
                    for (long dy = -1; dy <= 1; dy++)
                        for (long dx = -1; dx <= 1; dx++)
                        {
                            if (!cells.TryGetValue(CellKey(cx + dx, cy + dy, cz + dz), out int head)) continue;
                            for (int i = head; i >= 0; i = next[i])
                                if (SN.Vector3.DistanceSquared(verts[i], p) <= eps2) return i;
                        }
                int idx = verts.Count;
                verts.Add(p);
                long key = CellKey(cx, cy, cz);
                next.Add(cells.TryGetValue(key, out int h) ? h : -1);
                cells[key] = idx;
                return idx;
            }

            int triCount = soup.Count / 3;
            for (int t = 0; t < triCount; t++)
            {
                int a = WeldOne(soup[t * 3]);
                int b = WeldOne(soup[t * 3 + 1]);
                int c = WeldOne(soup[t * 3 + 2]);
                if (a == b || b == c || a == c) continue;
                if (SN.Vector3.Cross(verts[b] - verts[a], verts[c] - verts[a]).LengthSquared() < 1e-12f) continue;
                tris.Add(a); tris.Add(b); tris.Add(c);
                if (soupTag != null && triTag != null) triTag.Add(soupTag[t]);
            }
        }

        static long CellKey(long x, long y, long z)
            => ((x & 0x1FFFFF) << 42) | ((y & 0x1FFFFF) << 21) | (z & 0x1FFFFF);

        // ─────────────────────────────────────────────────────────
        //  Adjacency: shared welded edges + collinear overlaps (T-junctions)
        // ─────────────────────────────────────────────────────────

        internal struct Portal
        {
            public int A, B;
            public SN.Vector3 P0, P1;
            public Portal(int a, int b, SN.Vector3 p0, SN.Vector3 p1) { A = a; B = b; P0 = p0; P1 = p1; }
        }

        /// <summary>
        /// Builds triangle adjacency once. <paramref name="pairs"/> receives portals; <paramref name="boundary"/>
        /// receives unshared edge pieces (2 positions each).
        /// </summary>
        internal static void BuildAdjacency(List<SN.Vector3> verts, List<int> tris, float eps,
            List<Portal>? pairs, List<SN.Vector3>? boundary, CancellationToken ct)
        {
            Interlocked.Increment(ref _adjacencyBuilds);
            int triCount = tris.Count / 3;
            int edgeCount = triCount * 3;
            var head = new Dictionary<long, int>(edgeCount);
            var next = new int[edgeCount];
            var matched = new bool[edgeCount];

            for (int e = 0; e < edgeCount; e++)
            {
                int va = tris[e], vb = tris[e - e % 3 + (e % 3 + 1) % 3];
                long key = va < vb ? ((long)va << 32) | (uint)vb : ((long)vb << 32) | (uint)va;
                next[e] = head.TryGetValue(key, out int h) ? h : -1;
                head[key] = e;
            }

            foreach (int first in head.Values)
            {
                for (int i = first; i >= 0; i = next[i])
                    for (int j = next[i]; j >= 0; j = next[j])
                    {
                        int ti = i / 3, tj = j / 3;
                        if (ti == tj) continue;
                        matched[i] = matched[j] = true;
                        if (pairs != null)
                        {
                            EdgePoints(verts, tris, i, out var p0, out var p1);
                            pairs.Add(new Portal(ti, tj, p0, p1));
                        }
                    }
            }
            ct.ThrowIfCancellationRequested();

            var open = new List<int>();
            for (int e = 0; e < edgeCount; e++)
                if (!matched[e]) open.Add(e);
            if (open.Count == 0) return;

            var bounds = new SN.Vector4[open.Count];
            float lenSum = 0f;
            for (int u = 0; u < open.Count; u++)
            {
                EdgePoints(verts, tris, open[u], out var a, out var b);
                bounds[u] = new SN.Vector4(MathF.Min(a.X, b.X) - eps, MathF.Min(a.Z, b.Z) - eps,
                    MathF.Max(a.X, b.X) + eps, MathF.Max(a.Z, b.Z) + eps);
                lenSum += SN.Vector3.Distance(a, b);
            }
            var grid = NavMeshGrid.Build(bounds, MathF.Max(lenSum / open.Count, eps * 4f));
            var stamp = new int[open.Count];
            var intervals = new List<SN.Vector2>?[open.Count];
            // Leaf edges can be shorter than the weld epsilon; rejecting their overlaps leaves tiny false
            // boundary gaps that erosion then widens to a full agent radius.
            float minOverlap = MathF.Max(eps * 0.05f, 1e-4f);

            for (int u = 0; u < open.Count; u++)
            {
                if ((u & 4095) == 0) ct.ThrowIfCancellationRequested();
                EdgePoints(verts, tris, open[u], out var a, out var b);
                var bu = bounds[u];
                grid.CellRange(bu.X, bu.Y, bu.Z, bu.W, out int x0, out int z0, out int x1, out int z1);
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                        foreach (int v in grid.Items(x, z))
                        {
                            if (v <= u || stamp[v] == u + 1) continue;
                            stamp[v] = u + 1;
                            int tu = open[u] / 3, tv = open[v] / 3;
                            if (tu == tv) continue;
                            EdgePoints(verts, tris, open[v], out var c, out var d);
                            if (!TryOverlap(a, b, c, d, eps, minOverlap, out float lo, out float hi, out float lo2, out float hi2))
                                continue;
                            (intervals[u] ??= new List<SN.Vector2>(2)).Add(new SN.Vector2(lo, hi));
                            (intervals[v] ??= new List<SN.Vector2>(2)).Add(new SN.Vector2(lo2, hi2));
                            pairs?.Add(new Portal(tu, tv, SN.Vector3.Lerp(a, b, lo), SN.Vector3.Lerp(a, b, hi)));
                        }
            }

            if (boundary == null) return;
            for (int u = 0; u < open.Count; u++)
            {
                EdgePoints(verts, tris, open[u], out var a, out var b);
                float len = SN.Vector3.Distance(a, b);
                var list = intervals[u];
                if (list == null)
                {
                    boundary.Add(a); boundary.Add(b);
                    continue;
                }
                list.Sort((p, q) => p.X.CompareTo(q.X));
                float cursor = 0f;
                foreach (var iv in list)
                {
                    if (iv.X > cursor && (iv.X - cursor) * len > eps)
                    {
                        boundary.Add(SN.Vector3.Lerp(a, b, cursor));
                        boundary.Add(SN.Vector3.Lerp(a, b, iv.X));
                    }
                    cursor = MathF.Max(cursor, iv.Y);
                }
                if (cursor < 1f && (1f - cursor) * len > eps)
                {
                    boundary.Add(SN.Vector3.Lerp(a, b, cursor));
                    boundary.Add(b);
                }
            }
        }

        static void EdgePoints(List<SN.Vector3> verts, List<int> tris, int edge, out SN.Vector3 a, out SN.Vector3 b)
        {
            int baseIdx = edge - edge % 3;
            a = verts[tris[edge]];
            b = verts[tris[baseIdx + (edge % 3 + 1) % 3]];
        }

        static bool TryOverlap(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, SN.Vector3 d, float tol, float minOverlap,
            out float lo, out float hi, out float lo2, out float hi2)
        {
            lo = hi = lo2 = hi2 = 0f;
            var dir = b - a;
            float len2 = dir.LengthSquared();
            var dir2 = d - c;
            float len2b = dir2.LengthSquared();
            if (len2 < tol * tol || len2b < tol * tol) return false;

            float tc = SN.Vector3.Dot(c - a, dir) / len2;
            float td = SN.Vector3.Dot(d - a, dir) / len2;
            float tol2 = tol * tol;
            if (SN.Vector3.DistanceSquared(a + dir * tc, c) > tol2) return false;
            if (SN.Vector3.DistanceSquared(a + dir * td, d) > tol2) return false;

            lo = MathF.Max(0f, MathF.Min(tc, td));
            hi = MathF.Min(1f, MathF.Max(tc, td));
            if ((hi - lo) * MathF.Sqrt(len2) < minOverlap) return false;

            var p0 = a + dir * lo;
            var p1 = a + dir * hi;
            float s0 = SN.Vector3.Dot(p0 - c, dir2) / len2b;
            float s1 = SN.Vector3.Dot(p1 - c, dir2) / len2b;
            lo2 = Math.Clamp(MathF.Min(s0, s1), 0f, 1f);
            hi2 = Math.Clamp(MathF.Max(s0, s1), 0f, 1f);
            return true;
        }

        internal static float DistSqPointSegment(SN.Vector3 p, SN.Vector3 a, SN.Vector3 b)
        {
            var ab = b - a;
            float len2 = ab.LengthSquared();
            float t = len2 > 1e-12f ? Math.Clamp(SN.Vector3.Dot(p - a, ab) / len2, 0f, 1f) : 0f;
            return SN.Vector3.DistanceSquared(p, a + ab * t);
        }
    }
}
