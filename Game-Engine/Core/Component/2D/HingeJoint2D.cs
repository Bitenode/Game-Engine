#nullable enable
using System;
using Game_Engine.Core;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Pins the anchors together and lets the bodies rotate about that point, with an optional angle range and motor.
    /// <see cref="JointAngle"/> is this body's rotation relative to the connected body (or world), measured from the
    /// pose when the joint was configured. Limits and motor need <see cref="Rigidbody2D.FreezeRotation"/> off on at least one body.
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class HingeJoint2D : Joint2D
    {
        [Persist] public bool UseMotor { get; set; }

        /// <summary>Target <see cref="JointSpeed"/> in degrees per second.</summary>
        [Persist] public float MotorSpeed { get; set; }

        /// <summary>Largest torque the motor may apply (mass·u²/s²).</summary>
        [Persist] public float MaxMotorTorque { get; set; } = 1000f;

        [Persist] public bool UseLimits { get; set; }

        /// <summary>Lower limit of <see cref="JointAngle"/> in degrees.</summary>
        [Persist] public float LowerAngle { get; set; } = -45f;

        /// <summary>Upper limit of <see cref="JointAngle"/> in degrees.</summary>
        [Persist] public float UpperAngle { get; set; } = 45f;

        const float Rad2Deg = 180f / MathF.PI;
        const float Deg2Rad = MathF.PI / 180f;

        float _reference, _kAng, _angle, _accMotor, _accLower, _accUpper;

        /// <summary>Relative angle (degrees) captured when the joint was configured; <see cref="JointAngle"/> is measured from it.</summary>
        public float ReferenceAngle => _reference * Rad2Deg;

        /// <summary>Current relative angle in degrees, wrapped to (−180, 180].</summary>
        public float JointAngle
        {
            get
            {
                float a = AttachedRigidbody?.Rotation ?? 0f;
                float b = ConnectedBody?.Rotation ?? 0f;
                return WrapAngle((a - b) * Deg2Rad - _reference) * Rad2Deg;
            }
        }

        /// <summary>Relative angular velocity in degrees per second.</summary>
        public float JointSpeed => (AttachedRigidbody?.AngularVelocity ?? 0f) - (ConnectedBody?.AngularVelocity ?? 0f);

        private protected override void OnConfigure() => _reference = A.Angle - B.Angle;

        private protected override void PrepareConstraint(float dt)
        {
            _kAng = A.InvI + B.InvI;
            _angle = WrapAngle(A.Angle - B.Angle - _reference);
            _accMotor = _accLower = _accUpper = 0f;
        }

        internal override void SolveVelocity(float dt)
        {
            if (_kAng > 0f)
            {
                if (UseMotor)
                {
                    float cdot = A.W - B.W - MotorSpeed * Deg2Rad;
                    float maxImpulse = MathF.Max(0f, MaxMotorTorque) * dt;
                    float old = _accMotor;
                    _accMotor = Math.Clamp(old - cdot / _kAng, -maxImpulse, maxImpulse);
                    ApplyAngular(_accMotor - old);
                }
                if (UseLimits)
                {
                    float lower = MathF.Min(LowerAngle, UpperAngle) * Deg2Rad;
                    float upper = MathF.Max(LowerAngle, UpperAngle) * Deg2Rad;
                    if (_angle <= lower)
                    {
                        float cdot = A.W - B.W;
                        float lambda = -(cdot + Baumgarte / dt * (_angle - lower)) / _kAng;
                        float old = _accLower;
                        _accLower = MathF.Max(0f, old + lambda);
                        ApplyAngular(_accLower - old);
                    }
                    if (_angle >= upper)
                    {
                        float cdot = A.W - B.W;
                        float lambda = -(cdot + Baumgarte / dt * (_angle - upper)) / _kAng;
                        float old = _accUpper;
                        _accUpper = MathF.Min(0f, old + lambda);
                        ApplyAngular(_accUpper - old);
                    }
                }
            }
            SolvePointConstraint(dt);
        }
    }
}
