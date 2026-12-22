#nullable enable
using System;
using Game_Engine.Core;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Soft distance constraint: pulls/pushes the anchors toward <see cref="Distance"/> like a damped spring.
    /// Stiffness is given as <see cref="Frequency"/> (Hz) and <see cref="DampingRatio"/> (0 = none, 1 = critical),
    /// so it behaves the same for any mass. <see cref="Frequency"/> ≤ 0 makes it rigid.
    /// <see cref="Joint2D.AutoConfigureConnectedAnchor"/> defaults to off like <see cref="DistanceJoint2D"/>.
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class SpringJoint2D : Joint2D
    {
        public SpringJoint2D() => AutoConfigureConnectedAnchor = false;

        [Persist] public float Distance { get; set; } = 1f;

        /// <summary>On the first solve after enabling, set <see cref="Distance"/> to the current anchor distance.</summary>
        [Persist] public bool AutoConfigureDistance { get; set; } = true;

        [Persist] public float Frequency { get; set; } = 2f;
        [Persist] public float DampingRatio { get; set; } = 0.2f;

        SN.Vector2 _n;
        float _mass, _bias, _gamma, _acc;

        private protected override void OnConfigure()
        {
            if (AutoConfigureDistance) Distance = (WorldAnchorB - WorldAnchorA).Length();
        }

        private protected override void PrepareConstraint(float dt)
        {
            var d = WorldAnchorB - WorldAnchorA;
            float len = d.Length();
            _n = len > 1e-6f ? d / len : SN.Vector2.UnitY;
            float c = len - MathF.Max(0f, Distance);
            float crA = Cross(RA, _n), crB = Cross(RB, _n);
            float k = A.InvMass + B.InvMass + A.InvI * crA * crA + B.InvI * crB * crB;
            _acc = 0f;
            if (k <= 1e-12f) { _mass = 0f; return; }

            if (Frequency > 0f)
            {
                float m = 1f / k;
                float omega = 2f * MathF.PI * Frequency;
                float damping = 2f * m * MathF.Max(0f, DampingRatio) * omega;
                float stiffness = m * omega * omega;
                _gamma = dt * (damping + dt * stiffness);
                _gamma = _gamma > 0f ? 1f / _gamma : 0f;
                _bias = c * dt * stiffness * _gamma;
                _mass = 1f / (k + _gamma);
            }
            else
            {
                _gamma = 0f;
                _bias = Baumgarte / dt * c;
                _mass = 1f / k;
            }
        }

        internal override void SolveVelocity(float dt)
        {
            if (_mass == 0f) return;
            float cdot = SN.Vector2.Dot(_n, RelativeAnchorVelocity());
            float lambda = -_mass * (cdot + _bias + _gamma * _acc);
            _acc += lambda;
            ApplyLinear(_n * lambda);
        }
    }
}
