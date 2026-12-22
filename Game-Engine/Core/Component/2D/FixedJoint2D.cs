#nullable enable
using System;
using Game_Engine.Core;

namespace Game_Engine.Core.Component
{
    /// <summary>Welds the body to the connected body (or world): anchors stay together and the relative angle stays at its configured value.</summary>
    [ComponentCategory("2D")]
    public sealed class FixedJoint2D : Joint2D
    {
        float _reference, _kAng, _angle;

        /// <summary>Relative angle (degrees) captured when the joint was configured.</summary>
        public float ReferenceAngle => _reference * (180f / MathF.PI);

        private protected override void OnConfigure() => _reference = A.Angle - B.Angle;

        private protected override void PrepareConstraint(float dt)
        {
            _kAng = A.InvI + B.InvI;
            _angle = WrapAngle(A.Angle - B.Angle - _reference);
        }

        internal override void SolveVelocity(float dt)
        {
            if (_kAng > 0f)
            {
                float cdot = A.W - B.W;
                ApplyAngular(-(cdot + Baumgarte / dt * _angle) / _kAng);
            }
            SolvePointConstraint(dt);
        }
    }
}
