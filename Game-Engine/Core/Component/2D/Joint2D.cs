#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>Implement on any Behavior to be told when a <see cref="Joint2D"/> on the same GameObject breaks.</summary>
    public interface IJointBreak2DHandler
    {
        void OnJointBreak2D(Joint2D joint);
    }

    /// <summary>
    /// Base for 2D joints between this GameObject's <see cref="Rigidbody2D"/> and a connected body (or the world when
    /// none). Solved with sequential impulses inside <see cref="Physics2D.Step"/> using the bodies' masses and inertia.
    /// Anchors are in world units relative to each body's pivot and rotate with the body (they are not scaled).
    /// Without a connected body, the connected anchor is a world point.
    /// </summary>
    public abstract class Joint2D : Behavior
    {
        /// <summary>Hierarchy path (<c>Root/Child</c>) of the connected body's GameObject; empty = world. <see cref="ConnectedBody"/> overrides it.</summary>
        [Persist] public string ConnectedBodyPath { get; set; } = "";
        [Persist] public float AnchorX { get; set; }
        [Persist] public float AnchorY { get; set; }
        [Persist] public float ConnectedAnchorX { get; set; }
        [Persist] public float ConnectedAnchorY { get; set; }

        /// <summary>On the first solve after enabling, place the connected anchor where this body's anchor currently is.</summary>
        [Persist] public bool AutoConfigureConnectedAnchor { get; set; } = true;

        /// <summary>When false (default) the two connected bodies do not collide with each other.</summary>
        [Persist] public bool EnableCollision { get; set; }

        /// <summary>Breaks when the constraint force exceeds this (mass·u/s²). 0 = unbreakable.</summary>
        [Persist] public float BreakForce { get; set; }

        /// <summary>Breaks when the constraint torque exceeds this (mass·u²/s²). 0 = unbreakable.</summary>
        [Persist] public float BreakTorque { get; set; }

        Rigidbody2D? _connected;
        Rigidbody2D? _pathBody;
        string? _pathResolved;

        /// <summary>Connected body. Set from code to override <see cref="ConnectedBodyPath"/>; null = resolve the path (or world).</summary>
        [HideInInspector]
        public Rigidbody2D? ConnectedBody
        {
            get
            {
                if (_connected != null && _connected.gameObject != null) return _connected;
                if (string.IsNullOrEmpty(ConnectedBodyPath)) return null;
                if (_pathBody != null && _pathBody.gameObject != null && string.Equals(_pathResolved, ConnectedBodyPath, StringComparison.Ordinal))
                    return _pathBody;
                var go = SceneQuery.FindByPath(ConnectedBodyPath) ?? SceneQuery.FindByName(ConnectedBodyPath, StringComparison.Ordinal);
                _pathBody = go?.Behaviors.OfType<Rigidbody2D>().FirstOrDefault();
                _pathResolved = ConnectedBodyPath;
                return _pathBody;
            }
            set => _connected = value;
        }

        /// <summary>The <see cref="Rigidbody2D"/> this joint drives (same GameObject).</summary>
        public Rigidbody2D? AttachedRigidbody => GetComponent<Rigidbody2D>();

        /// <summary>Set once the joint exceeded <see cref="BreakForce"/>/<see cref="BreakTorque"/>; disable and re-enable to restore it.</summary>
        public bool IsBroken { get; private set; }

        /// <summary>Constraint force applied to the connected body during the last step (mass·u/s²).</summary>
        public SN.Vector2 ReactionForce { get; private set; }

        /// <summary>Constraint torque applied during the last step (mass·u²/s²).</summary>
        public float ReactionTorque { get; private set; }

        /// <summary>Raised once when the joint breaks.</summary>
        public event Action<Joint2D>? OnJointBreak;

        static readonly List<Joint2D> s_all = new(16);
        public static IReadOnlyList<Joint2D> All => s_all;

        public override void OnEnable()
        {
            base.OnEnable();
            if (!s_all.Contains(this)) s_all.Add(this);
            IsBroken = false;
            Configured = false;
        }

        public override void OnDisable()
        {
            s_all.Remove(this);
            base.OnDisable();
        }

        /// <summary>Breaks the joint now: stops solving, raises <see cref="OnJointBreak"/> and <see cref="IJointBreak2DHandler.OnJointBreak2D"/>.</summary>
        public void Break()
        {
            if (IsBroken) return;
            IsBroken = true;
            try { OnJointBreak?.Invoke(this); }
            catch (Exception ex) { Log.Error(ex, $"{GetType().Name}.OnJointBreak"); }
            var go = gameObject;
            if (go == null) return;
            foreach (var b in go.Behaviors.ToArray())
            {
                if (b is not IJointBreak2DHandler h || !b.IsActiveAndEnabled) continue;
                try { h.OnJointBreak2D(this); }
                catch (Exception ex) { Log.Error(ex, $"OnJointBreak2D@{b.GetType().Name}"); }
            }
        }

        // ───────────────────────────────────────────── solver plumbing

        internal const float Baumgarte = 0.2f;

        private protected SolverBody2D A = null!, B = null!;
        private protected SN.Vector2 RA, RB;
        internal SN.Vector2 AccLinear;
        internal float AccAngular;
        private protected bool Configured;

        private protected SN.Vector2 Anchor => new(AnchorX, AnchorY);
        private protected SN.Vector2 ConnectedAnchor => new(ConnectedAnchorX, ConnectedAnchorY);

        internal void Prepare(SolverBody2D a, SolverBody2D b, float dt)
        {
            A = a;
            B = b;
            AccLinear = default;
            AccAngular = 0f;
            RA = Rotate(Anchor, a.Angle);
            bool configure = !Configured;
            if (configure && AutoConfigureConnectedAnchor)
            {
                var world = a.P + RA;
                var local = b.Rb != null ? Rotate(world - b.P, -b.Angle) : world;
                ConnectedAnchorX = local.X;
                ConnectedAnchorY = local.Y;
            }
            RB = Rotate(ConnectedAnchor, b.Angle);
            if (configure)
            {
                Configured = true;
                OnConfigure();
            }
            PrepareConstraint(dt);
        }

        /// <summary>First solve after enabling (anchors are final). Joints capture rest distance / reference angle here.</summary>
        private protected virtual void OnConfigure() { }

        private protected abstract void PrepareConstraint(float dt);

        internal abstract void SolveVelocity(float dt);

        internal void StoreReaction(float dt)
        {
            ReactionForce = AccLinear / dt;
            ReactionTorque = AccAngular / dt;
        }

        internal bool ExceedsBreakLimits
            => (BreakForce > 0f && ReactionForce.Length() > BreakForce)
            || (BreakTorque > 0f && MathF.Abs(ReactionTorque) > BreakTorque);

        private protected SN.Vector2 WorldAnchorA => A.P + RA;
        private protected SN.Vector2 WorldAnchorB => B.P + RB;

        /// <summary>World position of this body's anchor (from the current transform).</summary>
        public SN.Vector2 GetWorldAnchor()
        {
            var rb = AttachedRigidbody;
            if (rb == null) return Anchor;
            return rb.Position + Rotate(Anchor, rb.Rotation * (MathF.PI / 180f));
        }

        /// <summary>World position of the connected anchor (from the current transform; a world point without a connected body).</summary>
        public SN.Vector2 GetWorldConnectedAnchor()
        {
            var rb = ConnectedBody;
            if (rb == null) return ConnectedAnchor;
            return rb.Position + Rotate(ConnectedAnchor, rb.Rotation * (MathF.PI / 180f));
        }

        private protected static SN.Vector2 Rotate(SN.Vector2 v, float radians)
        {
            float c = MathF.Cos(radians), s = MathF.Sin(radians);
            return new SN.Vector2(c * v.X - s * v.Y, s * v.X + c * v.Y);
        }

        private protected static float Cross(SN.Vector2 a, SN.Vector2 b) => a.X * b.Y - a.Y * b.X;

        /// <summary>ω × r for a scalar angular velocity.</summary>
        private protected static SN.Vector2 Perp(float w, SN.Vector2 r) => new(-w * r.Y, w * r.X);

        private protected static float WrapAngle(float radians) => (float)Math.IEEERemainder(radians, Math.PI * 2.0);

        /// <summary>Relative anchor velocity (B − A).</summary>
        private protected SN.Vector2 RelativeAnchorVelocity()
            => B.V + Perp(B.W, RB) - A.V - Perp(A.W, RA);

        /// <summary>Applies <paramref name="impulse"/> to B at its anchor and the opposite to A.</summary>
        private protected void ApplyLinear(SN.Vector2 impulse)
        {
            A.V -= impulse * A.InvMass;
            A.W -= A.InvI * Cross(RA, impulse);
            B.V += impulse * B.InvMass;
            B.W += B.InvI * Cross(RB, impulse);
            AccLinear += impulse;
        }

        /// <summary>Angular impulse that increases (θA − θB).</summary>
        private protected void ApplyAngular(float impulse)
        {
            A.W += A.InvI * impulse;
            B.W -= B.InvI * impulse;
            AccAngular += impulse;
        }

        /// <summary>Rigid point-to-point constraint (both anchors coincide) with Baumgarte stabilization.</summary>
        private protected void SolvePointConstraint(float dt)
        {
            float mA = A.InvMass, mB = B.InvMass, iA = A.InvI, iB = B.InvI;
            float k11 = mA + mB + iA * RA.Y * RA.Y + iB * RB.Y * RB.Y;
            float k12 = -iA * RA.X * RA.Y - iB * RB.X * RB.Y;
            float k22 = mA + mB + iA * RA.X * RA.X + iB * RB.X * RB.X;
            float det = k11 * k22 - k12 * k12;
            if (MathF.Abs(det) < 1e-12f) return;
            var c = WorldAnchorB - WorldAnchorA;
            var rhs = -(RelativeAnchorVelocity() + c * (Baumgarte / dt));
            float inv = 1f / det;
            var lambda = new SN.Vector2((k22 * rhs.X - k12 * rhs.Y) * inv, (k11 * rhs.Y - k12 * rhs.X) * inv);
            ApplyLinear(lambda);
        }
    }
}
