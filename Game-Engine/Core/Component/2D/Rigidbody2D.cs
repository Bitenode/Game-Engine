#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// 2D rigidbody for the XY plane. Has no per-object FixedUpdate: <see cref="Physics2D.Step"/> runs once per
    /// fixed step from the game loop and, for every body, integrates forces/gravity → solves 2D joints → moves and
    /// resolves against colliders and tilemaps → raises collision/trigger callbacks. Uses the first
    /// <see cref="Collider2D"/> on the GameObject; adds a <see cref="BoxCollider2D"/> at runtime when there is none.
    /// The body pivot (center of mass) is the transform's world origin. Rotation is the world Z angle and is only
    /// simulated when <see cref="FreezeRotation"/> is off (default on, so older scenes never start spinning).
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

        /// <summary>When true (default) contacts, torques and joints never rotate the body.</summary>
        [Persist] public bool FreezeRotation { get; set; } = true;

        /// <summary>Fraction of angular velocity removed per second (same model as <see cref="Drag"/>).</summary>
        [Persist] public float AngularDrag { get; set; } = 0.05f;

        public float VelocityX { get; set; }
        public float VelocityY { get; set; }

        /// <summary>Counter-clockwise angular velocity in degrees per second.</summary>
        public float AngularVelocity { get; set; }

        /// <summary>Convenience view of <see cref="VelocityX"/>/<see cref="VelocityY"/>.</summary>
        public SN.Vector2 Velocity
        {
            get => new(VelocityX, VelocityY);
            set { VelocityX = value.X; VelocityY = value.Y; }
        }

        /// <summary>World Z angle in degrees (counter-clockwise). Setting it writes the transform's local Z (roll) Euler angle.</summary>
        [HideInInspector]
        public float Rotation
        {
            get => Collider2D.WorldAngleRadians(Transform) * (180f / MathF.PI);
            set => SetWorldAngle(Transform, value);
        }

        /// <summary>World XY of the body pivot.</summary>
        [HideInInspector]
        public SN.Vector2 Position
        {
            get { var p = Transform.WorldPosition; return new SN.Vector2(p.X, p.Y); }
            set => Physics2D.SetWorldXY(Transform, value.X, value.Y);
        }

        /// <summary>Moment of inertia about the pivot (mass·u²), derived from the collider shape and <see cref="Mass"/>.</summary>
        public float Inertia => MathF.Max(1e-4f, Mass) * MathF.Max(1e-4f, Collider?.UnitInertia() ?? 1f / 6f);

        public bool IsGrounded { get; internal set; }
        /// <summary>True when the last step hit something above (velocity Y was zeroed).</summary>
        public bool IsTouchingCeiling { get; internal set; }
        /// <summary>True when the last step hit a wall on either side (velocity X was zeroed).</summary>
        public bool IsTouchingWall { get; internal set; }

        internal SN.Vector2 PendingForce;
        internal SN.Vector2 PendingImpulse;
        internal float PendingTorque;
        internal float PendingAngularImpulse;
        internal SN.Vector2 StepVelocity;

        internal float InverseMass => IsKinematic ? 0f : (Mass > 1e-4f ? 1f / Mass : 1f);
        internal float InverseInertia => IsKinematic || FreezeRotation ? 0f : 1f / Inertia;
        internal bool IsDynamic => !IsKinematic && IsActiveAndEnabled;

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

        /// <summary>Continuous torque (mass·u²/s², counter-clockwise positive). Ignored while <see cref="FreezeRotation"/> is on.</summary>
        public void AddTorque(float torque) => PendingTorque += torque;

        /// <summary>Instant angular impulse (mass·u²/s): angular velocity += impulse / <see cref="Inertia"/> (in rad/s).</summary>
        public void AddAngularImpulse(float impulse) => PendingAngularImpulse += impulse;

        /// <summary>Force at a world point: linear force plus torque (point − pivot) × force.</summary>
        public void AddForceAtPosition(SN.Vector2 force, SN.Vector2 worldPoint)
        {
            PendingForce += force;
            PendingTorque += Cross(worldPoint - Position, force);
        }

        /// <summary>Impulse at a world point: linear impulse plus angular impulse (point − pivot) × impulse.</summary>
        public void AddImpulseAtPosition(SN.Vector2 impulse, SN.Vector2 worldPoint)
        {
            PendingImpulse += impulse;
            PendingAngularImpulse += Cross(worldPoint - Position, impulse);
        }

        /// <summary>Velocity of a world point on the body (linear + angular).</summary>
        public SN.Vector2 GetPointVelocity(SN.Vector2 worldPoint)
        {
            var r = worldPoint - Position;
            float w = AngularVelocity * (MathF.PI / 180f);
            return Velocity + new SN.Vector2(-w * r.Y, w * r.X);
        }

        static float Cross(SN.Vector2 a, SN.Vector2 b) => a.X * b.Y - a.Y * b.X;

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

        /// <summary>Rotates <paramref name="t"/> about world Z to <paramref name="degrees"/> by adjusting its local roll; pitch/yaw are kept.</summary>
        internal static void SetWorldAngle(Transform t, float degrees)
        {
            float current = Collider2D.WorldAngleRadians(t) * (180f / MathF.PI);
            float delta = (float)Math.IEEERemainder(degrees - current, 360.0);
            if (MathF.Abs(delta) < 1e-6f) return;
            float sign = t.TransformDirection(SN.Vector3.UnitZ).Z >= 0f ? 1f : -1f;
            var r = t.Rotation;
            double z = Math.IEEERemainder(r.Z + delta * sign, 360.0);
            t.Rotation = new Vector3(r.X, r.Y, z);
        }
    }
}
