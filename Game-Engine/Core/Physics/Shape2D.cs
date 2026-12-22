#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    internal enum Shape2DKind : byte
    {
        /// <summary>Axis-aligned box (fast path; also used for tiles and box queries).</summary>
        Box,
        Circle,
        /// <summary>Convex polygon core (≥1 vertices) inflated by <see cref="Shape2D.R"/>: oriented boxes, polygons, capsules (2 vertices).</summary>
        Polygon,
        /// <summary>Open polyline; each segment collides separately, inflated by <see cref="Shape2D.R"/>.</summary>
        Chain,
    }

    /// <summary>World pose of a 2D collider: XY position, rotation (cos/sin of the world Z angle) and absolute XY scale.</summary>
    internal readonly record struct Pose2D(SN.Vector2 Position, float Cos, float Sin, SN.Vector2 Scale)
    {
        public SN.Vector2 Rotate(SN.Vector2 v) => new(Cos * v.X - Sin * v.Y, Sin * v.X + Cos * v.Y);
        public SN.Vector2 TransformPoint(SN.Vector2 local) => Position + Rotate(local);
        /// <summary>True when the rotation is a multiple of 90° (box stays axis-aligned).</summary>
        public bool IsAxisAligned => MathF.Abs(Sin) < 1e-4f || MathF.Abs(Cos) < 1e-4f;
        public Pose2D At(float x, float y) => this with { Position = new SN.Vector2(x, y) };
    }

    /// <summary>
    /// World-space narrow-phase shape for <see cref="Physics2D"/>. Boxes and circles keep their original
    /// AABB/circle routines; rotated boxes, polygons, capsules and edges use SAT on rounded convex cores.
    /// </summary>
    internal readonly struct Shape2D
    {
        public readonly Shape2DKind Kind;
        public readonly float MinX, MinY, MaxX, MaxY;
        public readonly float Cx, Cy, R;
        public readonly SN.Vector2[]? Verts;

        Shape2D(Shape2DKind kind, float minX, float minY, float maxX, float maxY, float cx, float cy, float r, SN.Vector2[]? verts)
        {
            Kind = kind;
            MinX = minX; MinY = minY; MaxX = maxX; MaxY = maxY;
            Cx = cx; Cy = cy; R = r;
            Verts = verts;
        }

        public bool IsCircle => Kind == Shape2DKind.Circle;

        public static Shape2D Box(float minX, float minY, float maxX, float maxY)
            => new(Shape2DKind.Box, minX, minY, maxX, maxY, (minX + maxX) * 0.5f, (minY + maxY) * 0.5f, 0f, null);

        public static Shape2D Circle(float cx, float cy, float r)
            => new(Shape2DKind.Circle, cx - r, cy - r, cx + r, cy + r, cx, cy, r, null);

        /// <summary>Convex core (any winding) inflated by <paramref name="radius"/>. The array is not copied.</summary>
        public static Shape2D Polygon(SN.Vector2[] verts, float radius = 0f) => FromVerts(Shape2DKind.Polygon, verts, radius);

        /// <summary>Polyline (≥2 vertices) inflated by <paramref name="radius"/>. The array is not copied.</summary>
        public static Shape2D Chain(SN.Vector2[] verts, float radius = 0f) => FromVerts(Shape2DKind.Chain, verts, radius);

        static Shape2D FromVerts(Shape2DKind kind, SN.Vector2[] verts, float radius)
        {
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            SN.Vector2 sum = default;
            for (int i = 0; i < verts.Length; i++)
            {
                var v = verts[i];
                if (v.X < minX) minX = v.X;
                if (v.Y < minY) minY = v.Y;
                if (v.X > maxX) maxX = v.X;
                if (v.Y > maxY) maxY = v.Y;
                sum += v;
            }
            var c = verts.Length > 0 ? sum / verts.Length : default;
            return new(kind, minX - radius, minY - radius, maxX + radius, maxY + radius, c.X, c.Y, radius, verts);
        }

        public SN.Vector2 Center => new(Cx, Cy);

        public Shape2D Inflate(float d) => Kind switch
        {
            Shape2DKind.Circle => Circle(Cx, Cy, R + d),
            Shape2DKind.Box => Box(MinX - d, MinY - d, MaxX + d, MaxY + d),
            _ => FromVerts(Kind, Verts!, R + d),
        };

        public bool AabbOverlaps(in Shape2D o)
            => MaxX > o.MinX && MinX < o.MaxX && MaxY > o.MinY && MinY < o.MaxY;

        /// <summary>Closest point on this shape's surface/interior to <paramref name="p"/>.</summary>
        public SN.Vector2 ClosestPoint(SN.Vector2 p)
        {
            if (Kind == Shape2DKind.Box)
                return new SN.Vector2(Math.Clamp(p.X, MinX, MaxX), Math.Clamp(p.Y, MinY, MaxY));
            if (Kind == Shape2DKind.Circle)
            {
                var d = p - Center;
                float len = d.Length();
                if (len <= R || len < 1e-6f) return p;
                return Center + d / len * R;
            }

            var v = Verts!;
            if (Kind == Shape2DKind.Polygon && v.Length >= 3 && PointInConvex(v, p)) return p;
            var q = ClosestOnCore(v, Kind == Shape2DKind.Chain, p);
            var dq = p - q;
            float dl = dq.Length();
            if (dl <= R || dl < 1e-6f) return p;
            return q + dq / dl * R;
        }

        /// <summary>Farthest point along <paramref name="dir"/> (unit); near-ties are averaged so flat faces report their middle.</summary>
        public SN.Vector2 SupportPoint(SN.Vector2 dir)
        {
            switch (Kind)
            {
                case Shape2DKind.Circle:
                    return Center + dir * R;
                case Shape2DKind.Box:
                {
                    Span<SN.Vector2> corners = stackalloc SN.Vector2[4];
                    BoxCorners(this, corners);
                    return AverageSupport(corners, dir, Tolerance(MaxX - MinX, MaxY - MinY));
                }
                default:
                    return AverageSupport(Verts!, dir, Tolerance(MaxX - MinX, MaxY - MinY)) + dir * R;
            }
        }

        static float Tolerance(float w, float h) => 1e-4f + 0.005f * MathF.Max(w, h);

        static SN.Vector2 AverageSupport(ReadOnlySpan<SN.Vector2> v, SN.Vector2 dir, float tol)
        {
            float best = float.MinValue;
            for (int i = 0; i < v.Length; i++) best = MathF.Max(best, SN.Vector2.Dot(v[i], dir));
            SN.Vector2 sum = default;
            int n = 0;
            for (int i = 0; i < v.Length; i++)
            {
                if (SN.Vector2.Dot(v[i], dir) >= best - tol) { sum += v[i]; n++; }
            }
            return n > 0 ? sum / n : default;
        }

        /// <summary>True when the shapes strictly overlap (touching edges do not count).</summary>
        public static bool Overlaps(in Shape2D a, in Shape2D b)
            => Penetration(a, b, out _, out _);

        /// <summary>
        /// Penetration of <paramref name="self"/> into <paramref name="other"/>. <paramref name="normal"/> is the
        /// unit direction to move <paramref name="self"/> by <paramref name="depth"/> to separate.
        /// </summary>
        public static bool Penetration(in Shape2D self, in Shape2D other, out SN.Vector2 normal, out float depth)
        {
            normal = default;
            depth = 0f;
            if (!self.AabbOverlaps(other)) return false;

            if (self.Kind <= Shape2DKind.Circle && other.Kind <= Shape2DKind.Circle)
            {
                if (!self.IsCircle && !other.IsCircle)
                    return BoxBox(self, other, out normal, out depth);
                if (self.IsCircle && !other.IsCircle)
                    return CircleBox(self, other, out normal, out depth);
                if (!self.IsCircle && other.IsCircle)
                {
                    if (!CircleBox(other, self, out var n, out depth)) return false;
                    normal = -n;
                    return true;
                }
                return CircleCircle(self, other, out normal, out depth);
            }

            Span<SN.Vector2> bufA = stackalloc SN.Vector2[4];
            Span<SN.Vector2> bufB = stackalloc SN.Vector2[4];
            var a = Core(self, bufA, out float ra);
            var b = Core(other, bufB, out float rb);
            bool chainA = self.Kind == Shape2DKind.Chain;
            bool chainB = other.Kind == Shape2DKind.Chain;
            if (!chainA && !chainB)
                return CorePenetration(a, ra, b, rb, out normal, out depth);

            bool found = false;
            int segA = chainA ? a.Length - 1 : 1;
            int segB = chainB ? b.Length - 1 : 1;
            for (int i = 0; i < segA; i++)
            {
                var pa = chainA ? a.Slice(i, 2) : a;
                for (int j = 0; j < segB; j++)
                {
                    var pb = chainB ? b.Slice(j, 2) : b;
                    if (!CorePenetration(pa, ra, pb, rb, out var n, out float d) || d <= depth) continue;
                    found = true;
                    normal = n;
                    depth = d;
                }
            }
            return found;
        }

        static ReadOnlySpan<SN.Vector2> Core(in Shape2D s, Span<SN.Vector2> buf, out float radius)
        {
            switch (s.Kind)
            {
                case Shape2DKind.Box:
                    radius = 0f;
                    BoxCorners(s, buf);
                    return buf.Slice(0, 4);
                case Shape2DKind.Circle:
                    radius = s.R;
                    buf[0] = s.Center;
                    return buf.Slice(0, 1);
                default:
                    radius = s.R;
                    return s.Verts!;
            }
        }

        static void BoxCorners(in Shape2D s, Span<SN.Vector2> buf)
        {
            buf[0] = new SN.Vector2(s.MinX, s.MinY);
            buf[1] = new SN.Vector2(s.MaxX, s.MinY);
            buf[2] = new SN.Vector2(s.MaxX, s.MaxY);
            buf[3] = new SN.Vector2(s.MinX, s.MaxY);
        }

        static int EdgeCount(int n) => n >= 3 ? n : 1;

        static void Edge(ReadOnlySpan<SN.Vector2> v, int i, out SN.Vector2 p, out SN.Vector2 q)
        {
            p = v[i];
            q = v.Length == 1 ? v[0] : v[(i + 1) % v.Length];
        }

        /// <summary>
        /// Rounded convex cores: closest features when the cores are disjoint, otherwise SAT over the
        /// edge normals of both cores. <paramref name="normal"/> moves <paramref name="a"/> out of <paramref name="b"/>.
        /// </summary>
        static bool CorePenetration(ReadOnlySpan<SN.Vector2> a, float ra, ReadOnlySpan<SN.Vector2> b, float rb,
            out SN.Vector2 normal, out float depth)
        {
            normal = default;
            depth = 0f;
            float best = float.MaxValue;
            SN.Vector2 ca = default, cb = default;
            int ea = EdgeCount(a.Length), eb = EdgeCount(b.Length);
            for (int i = 0; i < ea; i++)
            {
                Edge(a, i, out var a0, out var a1);
                for (int j = 0; j < eb; j++)
                {
                    Edge(b, j, out var b0, out var b1);
                    float d2 = SegmentSegment(a0, a1, b0, b1, out var p1, out var p2);
                    if (d2 < best) { best = d2; ca = p1; cb = p2; }
                }
            }

            float rs = ra + rb;
            bool coresOverlap = best <= 1e-12f
                || (b.Length >= 3 && PointInConvex(b, a[0]))
                || (a.Length >= 3 && PointInConvex(a, b[0]));
            if (!coresOverlap)
            {
                if (rs <= 0f) return false;
                float d = MathF.Sqrt(best);
                if (d >= rs) return false;
                normal = (ca - cb) / d;
                depth = rs - d;
                return true;
            }

            float bestPush = float.MaxValue;
            SN.Vector2 bestN = default;
            SatAxes(a, a, ra, b, rb, ref bestPush, ref bestN);
            SatAxes(b, a, ra, b, rb, ref bestPush, ref bestN);
            if (bestPush == float.MaxValue)
            {
                // Both cores are single points: plain circle-circle.
                var dd = a[0] - b[0];
                float len = dd.Length();
                normal = len > 1e-6f ? dd / len : SN.Vector2.UnitY;
                depth = rs - len;
                return depth > 0f;
            }
            if (bestPush <= 0f) return false;
            normal = bestN;
            depth = bestPush;
            return true;
        }

        static void SatAxes(ReadOnlySpan<SN.Vector2> axesFrom, ReadOnlySpan<SN.Vector2> a, float ra,
            ReadOnlySpan<SN.Vector2> b, float rb, ref float bestPush, ref SN.Vector2 bestN)
        {
            if (axesFrom.Length < 2) return;
            int edges = EdgeCount(axesFrom.Length);
            for (int i = 0; i < edges; i++)
            {
                Edge(axesFrom, i, out var p, out var q);
                var e = q - p;
                float len = e.Length();
                if (len < 1e-9f) continue;
                var axis = new SN.Vector2(-e.Y / len, e.X / len);
                Project(a, axis, out float minA, out float maxA);
                Project(b, axis, out float minB, out float maxB);
                float pushPos = maxB - minA + ra + rb;
                float pushNeg = maxA - minB + ra + rb;
                if (pushPos < bestPush) { bestPush = pushPos; bestN = axis; }
                if (pushNeg < bestPush) { bestPush = pushNeg; bestN = -axis; }
            }
        }

        static void Project(ReadOnlySpan<SN.Vector2> v, SN.Vector2 axis, out float min, out float max)
        {
            min = float.MaxValue;
            max = float.MinValue;
            for (int i = 0; i < v.Length; i++)
            {
                float d = SN.Vector2.Dot(v[i], axis);
                if (d < min) min = d;
                if (d > max) max = d;
            }
        }

        static float Cross(SN.Vector2 a, SN.Vector2 b) => a.X * b.Y - a.Y * b.X;

        /// <summary>Inclusive point-in-convex-polygon test (either winding).</summary>
        internal static bool PointInConvex(ReadOnlySpan<SN.Vector2> v, SN.Vector2 p)
        {
            bool pos = false, neg = false;
            for (int i = 0; i < v.Length; i++)
            {
                var a = v[i];
                var b = v[(i + 1) % v.Length];
                float c = Cross(b - a, p - a);
                if (c > 1e-7f) pos = true;
                else if (c < -1e-7f) neg = true;
                if (pos && neg) return false;
            }
            return true;
        }

        static SN.Vector2 ClosestOnCore(ReadOnlySpan<SN.Vector2> v, bool chain, SN.Vector2 p)
        {
            if (v.Length == 1) return v[0];
            int edges = chain ? v.Length - 1 : EdgeCount(v.Length);
            float best = float.MaxValue;
            SN.Vector2 bestQ = v[0];
            for (int i = 0; i < edges; i++)
            {
                var q = ClosestOnSegment(v[i], v[(i + 1) % v.Length], p);
                float d2 = SN.Vector2.DistanceSquared(p, q);
                if (d2 < best) { best = d2; bestQ = q; }
            }
            return bestQ;
        }

        static SN.Vector2 ClosestOnSegment(SN.Vector2 a, SN.Vector2 b, SN.Vector2 p)
        {
            var ab = b - a;
            float l2 = ab.LengthSquared();
            if (l2 < 1e-12f) return a;
            float t = Math.Clamp(SN.Vector2.Dot(p - a, ab) / l2, 0f, 1f);
            return a + ab * t;
        }

        /// <summary>Squared distance between segments p1q1 and p2q2 with the closest points (Ericson, RTCD 5.1.9).</summary>
        static float SegmentSegment(SN.Vector2 p1, SN.Vector2 q1, SN.Vector2 p2, SN.Vector2 q2, out SN.Vector2 c1, out SN.Vector2 c2)
        {
            const float eps = 1e-12f;
            var d1 = q1 - p1;
            var d2 = q2 - p2;
            var r = p1 - p2;
            float a = SN.Vector2.Dot(d1, d1), e = SN.Vector2.Dot(d2, d2), f = SN.Vector2.Dot(d2, r);
            float s, t;
            if (a <= eps && e <= eps)
            {
                c1 = p1; c2 = p2;
                return SN.Vector2.DistanceSquared(c1, c2);
            }
            if (a <= eps)
            {
                s = 0f;
                t = Math.Clamp(f / e, 0f, 1f);
            }
            else
            {
                float c = SN.Vector2.Dot(d1, r);
                if (e <= eps)
                {
                    t = 0f;
                    s = Math.Clamp(-c / a, 0f, 1f);
                }
                else
                {
                    float b = SN.Vector2.Dot(d1, d2);
                    float denom = a * e - b * b;
                    s = denom != 0f ? Math.Clamp((b * f - c * e) / denom, 0f, 1f) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Math.Clamp(-c / a, 0f, 1f); }
                    else if (t > 1f) { t = 1f; s = Math.Clamp((b - c) / a, 0f, 1f); }
                }
            }
            c1 = p1 + d1 * s;
            c2 = p2 + d2 * t;
            return SN.Vector2.DistanceSquared(c1, c2);
        }

        static bool BoxBox(in Shape2D a, in Shape2D b, out SN.Vector2 normal, out float depth)
        {
            float overlapL = a.MaxX - b.MinX;
            float overlapR = b.MaxX - a.MinX;
            float overlapB = a.MaxY - b.MinY;
            float overlapT = b.MaxY - a.MinY;
            float min = Math.Min(Math.Min(overlapL, overlapR), Math.Min(overlapB, overlapT));
            if (min <= 0f) { normal = default; depth = 0f; return false; }
            depth = min;
            if (min == overlapT) normal = SN.Vector2.UnitY;
            else if (min == overlapB) normal = -SN.Vector2.UnitY;
            else if (min == overlapL) normal = -SN.Vector2.UnitX;
            else normal = SN.Vector2.UnitX;
            return true;
        }

        static bool CircleBox(in Shape2D c, in Shape2D b, out SN.Vector2 normal, out float depth)
        {
            normal = default;
            depth = 0f;
            float qx = Math.Clamp(c.Cx, b.MinX, b.MaxX);
            float qy = Math.Clamp(c.Cy, b.MinY, b.MaxY);
            float dx = c.Cx - qx, dy = c.Cy - qy;
            float d2 = dx * dx + dy * dy;
            if (d2 > 1e-12f)
            {
                if (d2 >= c.R * c.R) return false;
                float d = MathF.Sqrt(d2);
                normal = new SN.Vector2(dx / d, dy / d);
                depth = c.R - d;
                return true;
            }

            // Center inside the box: leave through the nearest face.
            float l = c.Cx - b.MinX, r = b.MaxX - c.Cx, bo = c.Cy - b.MinY, t = b.MaxY - c.Cy;
            float m = Math.Min(Math.Min(l, r), Math.Min(bo, t));
            if (m == t) normal = SN.Vector2.UnitY;
            else if (m == bo) normal = -SN.Vector2.UnitY;
            else if (m == l) normal = -SN.Vector2.UnitX;
            else normal = SN.Vector2.UnitX;
            depth = m + c.R;
            return true;
        }

        static bool CircleCircle(in Shape2D a, in Shape2D b, out SN.Vector2 normal, out float depth)
        {
            normal = default;
            depth = 0f;
            float dx = a.Cx - b.Cx, dy = a.Cy - b.Cy;
            float rs = a.R + b.R;
            float d2 = dx * dx + dy * dy;
            if (d2 >= rs * rs) return false;
            float d = MathF.Sqrt(d2);
            normal = d > 1e-6f ? new SN.Vector2(dx / d, dy / d) : SN.Vector2.UnitY;
            depth = rs - d;
            return true;
        }

        /// <summary>Ray vs shape. Returns entry distance and outward normal; inside → distance 0, normal = -dir.</summary>
        public bool Raycast(SN.Vector2 origin, SN.Vector2 dir, float maxDist, out float dist, out SN.Vector2 normal)
        {
            dist = 0f;
            normal = default;
            if (IsCircle)
                return RayCircle(origin, dir, Center, R, maxDist, out dist, out normal);

            if (Kind == Shape2DKind.Box)
            {
                if (origin.X >= MinX && origin.X <= MaxX && origin.Y >= MinY && origin.Y <= MaxY)
                {
                    normal = -dir;
                    return true;
                }

                float tmin = float.NegativeInfinity, tmax = float.PositiveInfinity;
                SN.Vector2 enterN = default;
                if (!Slab(origin.X, dir.X, MinX, MaxX, SN.Vector2.UnitX, ref tmin, ref tmax, ref enterN)) return false;
                if (!Slab(origin.Y, dir.Y, MinY, MaxY, SN.Vector2.UnitY, ref tmin, ref tmax, ref enterN)) return false;
                if (tmin < 0f || tmin > maxDist) return false;
                dist = tmin;
                normal = enterN;
                return true;
            }

            return RaycastCore(origin, dir, maxDist, out dist, out normal);
        }

        bool RaycastCore(SN.Vector2 origin, SN.Vector2 dir, float maxDist, out float dist, out SN.Vector2 normal)
        {
            dist = 0f;
            normal = default;
            var v = Verts!;
            bool chain = Kind == Shape2DKind.Chain;
            bool inside = !chain && v.Length >= 3 && PointInConvex(v, origin);
            if (!inside && R > 0f)
                inside = SN.Vector2.DistanceSquared(origin, ClosestOnCore(v, chain, origin)) <= R * R;
            if (inside)
            {
                normal = -dir;
                return true;
            }

            float best = float.MaxValue;
            if (R > 0f)
            {
                for (int i = 0; i < v.Length; i++)
                {
                    if (RayCircle(origin, dir, v[i], R, maxDist, out float t, out var n) && t < best)
                    {
                        best = t;
                        normal = n;
                    }
                }
            }

            int edges = chain ? v.Length - 1 : (v.Length >= 3 ? v.Length : v.Length - 1);
            for (int i = 0; i < edges; i++)
            {
                var a = v[i];
                var b = v[(i + 1) % v.Length];
                var e = b - a;
                float len = e.Length();
                if (len < 1e-9f) continue;
                var n = new SN.Vector2(-e.Y / len, e.X / len);
                for (int side = -1; side <= 1; side += 2)
                {
                    if (R <= 0f && side < 0) continue;
                    var off = n * (R * side);
                    if (!RaySegment(origin, dir, a + off, b + off, out float t) || t > maxDist || t >= best) continue;
                    best = t;
                    var sn = R > 0f ? n * side : n;
                    normal = SN.Vector2.Dot(sn, dir) > 0f ? -sn : sn;
                }
            }

            if (best == float.MaxValue) return false;
            dist = best;
            return true;
        }

        static bool RayCircle(SN.Vector2 origin, SN.Vector2 dir, SN.Vector2 center, float r, float maxDist, out float dist, out SN.Vector2 normal)
        {
            dist = 0f;
            normal = default;
            var m = origin - center;
            float c = SN.Vector2.Dot(m, m) - r * r;
            if (c <= 0f) { normal = -dir; return true; }
            float b = SN.Vector2.Dot(m, dir);
            if (b > 0f) return false;
            float disc = b * b - c;
            if (disc < 0f) return false;
            float t = -b - MathF.Sqrt(disc);
            if (t < 0f || t > maxDist) return false;
            dist = t;
            var n = origin + dir * t - center;
            float nl = n.Length();
            normal = nl > 1e-6f ? n / nl : -dir;
            return true;
        }

        static bool RaySegment(SN.Vector2 origin, SN.Vector2 dir, SN.Vector2 a, SN.Vector2 b, out float t)
        {
            t = 0f;
            var e = b - a;
            float denom = Cross(dir, e);
            if (MathF.Abs(denom) < 1e-9f) return false;
            var ao = a - origin;
            t = Cross(ao, e) / denom;
            float u = Cross(ao, dir) / denom;
            return t >= 0f && u >= -1e-6f && u <= 1f + 1e-6f;
        }

        static bool Slab(float o, float d, float min, float max, SN.Vector2 axis, ref float tmin, ref float tmax, ref SN.Vector2 enterN)
        {
            if (MathF.Abs(d) < 1e-9f)
                return o >= min && o <= max;
            float t1 = (min - o) / d;
            float t2 = (max - o) / d;
            var n = -axis;
            if (t1 > t2) { (t1, t2) = (t2, t1); n = axis; }
            if (t1 > tmin) { tmin = t1; enterN = n; }
            if (t2 < tmax) tmax = t2;
            return tmin <= tmax;
        }
    }
}
