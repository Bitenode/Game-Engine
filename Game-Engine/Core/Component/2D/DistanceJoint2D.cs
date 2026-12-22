#nullable enable
using System;
using Game_Engine.Core;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Keeps the two anchors <see cref="Distance"/> apart (a rigid rod, or a rope with <see cref="MaxDistanceOnly"/>).
    /// <see cref="Joint2D.AutoConfigureConnectedAnchor"/> defaults to off so the connected anchor is the connected pivot (or world origin).
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class DistanceJoint2D : Joint2D
    {
        public DistanceJoint2D() => AutoConfigureConnectedAnchor = false;

        [Persist] public float Distance { get; set; } = 1f;

        /// <summary>On the first solve after enabling, set <see cref="Distance"/> to the current anchor distance.</summary>
        [Persist] public bool AutoConfigureDistance { get; set; } = true;

        /// <summary>Only stop the anchors from moving further apart than <see cref="Distance"/> (rope).</summary>
        [Persist] public bool MaxDistanceOnly { get; set; }

        SN.Vector2 _n;
        float _c, _mass, _acc;
        bool _active;

        private protected override void OnConfigure()
        {
            if (AutoConfigureDistance) Distance = (WorldAnchorB - WorldAnchorA).Length();
        }

        private protected override void PrepareConstraint(float dt)
        {
            var d = WorldAnchorB - WorldAnchorA;
            float len = d.Length();
            _n = len > 1e-6f ? d / len : SN.Vector2.UnitY;
            _c = len - MathF.Max(0f, Distance);
            _active = !MaxDistanceOnly || _c > 0f;
            float crA = Cross(RA, _n), crB = Cross(RB, _n);
            float k = A.InvMass + B.InvMass + A.InvI * crA * crA + B.InvI * crB * crB;
            _mass = k > 1e-12f ? 1f / k : 0f;
            _acc = 0f;
        }

        internal override void SolveVelocity(float dt)
        {
            if (!_active || _mass == 0f) return;
            float cdot = SN.Vector2.Dot(_n, RelativeAnchorVelocity());
            float lambda = -_mass * (cdot + Baumgarte / dt * _c);
            if (MaxDistanceOnly)
            {
                float old = _acc;
                _acc = MathF.Min(0f, old + lambda);
                lambda = _acc - old;
            }
            ApplyLinear(_n * lambda);
        }
    }
}
