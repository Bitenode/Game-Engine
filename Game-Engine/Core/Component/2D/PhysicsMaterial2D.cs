#nullable enable
using System;
using Game_Engine.Core;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Surface properties for every <see cref="Collider2D"/> on the same GameObject (static colliders included).
    /// Per contact pair: if both sides have a material, friction = √(f₁·f₂) and bounciness = max(b₁, b₂);
    /// if only one side has one, its values are used; with none, friction and bounciness are 0 (pre-material behaviour).
    /// Bounces below <see cref="Physics.Physics2D.BounceThreshold"/> are treated as inelastic.
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class PhysicsMaterial2D : Behavior
    {
        /// <summary>Coulomb friction coefficient (0 = ice, ~0.4 typical, ≥1 grippy).</summary>
        [Persist] public float Friction { get; set; } = 0.4f;

        /// <summary>Restitution: 0 = no bounce, 1 = fully elastic.</summary>
        [Persist] public float Bounciness { get; set; }

        /// <summary>The first enabled material on <paramref name="go"/>, if any.</summary>
        internal static PhysicsMaterial2D? On(GameObject? go)
        {
            if (go == null) return null;
            foreach (var b in go.Behaviors)
                if (b is PhysicsMaterial2D m && m.Enabled) return m;
            return null;
        }

        internal static void Combine(PhysicsMaterial2D? a, PhysicsMaterial2D? b, out float friction, out float bounciness)
        {
            if (a == null && b == null) { friction = 0f; bounciness = 0f; return; }
            if (a == null || b == null)
            {
                var m = a ?? b!;
                friction = MathF.Max(0f, m.Friction);
                bounciness = Math.Clamp(m.Bounciness, 0f, 1f);
                return;
            }
            friction = MathF.Sqrt(MathF.Max(0f, a.Friction) * MathF.Max(0f, b.Friction));
            bounciness = Math.Clamp(MathF.Max(a.Bounciness, b.Bounciness), 0f, 1f);
        }
    }
}
