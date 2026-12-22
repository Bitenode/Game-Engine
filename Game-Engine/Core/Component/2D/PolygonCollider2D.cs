#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Game_Engine.Core;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Convex polygon on the XY plane. <see cref="Points"/> are local (scaled by the transform, rotated with it,
    /// offset by <see cref="Collider2D.OffsetX"/>/<see cref="Collider2D.OffsetY"/>). A concave outline is replaced
    /// by its convex hull.
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class PolygonCollider2D : Collider2D
    {
        /// <summary>Local points as <c>"x,y;x,y;…"</c> (invariant culture). Use <see cref="GetPoints"/> / <see cref="SetPoints"/> from code.</summary>
        [Persist] public string Points { get; set; } = "-0.5,-0.5;0.5,-0.5;0.5,0.5;-0.5,0.5";

        string? _hullSource;
        SN.Vector2[] _hull = Array.Empty<SN.Vector2>();

        public SN.Vector2[] GetPoints() => Points2D.Parse(Points);

        public void SetPoints(IEnumerable<SN.Vector2> points) => Points = Points2D.Format(points);

        /// <summary>Convex hull of <see cref="Points"/> in local space (counter-clockwise).</summary>
        public SN.Vector2[] GetHull()
        {
            if (!ReferenceEquals(_hullSource, Points))
            {
                _hull = Points2D.ConvexHull(Points2D.Parse(Points));
                _hullSource = Points;
            }
            return _hull;
        }

        void LocalVerts(in Pose2D pose, Span<SN.Vector2> dst, SN.Vector2[] hull)
        {
            var offset = new SN.Vector2(OffsetX, OffsetY);
            for (int i = 0; i < hull.Length; i++)
                dst[i] = offset + hull[i] * pose.Scale;
        }

        internal override Shape2D BuildShape(in Pose2D pose)
        {
            var hull = GetHull();
            if (hull.Length == 0)
            {
                var c = pose.TransformPoint(new SN.Vector2(OffsetX, OffsetY));
                return Shape2D.Circle(c.X, c.Y, 0.001f);
            }
            Span<SN.Vector2> local = hull.Length <= 32 ? stackalloc SN.Vector2[hull.Length] : new SN.Vector2[hull.Length];
            LocalVerts(pose, local, hull);
            return Shape2D.Polygon(ToWorld(pose, local));
        }

        internal override float UnitInertia()
        {
            var hull = GetHull();
            if (hull.Length < 3) return base.UnitInertia();
            var pose = GetPose();
            Span<SN.Vector2> v = hull.Length <= 32 ? stackalloc SN.Vector2[hull.Length] : new SN.Vector2[hull.Length];
            LocalVerts(pose, v, hull);
            float num = 0f, den = 0f;
            for (int i = 0; i < v.Length; i++)
            {
                var a = v[i];
                var b = v[(i + 1) % v.Length];
                float cross = MathF.Abs(a.X * b.Y - a.Y * b.X);
                num += cross * (SN.Vector2.Dot(a, a) + SN.Vector2.Dot(a, b) + SN.Vector2.Dot(b, b));
                den += cross;
            }
            return den > 1e-9f ? num / (6f * den) : base.UnitInertia();
        }
    }

    /// <summary>Parsing / hull helpers for the point-list colliders.</summary>
    internal static class Points2D
    {
        public static SN.Vector2[] Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return Array.Empty<SN.Vector2>();
            var list = new List<SN.Vector2>();
            foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var xy = part.Split(',', StringSplitOptions.TrimEntries);
                if (xy.Length != 2) continue;
                if (float.TryParse(xy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                    && float.TryParse(xy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
                    && float.IsFinite(x) && float.IsFinite(y))
                    list.Add(new SN.Vector2(x, y));
            }
            return list.ToArray();
        }

        public static string Format(IEnumerable<SN.Vector2> points)
        {
            var sb = new StringBuilder();
            foreach (var p in points)
            {
                if (sb.Length > 0) sb.Append(';');
                sb.Append(p.X.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(p.Y.ToString("R", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        /// <summary>Andrew's monotone chain; counter-clockwise, collinear points dropped.</summary>
        public static SN.Vector2[] ConvexHull(SN.Vector2[] pts)
        {
            if (pts.Length <= 2) return (SN.Vector2[])pts.Clone();
            var p = (SN.Vector2[])pts.Clone();
            Array.Sort(p, static (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            var hull = new SN.Vector2[p.Length * 2];
            int k = 0;
            for (int i = 0; i < p.Length; i++)
            {
                while (k >= 2 && Cross(hull[k - 2], hull[k - 1], p[i]) <= 0f) k--;
                hull[k++] = p[i];
            }
            for (int i = p.Length - 2, t = k + 1; i >= 0; i--)
            {
                while (k >= t && Cross(hull[k - 2], hull[k - 1], p[i]) <= 0f) k--;
                hull[k++] = p[i];
            }
            k = Math.Max(1, k - 1);
            var result = new SN.Vector2[k];
            Array.Copy(hull, result, k);
            return result;
        }

        static float Cross(SN.Vector2 o, SN.Vector2 a, SN.Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
    }
}
