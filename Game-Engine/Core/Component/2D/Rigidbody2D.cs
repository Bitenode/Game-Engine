#nullable enable
using System.Collections.Generic;
using Game_Engine.Core.Physics;

namespace Game_Engine.Core.Component
{
    /// <summary>2D rigidbody for the XY plane. Stepped by <see cref="Physics2D"/> during FixedUpdate.</summary>
    [ComponentCategory("2D")]
    [Require(typeof(BoxCollider2D))]
    public sealed class Rigidbody2D : Behavior
    {
        [Persist] public float GravityScale { get; set; } = 1f;
        [Persist] public bool UseGravity { get; set; } = true;
        [Persist] public bool IsKinematic { get; set; }
        [Persist] public float Drag { get; set; } = 0.05f;
        [Persist] public int CollisionLayerMask { get; set; } = -1;

        public float VelocityX { get; set; }
        public float VelocityY { get; set; }
        public bool IsGrounded { get; internal set; }

        static readonly List<Rigidbody2D> s_all = new(16);
        public static IReadOnlyList<Rigidbody2D> All => s_all;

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

        public override void FixedUpdate()
        {
            // Physics2D.Step runs from the game loop so all bodies share one collision pass.
        }
    }
}
