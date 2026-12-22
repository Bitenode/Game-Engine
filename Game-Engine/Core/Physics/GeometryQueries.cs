#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics;

/// <summary>Shared primitive tests used by CollisionWorld and body simulation.</summary>
public static class GeometryQueries
{
    public static void TransformAabb(SN.Vector3 localMin, SN.Vector3 localMax, in SN.Matrix4x4 world,
        out SN.Vector3 worldMin, out SN.Vector3 worldMax)
    {
        var center = (localMin + localMax) * 0.5f;
        var extent = (localMax - localMin) * 0.5f;
        var wc = SN.Vector3.Transform(center, world);
        var we = new SN.Vector3(
            MathF.Abs(world.M11) * extent.X + MathF.Abs(world.M21) * extent.Y + MathF.Abs(world.M31) * extent.Z,
            MathF.Abs(world.M12) * extent.X + MathF.Abs(world.M22) * extent.Y + MathF.Abs(world.M32) * extent.Z,
            MathF.Abs(world.M13) * extent.X + MathF.Abs(world.M23) * extent.Y + MathF.Abs(world.M33) * extent.Z);
        worldMin = wc - we;
        worldMax = wc + we;
    }

    public static bool RayAABB(SN.Vector3 origin, SN.Vector3 dir, SN.Vector3 min, SN.Vector3 max,
        out float tHit, out SN.Vector3 normal)
    {
        tHit = 0;
        normal = SN.Vector3.Zero;
        float tmin = float.NegativeInfinity;
        float tmax = float.PositiveInfinity;
        int hitAxis = 0;
        bool hitMin = false;

        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? origin.X : axis == 1 ? origin.Y : origin.Z;
            float d = axis == 0 ? dir.X : axis == 1 ? dir.Y : dir.Z;
            float bmin = axis == 0 ? min.X : axis == 1 ? min.Y : min.Z;
            float bmax = axis == 0 ? max.X : axis == 1 ? max.Y : max.Z;

            if (MathF.Abs(d) < 1e-8f)
            {
                if (o < bmin || o > bmax) return false;
            }
            else
            {
                float t1 = (bmin - o) / d;
                float t2 = (bmax - o) / d;
                bool swapped = false;
                if (t1 > t2) { (t1, t2) = (t2, t1); swapped = true; }
                if (t1 > tmin) { tmin = t1; hitAxis = axis; hitMin = !swapped; }
                if (t2 < tmax) tmax = t2;
                if (tmin > tmax) return false;
            }
        }

        if (tmax < 0) return false;
        tHit = tmin >= 0 ? tmin : tmax;
        normal = hitAxis switch
        {
            0 => hitMin ? -SN.Vector3.UnitX : SN.Vector3.UnitX,
            1 => hitMin ? -SN.Vector3.UnitY : SN.Vector3.UnitY,
            _ => hitMin ? -SN.Vector3.UnitZ : SN.Vector3.UnitZ,
        };
        return true;
    }

    /// <summary>Möller–Trumbore. Returns true when the ray hits the triangle at t ≥ 0.</summary>
    public static bool RayTriangle(SN.Vector3 ro, SN.Vector3 rd, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c,
        out float t, bool twoSided = true)
    {
        t = 0f;
        const float eps = 1e-8f;
        var e1 = b - a;
        var e2 = c - a;
        var p = SN.Vector3.Cross(rd, e2);
        float det = SN.Vector3.Dot(e1, p);
        if (twoSided)
        {
            if (MathF.Abs(det) < eps) return false;
        }
        else if (det < eps) return false;

        float inv = 1f / det;
        var s = ro - a;
        float u = SN.Vector3.Dot(s, p) * inv;
        if (u < 0f || u > 1f) return false;
        var q = SN.Vector3.Cross(s, e1);
        float v = SN.Vector3.Dot(rd, q) * inv;
        if (v < 0f || u + v > 1f) return false;
        t = SN.Vector3.Dot(e2, q) * inv;
        return t >= 0f;
    }

    public static bool PointInTriangleExpanded(SN.Vector3 p, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, float expand)
    {
        var v0 = c - a;
        var v1 = b - a;
        var v2 = p - a;
        float d00 = SN.Vector3.Dot(v0, v0);
        float d01 = SN.Vector3.Dot(v0, v1);
        float d11 = SN.Vector3.Dot(v1, v1);
        float d20 = SN.Vector3.Dot(v2, v0);
        float d21 = SN.Vector3.Dot(v2, v1);
        float denom = d00 * d11 - d01 * d01;
        if (MathF.Abs(denom) < 1e-12f) return false;
        float v = (d11 * d20 - d01 * d21) / denom;
        float w = (d00 * d21 - d01 * d20) / denom;
        float u = 1f - v - w;
        float e = expand;
        return u >= -e && v >= -e && w >= -e;
    }

    public static bool SphereTriangle(SN.Vector3 center, float radius, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c,
        out SN.Vector3 normal, out float penetration)
    {
        normal = SN.Vector3.Zero;
        penetration = 0f;
        var e1 = b - a;
        var e2 = c - a;
        var n = SN.Vector3.Cross(e1, e2);
        float nLen = n.Length();
        if (nLen < 1e-8f) return false;
        n /= nLen;
        float dist = SN.Vector3.Dot(center - a, n);
        if (MathF.Abs(dist) > radius) return false;
        var proj = center - n * dist;
        if (!PointInTriangleExpanded(proj, a, b, c, radius * 0.15f / Math.Max(nLen, 1e-4f)))
            return false;
        penetration = radius - MathF.Abs(dist);
        normal = dist >= 0f ? n : -n;
        return penetration >= 0f;
    }

    /// <summary>Swept sphere vs triangle (ray from origin along dir with radius inflate via plane offset).</summary>
    public static bool SphereCastTriangle(SN.Vector3 origin, SN.Vector3 dir, float radius,
        SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, float maxDist, out float t, out SN.Vector3 normal)
    {
        t = 0f;
        normal = SN.Vector3.Zero;
        var e1 = b - a;
        var e2 = c - a;
        var n = SN.Vector3.Cross(e1, e2);
        float nLen = n.Length();
        if (nLen < 1e-8f) return false;
        n /= nLen;
        float denom = SN.Vector3.Dot(dir, n);
        if (MathF.Abs(denom) < 1e-8f) return false;
        float signed = SN.Vector3.Dot(origin - a, n);
        float offset = signed >= 0f ? radius : -radius;
        t = (offset - signed) / denom;
        if (t < 0f || t > maxDist) return false;
        var hit = origin + dir * t - n * offset;
        if (!PointInTriangleExpanded(hit, a, b, c, radius * 0.25f)) return false;
        normal = signed >= 0f ? n : -n;
        return true;
    }

    public static bool CapsuleCastTriangle(SN.Vector3 p0, SN.Vector3 p1, float radius, SN.Vector3 dir,
        SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, float maxDist, out float t, out SN.Vector3 normal)
    {
        // Approximate: sphere-cast from both capsule ends and the midpoint.
        t = maxDist + 1f;
        normal = SN.Vector3.Zero;
        bool hit = false;
        for (int i = 0; i < 3; i++)
        {
            var start = i == 0 ? p0 : i == 1 ? p1 : (p0 + p1) * 0.5f;
            if (SphereCastTriangle(start, dir, radius, a, b, c, maxDist, out float ti, out var ni) && ti < t)
            {
                t = ti;
                normal = ni;
                hit = true;
            }
        }
        return hit;
    }

    /// <summary>Ray (unit <paramref name="dir"/>) vs sphere. Starting inside reports the exit point.</summary>
    public static bool RaySphere(SN.Vector3 origin, SN.Vector3 dir, SN.Vector3 center, float radius, float maxDist,
        out float t, out SN.Vector3 normal)
    {
        t = 0f;
        normal = SN.Vector3.UnitY;
        var oc = origin - center;
        float b = SN.Vector3.Dot(oc, dir);
        float c = SN.Vector3.Dot(oc, oc) - radius * radius;
        float disc = b * b - c;
        if (disc < 0f) return false;
        float s = MathF.Sqrt(disc);
        float t0 = -b - s;
        float use = t0 >= 0f ? t0 : -b + s;
        if (use < 0f || use > maxDist) return false;
        t = use;
        var n = origin + dir * use - center;
        normal = n.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(n) : SN.Vector3.UnitY;
        return true;
    }

    /// <summary>
    /// Ray (unit <paramref name="dir"/>) vs capsule surface [a, b] with <paramref name="radius"/>.
    /// Does not special-case origins inside the capsule.
    /// </summary>
    public static bool RayCapsule(SN.Vector3 origin, SN.Vector3 dir, SN.Vector3 a, SN.Vector3 b, float radius, float maxDist,
        out float tHit, out SN.Vector3 normal)
    {
        tHit = maxDist;
        normal = SN.Vector3.UnitY;
        bool hit = false;
        var ab = b - a;
        float abLen2 = SN.Vector3.Dot(ab, ab);
        if (abLen2 > 1e-8f)
        {
            var oc = origin - a;
            float dirDotAb = SN.Vector3.Dot(dir, ab);
            float ocDotAb = SN.Vector3.Dot(oc, ab);
            var dirPerp = dir * abLen2 - ab * dirDotAb;
            var ocPerp = oc * abLen2 - ab * ocDotAb;
            float A = SN.Vector3.Dot(dirPerp, dirPerp);
            float B = 2f * SN.Vector3.Dot(dirPerp, ocPerp);
            float C = SN.Vector3.Dot(ocPerp, ocPerp) - radius * radius * abLen2 * abLen2;
            if (A > 1e-8f)
            {
                float disc = B * B - 4f * A * C;
                if (disc >= 0f)
                {
                    float s = MathF.Sqrt(disc);
                    float inv = 0.5f / A;
                    if (TryCylinderHit((-B - s) * inv, origin, dir, a, ab, abLen2, ref tHit, ref normal))
                        hit = true;
                    if (TryCylinderHit((-B + s) * inv, origin, dir, a, ab, abLen2, ref tHit, ref normal))
                        hit = true;
                }
            }
        }

        if (RaySphere(origin, dir, a, radius, tHit, out float ts, out var ns))
        {
            tHit = ts;
            normal = ns;
            hit = true;
        }
        if (RaySphere(origin, dir, b, radius, tHit, out ts, out ns))
        {
            tHit = ts;
            normal = ns;
            hit = true;
        }
        return hit;
    }

    static bool TryCylinderHit(float t, SN.Vector3 origin, SN.Vector3 dir, SN.Vector3 a, SN.Vector3 ab, float abLen2,
        ref float tHit, ref SN.Vector3 normal)
    {
        if (t < 0f || t > tHit || abLen2 <= 1e-8f) return false;
        var p = origin + dir * t;
        float u = SN.Vector3.Dot(p - a, ab) / abLen2;
        if (u < 0f || u > 1f) return false;
        var nrm = p - (a + ab * u);
        normal = nrm.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(nrm) : SN.Vector3.UnitY;
        tHit = t;
        return true;
    }

    public static float DistancePointToSegment(SN.Vector3 p, SN.Vector3 a, SN.Vector3 b, out SN.Vector3 closest)
    {
        var ab = b - a;
        float len2 = ab.LengthSquared();
        float u = len2 > 1e-8f ? Math.Clamp(SN.Vector3.Dot(p - a, ab) / len2, 0f, 1f) : 0f;
        closest = a + ab * u;
        return SN.Vector3.Distance(p, closest);
    }

    /// <summary>Closest points between segments [p1, q1] and [p2, q2] (Ericson, RTCD 5.1.9).</summary>
    public static void ClosestPointsOnSegments(
        SN.Vector3 p1, SN.Vector3 q1, SN.Vector3 p2, SN.Vector3 q2,
        out SN.Vector3 c1, out SN.Vector3 c2)
    {
        var d1 = q1 - p1;
        var d2 = q2 - p2;
        var r = p1 - p2;
        float a = SN.Vector3.Dot(d1, d1);
        float e = SN.Vector3.Dot(d2, d2);
        float f = SN.Vector3.Dot(d2, r);
        float s, t;
        if (a <= 1e-8f && e <= 1e-8f)
        {
            c1 = p1;
            c2 = p2;
            return;
        }
        if (a <= 1e-8f)
        {
            s = 0f;
            t = Math.Clamp(f / e, 0f, 1f);
        }
        else
        {
            float c = SN.Vector3.Dot(d1, r);
            if (e <= 1e-8f)
            {
                t = 0f;
                s = Math.Clamp(-c / a, 0f, 1f);
            }
            else
            {
                float b = SN.Vector3.Dot(d1, d2);
                float denom = a * e - b * b;
                s = denom > 1e-8f ? Math.Clamp((b * f - c * e) / denom, 0f, 1f) : 0f;
                t = (b * s + f) / e;
                if (t < 0f)
                {
                    t = 0f;
                    s = Math.Clamp(-c / a, 0f, 1f);
                }
                else if (t > 1f)
                {
                    t = 1f;
                    s = Math.Clamp((b - c) / a, 0f, 1f);
                }
            }
        }
        c1 = p1 + d1 * s;
        c2 = p2 + d2 * t;
    }

    /// <summary>Closest point on triangle abc to p (Ericson, RTCD 5.1.5).</summary>
    public static SN.Vector3 ClosestPointOnTriangle(SN.Vector3 p, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
    {
        var ab = b - a;
        var ac = c - a;
        var ap = p - a;
        float d1 = SN.Vector3.Dot(ab, ap);
        float d2 = SN.Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return a;

        var bp = p - b;
        float d3 = SN.Vector3.Dot(ab, bp);
        float d4 = SN.Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return b;

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            return a + ab * (d1 / (d1 - d3));

        var cp = p - c;
        float d5 = SN.Vector3.Dot(ab, cp);
        float d6 = SN.Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return c;

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            return a + ac * (d2 / (d2 - d6));

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
            return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));

        float denom = va + vb + vc;
        if (MathF.Abs(denom) < 1e-20f) return a;
        float inv = 1f / denom;
        return a + ab * (vb * inv) + ac * (vc * inv);
    }

    /// <summary>Closest points between segment [p, q] and triangle abc. Returns the distance.</summary>
    public static float ClosestPointsSegmentTriangle(SN.Vector3 p, SN.Vector3 q, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c,
        out SN.Vector3 onSegment, out SN.Vector3 onTriangle)
    {
        var d = q - p;
        if (d.LengthSquared() > 1e-12f && RayTriangle(p, d, a, b, c, out float s) && s <= 1f)
        {
            onSegment = onTriangle = p + d * s;
            return 0f;
        }

        onSegment = p;
        onTriangle = ClosestPointOnTriangle(p, a, b, c);
        float best = SN.Vector3.DistanceSquared(onSegment, onTriangle);

        var tq = ClosestPointOnTriangle(q, a, b, c);
        float dq = SN.Vector3.DistanceSquared(q, tq);
        if (dq < best) { best = dq; onSegment = q; onTriangle = tq; }

        for (int e = 0; e < 3; e++)
        {
            var e0 = e == 0 ? a : e == 1 ? b : c;
            var e1 = e == 0 ? b : e == 1 ? c : a;
            ClosestPointsOnSegments(p, q, e0, e1, out var x, out var y);
            float de = SN.Vector3.DistanceSquared(x, y);
            if (de < best) { best = de; onSegment = x; onTriangle = y; }
        }
        return MathF.Sqrt(best);
    }
}
