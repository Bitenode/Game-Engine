#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// 2D rigidbody for the XY plane. Has no per-object FixedUpdate: <see cref="Physics2D.Step"/> runs once per
    /// fixed step from the game loop and, for every body, integrates forces/gravity → moves and resolves against
    /// colliders and tilemaps → raises collision/trigger callbacks. Uses the first <see cref="Collider2D"/> on
    /// the GameObject; adds a <see cref="BoxCollider2D"/> at runtime when there is none.
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class Rigidbody2D : Behavior
    {
        [Persist] public float GravityScale { get; set; } = 1f;
        [Persist] public bool UseGravity { get; set; } = true;
        [Persist] public bool IsKinematic { get; set; }
        [Persist] public float Drag { get; set; } = 0.05f;
        [Persist] public float Mass { get; set; } = 1f;
        [Persist] public int CollisionLayerMask { get; set; } = -1;

        public float VelocityX { get; set; }
        public float VelocityY { get; set; }

        /// <summary>Convenience view of <see cref="VelocityX"/>/<see cref="VelocityY"/>.</summary>
        public SN.Vector2 Velocity
        {
            get => new(VelocityX, VelocityY);
            set { VelocityX = value.X; VelocityY = value.Y; }
        }

        public bool IsGrounded { get; internal set; }
        /// <summary>True when the last step hit something above (velocity Y was zeroed).</summary>
        public bool IsTouchingCeiling { get; internal set; }
        /// <summary>True when the last step hit a wall on either side (velocity X was zeroed).</summary>
        public bool IsTouchingWall { get; internal set; }

        internal SN.Vector2 PendingForce;
        internal SN.Vector2 PendingImpulse;

        static readonly List<Rigidbody2D> s_all = new(16);
        public static IReadOnlyList<Rigidbody2D> All => s_all;

        public override void Awake()
        {
            base.Awake();
            EnsureCollider();
        }

        public override void OnEnable()
        {
            base.OnEnable();
            if (!s_all.Contains(this)) s_all.Add(this);
        }

        public override void OnDisable()
        {
            s_all.Remove(this);
            base.OnDisable();
        }

        /// <summary>Continuous force (units: mass·u/s²), applied over the next <see cref="Physics2D.Step"/>.</summary>
        public void AddForce(SN.Vector2 force) => PendingForce += force;

        /// <summary>Instant change of momentum: velocity += impulse / <see cref="Mass"/> on the next step.</summary>
        public void AddImpulse(SN.Vector2 impulse) => PendingImpulse += impulse;

        /// <summary>First enabled <see cref="Collider2D"/> on this GameObject.</summary>
        public Collider2D? Collider
        {
            get
            {
                var go = gameObject;
                if (go == null) return null;
                foreach (var b in go.Behaviors)
                    if (b is Collider2D c && c.Enabled) return c;
                return null;
            }
        }

        /// <summary>Returns the body's collider, adding a <see cref="BoxCollider2D"/> if the GameObject has none.</summary>
        internal Collider2D? EnsureCollider()
        {
            var go = gameObject;
            if (go == null) return null;
            foreach (var b in go.Behaviors)
                if (b is Collider2D) return Collider;
            var box = new BoxCollider2D();
            go.AddBehavior(box);
            SceneService.NotifyChanged();
            return box;
        }
    }
}
