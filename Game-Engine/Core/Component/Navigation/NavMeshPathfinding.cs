#nullable enable
using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    public static partial class NavMesh
    {
        /// <summary>Surfaces up to this far above a query point still count as "under the feet".</summary>
        const float VerticalSnapAbove = 0.3f;
        /// <summary>Cost multiplier for vertical mismatch outside the agent-height band.</summary>
        const float OffBandVerticalWeight = 4f;

        // ─────────────────────────────────────────────────────────
        //  Per-thread scratch (stamps avoid clearing per query)
        // ─────────────────────────────────────────────────────────

        sealed class QueryScratch
        {
            public int[] Stamp = Array.Empty<int>();
            public int Mark;
            public int[] Visit = Array.Empty<int>();
            public int[] Closed = Array.Empty<int>();
            public float[] G = Array.Empty<float>();
            public int[] Parent = Array.Empty<int>();
            public int[] ParentVia = Array.Empty<int>();
            public int Search;
            public readonly PriorityQueue<int, float> Open = new();
        }

        [ThreadStatic] static QueryScratch? t_scratch;

        static QueryScratch Scratch(int n)
        {
            var s = t_scratch ??= new QueryScratch();
            if (s.Stamp.Length < n)
            {
                int size = Math.Max(n, s.Stamp.Length * 2);
                s.Stamp = new int[size];
                s.Visit = new int[size];
                s.Closed = new int[size];
                s.G = new float[size];
                s.Parent = new int[size];
                s.ParentVia = new int[size];
                s.Mark = 0;
                s.Search = 0;
            }
            return s;
        }

        static int NextMark(QueryScratch s)
        {
            if (++s.Mark == int.MaxValue)
            {
                Array.Clear(s.Stamp);
                s.Mark = 1;
            }
            return s.Mark;
        }

        static int NextSearch(QueryScratch s)
        {
            if (++s.Search == int.MaxValue)
            {
                Array.Clear(s.Visit);
                Array.Clear(s.Closed);
                s.Search = 1;
            }
            return s.Search;
        }

        /// <summary>Collect triangles whose XZ bounds may overlap the rectangle (deduplicated).</summary>
        internal static void QueryTriangles(NavMeshData d, float minX, float minZ, float maxX, float maxZ, List<int> results)
        {
            var g = d.Grid;
            var s = Scratch(d.TriangleCount);
            int mark = NextMark(s);
            g.CellRange(minX, minZ, maxX, maxZ, out int x0, out int z0, out int x1, out int z1);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    foreach (int t in g.Items(x, z))
                    {
                        if (s.Stamp[t] == mark) continue;
                        s.Stamp[t] = mark;
                        results.Add(t);
                    }
        }

        // ─────────────────────────────────────────────────────────
        //  Closest triangle (grid ring search)
        // ─────────────────────────────────────────────────────────

        /// <summary>Closest triangle to <paramref name="point"/>, preferring surfaces under it (agent-height band).</summary>
        internal static int FindClosestTriangle(SN.Vector3 point)
        {
            var d = _data;
            return d == null ? -1 : FindNearestTriangle(d, point, true, float.MaxValue, null, out _);
        }

        /// <param name="preferBelow">
        /// When true, cost = horizontal² + vertical², with the vertical term weighted ×4 unless the surface lies
        /// between <see cref="VerticalSnapAbove"/> above the point and agent height (+snap) below it.
        /// When false, plain 3D distance².
        /// </param>
        internal static int FindNearestTriangle(NavMeshData d, SN.Vector3 p, bool preferBelow, float maxDistance,
            int[]? blocked, out SN.Vector3 closest)
        {
            closest = p;
            int n = d.TriangleCount;
            if (n == 0) return -1;

            float bestCost = maxDistance >= float.MaxValue * 0.5f ? float.MaxValue : maxDistance * maxDistance;
            int best = -1;
            float bandBelow = d.AgentHeight + VerticalSnapAbove;
            var g = d.Grid;
            var s = Scratch(n);
            int mark = NextMark(s);
            var verts = d.Vertices;
            var tris = d.Triangles;

            g.CellOf(p.X, p.Z, out int cx, out int cz);
            int maxRing = Math.Max(g.Width, g.Depth);
            for (int ring = 0; ring <= maxRing; ring++)
            {
                if (ring > 0)
                {
                    float lb = (ring - 1) * g.CellSize;
                    if (lb * lb > bestCost) break;
                }
                int z0 = cz - ring, z1 = cz + ring, x0 = cx - ring, x1 = cx + ring;
                for (int z = z0; z <= z1; z++)
                {
                    if (z < 0 || z >= g.Depth) continue;
                    int step = (z == z0 || z == z1 || ring == 0) ? 1 : x1 - x0;
                    for (int x = x0; x <= x1; x += step)
                    {
                        if (x < 0 || x >= g.Width) continue;
                        foreach (int t in g.Items(x, z))
                        {
                            if (s.Stamp[t] == mark) continue;
                            s.Stamp[t] = mark;
                            if (blocked != null && blocked[t] > 0) continue;

                            int i = t * 3;
                            var q = ClosestPointOnTriangle(p, verts[tris[i]], verts[tris[i + 1]], verts[tris[i + 2]]);
                            float dx = p.X - q.X, dz = p.Z - q.Z, dy = p.Y - q.Y;
                            float w = preferBelow && (dy < -VerticalSnapAbove || dy > bandBelow) ? OffBandVerticalWeight : 1f;
                            float cost = dx * dx + dz * dz + dy * dy * w;
                            if (cost < bestCost)
                            {
                                bestCost = cost;
                                best = t;
                                closest = q;
                            }
                        }
                    }
                }
            }
            return best;
        }

        // ─────────────────────────────────────────────────────────
        //  Path search
        // ─────────────────────────────────────────────────────────

        /// <summary>
        /// A* over the cached triangle adjacency (plus off-mesh links), then funnel string-pulling.
        /// <paramref name="offMeshSegments"/> receives indices i where path[i]→path[i+1] traverses an off-mesh link.
        /// </summary>
        internal static List<SN.Vector3>? FindPathInternal(SN.Vector3 start, SN.Vector3 end, List<int>? offMeshSegments)
        {
            offMeshSegments?.Clear();
            var d = _data;
            if (d == null || d.TriangleCount == 0) return null;

            var blocked = RefreshCarving(d);
            var links = RefreshOffMeshLinks(d);

            int startTri = FindNearestTriangle(d, start, true, float.MaxValue, null, out var s);
            int endTri = FindNearestTriangle(d, end, true, float.MaxValue, blocked, out var e);
            if (startTri < 0 || endTri < 0) return null;
            if (startTri == endTri) return new List<SN.Vector3> { s, e };

            var steps = AStar(d, startTri, endTri, e, blocked, links);
            if (steps == null) return null;
            return BuildWaypoints(d, steps, s, e, blocked, links, offMeshSegments);
        }

        static List<(int tri, int via)>? AStar(NavMeshData d, int start, int end, SN.Vector3 endPos, int[]? blocked, OffMeshGraph? links)
        {
            var s = Scratch(d.TriangleCount);
            int search = NextSearch(s);
            var open = s.Open;
            open.Clear();
            var c = d.Centroids;

            s.Visit[start] = search;
            s.G[start] = 0f;
            s.Parent[start] = -1;
            s.ParentVia[start] = int.MinValue;
            open.Enqueue(start, SN.Vector3.Distance(c[start], endPos));

            while (open.TryDequeue(out int node, out _))
            {
                if (s.Closed[node] == search) continue;
                s.Closed[node] = search;
                if (node == end) break;

                float gNode = s.G[node];
                for (int li = d.LinkStart[node]; li < d.LinkStart[node + 1]; li++)
                {
                    int nb = d.LinkTri[li];
                    if (s.Closed[nb] == search) continue;
                    if (blocked != null && blocked[nb] > 0) continue;
                    var mid = (d.LinkA[li] + d.LinkB[li]) * 0.5f;
                    float g = gNode + SN.Vector3.Distance(c[node], mid) + SN.Vector3.Distance(mid, c[nb]);
                    Relax(s, open, search, nb, node, li, g, SN.Vector3.Distance(c[nb], endPos));
                }

                if (links != null && links.From.TryGetValue(node, out var edges))
                {
                    foreach (int ei in edges)
                    {
                        var edge = links.Edges[ei];
                        int nb = edge.ToTri;
                        if (s.Closed[nb] == search) continue;
                        if (blocked != null && blocked[nb] > 0) continue;
                        float g = gNode + SN.Vector3.Distance(c[node], edge.Start) + edge.Cost + SN.Vector3.Distance(edge.End, c[nb]);
                        Relax(s, open, search, nb, node, -(ei + 1), g, SN.Vector3.Distance(c[nb], endPos));
                    }
                }
            }

            if (s.Closed[end] != search) return null;
            var steps = new List<(int, int)>();
            for (int t = end; t >= 0; t = s.Parent[t])
                steps.Add((t, s.ParentVia[t]));
            steps.Reverse();
            return steps;
        }

        static void Relax(QueryScratch s, PriorityQueue<int, float> open, int search, int nb, int from, int via, float g, float h)
        {
            if (s.Visit[nb] == search && g >= s.G[nb]) return;
            s.Visit[nb] = search;
            s.G[nb] = g;
            s.Parent[nb] = from;
            s.ParentVia[nb] = via;
            open.Enqueue(nb, g + h);
        }

        static List<SN.Vector3> BuildWaypoints(NavMeshData d, List<(int tri, int via)> steps, SN.Vector3 start, SN.Vector3 end,
            int[]? blocked, OffMeshGraph? links, List<int>? offMeshSegments)
        {
            var pts = new List<SN.Vector3>(8);
            var segment = new List<SN.Vector3>(8);
            var portals = new List<(SN.Vector3 left, SN.Vector3 right)>(steps.Count + 1) { (start, start) };

            for (int i = 1; i < steps.Count; i++)
            {
                int prev = steps[i - 1].tri;
                int via = steps[i].via;
                if (via >= 0)
                {
                    OrientPortal(d.Centroids[prev], d.LinkA[via], d.LinkB[via], out var left, out var right);
                    portals.Add((left, right));
                }
                else
                {
                    var edge = links!.Edges[-via - 1];
                    portals.Add((edge.Start, edge.Start));
                    FinishSegment(d, blocked, portals, segment, pts);
                    offMeshSegments?.Add(pts.Count - 1);
                    portals.Clear();
                    portals.Add((edge.End, edge.End));
                }
            }
            portals.Add((end, end));
            FinishSegment(d, blocked, portals, segment, pts);
            return pts;
        }

        static void FinishSegment(NavMeshData d, int[]? blocked, List<(SN.Vector3 left, SN.Vector3 right)> portals,
            List<SN.Vector3> segment, List<SN.Vector3> pts)
        {
            segment.Clear();
            StringPull(portals, segment);

            // The A* corridor is not always the straightest one; drop corners with direct line of sight.
            int i = 0;
            while (i < segment.Count - 2)
            {
                if (IsStraightWalkable(d, blocked, segment[i], segment[i + 2])) segment.RemoveAt(i + 1);
                else i++;
            }
            foreach (var p in segment) AppendPoint(pts, p);
        }

        /// <summary>
        /// Walks the triangle adjacency along the XZ segment a→b; true when b is reached without leaving the
        /// mesh or entering a blocked triangle. Segments through a vertex rotate around its triangle fan.
        /// </summary>
        internal static bool IsStraightWalkable(NavMeshData d, int[]? blocked, SN.Vector3 a, SN.Vector3 b)
        {
            float dx = b.X - a.X, dz = b.Z - a.Z;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 1e-5f) return true;

            float nudgeLen = MathF.Min(1e-3f, len * 0.5f);
            var probe = new SN.Vector3(a.X + dx / len * nudgeLen, a.Y, a.Z + dz / len * nudgeLen);
            int cur = FindNearestTriangle(d, probe, true, 0.05f, blocked, out _);
            if (cur < 0 || !TriangleContainsXZ(d, cur, probe)) return false;

            var s = Scratch(d.TriangleCount);
            int mark = NextMark(s);
            s.Stamp[cur] = mark;
            float tPrev = 0f;
            for (int guard = 0; guard < 65536; guard++)
            {
                if (TriangleContainsXZ(d, cur, b)) return true;

                int next = -1;
                float bestT = tPrev - 1e-5f;
                for (int li = d.LinkStart[cur]; li < d.LinkStart[cur + 1]; li++)
                {
                    int nb = d.LinkTri[li];
                    if (s.Stamp[nb] == mark) continue;
                    if (SegmentIntersectXZ(a, b, d.LinkA[li], d.LinkB[li], out float t) && t > bestT)
                    {
                        bestT = t;
                        next = nb;
                    }
                }
                if (next < 0) return false;
                if (blocked != null && blocked[next] > 0) return false;
                s.Stamp[next] = mark;
                cur = next;
                tPrev = MathF.Max(tPrev, bestT);
            }
            return false;
        }

        static bool TriangleContainsXZ(NavMeshData d, int t, SN.Vector3 p)
        {
            int i = t * 3;
            return PointInTriangleXZ(p, d.Vertices[d.Triangles[i]], d.Vertices[d.Triangles[i + 1]], d.Vertices[d.Triangles[i + 2]], out _, out _);
        }

        static bool SegmentIntersectXZ(SN.Vector3 a, SN.Vector3 b, SN.Vector3 p0, SN.Vector3 p1, out float t)
        {
            t = 0f;
            float rx = b.X - a.X, rz = b.Z - a.Z;
            float sx = p1.X - p0.X, sz = p1.Z - p0.Z;
            float denom = rx * sz - rz * sx;
            if (MathF.Abs(denom) < 1e-12f) return false;
            float qx = p0.X - a.X, qz = p0.Z - a.Z;
            t = (qx * sz - qz * sx) / denom;
            float u = (qx * rz - qz * rx) / denom;
            return u >= -1e-4f && u <= 1f + 1e-4f;
        }

        /// <summary>Left/right as seen when crossing the portal away from <paramref name="from"/> (XZ plane).</summary>
        static void OrientPortal(SN.Vector3 from, SN.Vector3 a, SN.Vector3 b, out SN.Vector3 left, out SN.Vector3 right)
        {
            float ex = b.X - a.X, ez = b.Z - a.Z;
            float mx = (a.X + b.X) * 0.5f, mz = (a.Z + b.Z) * 0.5f;
            float nx = ez, nz = -ex;
            if (nx * (mx - from.X) + nz * (mz - from.Z) < 0f) { nx = -nx; nz = -nz; }
            float side = nx * (a.Z - mz) - nz * (a.X - mx);
            if (side < 0f) { right = a; left = b; }
            else { left = a; right = b; }
        }

        static float TriArea2(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            float ax = b.X - a.X, az = b.Z - a.Z;
            float bx = c.X - a.X, bz = c.Z - a.Z;
            return bx * az - ax * bz;
        }

        static bool SameXZ(SN.Vector3 a, SN.Vector3 b)
        {
            float dx = a.X - b.X, dz = a.Z - b.Z;
            return dx * dx + dz * dz < 1e-8f;
        }

        static void AppendPoint(List<SN.Vector3> pts, SN.Vector3 p)
        {
            if (pts.Count > 0 && SN.Vector3.DistanceSquared(pts[^1], p) < 1e-8f) return;
            pts.Add(p);
        }

        /// <summary>Simple stupid funnel algorithm over the portal list (first and last portals are points).</summary>
        static void StringPull(List<(SN.Vector3 left, SN.Vector3 right)> portals, List<SN.Vector3> pts)
        {
            var apex = portals[0].left;
            var left = portals[0].left;
            var right = portals[0].right;
            int apexIndex = 0, leftIndex = 0, rightIndex = 0;
            AppendPoint(pts, apex);

            int guard = portals.Count * portals.Count + 16;
            for (int i = 1; i < portals.Count && guard-- > 0; i++)
            {
                var pl = portals[i].left;
                var pr = portals[i].right;

                if (TriArea2(apex, right, pr) <= 0f)
                {
                    if (SameXZ(apex, right) || TriArea2(apex, left, pr) > 0f)
                    {
                        right = pr;
                        rightIndex = i;
                    }
                    else
                    {
                        AppendPoint(pts, left);
                        apex = left;
                        apexIndex = leftIndex;
                        right = left = apex;
                        leftIndex = rightIndex = apexIndex;
                        i = apexIndex;
                        continue;
                    }
                }

                if (TriArea2(apex, left, pl) >= 0f)
                {
                    if (SameXZ(apex, left) || TriArea2(apex, right, pl) < 0f)
                    {
                        left = pl;
                        leftIndex = i;
                    }
                    else
                    {
                        AppendPoint(pts, right);
                        apex = right;
                        apexIndex = rightIndex;
                        right = left = apex;
                        leftIndex = rightIndex = apexIndex;
                        i = apexIndex;
                        continue;
                    }
                }
            }
            AppendPoint(pts, portals[^1].left);
        }

        // ─────────────────────────────────────────────────────────
        //  Obstacle carving (main thread)
        // ─────────────────────────────────────────────────────────

        static readonly List<NavMeshObstacle> _obstacles = new(8);
        static NavMeshData? _carveData;
        static int[]? _blockCounts;
        static int _blockedTriangles;

        /// <summary>Registered (enabled) obstacles.</summary>
        public static IReadOnlyList<NavMeshObstacle> Obstacles => _obstacles;

        /// <summary>Incremented whenever the carved (blocked) triangle set changes.</summary>
        public static int CarvingVersion { get; private set; }

        internal static void RegisterObstacle(NavMeshObstacle o)
        {
            if (_obstacles.Contains(o)) return;
            _obstacles.Add(o);
            CarvingVersion++;
        }

        internal static void UnregisterObstacle(NavMeshObstacle o)
        {
            if (!_obstacles.Remove(o)) return;
            if (_blockCounts != null && _carveData != null)
                o.RemoveCarve(_carveData, _blockCounts, ref _blockedTriangles);
            o.ResetCarve();
            CarvingVersion++;
        }

        /// <summary>Re-evaluate obstacles that moved or changed since the last query. Cheap when nothing moved.</summary>
        public static void UpdateCarving()
        {
            var d = _data;
            if (d != null) RefreshCarving(d);
        }

        /// <summary>True when an enabled <see cref="NavMeshObstacle"/> currently blocks the triangle.</summary>
        public static bool IsTriangleBlocked(int triangle)
        {
            var d = _data;
            if (d == null || (uint)triangle >= (uint)d.TriangleCount) return false;
            var counts = RefreshCarving(d);
            return counts != null && counts[triangle] > 0;
        }

        /// <summary>Number of triangles currently blocked by obstacles.</summary>
        public static int BlockedTriangleCount
        {
            get
            {
                UpdateCarving();
                return _blockedTriangles;
            }
        }

        static int[]? RefreshCarving(NavMeshData d)
        {
            if (!ReferenceEquals(_carveData, d) || _blockCounts == null)
            {
                _carveData = d;
                _blockCounts = new int[d.TriangleCount];
                _blockedTriangles = 0;
                foreach (var o in _obstacles) o.ResetCarve();
                CarvingVersion++;
            }
            foreach (var o in _obstacles)
                if (o.UpdateCarve(d, _blockCounts, ref _blockedTriangles))
                    CarvingVersion++;
            return _blockedTriangles > 0 ? _blockCounts : null;
        }

        static void ResetCarvingState()
        {
            _carveData = null;
            _blockCounts = null;
            _blockedTriangles = 0;
            foreach (var o in _obstacles) o.ResetCarve();
            CarvingVersion++;
        }

        // ─────────────────────────────────────────────────────────
        //  Off-mesh links (main thread)
        // ─────────────────────────────────────────────────────────

        internal struct OffMeshEdge
        {
            public int FromTri, ToTri;
            public SN.Vector3 Start, End;
            public float Cost;
            public OffMeshLink Link;
        }

        internal sealed class OffMeshGraph
        {
            public readonly List<OffMeshEdge> Edges = new();
            public readonly Dictionary<int, List<int>> From = new();

            public void Add(OffMeshEdge e)
            {
                if (!From.TryGetValue(e.FromTri, out var list))
                    From[e.FromTri] = list = new List<int>(1);
                list.Add(Edges.Count);
                Edges.Add(e);
            }
        }

        static readonly List<OffMeshLink> _offMeshLinks = new(8);
        static OffMeshGraph? _linkGraph;
        static NavMeshData? _linkGraphData;
        static bool _linksDirty = true;

        /// <summary>Registered (enabled) off-mesh links.</summary>
        public static IReadOnlyList<OffMeshLink> OffMeshLinks => _offMeshLinks;

        internal static void RegisterOffMeshLink(OffMeshLink l)
        {
            if (_offMeshLinks.Contains(l)) return;
            _offMeshLinks.Add(l);
            _linksDirty = true;
        }

        internal static void UnregisterOffMeshLink(OffMeshLink l)
        {
            if (_offMeshLinks.Remove(l)) _linksDirty = true;
        }

        static OffMeshGraph? RefreshOffMeshLinks(NavMeshData d)
        {
            if (_offMeshLinks.Count == 0)
            {
                _linkGraph = null;
                _linkGraphData = null;
                return null;
            }

            bool dirty = _linksDirty || !ReferenceEquals(_linkGraphData, d);
            foreach (var l in _offMeshLinks)
                if (l.RefreshSignature()) dirty = true;
            if (!dirty) return _linkGraph;

            _linksDirty = false;
            _linkGraphData = d;
            var graph = new OffMeshGraph();
            float snap = MathF.Max(1f, d.AgentHeight);
            foreach (var l in _offMeshLinks)
            {
                if (!l.Activated || !l.IsActiveAndEnabled) continue;
                int ts = FindNearestTriangle(d, l.WorldStart, true, snap, null, out var ps);
                int te = FindNearestTriangle(d, l.WorldEnd, true, snap, null, out var pe);
                if (ts < 0 || te < 0) continue;
                float cost = l.CostOverride > 0f ? l.CostOverride : SN.Vector3.Distance(ps, pe);
                graph.Add(new OffMeshEdge { FromTri = ts, ToTri = te, Start = ps, End = pe, Cost = cost, Link = l });
                if (l.Bidirectional)
                    graph.Add(new OffMeshEdge { FromTri = te, ToTri = ts, Start = pe, End = ps, Cost = cost, Link = l });
            }
            _linkGraph = graph.Edges.Count > 0 ? graph : null;
            return _linkGraph;
        }
    }
}
