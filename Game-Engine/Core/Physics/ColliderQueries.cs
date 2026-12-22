#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics;

/// <summary>Narrow-phase tests against a single collider.</summary>
public static class ColliderQueries
{
    /// <summary>
    /// Convex query/collider shape: an oriented box, or a segment inflated by a radius
    /// (a sphere when both ends coincide, a ray when the radius is zero).
    /// </summary>
    public readonly struct Shape
    {
        public readonly bool IsBox;
        public readonly OrientedBox Box;
        public readonly SN.Vector3 A, B;
        public readonly float Radius;

        Shape(bool isBox, in OrientedBox box, SN.Vector3 a, SN.Vector3 b, float radius)
        {
            IsBox = isBox;
            Box = box;
            A = a;
            B = b;
            Radius = radius;
        }

        public static Shape Sphere(SN.Vector3 center, float radius) => new(false, default, center, center, MathF.Max(0f, radius));
        public static Shape Capsule(SN.Vector3 a, SN.Vector3 b, float radius) => new(false, default, a, b, MathF.Max(0f, radius));
        public static Shape FromBox(in OrientedBox box) => new(true, box, box.Center, box.Center, 0f);

        public bool IsPoint => !IsBox && (B - A).LengthSquared() < 1e-12f;

        public void GetAabb(out SN.Vector3 min, out SN.Vector3 max)
        {
            if (IsBox)
            {
                Box.GetAabb(out min, out max);
                return;
            }
            var r = new SN.Vector3(Radius);
            min = SN.Vector3.Min(A, B) - r;
            max = SN.Vector3.Max(A, B) + r;
        }
    }

    /// <summary>Exact shape for box, sphere and capsule colliders. False for mesh, planet and unknown colliders.</summary>
    public static bool TryGetShape(Collider c, out Shape shape)
    {
        switch (c)
        {
            case BoxCollider box:
                shape = Shape.FromBox(box.GetWorldBox());
                return true;
            case SphereCollider sphere:
                sphere.GetWorldSphere(out var sc, out float sr);
                shape = Shape.Sphere(sc, sr);
                return true;
            case CapsuleCollider capsule:
                capsule.GetWorldCapsule(out var a, out var b, out float cr);
                shape = Shape.Capsule(a, b, MathF.Max(0.001f, cr));
                return true;
            default:
                shape = default;
                return false;
        }
    }

    static bool NormalizeDir(ref SN.Vector3 dir)
    {
        float len2 = dir.LengthSquared();
        if (len2 < 1e-12f || !float.IsFinite(len2)) return false;
        if (MathF.Abs(len2 - 1f) > 1e-5f) dir /= MathF.Sqrt(len2);
        return true;
    }

    static CollisionWorld.RaycastHit MakeHit(Collider c, SN.Vector3 point, SN.Vector3 normal, float distance)
        => new CollisionWorld.RaycastHit { Point = point, Normal = normal, Distance = distance, Collider = c };

    // ── Ray / casts ──

    /// <summary>Ray vs collider. A ray starting inside a box, sphere or capsule reports Distance 0.</summary>
    public static bool Raycast(Collider c, SN.Vector3 origin, SN.Vector3 dir, float maxDist,
        out CollisionWorld.RaycastHit hit)
    {
        hit = default;
        if (c is PlanetCollider || !NormalizeDir(ref dir)) return false;

        if (c is MeshCollider mesh)
            return RaycastMesh(mesh, origin, dir, maxDist, out hit);

        if (TryGetShape(c, out var target))
        {
            if (!Cast(Shape.Sphere(origin, 0f), dir, maxDist, target, out float t, out var n, out var p)) return false;
            hit = MakeHit(c, p, n, t);
            return true;
        }

        var aabb = c.GetWorldAABB();
        if (!GeometryQueries.RayAABB(origin, dir, aabb.Min, aabb.Max, out float ta, out var na) || ta < 0f || ta > maxDist)
            return false;
        hit = MakeHit(c, origin + dir * ta, na, ta);
        return true;
    }

    /// <summary>
    /// Sphere sweep vs collider. Exact for box, sphere and capsule colliders; mesh colliders use the triangle-plane approximation.
    /// <see cref="CollisionWorld.RaycastHit.Point"/> is the contact point on the collider for primitives.
    /// </summary>
    public static bool SphereCast(Collider c, SN.Vector3 origin, SN.Vector3 dir, float radius, float maxDist,
        out CollisionWorld.RaycastHit hit)
    {
        hit = default;
        if (c is PlanetCollider || !NormalizeDir(ref dir)) return false;

        if (c is MeshCollider mesh)
            return SphereCastMesh(mesh, origin, dir, radius, maxDist, out hit);

        if (TryGetShape(c, out var target))
        {
            if (!Cast(Shape.Sphere(origin, radius), dir, maxDist, target, out float t, out var n, out var p)) return false;
            hit = MakeHit(c, p, n, t);
            return true;
        }

        var aabb = c.GetWorldAABB();
        var expand = new SN.Vector3(radius);
        if (!GeometryQueries.RayAABB(origin, dir, aabb.Min - expand, aabb.Max + expand, out float ta, out var na)
            || ta < 0f || ta > maxDist)
            return false;
        hit = MakeHit(c, origin + dir * ta - na * radius, na, ta);
        return true;
    }

    public static bool CapsuleCast(Collider c, SN.Vector3 p0, SN.Vector3 p1, float radius, SN.Vector3 dir, float maxDist,
        out CollisionWorld.RaycastHit hit, SN.Vector3 slopeUp = default, float walkableSlopeDot = 0f)
    {
        hit = default;
        if (c is PlanetCollider || !NormalizeDir(ref dir)) return false;

        if (c is MeshCollider mesh)
            return CapsuleCastMesh(mesh, p0, p1, radius, dir, maxDist, out hit, slopeUp, walkableSlopeDot);

        if (TryGetShape(c, out var target))
        {
            if (!Cast(Shape.Capsule(p0, p1, radius), dir, maxDist, target, out float t, out var n, out var p)) return false;
            hit = MakeHit(c, p, n, t);
            return true;
        }

        var mid = (p0 + p1) * 0.5f;
        return SphereCast(c, mid, dir, radius + SN.Vector3.Distance(p0, p1) * 0.5f, maxDist, out hit);
    }

    /// <summary>Oriented box sweep vs collider (swept SAT for boxes and mesh triangles).</summary>
    public static bool BoxCast(Collider c, in OrientedBox box, SN.Vector3 dir, float maxDist,
        out CollisionWorld.RaycastHit hit)
    {
        hit = default;
        if (c is PlanetCollider || !NormalizeDir(ref dir)) return false;

        if (c is MeshCollider mesh)
            return BoxCastMesh(mesh, box, dir, maxDist, out hit);

        Shape target;
        if (!TryGetShape(c, out target))
        {
            var aabb = c.GetWorldAABB();
            target = Shape.FromBox(new OrientedBox((aabb.Min + aabb.Max) * 0.5f, (aabb.Max - aabb.Min) * 0.5f, SN.Quaternion.Identity));
        }
        if (!Cast(Shape.FromBox(box), dir, maxDist, target, out float t, out var n, out var p)) return false;
        hit = MakeHit(c, p, n, t);
        return true;
    }

    /// <summary>
    /// Sweep <paramref name="caster"/> along unit <paramref name="dir"/> against <paramref name="target"/>.
    /// Normal is the target's surface normal facing the caster; point is the contact on the target.
    /// Shapes that already overlap report t = 0.
    /// </summary>
    public static bool Cast(in Shape caster, SN.Vector3 dir, float maxDist, in Shape target,
        out float t, out SN.Vector3 normal, out SN.Vector3 point)
    {
        t = 0f;
        normal = default;
        point = default;
        if (maxDist < 0f) return false;

        if (caster.IsBox && target.IsBox)
        {
            if (!OrientedBox.Sweep(caster.Box, dir, maxDist, target.Box, out t, out normal)) return false;
            point = target.Box.ClosestPoint(caster.Box.Center + dir * t);
            return true;
        }

        if (target.IsBox && caster.IsPoint)
        {
            if (!target.Box.RaycastRounded(caster.A, dir, caster.Radius, maxDist, out t, out normal)) return false;
            var center = caster.A + dir * t;
            point = t > 0f ? center - normal * caster.Radius : target.Box.ClosestPoint(center);
            return true;
        }

        if (caster.IsBox && target.IsPoint)
        {
            if (!caster.Box.RaycastRounded(target.A, -dir, target.Radius, maxDist, out t, out var n)) return false;
            normal = -n;
            point = t > 0f ? target.A + normal * target.Radius : target.A;
            return true;
        }

        if (!caster.IsBox && !target.IsBox)
        {
            if (caster.IsPoint)
            {
                if (!RayInflatedSegment(caster.A, dir, target.A, target.B, caster.Radius + target.Radius, maxDist, out t, out normal))
                    return false;
                point = caster.A + dir * t - normal * caster.Radius;
                return true;
            }
            if (target.IsPoint)
            {
                if (!RayInflatedSegment(target.A, -dir, caster.A, caster.B, caster.Radius + target.Radius, maxDist, out t, out var n))
                    return false;
                normal = -n;
                point = target.A + normal * target.Radius;
                return true;
            }
        }

        return ConservativeCast(caster, dir, maxDist, target, out t, out normal, out point);
    }

    static bool RayInflatedSegment(SN.Vector3 origin, SN.Vector3 dir, SN.Vector3 a, SN.Vector3 b, float radius, float maxDist,
        out float t, out SN.Vector3 normal)
    {
        float d = GeometryQueries.DistancePointToSegment(origin, a, b, out var closest);
        if (d <= radius)
        {
            t = 0f;
            normal = d > 1e-6f ? (origin - closest) / d : -dir;
            return true;
        }
        return GeometryQueries.RayCapsule(origin, dir, a, b, MathF.Max(radius, 1e-6f), maxDist, out t, out normal);
    }

    /// <summary>
    /// Conservative advancement: step by the current separation (safe for unit-speed convex motion)
    /// until contact. The separation is convex in t, so growth means the shapes are diverging.
    /// </summary>
    static bool ConservativeCast(in Shape caster, SN.Vector3 dir, float maxDist, in Shape target,
        out float t, out SN.Vector3 normal, out SN.Vector3 point)
    {
        const float contact = 1e-4f;
        t = 0f;
        float prev = float.PositiveInfinity;
        for (int i = 0; i < 64; i++)
        {
            float d = Separation(caster, dir * t, target, dir, out normal, out point);
            if (d <= contact) return true;
            if (d >= prev - 1e-6f) return false;
            prev = d;
            t += d;
            if (t > maxDist) return false;
        }
        normal = default;
        point = default;
        return false;
    }

    /// <summary>Signed separation between <paramref name="a"/> (translated) and <paramref name="b"/> (≤ 0 when touching).</summary>
    static float Separation(in Shape a, SN.Vector3 offset, in Shape b, SN.Vector3 dir, out SN.Vector3 normalBtoA, out SN.Vector3 pointOnB)
    {
        SN.Vector3 onA, onB;
        float radiusA = a.IsBox ? 0f : a.Radius;
        float radiusB = b.IsBox ? 0f : b.Radius;
        if (!a.IsBox && !b.IsBox)
            GeometryQueries.ClosestPointsOnSegments(a.A + offset, a.B + offset, b.A, b.B, out onA, out onB);
        else if (!a.IsBox)
            b.Box.ClosestPointsToSegment(a.A + offset, a.B + offset, out onA, out onB);
        else if (!b.IsBox)
        {
            a.Box.ClosestPointsToSegment(b.A - offset, b.B - offset, out var segShifted, out var boxLocal);
            onB = segShifted + offset;
            onA = boxLocal + offset;
        }
        else
        {
            OrientedBox.Sweep(a.Box, dir, 0f, b.Box, out _, out normalBtoA);
            pointOnB = b.Box.ClosestPoint(a.Box.Center + offset);
            return 0f;
        }

        var delta = onA - onB;
        float len = delta.Length();
        normalBtoA = len > 1e-6f ? delta / len : -dir;
        pointOnB = onB + normalBtoA * radiusB;
        return len - radiusA - radiusB;
    }

    // ── Overlaps ──

    /// <summary>True when <paramref name="query"/> touches collider <paramref name="c"/> (mesh colliders test their surface triangles).</summary>
    public static bool Overlap(Collider c, in Shape query)
    {
        if (c is PlanetCollider) return false;
        if (c is MeshCollider mesh) return OverlapMesh(mesh, query);
        if (TryGetShape(c, out var target)) return ShapesOverlap(query, target);
        var aabb = c.GetWorldAABB();
        query.GetAabb(out var qMin, out var qMax);
        return AabbOverlap(aabb.Min, aabb.Max, qMin, qMax);
    }

    /// <summary>Exact overlap between two colliders. Mesh vs mesh falls back to AABBs.</summary>
    public static bool Overlap(Collider a, Collider b)
    {
        if (a is PlanetCollider || b is PlanetCollider) return false;
        if (TryGetShape(a, out var sa)) return Overlap(b, sa);
        if (TryGetShape(b, out var sb)) return Overlap(a, sb);
        var aa = a.GetWorldAABB();
        var bb = b.GetWorldAABB();
        return AabbOverlap(aa.Min, aa.Max, bb.Min, bb.Max);
    }

    public static bool ShapesOverlap(in Shape a, in Shape b)
    {
        if (a.IsBox && b.IsBox) return OrientedBox.Intersect(a.Box, b.Box, out _, out _);
        if (a.IsBox) return a.Box.ClosestPointsToSegment(b.A, b.B, out _, out _) <= b.Radius;
        if (b.IsBox) return b.Box.ClosestPointsToSegment(a.A, a.B, out _, out _) <= a.Radius;
        GeometryQueries.ClosestPointsOnSegments(a.A, a.B, b.A, b.B, out var ca, out var cb);
        float r = a.Radius + b.Radius;
        return SN.Vector3.DistanceSquared(ca, cb) <= r * r;
    }

    static bool AabbOverlap(SN.Vector3 aMin, SN.Vector3 aMax, SN.Vector3 bMin, SN.Vector3 bMax)
        => aMin.X <= bMax.X && aMax.X >= bMin.X
        && aMin.Y <= bMax.Y && aMax.Y >= bMin.Y
        && aMin.Z <= bMax.Z && aMax.Z >= bMin.Z;

    /// <summary>Closest point on <paramref name="c"/> to <paramref name="point"/> (see <see cref="Collider.ClosestPoint"/>).</summary>
    public static SN.Vector3 ClosestPoint(Collider c, SN.Vector3 point) => c.ClosestPoint(point);

    // ── Mesh helpers ──

    static readonly List<int> TriScratch = new(128);

    interface ITriangleVisitor
    {
        /// <summary>Return false to stop the walk.</summary>
        bool Visit(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c);
    }

    static void VisitTriangles<T>(MeshCollider mesh, SN.Vector3 qMin, SN.Vector3 qMax, ref T visitor)
        where T : struct, ITriangleVisitor
        => VisitTriangles(mesh, qMin, qMax, -1f, ref visitor);

    /// <summary>
    /// Visit world-space triangles near the query. With <paramref name="segmentPad"/> ≥ 0, <paramref name="p0"/>–<paramref name="p1"/>
    /// is a segment inflated by that pad; otherwise they are the min/max of an AABB.
    /// </summary>
    static void VisitTriangles<T>(MeshCollider mesh, SN.Vector3 p0, SN.Vector3 p1, float segmentPad, ref T visitor)
        where T : struct, ITriangleVisitor
    {
        foreach (var (m, world) in mesh.TargetMeshesWorld())
        {
            var tris = m.TriIndices;
            var verts = m.Vertices;
            if (tris == null || verts == null) continue;
            TriScratch.Clear();
            if (segmentPad >= 0f)
                MeshSpatialIndex.For(m).QueryWorldSegment(world, p0, p1, segmentPad, TriScratch);
            else
                MeshSpatialIndex.For(m).QueryWorldAabb(world, p0, p1, TriScratch);
            for (int n = 0; n < TriScratch.Count; n++)
            {
                int i = TriScratch[n];
                if ((uint)(i + 2) >= (uint)tris.Length) continue;
                int ia = tris[i], ib = tris[i + 1], ic = tris[i + 2];
                if ((uint)ia >= (uint)verts.Length || (uint)ib >= (uint)verts.Length || (uint)ic >= (uint)verts.Length) continue;
                if (!visitor.Visit(SN.Vector3.Transform(verts[ia], world), SN.Vector3.Transform(verts[ib], world),
                        SN.Vector3.Transform(verts[ic], world)))
                    return;
            }
        }
    }

    struct OverlapVisitor : ITriangleVisitor
    {
        public Shape Query;
        public bool Hit;

        public bool Visit(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            Hit = Query.IsBox
                ? OrientedBox.IntersectTriangle(Query.Box, a, b, c)
                : GeometryQueries.ClosestPointsSegmentTriangle(Query.A, Query.B, a, b, c, out _, out _) <= Query.Radius;
            return !Hit;
        }
    }

    static bool OverlapMesh(MeshCollider mesh, in Shape query)
    {
        query.GetAabb(out var qMin, out var qMax);
        var aabb = mesh.GetWorldAABB();
        if (!AabbOverlap(aabb.Min, aabb.Max, qMin, qMax)) return false;
        var v = new OverlapVisitor { Query = query };
        VisitTriangles(mesh, qMin, qMax, ref v);
        return v.Hit;
    }

    struct ClosestVisitor : ITriangleVisitor
    {
        public SN.Vector3 Point;
        public SN.Vector3 Best;
        public float BestSq;

        public bool Visit(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            var q = GeometryQueries.ClosestPointOnTriangle(Point, a, b, c);
            float d = SN.Vector3.DistanceSquared(q, Point);
            if (d < BestSq)
            {
                BestSq = d;
                Best = q;
            }
            return true;
        }
    }

    /// <summary>Closest point on the mesh surface. Widens the triangle search until the result is provably nearest.</summary>
    public static bool ClosestPointOnMesh(MeshCollider mesh, SN.Vector3 point, out SN.Vector3 closest)
    {
        closest = point;
        var aabb = mesh.GetWorldAABB();
        var size = aabb.Max - aabb.Min;
        float diag = size.Length();
        float toBox = SN.Vector3.Distance(SN.Vector3.Clamp(point, aabb.Min, aabb.Max), point);
        float farthest = SN.Vector3.Distance(point, (aabb.Min + aabb.Max) * 0.5f) + diag * 0.5f;
        float radius = toBox + MathF.Max(diag / 64f, 1e-3f);

        var v = new ClosestVisitor { Point = point, BestSq = float.PositiveInfinity };
        for (int pass = 0; pass < 24; pass++)
        {
            var r = new SN.Vector3(radius);
            VisitTriangles(mesh, point - r, point + r, ref v);
            // Any triangle nearer than the best hit intersects the queried cube.
            if (v.BestSq <= radius * radius || radius >= farthest)
                break;
            radius *= 2f;
        }
        if (float.IsPositiveInfinity(v.BestSq)) return false;
        closest = v.Best;
        return true;
    }

    struct RayVisitor : ITriangleVisitor
    {
        public SN.Vector3 Origin, Dir;
        public float Best;
        public SN.Vector3 Normal;
        public bool Found;

        public bool Visit(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            if (!GeometryQueries.RayTriangle(Origin, Dir, a, b, c, out float t) || t > Best)
                return true;
            Best = t;
            var nrm = SN.Vector3.Cross(b - a, c - a);
            if (nrm.LengthSquared() > 1e-12f) Normal = SN.Vector3.Normalize(nrm);
            if (SN.Vector3.Dot(Normal, Dir) > 0f) Normal = -Normal;
            Found = true;
            return true;
        }
    }

    static bool RaycastMesh(MeshCollider mesh, SN.Vector3 origin, SN.Vector3 dir, float maxDist,
        out CollisionWorld.RaycastHit hit)
    {
        hit = default;
        var v = new RayVisitor { Origin = origin, Dir = dir, Best = maxDist, Normal = SN.Vector3.UnitY };
        VisitTriangles(mesh, origin, origin + dir * maxDist, 0f, ref v);
        if (!v.Found) return false;
        hit = MakeHit(mesh, origin + dir * v.Best, v.Normal, v.Best);
        return true;
    }

    struct SphereCastVisitor : ITriangleVisitor
    {
        public SN.Vector3 Origin, Dir;
        public float Radius, Best;
        public SN.Vector3 Normal;
        public bool Found;

        public bool Visit(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            if (!GeometryQueries.SphereCastTriangle(Origin, Dir, Radius, a, b, c, Best, out float t, out var nrm))
                return true;
            Best = t;
            Normal = nrm;
            Found = true;
            return true;
        }
    }

    static bool SphereCastMesh(MeshCollider mesh, SN.Vector3 origin, SN.Vector3 dir, float radius, float maxDist,
        out CollisionWorld.RaycastHit hit)
    {
        hit = default;
        var v = new SphereCastVisitor { Origin = origin, Dir = dir, Radius = radius, Best = maxDist, Normal = SN.Vector3.UnitY };
        VisitTriangles(mesh, origin, origin + dir * maxDist, Math.Max(0.01f, radius), ref v);
        if (!v.Found) return false;
        hit = MakeHit(mesh, origin + dir * v.Best - v.Normal * radius, v.Normal, v.Best);
        return true;
    }

    struct BoxCastVisitor : ITriangleVisitor
    {
        public OrientedBox Box;
        public SN.Vector3 Dir;
        public float Best;
        public SN.Vector3 Normal, Point;
        public bool Found;

        public bool Visit(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            if (!OrientedBox.SweepTriangle(Box, Dir, Best, a, b, c, out float t, out var n) || t > Best)
                return true;
            Best = t;
            Normal = n;
            Point = GeometryQueries.ClosestPointOnTriangle(Box.Center + Dir * t, a, b, c);
            Found = true;
            return true;
        }
    }

    static bool BoxCastMesh(MeshCollider mesh, in OrientedBox box, SN.Vector3 dir, float maxDist,
        out CollisionWorld.RaycastHit hit)
    {
        hit = default;
        box.GetAabb(out var bMin, out var bMax);
        var delta = dir * maxDist;
        var qMin = bMin + SN.Vector3.Min(delta, SN.Vector3.Zero);
        var qMax = bMax + SN.Vector3.Max(delta, SN.Vector3.Zero);
        var v = new BoxCastVisitor { Box = box, Dir = dir, Best = maxDist };
        VisitTriangles(mesh, qMin, qMax, ref v);
        if (!v.Found) return false;
        hit = MakeHit(mesh, v.Point, v.Normal, v.Best);
        return true;
    }

    struct CapsuleCastVisitor : ITriangleVisitor
    {
        public SN.Vector3 P0, P1, Dir, SlopeUp;
        public float Radius, Best, WalkableSlopeDot;
        public bool Landmark, SkipWalkable, Found;
        public SN.Vector3 Normal;

        public bool Visit(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            if (SkipWalkable && !Landmark)
            {
                var face = SN.Vector3.Cross(b - a, c - a);
                float fl = face.LengthSquared();
                if (fl > 1e-12f && MathF.Abs(SN.Vector3.Dot(face / MathF.Sqrt(fl), SlopeUp)) >= WalkableSlopeDot)
                    return true;
            }
            bool intersects = Landmark
                ? CastCapsuleAgainstLandmarkTriangle(P0, P1, Radius, Dir, a, b, c, Best, out float t, out var nrm)
                : GeometryQueries.CapsuleCastTriangle(P0, P1, Radius, Dir, a, b, c, Best, out t, out nrm);
            if (!intersects) return true;
            Best = t;
            Normal = nrm;
            Found = true;
            return true;
        }
    }

    static bool CapsuleCastMesh(MeshCollider mesh, SN.Vector3 p0, SN.Vector3 p1, float radius, SN.Vector3 dir, float maxDist,
        out CollisionWorld.RaycastHit hit, SN.Vector3 slopeUp = default, float walkableSlopeDot = 0f)
    {
        hit = default;
        var delta = dir * maxDist;
        var pad = new SN.Vector3(Math.Max(0.01f, radius) + 0.002f);
        var qMin = SN.Vector3.Min(p0, p1) + SN.Vector3.Min(delta, SN.Vector3.Zero) - pad;
        var qMax = SN.Vector3.Max(p0, p1) + SN.Vector3.Max(delta, SN.Vector3.Zero) + pad;
        bool skipWalkable = walkableSlopeDot > 0.05f && slopeUp.LengthSquared() > 0.5f;
        var v = new CapsuleCastVisitor
        {
            P0 = p0,
            P1 = p1,
            Dir = dir,
            Radius = radius,
            Best = maxDist,
            Normal = SN.Vector3.UnitY,
            Landmark = LandmarkSolid.IsOn(mesh.gameObject),
            SkipWalkable = skipWalkable,
            SlopeUp = skipWalkable ? SN.Vector3.Normalize(slopeUp) : slopeUp,
            WalkableSlopeDot = walkableSlopeDot,
        };
        VisitTriangles(mesh, qMin, qMax, ref v);
        if (!v.Found) return false;
        hit = MakeHit(mesh, p0 + dir * v.Best, v.Normal, v.Best);
        return true;
    }

    static bool CastCapsuleAgainstLandmarkTriangle(SN.Vector3 p0, SN.Vector3 p1, float radius, SN.Vector3 dir,
        SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, float maxDist, out float t, out SN.Vector3 normal)
    {
        t = 0f;
        normal = default;
        var face = SN.Vector3.Cross(b - a, c - a);
        if (face.LengthSquared() < 1e-12f) return false;
        face = SN.Vector3.Normalize(face);

        // Advance against the closest-feature separating plane. This tests the entire
        // capsule against the actual triangle edges, without inflating large door jambs.
        for (int i = 0; i < 16; i++)
        {
            var start = p0 + dir * t;
            var end = p1 + dir * t;
            var separation = SegmentTriangleSeparation(start, end, a, b, c, face);
            float dist = separation.Length();
            normal = dist > 1e-5f ? separation / dist
                : SN.Vector3.Dot((start + end) * 0.5f - a, face) < 0f ? -face : face;

            float approach = -SN.Vector3.Dot(dir, normal);
            // Existing contact must not block motion away or along the surface.
            if (approach <= 1e-5f) return false;
            float gap = dist - radius;
            if (gap <= 0.001f) return true;
            t += gap / approach;
            if (t > maxDist) return false;
        }
        return false;
    }

    static SN.Vector3 SegmentTriangleSeparation(SN.Vector3 p, SN.Vector3 q,
        SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, SN.Vector3 face)
    {
        if (GeometryQueries.RayTriangle(p, q - p, a, b, c, out float s) && s <= 1f)
            return SN.Vector3.Zero;

        var closest = new SN.Vector3(float.PositiveInfinity);
        float distanceSq = float.PositiveInfinity;

        var pOffset = face * SN.Vector3.Dot(p - a, face);
        if (GeometryQueries.PointInTriangleExpanded(p - pOffset, a, b, c, 0f)) Keep(pOffset, ref closest, ref distanceSq);
        var qOffset = face * SN.Vector3.Dot(q - a, face);
        if (GeometryQueries.PointInTriangleExpanded(q - qOffset, a, b, c, 0f)) Keep(qOffset, ref closest, ref distanceSq);
        GeometryQueries.ClosestPointsOnSegments(p, q, a, b, out var x, out var y);
        Keep(x - y, ref closest, ref distanceSq);
        GeometryQueries.ClosestPointsOnSegments(p, q, b, c, out x, out y);
        Keep(x - y, ref closest, ref distanceSq);
        GeometryQueries.ClosestPointsOnSegments(p, q, c, a, out x, out y);
        Keep(x - y, ref closest, ref distanceSq);
        return closest;

        static void Keep(SN.Vector3 offset, ref SN.Vector3 closest, ref float distanceSq)
        {
            float d = offset.LengthSquared();
            if (d >= distanceSq) return;
            closest = offset;
            distanceSq = d;
        }
    }

    /// <summary>
    /// Push the first capsule out of the second. False when they do not overlap.
    /// </summary>
    public static bool TrySeparateCapsules(
        SN.Vector3 a0, SN.Vector3 b0, float r0,
        SN.Vector3 a1, SN.Vector3 b1, float r1,
        out SN.Vector3 push)
    {
        push = default;
        GeometryQueries.ClosestPointsOnSegments(a0, b0, a1, b1, out var c0, out var c1);
        var away = c0 - c1;
        float dist = away.Length();
        float need = MathF.Max(0.001f, r0) + MathF.Max(0.001f, r1);
        if (dist >= need)
            return false;

        SN.Vector3 n;
        if (dist > 1e-5f)
            n = away / dist;
        else
        {
            var axis = b0 - a0;
            if (axis.LengthSquared() < 1e-8f)
                axis = SN.Vector3.UnitY;
            var side = SN.Vector3.Cross(axis, MathF.Abs(axis.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX);
            n = side.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(side) : SN.Vector3.UnitX;
        }

        push = n * (need - dist + 0.001f);
        return true;
    }

    // ── Heightmap terrain ──

    readonly struct Heightfield
    {
        public readonly float[] Heights;
        public readonly bool[]? Holes;
        public readonly int ResX, ResZ;
        public readonly float HalfX, HalfZ, CellX, CellZ, HeightScale;
        public readonly SN.Matrix4x4 World, Inverse, NormalMatrix;

        Heightfield(Terrain t, SN.Matrix4x4 world, SN.Matrix4x4 inverse)
        {
            Heights = t.Heights;
            Holes = t.Holes;
            ResX = t.ResX;
            ResZ = t.ResZ;
            HalfX = t.SizeX * 0.5f;
            HalfZ = t.SizeZ * 0.5f;
            CellX = t.SizeX / (ResX - 1);
            CellZ = t.SizeZ / (ResZ - 1);
            HeightScale = t.HeightScale;
            World = world;
            Inverse = inverse;
            NormalMatrix = SN.Matrix4x4.Transpose(inverse);
        }

        public static bool TryCreate(Terrain t, out Heightfield hf)
        {
            hf = default;
            if (t?.gameObject == null) return false;
            var h = t.Heights;
            if (h == null || t.ResX < 2 || t.ResZ < 2 || h.Length < t.ResX * t.ResZ) return false;
            if (!(t.SizeX > 1e-6f) || !(t.SizeZ > 1e-6f)) return false;
            var world = SceneGraphUtil.AccumulateWorld(t.gameObject);
            if (!SN.Matrix4x4.Invert(world, out var inv)) return false;
            hf = new Heightfield(t, world, inv);
            return true;
        }

        public bool CellIsHole(int ix, int iz)
        {
            var holes = Holes;
            if (holes == null || holes.Length < ResX * ResZ) return false;
            int i = iz * ResX + ix;
            return holes[i] || holes[i + 1] || holes[i + ResX] || holes[i + ResX + 1];
        }

        /// <summary>Bilinear height and local-space slope at local (x, z). False outside the grid or over a hole.</summary>
        public bool Sample(float lx, float lz, out float height, out SN.Vector3 localNormal)
        {
            height = 0f;
            localNormal = SN.Vector3.UnitY;
            float gx = (lx + HalfX) / CellX;
            float gz = (lz + HalfZ) / CellZ;
            if (!(gx >= 0f && gx <= ResX - 1 && gz >= 0f && gz <= ResZ - 1)) return false;
            int ix = Math.Clamp((int)gx, 0, ResX - 2);
            int iz = Math.Clamp((int)gz, 0, ResZ - 2);
            if (CellIsHole(ix, iz)) return false;
            Patch(ix, iz, gx - ix, gz - iz, out height, out localNormal);
            return true;
        }

        public void Patch(int ix, int iz, float fx, float fz, out float height, out SN.Vector3 localNormal)
        {
            int i = iz * ResX + ix;
            float h00 = Heights[i], h10 = Heights[i + 1], h01 = Heights[i + ResX], h11 = Heights[i + ResX + 1];
            float d10 = h10 - h00, d01 = h01 - h00, k = h00 - h10 - h01 + h11;
            height = HeightScale * (h00 + d10 * fx + d01 * fz + k * fx * fz);
            float dx = HeightScale * (d10 + k * fz) / CellX;
            float dz = HeightScale * (d01 + k * fx) / CellZ;
            localNormal = new SN.Vector3(-dx, 1f, -dz);
        }

        public SN.Vector3 WorldNormal(SN.Vector3 localNormal)
        {
            var n = SN.Vector3.TransformNormal(localNormal, NormalMatrix);
            float len = n.Length();
            return len > 1e-12f ? n / len : SN.Vector3.UnitY;
        }

        /// <summary>World surface point and normal below/above <paramref name="world"/>; false off the terrain.</summary>
        public bool SurfaceAt(SN.Vector3 world, out SN.Vector3 surface, out SN.Vector3 normal, out bool below)
        {
            var l = SN.Vector3.Transform(world, Inverse);
            surface = default;
            normal = SN.Vector3.UnitY;
            below = false;
            if (!Sample(l.X, l.Z, out float h, out var ln)) return false;
            below = l.Y < h;
            surface = SN.Vector3.Transform(new SN.Vector3(l.X, h, l.Z), World);
            normal = WorldNormal(ln);
            return true;
        }
    }

    static bool ClipSlab(float o, float d, float min, float max, ref float t0, ref float t1)
    {
        if (MathF.Abs(d) < 1e-12f) return o >= min && o <= max;
        float a = (min - o) / d, b = (max - o) / d;
        if (a > b) (a, b) = (b, a);
        if (a > t0) t0 = a;
        if (b < t1) t1 = b;
        return t0 <= t1;
    }

    /// <summary>
    /// Ray vs heightmap terrain (top surface only, bilinear patches, holes respected).
    /// Walks the grid cells under the ray and solves each patch exactly.
    /// </summary>
    public static bool RaycastTerrain(Terrain terrain, SN.Vector3 origin, SN.Vector3 dir, float maxDist,
        out float distance, out SN.Vector3 point, out SN.Vector3 normal)
    {
        distance = 0f;
        point = default;
        normal = SN.Vector3.UnitY;
        if (!NormalizeDir(ref dir) || !Heightfield.TryCreate(terrain, out var hf)) return false;

        var lo = SN.Vector3.Transform(origin, hf.Inverse);
        var ld = SN.Vector3.TransformNormal(dir, hf.Inverse);
        float t0 = 0f, t1 = maxDist;
        if (!ClipSlab(lo.X, ld.X, -hf.HalfX, hf.HalfX, ref t0, ref t1)) return false;
        if (!ClipSlab(lo.Z, ld.Z, -hf.HalfZ, hf.HalfZ, ref t0, ref t1)) return false;

        var p0 = lo + ld * t0;
        int ix = Math.Clamp((int)MathF.Floor((p0.X + hf.HalfX) / hf.CellX), 0, hf.ResX - 2);
        int iz = Math.Clamp((int)MathF.Floor((p0.Z + hf.HalfZ) / hf.CellZ), 0, hf.ResZ - 2);
        int stepX = ld.X > 1e-12f ? 1 : ld.X < -1e-12f ? -1 : 0;
        int stepZ = ld.Z > 1e-12f ? 1 : ld.Z < -1e-12f ? -1 : 0;
        float tMaxX = stepX == 0 ? float.PositiveInfinity
            : ((stepX > 0 ? ix + 1 : ix) * hf.CellX - hf.HalfX - lo.X) / ld.X;
        float tMaxZ = stepZ == 0 ? float.PositiveInfinity
            : ((stepZ > 0 ? iz + 1 : iz) * hf.CellZ - hf.HalfZ - lo.Z) / ld.Z;
        float tDeltaX = stepX == 0 ? float.PositiveInfinity : hf.CellX / MathF.Abs(ld.X);
        float tDeltaZ = stepZ == 0 ? float.PositiveInfinity : hf.CellZ / MathF.Abs(ld.Z);

        float tEnter = t0;
        int guard = hf.ResX + hf.ResZ + 4;
        while (guard-- > 0)
        {
            float tExit = MathF.Min(t1, MathF.Min(tMaxX, tMaxZ));
            if (tExit >= tEnter && !hf.CellIsHole(ix, iz)
                && CellRay(hf, ix, iz, lo, ld, tEnter, tExit, out float th, out var ln))
            {
                distance = th;
                point = origin + dir * th;
                normal = hf.WorldNormal(ln);
                if (SN.Vector3.Dot(normal, dir) > 0f) normal = -normal;
                return true;
            }
            if (tExit >= t1) break;
            if (tMaxX < tMaxZ)
            {
                ix += stepX;
                tEnter = tMaxX;
                tMaxX += tDeltaX;
            }
            else
            {
                iz += stepZ;
                tEnter = tMaxZ;
                tMaxZ += tDeltaZ;
            }
            if (ix < 0 || ix > hf.ResX - 2 || iz < 0 || iz > hf.ResZ - 2) break;
        }
        return false;
    }

    /// <summary>First downward crossing of the ray through bilinear patch (ix, iz) between tEnter and tExit.</summary>
    static bool CellRay(in Heightfield hf, int ix, int iz, SN.Vector3 lo, SN.Vector3 ld, float tEnter, float tExit,
        out float tHit, out SN.Vector3 localNormal)
    {
        tHit = 0f;
        localNormal = SN.Vector3.UnitY;
        int i = iz * hf.ResX + ix;
        var h = hf.Heights;
        float h00 = h[i], h10 = h[i + 1], h01 = h[i + hf.ResX], h11 = h[i + hf.ResX + 1];
        float d10 = h10 - h00, d01 = h01 - h00, k = h00 - h10 - h01 + h11;
        float hs = hf.HeightScale;

        var pa = lo + ld * tEnter;
        float ax = (pa.X + hf.HalfX) / hf.CellX - ix;
        float az = (pa.Z + hf.HalfZ) / hf.CellZ - iz;
        float bx = ld.X / hf.CellX;
        float bz = ld.Z / hf.CellZ;

        // f(u) = rayY - surfaceY along the ray, a quadratic in u = t - tEnter.
        float c0 = pa.Y - hs * (h00 + d10 * ax + d01 * az + k * ax * az);
        float c1 = ld.Y - hs * (d10 * bx + d01 * bz + k * (ax * bz + az * bx));
        float c2 = -hs * k * bx * bz;
        float len = tExit - tEnter;
        const float eps = 1e-5f;

        float u = float.NaN;
        if (c0 <= 0f && c0 > -1e-4f * MathF.Max(1f, MathF.Abs(hs)) && c1 < 0f)
            u = 0f;
        else if (MathF.Abs(c2) < 1e-12f)
        {
            if (MathF.Abs(c1) > 1e-12f && c1 < 0f)
            {
                float r = -c0 / c1;
                if (r >= -eps && r <= len + eps) u = r;
            }
        }
        else
        {
            float disc = c1 * c1 - 4f * c2 * c0;
            if (disc >= 0f)
            {
                float sq = MathF.Sqrt(disc);
                float q = -0.5f * (c1 + (c1 >= 0f ? sq : -sq));
                float r1 = q / c2;
                float r2 = MathF.Abs(q) > 1e-20f ? c0 / q : r1;
                if (r1 > r2) (r1, r2) = (r2, r1);
                if (r1 >= -eps && r1 <= len + eps && c1 + 2f * c2 * r1 < 0f) u = r1;
                else if (r2 >= -eps && r2 <= len + eps && c1 + 2f * c2 * r2 < 0f) u = r2;
            }
        }
        if (float.IsNaN(u)) return false;

        u = Math.Clamp(u, 0f, len);
        tHit = tEnter + u;
        float fx = Math.Clamp(ax + bx * u, 0f, 1f);
        float fz = Math.Clamp(az + bz * u, 0f, 1f);
        hf.Patch(ix, iz, fx, fz, out _, out localNormal);
        return true;
    }

    /// <summary>
    /// Sphere sweep vs heightmap terrain. Marches the sphere centre along the ray (≤ 4 cells per step) using the
    /// tangent-plane distance, then bisects the contact. Approximate on very sharp peaks.
    /// </summary>
    public static bool SphereCastTerrain(Terrain terrain, SN.Vector3 origin, SN.Vector3 dir, float radius, float maxDist,
        out float distance, out SN.Vector3 point, out SN.Vector3 normal)
    {
        if (radius <= 1e-5f)
            return RaycastTerrain(terrain, origin, dir, maxDist, out distance, out point, out normal);
        distance = 0f;
        point = default;
        normal = SN.Vector3.UnitY;
        if (!NormalizeDir(ref dir) || !Heightfield.TryCreate(terrain, out var hf)) return false;

        float sx = new SN.Vector3(hf.World.M11, hf.World.M12, hf.World.M13).Length();
        float sz = new SN.Vector3(hf.World.M31, hf.World.M32, hf.World.M33).Length();
        float cell = MathF.Max(1e-3f, MathF.Min(hf.CellX * sx, hf.CellZ * sz));

        var lo = SN.Vector3.Transform(origin, hf.Inverse);
        var ld = SN.Vector3.TransformNormal(dir, hf.Inverse);
        float pad = radius / MathF.Max(1e-6f, MathF.Min(sx, sz));
        float t0 = 0f, t1 = maxDist;
        if (!ClipSlab(lo.X, ld.X, -hf.HalfX - pad, hf.HalfX + pad, ref t0, ref t1)) return false;
        if (!ClipSlab(lo.Z, ld.Z, -hf.HalfZ - pad, hf.HalfZ + pad, ref t0, ref t1)) return false;

        float t = t0, prevT = t0;
        float gap = Gap(hf, origin + dir * t, radius, out var surf, out var n);
        if (gap <= 0f && t <= 0f)
        {
            distance = 0f;
            point = surf;
            normal = n;
            return true;
        }

        for (int iter = 0; iter < 4096; iter++)
        {
            if (gap <= 0f)
            {
                float lo2 = prevT, hi2 = t;
                for (int b = 0; b < 14; b++)
                {
                    float mid = 0.5f * (lo2 + hi2);
                    if (Gap(hf, origin + dir * mid, radius, out _, out _) <= 0f) hi2 = mid;
                    else lo2 = mid;
                }
                distance = hi2;
                Gap(hf, origin + dir * hi2, radius, out surf, out n);
                point = surf;
                normal = n;
                return true;
            }
            if (t >= t1) break;
            float step = float.IsPositiveInfinity(gap) ? 4f * cell : Math.Clamp(gap, 0.5f * cell, 4f * cell);
            prevT = t;
            t = MathF.Min(t1, t + step);
            gap = Gap(hf, origin + dir * t, radius, out surf, out n);
        }
        return false;

        static float Gap(in Heightfield hf, SN.Vector3 center, float radius, out SN.Vector3 surface, out SN.Vector3 normal)
        {
            if (!hf.SurfaceAt(center, out surface, out normal, out bool below)) return float.PositiveInfinity;
            if (below) return -radius;
            return SN.Vector3.Dot(center - surface, normal) - radius;
        }
    }

    /// <summary>Sphere vs heightmap terrain: centre below the surface, or the surface within the radius.</summary>
    public static bool OverlapSphereTerrain(Terrain terrain, SN.Vector3 center, float radius)
        => Heightfield.TryCreate(terrain, out var hf) && OverlapSphereTerrain(hf, center, radius);

    static bool OverlapSphereTerrain(in Heightfield hf, SN.Vector3 center, float radius)
    {
        if (hf.SurfaceAt(center, out var s, out var n, out bool below)
            && (below || SN.Vector3.Dot(center - s, n) <= radius))
            return true;
        float o = radius * 0.7071f;
        for (int i = 0; i < 4; i++)
        {
            var p = center + new SN.Vector3(i == 0 ? o : i == 1 ? -o : 0f, 0f, i == 2 ? o : i == 3 ? -o : 0f);
            if (hf.SurfaceAt(p, out s, out _, out below) && (below || SN.Vector3.DistanceSquared(s, center) <= radius * radius))
                return true;
        }
        return false;
    }

    /// <summary>Shape vs heightmap terrain (point-sampled: box corners/faces, spheres along a capsule).</summary>
    public static bool OverlapTerrain(Terrain terrain, in Shape shape)
    {
        if (!Heightfield.TryCreate(terrain, out var hf)) return false;
        if (shape.IsBox)
        {
            var b = shape.Box;
            for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
            for (int z = -1; z <= 1; z++)
            {
                var p = b.ToWorld(new SN.Vector3(x * b.HalfExtents.X, y * b.HalfExtents.Y, z * b.HalfExtents.Z));
                if (hf.SurfaceAt(p, out _, out _, out bool below) && below) return true;
            }
            return false;
        }
        float len = SN.Vector3.Distance(shape.A, shape.B);
        int samples = Math.Clamp((int)MathF.Ceiling(len / MathF.Max(1e-3f, shape.Radius)) + 1, 1, 9);
        for (int i = 0; i < samples; i++)
        {
            float s = samples == 1 ? 0f : (float)i / (samples - 1);
            if (OverlapSphereTerrain(hf, SN.Vector3.Lerp(shape.A, shape.B, s), shape.Radius)) return true;
        }
        return false;
    }
}
