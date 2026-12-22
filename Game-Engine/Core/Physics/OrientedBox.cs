#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics;

/// <summary>World-space oriented bounding box (center, half extents, orthonormal axes).</summary>
public readonly struct OrientedBox
{
    public readonly SN.Vector3 Center, HalfExtents, AxisX, AxisY, AxisZ;

    public OrientedBox(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation)
    {
        if (rotation.LengthSquared() < 1e-12f || !float.IsFinite(rotation.LengthSquared()))
            rotation = SN.Quaternion.Identity;
        else
            rotation = SN.Quaternion.Normalize(rotation);
        Center = center;
        HalfExtents = SN.Vector3.Abs(halfExtents);
        AxisX = SN.Vector3.Transform(SN.Vector3.UnitX, rotation);
        AxisY = SN.Vector3.Transform(SN.Vector3.UnitY, rotation);
        AxisZ = SN.Vector3.Transform(SN.Vector3.UnitZ, rotation);
    }

    public SN.Vector3 GetAxis(int i) => i == 0 ? AxisX : i == 1 ? AxisY : AxisZ;

    public float GetExtent(int i) => i == 0 ? HalfExtents.X : i == 1 ? HalfExtents.Y : HalfExtents.Z;

    /// <summary>World point → box-local coordinates (relative to <see cref="Center"/>, along the box axes).</summary>
    public SN.Vector3 ToLocal(SN.Vector3 p)
    {
        var d = p - Center;
        return new SN.Vector3(SN.Vector3.Dot(d, AxisX), SN.Vector3.Dot(d, AxisY), SN.Vector3.Dot(d, AxisZ));
    }

    public SN.Vector3 ToWorld(SN.Vector3 local) => Center + AxisX * local.X + AxisY * local.Y + AxisZ * local.Z;

    /// <summary>Half the box's extent when projected onto <paramref name="axis"/> (scaled by the axis length).</summary>
    public float ProjectRadius(SN.Vector3 axis)
        => MathF.Abs(SN.Vector3.Dot(axis, AxisX)) * HalfExtents.X
         + MathF.Abs(SN.Vector3.Dot(axis, AxisY)) * HalfExtents.Y
         + MathF.Abs(SN.Vector3.Dot(axis, AxisZ)) * HalfExtents.Z;

    /// <summary>Closest point on or inside the box. Returns <paramref name="p"/> when it is inside.</summary>
    public SN.Vector3 ClosestPoint(SN.Vector3 p)
    {
        var l = ToLocal(p);
        l = SN.Vector3.Clamp(l, -HalfExtents, HalfExtents);
        return ToWorld(l);
    }

    public bool Contains(SN.Vector3 p)
    {
        var l = SN.Vector3.Abs(ToLocal(p));
        const float eps = 1e-5f;
        return l.X <= HalfExtents.X + eps && l.Y <= HalfExtents.Y + eps && l.Z <= HalfExtents.Z + eps;
    }

    public void GetAabb(out SN.Vector3 min, out SN.Vector3 max)
    {
        var e = new SN.Vector3(
            MathF.Abs(AxisX.X) * HalfExtents.X + MathF.Abs(AxisY.X) * HalfExtents.Y + MathF.Abs(AxisZ.X) * HalfExtents.Z,
            MathF.Abs(AxisX.Y) * HalfExtents.X + MathF.Abs(AxisY.Y) * HalfExtents.Y + MathF.Abs(AxisZ.Y) * HalfExtents.Z,
            MathF.Abs(AxisX.Z) * HalfExtents.X + MathF.Abs(AxisY.Z) * HalfExtents.Y + MathF.Abs(AxisZ.Z) * HalfExtents.Z);
        min = Center - e;
        max = Center + e;
    }

    public void GetCorners(Span<SN.Vector3> corners)
    {
        int i = 0;
        for (int x = -1; x <= 1; x += 2)
        for (int y = -1; y <= 1; y += 2)
        for (int z = -1; z <= 1; z += 2)
            corners[i++] = Center + AxisX * (HalfExtents.X * x) + AxisY * (HalfExtents.Y * y) + AxisZ * (HalfExtents.Z * z);
    }

    /// <summary>
    /// Ray vs box. <paramref name="t"/> is in units of <paramref name="dir"/>'s length.
    /// A ray starting inside reports t = 0 with normal = -dir.
    /// </summary>
    public bool Raycast(SN.Vector3 origin, SN.Vector3 dir, float maxDist, out float t, out SN.Vector3 normal)
        => RaycastExpanded(origin, dir, maxDist, SN.Vector3.Zero, out t, out normal);

    internal bool RaycastExpanded(SN.Vector3 origin, SN.Vector3 dir, float maxDist, SN.Vector3 expand,
        out float t, out SN.Vector3 normal)
    {
        t = 0f;
        normal = default;
        var lo = ToLocal(origin);
        var ld = new SN.Vector3(SN.Vector3.Dot(dir, AxisX), SN.Vector3.Dot(dir, AxisY), SN.Vector3.Dot(dir, AxisZ));
        var ext = HalfExtents + expand;
        float tmin = float.NegativeInfinity, tmax = float.PositiveInfinity;
        int hitAxis = -1;
        float hitSign = 0f;
        for (int i = 0; i < 3; i++)
        {
            float o = i == 0 ? lo.X : i == 1 ? lo.Y : lo.Z;
            float d = i == 0 ? ld.X : i == 1 ? ld.Y : ld.Z;
            float e = i == 0 ? ext.X : i == 1 ? ext.Y : ext.Z;
            if (MathF.Abs(d) < 1e-12f)
            {
                if (o < -e || o > e) return false;
                continue;
            }
            float inv = 1f / d;
            float t1 = (-e - o) * inv;
            float t2 = (e - o) * inv;
            float sign = -1f;
            if (t1 > t2) { (t1, t2) = (t2, t1); sign = 1f; }
            if (t1 > tmin) { tmin = t1; hitAxis = i; hitSign = sign; }
            if (t2 < tmax) tmax = t2;
            if (tmin > tmax) return false;
        }
        if (tmax < 0f) return false;
        if (tmin < 0f || hitAxis < 0)
        {
            t = 0f;
            float len = dir.Length();
            normal = len > 1e-12f ? -dir / len : SN.Vector3.UnitY;
            return true;
        }
        if (tmin > maxDist) return false;
        t = tmin;
        normal = GetAxis(hitAxis) * hitSign;
        return true;
    }

    public bool OverlapsSphere(SN.Vector3 c, float r)
        => SN.Vector3.DistanceSquared(ClosestPoint(c), c) <= r * r;

    /// <summary>SAT over 15 axes. normal is unit and points from b toward a; moving a by normal*depth separates them.</summary>
    public static bool Intersect(in OrientedBox a, in OrientedBox b, out SN.Vector3 normal, out float depth)
    {
        normal = SN.Vector3.UnitY;
        depth = float.PositiveInfinity;
        var d = a.Center - b.Center;

        for (int i = 0; i < 3; i++)
        {
            if (!TestAxis(a.GetAxis(i), a, b, d, ref normal, ref depth, edge: false)) return false;
            if (!TestAxis(b.GetAxis(i), a, b, d, ref normal, ref depth, edge: false)) return false;
        }
        for (int i = 0; i < 3; i++)
        for (int j = 0; j < 3; j++)
        {
            var axis = SN.Vector3.Cross(a.GetAxis(i), b.GetAxis(j));
            float len2 = axis.LengthSquared();
            if (len2 < 1e-8f) continue;
            if (!TestAxis(axis / MathF.Sqrt(len2), a, b, d, ref normal, ref depth, edge: true)) return false;
        }
        return true;
    }

    static bool TestAxis(SN.Vector3 axis, in OrientedBox a, in OrientedBox b, SN.Vector3 d,
        ref SN.Vector3 bestNormal, ref float bestDepth, bool edge)
    {
        float dist = SN.Vector3.Dot(d, axis);
        float overlap = a.ProjectRadius(axis) + b.ProjectRadius(axis) - MathF.Abs(dist);
        if (overlap < 0f) return false;
        // Edge axes only win when clearly shallower; otherwise resting face contacts jitter between axes.
        if (edge ? overlap < bestDepth * 0.95f - 1e-4f : overlap < bestDepth)
        {
            bestDepth = overlap;
            bestNormal = dist < 0f ? -axis : axis;
        }
        return true;
    }

    /// <summary>Sphere vs box: normal points from box toward sphere center.</summary>
    public static bool IntersectSphere(in OrientedBox box, SN.Vector3 center, float radius, out SN.Vector3 normal, out float depth)
    {
        normal = SN.Vector3.UnitY;
        depth = 0f;
        var l = box.ToLocal(center);
        var e = box.HalfExtents;
        var clamped = SN.Vector3.Clamp(l, -e, e);
        var delta = l - clamped;
        float d2 = delta.LengthSquared();
        if (d2 > radius * radius) return false;
        if (d2 > 1e-12f)
        {
            float dist = MathF.Sqrt(d2);
            normal = box.AxisX * (delta.X / dist) + box.AxisY * (delta.Y / dist) + box.AxisZ * (delta.Z / dist);
            depth = radius - dist;
            return true;
        }

        int axis = 0;
        float best = e.X - MathF.Abs(l.X);
        float py = e.Y - MathF.Abs(l.Y);
        float pz = e.Z - MathF.Abs(l.Z);
        if (py < best) { best = py; axis = 1; }
        if (pz < best) { best = pz; axis = 2; }
        float s = axis == 0 ? l.X : axis == 1 ? l.Y : l.Z;
        normal = box.GetAxis(axis) * (s < 0f ? -1f : 1f);
        depth = radius + best;
        return true;
    }

    /// <summary>Static SAT box vs triangle (13 axes).</summary>
    public static bool IntersectTriangle(in OrientedBox box, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
    {
        var e0 = b - a;
        var e1 = c - b;
        var e2 = a - c;
        var n = SN.Vector3.Cross(e0, c - a);
        if (!TriAxisOverlaps(box, n, a, b, c)) return false;
        for (int i = 0; i < 3; i++)
        {
            var ax = box.GetAxis(i);
            if (!TriAxisOverlaps(box, ax, a, b, c)) return false;
            if (!TriAxisOverlaps(box, SN.Vector3.Cross(ax, e0), a, b, c)) return false;
            if (!TriAxisOverlaps(box, SN.Vector3.Cross(ax, e1), a, b, c)) return false;
            if (!TriAxisOverlaps(box, SN.Vector3.Cross(ax, e2), a, b, c)) return false;
        }
        return true;
    }

    static bool TriAxisOverlaps(in OrientedBox box, SN.Vector3 axis, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
    {
        if (axis.LengthSquared() < 1e-12f) return true;
        float pa = SN.Vector3.Dot(a, axis), pb = SN.Vector3.Dot(b, axis), pc = SN.Vector3.Dot(c, axis);
        float tMin = MathF.Min(pa, MathF.Min(pb, pc));
        float tMax = MathF.Max(pa, MathF.Max(pb, pc));
        float bc = SN.Vector3.Dot(box.Center, axis);
        float r = box.ProjectRadius(axis);
        return bc + r >= tMin && bc - r <= tMax;
    }

    /// <summary>
    /// Swept SAT: first time box <paramref name="a"/> moving along unit <paramref name="dir"/> touches box <paramref name="b"/>.
    /// Normal points from b toward a. Already-overlapping boxes report t = 0 with the minimum-penetration normal.
    /// </summary>
    public static bool Sweep(in OrientedBox a, SN.Vector3 dir, float maxDist, in OrientedBox b, out float t, out SN.Vector3 normal)
    {
        var state = new SweepState(maxDist);
        for (int i = 0; i < 3; i++)
        {
            if (!state.Axis(a.GetAxis(i), a, dir, b)) { t = 0f; normal = default; return false; }
            if (!state.Axis(b.GetAxis(i), a, dir, b)) { t = 0f; normal = default; return false; }
        }
        for (int i = 0; i < 3; i++)
        for (int j = 0; j < 3; j++)
        {
            var axis = SN.Vector3.Cross(a.GetAxis(i), b.GetAxis(j));
            float len2 = axis.LengthSquared();
            if (len2 < 1e-8f) continue;
            if (!state.Axis(axis / MathF.Sqrt(len2), a, dir, b)) { t = 0f; normal = default; return false; }
        }
        if (!state.Finish(out t, out normal)) return false;
        if (t <= 0f)
        {
            t = 0f;
            if (!Intersect(a, b, out normal, out _)) normal = -dir;
        }
        return true;
    }

    /// <summary>Swept SAT: box moving along unit <paramref name="dir"/> vs a static triangle. Normal faces the box.</summary>
    public static bool SweepTriangle(in OrientedBox a, SN.Vector3 dir, float maxDist,
        SN.Vector3 p0, SN.Vector3 p1, SN.Vector3 p2, out float t, out SN.Vector3 normal)
    {
        var state = new SweepState(maxDist);
        t = 0f;
        normal = default;
        var e0 = p1 - p0;
        var e1 = p2 - p1;
        var e2 = p0 - p2;
        var n = SN.Vector3.Cross(e0, p2 - p0);
        float nl = n.LengthSquared();
        if (nl < 1e-14f) return false;
        if (!state.AxisTri(n / MathF.Sqrt(nl), a, dir, p0, p1, p2)) return false;
        for (int i = 0; i < 3; i++)
        {
            var ax = a.GetAxis(i);
            if (!state.AxisTri(ax, a, dir, p0, p1, p2)) return false;
            for (int k = 0; k < 3; k++)
            {
                var c = SN.Vector3.Cross(ax, k == 0 ? e0 : k == 1 ? e1 : e2);
                float l2 = c.LengthSquared();
                if (l2 < 1e-10f) continue;
                if (!state.AxisTri(c / MathF.Sqrt(l2), a, dir, p0, p1, p2)) return false;
            }
        }
        if (!state.Finish(out t, out normal)) return false;
        if (t <= 0f)
        {
            t = 0f;
            var tn = n / MathF.Sqrt(nl);
            normal = SN.Vector3.Dot(a.Center - p0, tn) >= 0f ? tn : -tn;
        }
        return true;
    }

    struct SweepState
    {
        float _enter, _exit;
        readonly float _max;
        SN.Vector3 _normal;

        public SweepState(float maxDist)
        {
            _enter = float.NegativeInfinity;
            _exit = float.PositiveInfinity;
            _max = maxDist;
            _normal = default;
        }

        public bool Axis(SN.Vector3 axis, in OrientedBox a, SN.Vector3 dir, in OrientedBox b)
        {
            float ac = SN.Vector3.Dot(a.Center, axis), ar = a.ProjectRadius(axis);
            float bc = SN.Vector3.Dot(b.Center, axis), br = b.ProjectRadius(axis);
            return Interval(axis, ac - ar, ac + ar, bc - br, bc + br, SN.Vector3.Dot(dir, axis));
        }

        public bool AxisTri(SN.Vector3 axis, in OrientedBox a, SN.Vector3 dir, SN.Vector3 p0, SN.Vector3 p1, SN.Vector3 p2)
        {
            float ac = SN.Vector3.Dot(a.Center, axis), ar = a.ProjectRadius(axis);
            float q0 = SN.Vector3.Dot(p0, axis), q1 = SN.Vector3.Dot(p1, axis), q2 = SN.Vector3.Dot(p2, axis);
            return Interval(axis, ac - ar, ac + ar, MathF.Min(q0, MathF.Min(q1, q2)), MathF.Max(q0, MathF.Max(q1, q2)),
                SN.Vector3.Dot(dir, axis));
        }

        bool Interval(SN.Vector3 axis, float aMin, float aMax, float bMin, float bMax, float v)
        {
            if (MathF.Abs(v) < 1e-9f)
                return aMax >= bMin && aMin <= bMax;
            float t0 = (bMin - aMax) / v;
            float t1 = (bMax - aMin) / v;
            if (t0 > t1) (t0, t1) = (t1, t0);
            if (t0 > _enter)
            {
                _enter = t0;
                _normal = v > 0f ? -axis : axis;
            }
            if (t1 < _exit) _exit = t1;
            return _enter <= _exit && _exit >= 0f && _enter <= _max;
        }

        public bool Finish(out float t, out SN.Vector3 normal)
        {
            t = _enter;
            normal = _normal;
            if (_enter > _exit || _exit < 0f || _enter > _max) return false;
            if (float.IsNegativeInfinity(_enter)) t = 0f;
            return true;
        }
    }

    /// <summary>
    /// Closest points between segment [p, q] and the box. Returns the distance (0 when they touch).
    /// </summary>
    public float ClosestPointsToSegment(SN.Vector3 p, SN.Vector3 q, out SN.Vector3 onSegment, out SN.Vector3 onBox)
    {
        var dir = q - p;
        if (dir.LengthSquared() > 1e-12f && Raycast(p, dir, 1f, out float th, out _))
        {
            onSegment = onBox = p + dir * th;
            return 0f;
        }

        // Squared distance to a convex set is convex along the segment.
        const float invPhi = 0.618034f;
        float lo = 0f, hi = 1f;
        float s1 = hi - invPhi * (hi - lo), s2 = lo + invPhi * (hi - lo);
        float f1 = DistSq(p + dir * s1), f2 = DistSq(p + dir * s2);
        for (int i = 0; i < 40 && hi - lo > 1e-6f; i++)
        {
            if (f1 <= f2)
            {
                hi = s2; s2 = s1; f2 = f1;
                s1 = hi - invPhi * (hi - lo);
                f1 = DistSq(p + dir * s1);
            }
            else
            {
                lo = s1; s1 = s2; f1 = f2;
                s2 = lo + invPhi * (hi - lo);
                f2 = DistSq(p + dir * s2);
            }
        }
        float s = 0.5f * (lo + hi);
        float best = DistSq(p + dir * s);
        float fp = DistSq(p), fq = DistSq(q);
        if (fp < best) { s = 0f; best = fp; }
        if (fq < best) { s = 1f; best = fq; }
        onSegment = p + dir * s;
        onBox = ClosestPoint(onSegment);
        return MathF.Sqrt(best);
    }

    float DistSq(SN.Vector3 p) => SN.Vector3.DistanceSquared(p, ClosestPoint(p));

    /// <summary>
    /// Ray vs the box inflated by a sphere of <paramref name="radius"/> (rounded box). Exact sphere-cast against a box.
    /// <paramref name="dir"/> must be unit length. Starting inside reports t = 0 with normal = -dir.
    /// </summary>
    public bool RaycastRounded(SN.Vector3 origin, SN.Vector3 dir, float radius, float maxDist, out float t, out SN.Vector3 normal)
    {
        if (radius <= 1e-6f)
            return Raycast(origin, dir, maxDist, out t, out normal);

        t = 0f;
        normal = default;
        var closest = ClosestPoint(origin);
        var away = origin - closest;
        float d2 = away.LengthSquared();
        if (d2 <= radius * radius)
        {
            normal = d2 > 1e-12f ? away / MathF.Sqrt(d2) : -dir;
            return true;
        }

        // Rounded box = three face-inflated boxes ∪ twelve edge capsules.
        float best = maxDist;
        bool found = false;
        for (int i = 0; i < 3; i++)
        {
            var expand = new SN.Vector3(i == 0 ? radius : 0f, i == 1 ? radius : 0f, i == 2 ? radius : 0f);
            if (RaycastExpanded(origin, dir, best, expand, out float ti, out var ni) && ti > 0f && ti <= best)
            {
                best = ti;
                normal = ni;
                found = true;
            }
        }
        for (int i = 0; i < 3; i++)
        {
            var ai = GetAxis(i) * GetExtent(i);
            var aj = GetAxis((i + 1) % 3) * GetExtent((i + 1) % 3);
            var ak = GetAxis((i + 2) % 3) * GetExtent((i + 2) % 3);
            for (int sj = -1; sj <= 1; sj += 2)
            for (int sk = -1; sk <= 1; sk += 2)
            {
                var mid = Center + aj * sj + ak * sk;
                if (GeometryQueries.RayCapsule(origin, dir, mid - ai, mid + ai, radius, best, out float ti, out var ni) && ti <= best)
                {
                    best = ti;
                    normal = ni;
                    found = true;
                }
            }
        }
        t = best;
        return found;
    }
}
