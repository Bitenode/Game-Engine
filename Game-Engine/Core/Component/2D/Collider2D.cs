#nullable enable
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Base class for XY-plane colliders (<see cref="BoxCollider2D"/>, <see cref="CircleCollider2D"/>).
    /// Owns the shared registry, trigger flag and offset. <see cref="Physics2D"/> iterates <see cref="All"/>.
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

        /// <summary>World-space center (transform XY + offset).</summary>
        public SN.Vector2 WorldCenter
        {
            get
            {
                var p = Transform?.Position ?? default;
                return new SN.Vector2((float)p.X + OffsetX, (float)p.Y + OffsetY);
            }
        }

        public void GetWorldAabb(out float minX, out float minY, out float maxX, out float maxY)
        {
            var p = Transform?.Position ?? default;
            GetWorldAabbAt((float)p.X, (float)p.Y, out minX, out minY, out maxX, out maxY);
        }

        /// <summary>World AABB if the transform were at (<paramref name="worldX"/>, <paramref name="worldY"/>).</summary>
        public abstract void GetWorldAabbAt(float worldX, float worldY, out float minX, out float minY, out float maxX, out float maxY);

        /// <summary>Narrow-phase shape if the transform were at (<paramref name="worldX"/>, <paramref name="worldY"/>).</summary>
        internal abstract Shape2D GetShapeAt(float worldX, float worldY);

        internal Shape2D GetShape()
        {
            var p = Transform?.Position ?? default;
            return GetShapeAt((float)p.X, (float)p.Y);
        }
    }
}
