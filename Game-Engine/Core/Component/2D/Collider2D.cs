#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Base class for XY-plane colliders (<see cref="BoxCollider2D"/>, <see cref="CircleCollider2D"/>,
    /// <see cref="CapsuleCollider2D"/>, <see cref="PolygonCollider2D"/>, <see cref="EdgeCollider2D"/>).
    /// Owns the shared registry, trigger flag and offset. <see cref="Physics2D"/> iterates <see cref="All"/>.
    /// Shapes follow the world transform: world XY position, world Z rotation (2D angle) and lossy XY scale.
    /// The offset rotates with the object but is not scaled.
    /// </summary>
    public abstract class Collider2D : Behavior
    {
        [Persist] public float OffsetX { get; set; }
        [Persist] public float OffsetY { get; set; }
        [Persist] public bool IsTrigger { get; set; }

        static readonly List<Collider2D> s_all = new(32);

        /// <summary>Every enabled 2D collider (box, circle, …).</summary>
        public static IReadOnlyList<Collider2D> All => s_all;

        public override void OnEnable()
        {
            base.OnEnable();
            if (!s_all.Contains(this)) s_all.Add(this);
        }

        public override void OnDisable()
        {
            s_all.Remove(this);
            Physics2D.NotifyColliderDisabled(this);
            base.OnDisable();
        }

        /// <summary>The <see cref="Rigidbody2D"/> on the same GameObject, if any.</summary>
        public Rigidbody2D? AttachedRigidbody
        {
            get
            {
                var go = gameObject;
                if (go == null) return null;
                foreach (var b in go.Behaviors)
                    if (b is Rigidbody2D rb) return rb;
                return null;
            }
        }

        /// <summary>The enabled <see cref="PhysicsMaterial2D"/> on the same GameObject, if any (friction / bounciness).</summary>
        public PhysicsMaterial2D? Material => PhysicsMaterial2D.On(gameObject);

        /// <summary>World-space center (world XY + rotated offset).</summary>
        public SN.Vector2 WorldCenter
        {
            get
            {
                var pose = GetPose();
                return pose.TransformPoint(new SN.Vector2(OffsetX, OffsetY));
            }
        }

        /// <summary>World Z rotation of this collider's transform in degrees (counter-clockwise).</summary>
        public float WorldAngle => WorldAngleRadians(Transform) * (180f / MathF.PI);

        public void GetWorldAabb(out float minX, out float minY, out float maxX, out float maxY)
        {
            var s = GetShape();
            minX = s.MinX; minY = s.MinY; maxX = s.MaxX; maxY = s.MaxY;
        }

        /// <summary>World AABB if the transform were at (<paramref name="worldX"/>, <paramref name="worldY"/>).</summary>
        public void GetWorldAabbAt(float worldX, float worldY, out float minX, out float minY, out float maxX, out float maxY)
        {
            var s = GetShapeAt(worldX, worldY);
            minX = s.MinX; minY = s.MinY; maxX = s.MaxX; maxY = s.MaxY;
        }

        /// <summary>
        /// Fills <paramref name="points"/> with the world-space outline (closed loop for boxes/polygons, open polyline
        /// for edges, sampled arcs for circles/capsules). Useful for gizmos and debugging.
        /// </summary>
        public void GetWorldOutline(List<SN.Vector2> points, int arcSegments = 16)
        {
            points.Clear();
            var s = GetShape();
            switch (s.Kind)
            {
                case Shape2DKind.Box:
                    points.Add(new SN.Vector2(s.MinX, s.MinY));
                    points.Add(new SN.Vector2(s.MaxX, s.MinY));
                    points.Add(new SN.Vector2(s.MaxX, s.MaxY));
                    points.Add(new SN.Vector2(s.MinX, s.MaxY));
                    return;
                case Shape2DKind.Circle:
                    for (int i = 0; i < arcSegments; i++)
                    {
                        float a = i * MathF.Tau / arcSegments;
                        points.Add(s.Center + new SN.Vector2(MathF.Cos(a), MathF.Sin(a)) * s.R);
                    }
                    return;
            }
            var v = s.Verts!;
            if (s.R <= 0f || s.Kind == Shape2DKind.Chain)
            {
                points.AddRange(v);
                return;
            }
            if (v.Length == 2)
            {
                var axis = v[1] - v[0];
                float baseAngle = axis.LengthSquared() > 1e-12f ? MathF.Atan2(axis.Y, axis.X) : MathF.PI * 0.5f;
                int half = Math.Max(2, arcSegments / 2);
                for (int i = 0; i <= half; i++)
                {
                    float a = baseAngle - MathF.PI * 0.5f + MathF.PI * i / half;
                    points.Add(v[1] + new SN.Vector2(MathF.Cos(a), MathF.Sin(a)) * s.R);
                }
                for (int i = 0; i <= half; i++)
                {
                    float a = baseAngle + MathF.PI * 0.5f + MathF.PI * i / half;
                    points.Add(v[0] + new SN.Vector2(MathF.Cos(a), MathF.Sin(a)) * s.R);
                }
                return;
            }
            points.AddRange(v);
        }

        /// <summary>Narrow-phase shape at an explicit pose.</summary>
        internal abstract Shape2D BuildShape(in Pose2D pose);

        /// <summary>Narrow-phase shape if the transform's world origin were at (<paramref name="worldX"/>, <paramref name="worldY"/>).</summary>
        internal Shape2D GetShapeAt(float worldX, float worldY) => BuildShape(GetPose().At(worldX, worldY));

        internal Shape2D GetShape() => BuildShape(GetPose());

        /// <summary>Moment of inertia per unit mass about the transform origin (body pivot), in world units².</summary>
        internal virtual float UnitInertia()
        {
            var s = GetShape();
            var pose = GetPose();
            float w = s.MaxX - s.MinX, h = s.MaxY - s.MinY;
            return (w * w + h * h) / 12f + SN.Vector2.DistanceSquared(s.Center, pose.Position);
        }

        internal Pose2D GetPose()
        {
            var t = Transform;
            var wp = t.WorldPosition;
            float angle = WorldAngleRadians(t);
            var ls = t.LossyScale;
            return new Pose2D(new SN.Vector2(wp.X, wp.Y), MathF.Cos(angle), MathF.Sin(angle), new SN.Vector2(ls.X, ls.Y));
        }

        /// <summary>World Z angle (radians) from the transform's world right axis.</summary>
        internal static float WorldAngleRadians(Transform t)
        {
            if (t.Parent == null && !t.TryGetExplicitRotationMatrix(out _))
            {
                var r = t.Rotation;
                if (r.X == 0 && r.Y == 0) return (float)(r.Z * (Math.PI / 180.0));
            }
            var right = t.Right;
            if (right.X * right.X + right.Y * right.Y < 1e-12f) return 0f;
            return MathF.Atan2(right.Y, right.X);
        }

        SN.Vector2[]? _worldVerts;
        SN.Vector2[]? _localVerts;
        Pose2D _worldVertsPose;

        /// <summary>
        /// Transforms pose-local vertices (offset already applied, scale applied) to world space. Returns a cached
        /// array when nothing changed; never mutates an array it has already returned.
        /// </summary>
        private protected SN.Vector2[] ToWorld(in Pose2D pose, ReadOnlySpan<SN.Vector2> local)
        {
            if (_worldVerts != null && _localVerts != null && _worldVertsPose.Equals(pose) && local.SequenceEqual(_localVerts))
                return _worldVerts;
            var w = new SN.Vector2[local.Length];
            for (int i = 0; i < local.Length; i++)
                w[i] = pose.TransformPoint(local[i]);
            _worldVerts = w;
            _localVerts = local.ToArray();
            _worldVertsPose = pose;
            return w;
        }
    }
}
