#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Open polyline on the XY plane (ground lines, one-off slopes). Each segment collides separately; intended for
    /// static geometry. <see cref="EdgeRadius"/> thickens the line. Points are local like <see cref="PolygonCollider2D"/>.
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class EdgeCollider2D : Collider2D
    {
        /// <summary>Local points as <c>"x,y;x,y;…"</c> (invariant culture), at least two.</summary>
        [Persist] public string Points { get; set; } = "-0.5,0;0.5,0";
        [Persist] public float EdgeRadius { get; set; }

        string? _parsedSource;
        SN.Vector2[] _parsed = Array.Empty<SN.Vector2>();

        public SN.Vector2[] GetPoints() => (SN.Vector2[])Parsed().Clone();

        public void SetPoints(IEnumerable<SN.Vector2> points) => Points = Points2D.Format(points);

        SN.Vector2[] Parsed()
        {
            if (!ReferenceEquals(_parsedSource, Points))
            {
                _parsed = Points2D.Parse(Points);
                _parsedSource = Points;
            }
            return _parsed;
        }

        internal override Shape2D BuildShape(in Pose2D pose)
        {
            var pts = Parsed();
            var offset = new SN.Vector2(OffsetX, OffsetY);
            float radius = MathF.Max(0f, EdgeRadius * MathF.Max(pose.Scale.X, pose.Scale.Y));
            if (pts.Length < 2)
            {
                var c = pose.TransformPoint(pts.Length == 1 ? offset + pts[0] * pose.Scale : offset);
                return Shape2D.Circle(c.X, c.Y, MathF.Max(0.001f, radius));
            }
            Span<SN.Vector2> local = pts.Length <= 32 ? stackalloc SN.Vector2[pts.Length] : new SN.Vector2[pts.Length];
            for (int i = 0; i < pts.Length; i++)
                local[i] = offset + pts[i] * pose.Scale;
            return Shape2D.Chain(ToWorld(pose, local), radius);
        }
    }
}
