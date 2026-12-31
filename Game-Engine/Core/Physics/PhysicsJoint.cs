#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// <summary>Type of physics joint constraint.</summary>
    public enum JointType
    {
        Fixed,      // No relative movement allowed
        Hinge,      // Rotation around a single axis (optional limits and motor)
        Spring,     // Soft distance constraint (stiffness + damping)
        Slider,     // Movement along a single axis, no rotation
        BallSocket, // Free rotation, no translation
        Distance,   // Rigid rod (or rope with DistanceIsMaxOnly)
    }

    /// <summary>Implement on a Behavior next to a <see cref="PhysicsJoint"/> to hear when it breaks.</summary>
    public interface IJointBreakHandler
    {
        void OnJointBreak(PhysicsJoint joint, float breakForce);
    }

    /// <summary>
    /// Constrains this GameObject's <see cref="Rigidbody"/> to another body (or a world point) with velocity impulses
    /// that respect both masses and inertia tensors. Solved for all joints at the start of each fixed step
    /// (<see cref="SolveAll"/>), before bodies integrate. Anchors are local to their body and rotate with it.
    /// </summary>
    public sealed class PhysicsJoint : Behavior
    {
        // ── Configuration ──
        [Persist] public JointType Type { get; set; } = JointType.Fixed;

        /// <summary>Path to the connected body's GameObject (empty = world anchor).</summary>
        [Persist] public string ConnectedBodyPath { get; set; } = "";

        /// <summary>Local-space anchor point on this body.</summary>
        [Persist] public Vector3 Anchor { get; set; } = new(0, 0, 0);

        /// <summary>Local-space anchor point on the connected body (or world if no body).</summary>
        [Persist] public Vector3 ConnectedAnchor { get; set; } = new(0, 0, 0);

        /// <summary>When true, <see cref="ConnectedAnchor"/> is computed on the first step so both anchors start at the same world point.</summary>
        [Persist] public bool AutoConfigureConnectedAnchor { get; set; } = false;

        /// <summary>Axis for hinge/slider joints (local space of this body).</summary>
        [Persist] public Vector3 Axis { get; set; } = new(0, 1, 0);

        /// <summary>Break force (N) — joint breaks if the constraint force exceeds this value (0 = unbreakable).</summary>
        [Persist] public float BreakForce { get; set; } = 0f;

        /// <summary>Break torque (N·m) — joint breaks if the constraint torque exceeds this value (0 = unbreakable).</summary>
        [Persist] public float BreakTorque { get; set; } = 0f;

        // ── Spring parameters ──
        /// <summary>Spring stiffness (N/m).</summary>
        [Persist] public float SpringForce { get; set; } = 100f;
        /// <summary>Spring damping (N·s/m).</summary>
        [Persist] public float SpringDamper { get; set; } = 10f;
        [Persist] public float SpringTargetDistance { get; set; } = 0f;

        // ── Distance ──
        /// <summary>Rod length for <see cref="JointType.Distance"/>; negative = the distance when the joint first solves.</summary>
        [Persist] public float Distance { get; set; } = -1f;
        /// <summary>Rope: only stops the anchors from moving further apart than <see cref="Distance"/>.</summary>
        [Persist] public bool DistanceIsMaxOnly { get; set; } = false;

        // ── Hinge limits (degrees, relative to the starting angle) ──
        [Persist] public bool UseLimits { get; set; } = false;
        [Persist] public float LimitMin { get; set; } = -45f;
        [Persist] public float LimitMax { get; set; } = 45f;

        // ── Motor ──
        [Persist] public bool UseMotor { get; set; } = false;
        /// <summary>Target hinge speed in degrees per second.</summary>
        [Persist] public float MotorTargetVelocity { get; set; } = 0f;
        /// <summary>Maximum motor torque (N·m).</summary>
        [Persist] public float MotorForce { get; set; } = 10f;

        /// <summary>Solver iterations shared by all joints each fixed step.</summary>
        public static int SolverIterations { get; set; } = 10;

        /// <summary>Fraction of the position error corrected per step (Baumgarte).</summary>
        const float Beta = 0.2f;

        // ── Runtime ──
        private Rigidbody? _body;
        private Rigidbody? _connectedBody;
        private bool _bodiesResolved;
        private bool _broken;
        private bool _initialized;

        // Frames captured on the first solve.
        SN.Quaternion _relRot0 = SN.Quaternion.Identity; // inverse(qB) * qA at start
        SN.Vector3 _axisInB, _refInA, _refInB;
        float _distance;

        // Per-step accumulated impulses (for break detection and clamped rows).
        SN.Vector3 _linImpulse, _angImpulse;
        float _limitImpulse, _motorImpulse;

        /// <summary>True if the joint has been broken by exceeding break thresholds.</summary>
        public bool IsBroken => _broken;

        /// <summary>Connected body set from script (overrides <see cref="ConnectedBodyPath"/>).</summary>
        public Rigidbody? ConnectedBody
        {
            get { ResolveBodies(); return _connectedBody; }
            set { _connectedBody = value; _bodiesResolved = true; _body ??= GetComponent<Rigidbody>(); _initialized = false; }
        }

        /// <summary>Constraint force (N) and torque (N·m) applied during the last fixed step.</summary>
        public SN.Vector3 CurrentForce { get; private set; }
        public SN.Vector3 CurrentTorque { get; private set; }

        /// <summary>Current hinge angle in degrees, relative to the starting pose.</summary>
        public float HingeAngle { get; private set; }

        /// <summary>Event fired when the joint breaks.</summary>
        public event Action? OnJointBreak;

        // ── Static registry ──
        private static readonly List<PhysicsJoint> _allJoints = new(32);
        public static IReadOnlyList<PhysicsJoint> AllJoints => _allJoints;

        public override void OnEnable()
        {
            base.OnEnable();
            if (!_allJoints.Contains(this)) _allJoints.Add(this);
        }

        public override void OnDisable()
        {
            _allJoints.Remove(this);
            base.OnDisable();
        }

        internal void ShiftCachedWorld(SN.Vector3 delta)
        {
            // A world-anchored joint stores its anchor in world space.
            if (_connectedBody != null || !string.IsNullOrEmpty(ConnectedBodyPath)) return;
            if (AutoConfigureConnectedAnchor && !_initialized) return;
            ConnectedAnchor = new Vector3(ConnectedAnchor.X + delta.X, ConnectedAnchor.Y + delta.Y, ConnectedAnchor.Z + delta.Z);
        }

        public override void Start()
        {
            _bodiesResolved = false;
            ResolveBodies();
        }

        void ResolveBodies()
        {
            if (_bodiesResolved) return;
            _bodiesResolved = true;
            _body = GetComponent<Rigidbody>();
            _connectedBody = null;
            if (string.IsNullOrEmpty(ConnectedBodyPath)) return;
            var go = SceneQuery.FindByPath(ConnectedBodyPath);
            _connectedBody = go?.GetComponent<Rigidbody>();
        }

        /// <summary>Solve every active joint for one fixed step of <paramref name="dt"/> seconds.</summary>
        public static void SolveAll(float dt)
        {
            if (dt <= 0f || _allJoints.Count == 0) return;
            int n = _allJoints.Count;
            var active = s_scratch;
            active.Clear();
            for (int i = 0; i < n; i++)
            {
                var j = _allJoints[i];
                if (j.Prepare(dt)) active.Add(j);
            }
            if (active.Count == 0) return;

            int iterations = Math.Max(1, SolverIterations);
            for (int it = 0; it < iterations; it++)
                for (int i = 0; i < active.Count; i++)
                    active[i].SolveVelocity(dt);

            for (int i = 0; i < active.Count; i++)
                active[i].Finish(dt);
            active.Clear();
        }

        static readonly List<PhysicsJoint> s_scratch = new(32);

        // ── Body state used during a solve (velocities include this step's gravity / forces) ──
        SN.Vector3 _vA, _wA, _vB, _wB;
        SN.Vector3 _pendingA, _pendingB;
        float _invMA, _invMB;

        bool Prepare(float dt)
        {
            if (_broken || !IsActiveAndEnabled) return false;
            ResolveBodies();
            var a = _body;
            if (a == null || !a.IsActiveAndEnabled) return false;
            var b = _connectedBody != null && _connectedBody.IsActiveAndEnabled ? _connectedBody : null;
            if (a.IsKinematic && (b == null || b.IsKinematic)) return false;

            if (!_initialized) Initialize(a, b);

            _invMA = a.InverseMass;
            _invMB = b?.InverseMass ?? 0f;
            _pendingA = a.PendingVelocityDelta(dt);
            _pendingB = b?.PendingVelocityDelta(dt) ?? SN.Vector3.Zero;
            _vA = a.Velocity + _pendingA;
            _wA = a.AngularVelocity;
            _vB = b != null ? b.Velocity + _pendingB : SN.Vector3.Zero;
            _wB = b?.AngularVelocity ?? SN.Vector3.Zero;
            _linImpulse = _angImpulse = SN.Vector3.Zero;
            _limitImpulse = _motorImpulse = 0f;
            return true;
        }

        void Initialize(Rigidbody a, Rigidbody? b)
        {
            _initialized = true;
            var qA = a.Transform.WorldRotation;
            var qB = b?.Transform.WorldRotation ?? SN.Quaternion.Identity;
            if (AutoConfigureConnectedAnchor)
            {
                var pA = a.Transform.TransformPoint(ToSN(Anchor));
                var local = b != null ? b.Transform.InverseTransformPoint(pA) : pA;
                ConnectedAnchor = new Vector3(local.X, local.Y, local.Z);
            }
            _relRot0 = SN.Quaternion.Concatenate(qA, SN.Quaternion.Inverse(qB));

            var axisW = WorldAxis(a);
            _axisInB = SN.Vector3.Transform(axisW, SN.Quaternion.Inverse(qB));
            var refW = AnyPerpendicular(axisW);
            _refInA = SN.Vector3.Transform(refW, SN.Quaternion.Inverse(qA));
            _refInB = SN.Vector3.Transform(refW, SN.Quaternion.Inverse(qB));

            GetAnchors(a, b, out var wa, out var wb);
            float d = SN.Vector3.Distance(wa, wb);
            _distance = Distance >= 0f ? Distance : d;
        }

        void GetAnchors(Rigidbody a, Rigidbody? b, out SN.Vector3 anchorA, out SN.Vector3 anchorB)
        {
            anchorA = a.Transform.TransformPoint(ToSN(Anchor));
            anchorB = b != null ? b.Transform.TransformPoint(ToSN(ConnectedAnchor)) : ToSN(ConnectedAnchor);
        }

        SN.Vector3 WorldAxis(Rigidbody a)
        {
            var axis = ToSN(Axis);
            if (axis.LengthSquared() < 1e-12f) axis = SN.Vector3.UnitY;
            return SN.Vector3.Normalize(a.Transform.TransformDirection(SN.Vector3.Normalize(axis)));
        }

        void SolveVelocity(float dt)
        {
            var a = _body!;
            var b = _connectedBody != null && _connectedBody.IsActiveAndEnabled ? _connectedBody : null;
            var comA = a.Transform.WorldPosition;
            var comB = b?.Transform.WorldPosition ?? SN.Vector3.Zero;
            GetAnchors(a, b, out var pA, out var pB);
            var rA = pA - comA;
            var rB = b != null ? pB - comB : SN.Vector3.Zero;
            var error = pA - pB;
            float bias = Beta / dt;

            switch (Type)
            {
                case JointType.BallSocket:
                    SolvePoint(a, b, rA, rB, error, bias);
                    break;
                case JointType.Fixed:
                    SolveAngularLock(a, b, bias);
                    SolvePoint(a, b, rA, rB, error, bias);
                    break;
                case JointType.Hinge:
                    SolveHingeAngular(a, b, bias, dt);
                    SolvePoint(a, b, rA, rB, error, bias);
                    break;
                case JointType.Slider:
                {
                    SolveAngularLock(a, b, bias);
                    var axis = WorldAxis(a);
                    var t1 = AnyPerpendicular(axis);
                    var t2 = SN.Vector3.Cross(axis, t1);
                    SolveLinearRow(a, b, rA, rB, t1, SN.Vector3.Dot(error, t1) * bias);
                    SolveLinearRow(a, b, rA, rB, t2, SN.Vector3.Dot(error, t2) * bias);
                    break;
                }
                case JointType.Distance:
                {
                    float len = error.Length();
                    if (len < 1e-6f) break;
                    var n = error / len;
                    float c = len - _distance;
                    if (DistanceIsMaxOnly && c < 0f) break;
                    float lambda = SolveLinearRow(a, b, rA, rB, n, c * bias, apply: false);
                    if (DistanceIsMaxOnly && lambda > 0f) break;
                    ApplyLinear(a, b, rA, rB, n * lambda);
                    break;
                }
                case JointType.Spring:
                    SolveSpring(a, b, rA, rB, error, dt);
                    break;
            }
        }

        /// <summary>
        /// Point-to-point rows solved as one 3×3 block: per-axis rows are strongly coupled when the lever arm is
        /// long relative to the inertia (a pendulum bob), and Gauss-Seidel on them converges too slowly.
        /// </summary>
        void SolvePoint(Rigidbody a, Rigidbody? b, SN.Vector3 rA, SN.Vector3 rB, SN.Vector3 error, float bias)
        {
            var c0 = PointResponse(a, b, rA, rB, SN.Vector3.UnitX);
            var c1 = PointResponse(a, b, rA, rB, SN.Vector3.UnitY);
            var c2 = PointResponse(a, b, rA, rB, SN.Vector3.UnitZ);
            var k = new SN.Matrix4x4(
                c0.X, c0.Y, c0.Z, 0f,
                c1.X, c1.Y, c1.Z, 0f,
                c2.X, c2.Y, c2.Z, 0f,
                0f, 0f, 0f, 1f);
            if (!SN.Matrix4x4.Invert(k, out var kInv))
            {
                SolveLinearRow(a, b, rA, rB, SN.Vector3.UnitX, error.X * bias);
                SolveLinearRow(a, b, rA, rB, SN.Vector3.UnitY, error.Y * bias);
                SolveLinearRow(a, b, rA, rB, SN.Vector3.UnitZ, error.Z * bias);
                return;
            }
            var relV = _vA + SN.Vector3.Cross(_wA, rA) - _vB - SN.Vector3.Cross(_wB, rB);
            var p = SN.Vector3.TransformNormal(-(relV + error * bias), kInv);
            ApplyLinear(a, b, rA, rB, p);
        }

        /// <summary>Relative anchor velocity change caused by a unit impulse along <paramref name="dir"/>.</summary>
        SN.Vector3 PointResponse(Rigidbody a, Rigidbody? b, SN.Vector3 rA, SN.Vector3 rB, SN.Vector3 dir)
        {
            var dv = dir * (_invMA + _invMB) + SN.Vector3.Cross(a.ApplyInverseInertia(SN.Vector3.Cross(rA, dir)), rA);
            if (b != null) dv += SN.Vector3.Cross(b.ApplyInverseInertia(SN.Vector3.Cross(rB, dir)), rB);
            return dv;
        }

        /// <summary>One scalar row along <paramref name="n"/>: drives n·(vA + wA×rA − vB − wB×rB) to −<paramref name="biasVel"/>.</summary>
        float SolveLinearRow(Rigidbody a, Rigidbody? b, SN.Vector3 rA, SN.Vector3 rB, SN.Vector3 n, float biasVel, bool apply = true)
        {
            var relV = _vA + SN.Vector3.Cross(_wA, rA) - _vB - SN.Vector3.Cross(_wB, rB);
            float cdot = SN.Vector3.Dot(relV, n);
            var rnA = SN.Vector3.Cross(rA, n);
            var rnB = SN.Vector3.Cross(rB, n);
            float k = _invMA + _invMB
                + SN.Vector3.Dot(rnA, a.ApplyInverseInertia(rnA))
                + (b != null ? SN.Vector3.Dot(rnB, b.ApplyInverseInertia(rnB)) : 0f);
            if (k < 1e-9f) return 0f;
            float lambda = -(cdot + biasVel) / k;
            if (apply) ApplyLinear(a, b, rA, rB, n * lambda);
            return lambda;
        }

        void ApplyLinear(Rigidbody a, Rigidbody? b, SN.Vector3 rA, SN.Vector3 rB, SN.Vector3 p)
        {
            _vA += p * _invMA;
            _wA += a.ApplyInverseInertia(SN.Vector3.Cross(rA, p));
            if (b != null)
            {
                _vB -= p * _invMB;
                _wB -= b.ApplyInverseInertia(SN.Vector3.Cross(rB, p));
            }
            _linImpulse += p;
        }

        /// <summary>Angular row about unit <paramref name="axis"/>: drives axis·(wA − wB) to −<paramref name="biasVel"/>.</summary>
        float AngularLambda(Rigidbody a, Rigidbody? b, SN.Vector3 axis, float biasVel)
        {
            float cdot = SN.Vector3.Dot(_wA - _wB, axis);
            float k = SN.Vector3.Dot(axis, a.ApplyInverseInertia(axis))
                + (b != null ? SN.Vector3.Dot(axis, b.ApplyInverseInertia(axis)) : 0f);
            if (k < 1e-9f) return 0f;
            return -(cdot + biasVel) / k;
        }

        void ApplyAngular(Rigidbody a, Rigidbody? b, SN.Vector3 angularImpulse)
        {
            _wA += a.ApplyInverseInertia(angularImpulse);
            if (b != null) _wB -= b.ApplyInverseInertia(angularImpulse);
            _angImpulse += angularImpulse;
        }

        /// <summary>Small-angle rotation error of A relative to B, as a world vector (axis × angle).</summary>
        SN.Vector3 RotationError(Rigidbody a, Rigidbody? b)
        {
            var qA = a.Transform.WorldRotation;
            var qB = b?.Transform.WorldRotation ?? SN.Quaternion.Identity;
            // Current relative rotation vs the starting one, expressed in world space.
            var target = SN.Quaternion.Concatenate(_relRot0, qB); // where A should be
            var err = SN.Quaternion.Concatenate(SN.Quaternion.Inverse(target), qA); // qA * inverse(target)
            if (err.W < 0f) err = new SN.Quaternion(-err.X, -err.Y, -err.Z, -err.W);
            return new SN.Vector3(err.X, err.Y, err.Z) * 2f;
        }

        void SolveAngularLock(Rigidbody a, Rigidbody? b, float bias)
        {
            var e = RotationError(a, b);
            for (int i = 0; i < 3; i++)
            {
                var axis = i == 0 ? SN.Vector3.UnitX : i == 1 ? SN.Vector3.UnitY : SN.Vector3.UnitZ;
                float lambda = AngularLambda(a, b, axis, SN.Vector3.Dot(e, axis) * bias);
                ApplyAngular(a, b, axis * lambda);
            }
        }

        void SolveHingeAngular(Rigidbody a, Rigidbody? b, float bias, float dt)
        {
            var qB = b?.Transform.WorldRotation ?? SN.Quaternion.Identity;
            var axisA = WorldAxis(a);
            var axisB = SN.Vector3.Normalize(SN.Vector3.Transform(_axisInB, qB));

            // Keep the hinge axes aligned: only rotation about the axis is free.
            var misalign = SN.Vector3.Cross(axisA, axisB);
            var t1 = AnyPerpendicular(axisA);
            var t2 = SN.Vector3.Cross(axisA, t1);
            ApplyAngular(a, b, t1 * AngularLambda(a, b, t1, -SN.Vector3.Dot(misalign, t1) * bias));
            ApplyAngular(a, b, t2 * AngularLambda(a, b, t2, -SN.Vector3.Dot(misalign, t2) * bias));

            var qA = a.Transform.WorldRotation;
            var refA = SN.Vector3.Transform(_refInA, qA);
            var refB = SN.Vector3.Transform(_refInB, qB);
            float angle = MathF.Atan2(SN.Vector3.Dot(SN.Vector3.Cross(refB, refA), axisA), SN.Vector3.Dot(refB, refA));
            HingeAngle = angle * (180f / MathF.PI);

            if (UseMotor)
            {
                float target = MotorTargetVelocity * (MathF.PI / 180f);
                float lambda = AngularLambda(a, b, axisA, -target);
                float maxImpulse = MathF.Max(0f, MotorForce) * dt;
                float old = _motorImpulse;
                _motorImpulse = Math.Clamp(old + lambda, -maxImpulse, maxImpulse);
                ApplyAngular(a, b, axisA * (_motorImpulse - old));
            }

            if (UseLimits)
            {
                float min = MathF.Min(LimitMin, LimitMax) * (MathF.PI / 180f);
                float max = MathF.Max(LimitMin, LimitMax) * (MathF.PI / 180f);
                if (angle < min)
                {
                    float lambda = AngularLambda(a, b, axisA, (angle - min) * bias);
                    float old = _limitImpulse;
                    _limitImpulse = MathF.Max(0f, old + lambda);
                    ApplyAngular(a, b, axisA * (_limitImpulse - old));
                }
                else if (angle > max)
                {
                    float lambda = AngularLambda(a, b, axisA, (angle - max) * bias);
                    float old = _limitImpulse;
                    _limitImpulse = MathF.Min(0f, old + lambda);
                    ApplyAngular(a, b, axisA * (_limitImpulse - old));
                }
            }
        }

        // Soft constraint (implicit spring): stable for any stiffness / damping.
        void SolveSpring(Rigidbody a, Rigidbody? b, SN.Vector3 rA, SN.Vector3 rB, SN.Vector3 error, float dt)
        {
            float len = error.Length();
            if (len < 1e-6f) return;
            var n = error / len;
            float c = len - SpringTargetDistance;
            float stiffness = MathF.Max(0f, SpringForce);
            float damping = MathF.Max(0f, SpringDamper);
            float denom = dt * (damping + dt * stiffness);
            if (denom < 1e-9f) return;
            float gamma = 1f / denom;
            float biasVel = c * dt * stiffness * gamma;

            var relV = _vA + SN.Vector3.Cross(_wA, rA) - _vB - SN.Vector3.Cross(_wB, rB);
            float cdot = SN.Vector3.Dot(relV, n);
            var rnA = SN.Vector3.Cross(rA, n);
            var rnB = SN.Vector3.Cross(rB, n);
            float k = _invMA + _invMB
                + SN.Vector3.Dot(rnA, a.ApplyInverseInertia(rnA))
                + (b != null ? SN.Vector3.Dot(rnB, b.ApplyInverseInertia(rnB)) : 0f);
            float accumulated = SN.Vector3.Dot(_linImpulse, n);
            float lambda = -(cdot + biasVel + gamma * accumulated) / (k + gamma);
            ApplyLinear(a, b, rA, rB, n * lambda);
        }

        void Finish(float dt)
        {
            var a = _body!;
            var b = _connectedBody != null && _connectedBody.IsActiveAndEnabled ? _connectedBody : null;

            // Write back, removing the predicted gravity / force delta the bodies add themselves.
            if (!a.IsKinematic)
            {
                a.Velocity = _vA - _pendingA;
                a.AngularVelocity = _wA;
                a.WakeUp();
            }
            if (b != null && !b.IsKinematic)
            {
                b.Velocity = _vB - _pendingB;
                b.AngularVelocity = _wB;
                b.WakeUp();
            }

            CurrentForce = _linImpulse / dt;
            CurrentTorque = _angImpulse / dt;
            float force = CurrentForce.Length();
            float torque = CurrentTorque.Length();
            if (BreakForce > 0f && force > BreakForce) Break(force);
            else if (BreakTorque > 0f && torque > BreakTorque) Break(torque);
        }

        /// <summary>Break the joint (stops solving; raises <see cref="OnJointBreak"/> and <see cref="IJointBreakHandler"/>).</summary>
        public void Break() => Break(CurrentForce.Length());

        void Break(float breakForce)
        {
            if (_broken) return;
            _broken = true;
            try { OnJointBreak?.Invoke(); }
            catch (Exception ex) { Log.Error(ex, "PhysicsJoint.OnJointBreak"); }
            var go = gameObject;
            if (go == null) return;
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is not IJointBreakHandler h || !behaviors[i].IsActiveAndEnabled) continue;
                try { h.OnJointBreak(this, breakForce); }
                catch (Exception ex) { Log.Error(ex, $"OnJointBreak@{behaviors[i].GetType().Name}"); }
            }
        }

        /// <summary>Re-enable a broken joint and re-capture its starting frames on the next step.</summary>
        public void Repair()
        {
            _broken = false;
            _initialized = false;
        }

        static SN.Vector3 AnyPerpendicular(SN.Vector3 axis)
        {
            var other = MathF.Abs(axis.X) < 0.9f ? SN.Vector3.UnitX : SN.Vector3.UnitY;
            return SN.Vector3.Normalize(SN.Vector3.Cross(axis, other));
        }

        private static SN.Vector3 ToSN(Vector3 v) => new((float)v.X, (float)v.Y, (float)v.Z);
    }
}
