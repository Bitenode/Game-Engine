#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// <summary>World-space narrow-phase shape for <see cref="Physics2D"/>: an AABB or a circle.</summary>
    internal readonly struct Shape2D
    {
        public readonly bool IsCircle;
        public readonly float MinX, MinY, MaxX, MaxY;
        public readonly float Cx, Cy, R;

        Shape2D(bool circle, float minX, float minY, float maxX, float maxY, float cx, float cy, float r)
        {
            IsCircle = circle;
            MinX = minX; MinY = minY; MaxX = maxX; MaxY = maxY;
            Cx = cx; Cy = cy; R = r;
        }

        public static Shape2D Box(float minX, float minY, float maxX, float maxY)
            => new(false, minX, minY, maxX, maxY, (minX + maxX) * 0.5f, (minY + maxY) * 0.5f, 0f);

        public static Shape2D Circle(float cx, float cy, float r)
            => new(true, cx - r, cy - r, cx + r, cy + r, cx, cy, r);

        public SN.Vector2 Center => new(Cx, Cy);

        public Shape2D Inflate(float d)
            => IsCircle ? Circle(Cx, Cy, R + d) : Box(MinX - d, MinY - d, MaxX + d, MaxY + d);

        public bool AabbOverlaps(in Shape2D o)
            => MaxX > o.MinX && MinX < o.MaxX && MaxY > o.MinY && MinY < o.MaxY;

        /// <summary>Closest point on this shape's surface/interior to <paramref name="p"/>.</summary>
        public SN.Vector2 ClosestPoint(SN.Vector2 p)
        {
            if (!IsCircle)
                return new SN.Vector2(Math.Clamp(p.X, MinX, MaxX), Math.Clamp(p.Y, MinY, MaxY));
            var d = p - Center;
            float len = d.Length();
            if (len <= R || len < 1e-6f) return p;
            return Center + d / len * R;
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
            {
                var m = origin - Center;
                float c = SN.Vector2.Dot(m, m) - R * R;
                if (c <= 0f) { normal = -dir; return true; }
                float b = SN.Vector2.Dot(m, dir);
                if (b > 0f) return false;
                float disc = b * b - c;
                if (disc < 0f) return false;
                float t = -b - MathF.Sqrt(disc);
                if (t < 0f || t > maxDist) return false;
                dist = t;
                var p = origin + dir * t;
                var n = p - Center;
                float nl = n.Length();
                normal = nl > 1e-6f ? n / nl : -dir;
                return true;
            }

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
