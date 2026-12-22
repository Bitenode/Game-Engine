#nullable enable
using System;
using System.Collections.Generic;
using SN = System.Numerics;
using CoreVec3 = Game_Engine.Core.Vector3;

namespace Game_Engine.Core.Component
{
    public enum NavMeshObstacleShape
    {
        Box,
        Capsule     // upright cylinder footprint
    }

    /// <summary>
    /// Dynamic NavMesh obstacle. Triangles overlapping the obstacle's world-space shape (grown by the baked
    /// agent radius, and extended downward by the baked agent height) are blocked for pathfinding without a re-bake.
    /// Moving or resizing the obstacle re-evaluates only its own triangle set on the next path query.
    /// </summary>
    [ComponentCategory("Navigation")]
    public sealed class NavMeshObstacle : Behavior
    {
        const float TopSkin = 0.05f;

        [Persist] public NavMeshObstacleShape Shape { get; set; } = NavMeshObstacleShape.Box;
        [Persist] public CoreVec3 Center { get; set; } = new CoreVec3(0, 0, 0);
        /// <summary>Box size in local units (Box shape).</summary>
        [Persist] public CoreVec3 Size { get; set; } = new CoreVec3(1, 1, 1);
        /// <summary>Radius in local units (Capsule shape).</summary>
        [Persist] public float Radius { get; set; } = 0.5f;
        /// <summary>Total height in local units (Capsule shape).</summary>
        [Persist] public float Height { get; set; } = 2f;

        readonly List<int> _carved = new();
        readonly List<int> _scratch = new();
        NavMeshData? _carvedFor;
        CarveSignature _signature;

        /// <summary>Number of NavMesh triangles this obstacle currently blocks.</summary>
        public int CarvedTriangleCount => _carved.Count;

        public override void OnEnable()
        {
            base.OnEnable();
            NavMesh.RegisterObstacle(this);
        }

        public override void OnDisable()
        {
            NavMesh.UnregisterObstacle(this);
            base.OnDisable();
        }

        readonly record struct CarveSignature(SN.Matrix4x4 World, NavMeshObstacleShape Shape, SN.Vector3 Center,
            SN.Vector3 Size, float Radius, float Height);

        CarveSignature CurrentSignature()
            => new(SceneGraphUtil.AccumulateWorld(gameObject), Shape, ToSN(Center), ToSN(Size), Radius, Height);

        static SN.Vector3 ToSN(CoreVec3? v) => v == null ? SN.Vector3.Zero : new((float)v.X, (float)v.Y, (float)v.Z);

        internal void ResetCarve()
        {
            _carved.Clear();
            _carvedFor = null;
        }

        internal void RemoveCarve(NavMeshData d, int[] counts, ref int blockedTriangles)
        {
            if (!ReferenceEquals(_carvedFor, d)) return;
            foreach (int t in _carved)
                if (--counts[t] == 0) blockedTriangles--;
            _carved.Clear();
        }

        /// <summary>Returns true when the blocked set changed.</summary>
        internal bool UpdateCarve(NavMeshData d, int[] counts, ref int blockedTriangles)
        {
            if (gameObject == null) return false;
            var sig = CurrentSignature();
            if (ReferenceEquals(_carvedFor, d) && sig.Equals(_signature)) return false;

            int before = _carved.Count;
            RemoveCarve(d, counts, ref blockedTriangles);
            Collect(d, sig, _carved);
            foreach (int t in _carved)
                if (counts[t]++ == 0) blockedTriangles++;
            _carvedFor = d;
            _signature = sig;
            return before != 0 || _carved.Count != 0;
        }

        void Collect(NavMeshData d, CarveSignature sig, List<int> output)
        {
            output.Clear();
            if (d.TriangleCount == 0) return;
            var world = sig.World;
            var scale = new SN.Vector3(
                new SN.Vector3(world.M11, world.M12, world.M13).Length(),
                new SN.Vector3(world.M21, world.M22, world.M23).Length(),
                new SN.Vector3(world.M31, world.M32, world.M33).Length());
            float r = d.AgentRadius, h = d.AgentHeight;
            var verts = d.Vertices;
            var tris = d.Triangles;

            if (sig.Shape == NavMeshObstacleShape.Capsule)
            {
                var c = SN.Vector3.Transform(sig.Center, world);
                float radius = MathF.Abs(sig.Radius) * MathF.Max(scale.X, scale.Z) + r;
                float half = MathF.Abs(sig.Height) * 0.5f * scale.Y;
                float yMin = c.Y - half - h, yMax = c.Y + half + TopSkin;

                _scratch.Clear();
                NavMesh.QueryTriangles(d, c.X - radius, c.Z - radius, c.X + radius, c.Z + radius, _scratch);
                foreach (int t in _scratch)
                {
                    var a = verts[tris[t * 3]]; var b = verts[tris[t * 3 + 1]]; var e = verts[tris[t * 3 + 2]];
                    if (MathF.Max(a.Y, MathF.Max(b.Y, e.Y)) < yMin || MathF.Min(a.Y, MathF.Min(b.Y, e.Y)) > yMax) continue;
                    if (TriangleDistSqXZ(c, a, b, e) <= radius * radius) output.Add(t);
                }
                return;
            }

            if (!SN.Matrix4x4.Invert(world, out var inv)) return;
            var ext = SN.Vector3.Abs(sig.Size) * 0.5f;
            var center = sig.Center;
            float rx = r / MathF.Max(scale.X, 1e-4f);
            float rz = r / MathF.Max(scale.Z, 1e-4f);
            float hy = h / MathF.Max(scale.Y, 1e-4f);
            float skin = TopSkin / MathF.Max(scale.Y, 1e-4f);
            float bx = ext.X + rx, bz = ext.Z + rz;
            float by0 = center.Y - ext.Y - hy, by1 = center.Y + ext.Y + skin;

            var min = new SN.Vector3(float.MaxValue);
            var max = new SN.Vector3(float.MinValue);
            for (int i = 0; i < 8; i++)
            {
                var corner = center + new SN.Vector3((i & 1) == 0 ? -bx : bx, (i & 2) == 0 ? by0 - center.Y : by1 - center.Y, (i & 4) == 0 ? -bz : bz);
                var w = SN.Vector3.Transform(corner, world);
                min = SN.Vector3.Min(min, w);
                max = SN.Vector3.Max(max, w);
            }

            _scratch.Clear();
            NavMesh.QueryTriangles(d, min.X, min.Z, max.X, max.Z, _scratch);
            foreach (int t in _scratch)
            {
                var a = SN.Vector3.Transform(verts[tris[t * 3]], inv) - center;
                var b = SN.Vector3.Transform(verts[tris[t * 3 + 1]], inv) - center;
                var e = SN.Vector3.Transform(verts[tris[t * 3 + 2]], inv) - center;
                float ly0 = by0 - center.Y, ly1 = by1 - center.Y;
                if (MathF.Max(a.Y, MathF.Max(b.Y, e.Y)) < ly0 || MathF.Min(a.Y, MathF.Min(b.Y, e.Y)) > ly1) continue;
                if (TriangleOverlapsRectXZ(a, b, e, bx, bz)) output.Add(t);
            }
        }

        /// <summary>2D separating-axis test: triangle vs centered rectangle [-hx,hx]×[-hz,hz] in XZ.</summary>
        static bool TriangleOverlapsRectXZ(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, float hx, float hz)
        {
            if (MathF.Max(a.X, MathF.Max(b.X, c.X)) < -hx || MathF.Min(a.X, MathF.Min(b.X, c.X)) > hx) return false;
            if (MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) < -hz || MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) > hz) return false;
            return !Separates(a, b, c, hx, hz) && !Separates(b, c, a, hx, hz) && !Separates(c, a, b, hx, hz);
        }

        static bool Separates(SN.Vector3 p, SN.Vector3 q, SN.Vector3 other, float hx, float hz)
        {
            float nx = -(q.Z - p.Z), nz = q.X - p.X;
            float edge = nx * p.X + nz * p.Z;
            float o = nx * other.X + nz * other.Z;
            float rectR = hx * MathF.Abs(nx) + hz * MathF.Abs(nz);
            return o >= edge ? edge - rectR > 0f : -edge - rectR > 0f;
        }

        static float TriangleDistSqXZ(SN.Vector3 p, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            float d1 = Cross(a, b, p), d2 = Cross(b, c, p), d3 = Cross(c, a, p);
            bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
            if (!(neg && pos)) return 0f;
            return MathF.Min(SegDistSqXZ(p, a, b), MathF.Min(SegDistSqXZ(p, b, c), SegDistSqXZ(p, c, a)));
        }

        static float Cross(SN.Vector3 a, SN.Vector3 b, SN.Vector3 p)
            => (b.X - a.X) * (p.Z - a.Z) - (b.Z - a.Z) * (p.X - a.X);

        static float SegDistSqXZ(SN.Vector3 p, SN.Vector3 a, SN.Vector3 b)
        {
            float ex = b.X - a.X, ez = b.Z - a.Z;
            float len2 = ex * ex + ez * ez;
            float t = len2 > 1e-12f ? Math.Clamp(((p.X - a.X) * ex + (p.Z - a.Z) * ez) / len2, 0f, 1f) : 0f;
            float dx = p.X - (a.X + ex * t), dz = p.Z - (a.Z + ez * t);
            return dx * dx + dz * dz;
        }
    }
}
