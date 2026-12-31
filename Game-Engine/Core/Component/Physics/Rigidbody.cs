#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Physics;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Rigidbody component — adds physics simulation (velocity, gravity, collision response)
    /// to a GameObject. Works with the CollisionWorld for overlap detection and triggers.
    /// Supports terrain heightmap collision, MeshCollider triangle collision,
    /// planet-relative gravity (pulls toward nearest planet center), and triggers.
    /// </summary>
    [ComponentCategory("Physics")]
    public sealed class Rigidbody : Behavior
    {
        // ── Properties ──
        [Persist] public float Mass { get; set; } = 1f;
        [Persist] public float Drag { get; set; } = 0.05f;
        [Persist] public float AngularDrag { get; set; } = 0.1f;
        [Persist] public bool UseGravity { get; set; } = true;
        [Persist] public bool IsKinematic { get; set; } = false;
        [Persist] public float Bounciness { get; set; } = 0.3f;
        [Persist] public float Friction { get; set; } = 0.5f;
        [Persist] public bool FreezeRotation { get; set; } = false;

        // ── Constraints ──
        [Persist] public bool FreezePositionX { get; set; } = false;
        [Persist] public bool FreezePositionY { get; set; } = false;
        [Persist] public bool FreezePositionZ { get; set; } = false;

        /// <summary>Bitmask of scene layers this body collides with (see <see cref="GameObject.Layer"/>). <c>-1</c> = all layers.</summary>
        [Persist] public int CollisionLayerMask { get; set; } = -1;

        /// <summary>
        /// <see cref="CollisionDetectionMode.Continuous"/> sweeps the collider along its motion when it moves more than
        /// half its smallest extent in one step and stops at the first box/capsule/mesh hit, so fast bodies do not tunnel.
        /// </summary>
        [Persist] public CollisionDetectionMode CollisionDetection { get; set; } = CollisionDetectionMode.Discrete;

        /// <summary>Multiplier on <see cref="Physics.Gravity"/> (or planet gravity) for this body. 0 = weightless.</summary>
        [Persist] public float GravityScale { get; set; } = 1f;

        /// <summary>
        /// <see cref="RigidbodyInterpolation.Interpolate"/> renders the body between its last two physics poses
        /// (using <see cref="Time.fixedInterpolationFactor"/>) so motion is smooth when the frame rate differs from the fixed rate.
        /// </summary>
        [Persist] public RigidbodyInterpolation Interpolation { get; set; } = RigidbodyInterpolation.None;

        // ── Runtime state ──
        public SN.Vector3 Velocity { get; set; } = SN.Vector3.Zero;
        /// <summary>World-space angular velocity in radians per second.</summary>
        public SN.Vector3 AngularVelocity { get; set; } = SN.Vector3.Zero;
        public bool IsGrounded { get; private set; }
        public bool IsSleeping { get; private set; }
        public bool IsUnderwater { get; private set; }
        public float UnderwaterDepth { get; private set; }
        public SN.Vector3 GroundNormal { get; private set; } = SN.Vector3.UnitY;

        /// <summary>Local "up" direction: toward planet surface if on a planet, else world +Y.</summary>
        public SN.Vector3 LocalUp { get; private set; } = SN.Vector3.UnitY;

        RigidbodyPlayer? _playerMotor;
        bool _playerMotorResolved;

        private SN.Vector3 _forceAccum = SN.Vector3.Zero;
        private SN.Vector3 _impulseAccum = SN.Vector3.Zero;
        private SN.Vector3 _torqueAccum = SN.Vector3.Zero;
        private float _sleepTimer;

        // Cached sibling components, refreshed when the GameObject's behavior list changes.
        Collider? _collider;
        CapsuleCollider? _capsule;
        BoxCollider? _box;
        SphereCollider? _sphere;
        int _componentVersion = -1;
        GameObject? _componentOwner;

        // Interpolation: physics pose before / after the last step, and what was last written for rendering.
        SN.Vector3 _prevPos, _currPos, _shownPos;
        SN.Quaternion _prevRot = SN.Quaternion.Identity, _currRot = SN.Quaternion.Identity, _shownRot = SN.Quaternion.Identity;
        bool _hasPose, _showingInterpolated;
        SN.Vector3 _sleepPos;

        // ── Trigger tracking ──
        private readonly HashSet<Collider> _currentTriggers = new();
        private readonly HashSet<Collider> _previousTriggers = new();
        static readonly List<int> _meshTriScratch = new(128);

        // ── Events ──
        public new event Action<Collider>? OnTriggerEnter;
        public new event Action<Collider>? OnTriggerStay;
        public new event Action<Collider>? OnTriggerExit;

        /// <summary>This body started touching something (fires once per contact). Behaviors also get <see cref="Behavior.OnCollisionEnter"/>.</summary>
        public event Action<Collision>? CollisionEntered;
        /// <summary>Each fixed step a contact continues.</summary>
        public event Action<Collision>? CollisionStayed;
        /// <summary>A contact ended (separated, or a side was disabled/destroyed).</summary>
        public event Action<Collision>? CollisionExited;

        /// <summary>Legacy (collider, normal) form. Fires once per contact on enter; collider is null for terrain/ground.</summary>
        [Obsolete("Use CollisionEntered (Action<Collision>) or override Behavior.OnCollisionEnter(Collision).")]
        public new event Action<Collider, SN.Vector3>? OnCollisionEnter;

        // ── Contact tracking (Enter/Stay/Exit) ──
        // Keyed by the other Collider, Terrain, PlanetTerrain, or s_groundKey for the Y=0 fallback plane.
        private readonly Dictionary<object, Collision> _contactsCurrent = new();
        private readonly Dictionary<object, Collision> _contactsPrevious = new();
        private int _contactsGeneration;
        static readonly object s_groundKey = new();
        static int s_sceneGeneration;

        static Rigidbody()
        {
            SceneService.SceneReplaced += () => s_sceneGeneration++;
        }

        // ── Registry ──
        private static readonly List<Rigidbody> _all = new(64);
        public static IReadOnlyList<Rigidbody> All => _all;

        public override void OnEnable()
        {
            base.OnEnable();
            _playerMotorResolved = false;
            _playerMotor = null;
            if (!_all.Contains(this)) _all.Add(this);
        }

        public override void OnDisable()
        {
            _all.Remove(this);
            _playerMotorResolved = false;
            _playerMotor = null;
            ExitAllContacts();
            base.OnDisable();
        }

        RigidbodyPlayer? PlayerMotor
        {
            get
            {
                if (!_playerMotorResolved)
                {
                    _playerMotor = GetComponent<RigidbodyPlayer>();
                    _playerMotorResolved = true;
                }
                return _playerMotor;
            }
        }

        internal void ApplyPlayerPlanetStand(bool grounded, SN.Vector3 groundNormal, SN.Vector3 localUp)
        {
            IsGrounded = grounded;
            GroundNormal = groundNormal;
            LocalUp = localUp;
            if (grounded && PlayerMotor?.IsPlanetSwimming != true)
                IsUnderwater = false;
        }

        /// <summary>Apply a force (continuous, multiplied by dt in FixedUpdate).</summary>
        public void AddForce(SN.Vector3 force) => _forceAccum += force;

        /// <summary>Unity-style force modes: Force (N), Acceleration (m/s²), Impulse (N·s, divided by mass), VelocityChange (m/s).</summary>
        public void AddForce(SN.Vector3 force, ForceMode mode)
        {
            switch (mode)
            {
                case ForceMode.Acceleration: _forceAccum += force * EffectiveMass; break;
                case ForceMode.Impulse: _impulseAccum += force * InverseMassRaw; break;
                case ForceMode.VelocityChange: _impulseAccum += force; break;
                default: _forceAccum += force; break;
            }
        }

        /// <summary>Instant velocity change (not multiplied by dt, not divided by mass — use <see cref="ForceMode.Impulse"/> for a mass-aware impulse).</summary>
        public void AddImpulse(SN.Vector3 impulse) => _impulseAccum += impulse;

        /// <summary>Continuous torque (N·m, world space), applied through the inertia tensor.</summary>
        public void AddTorque(SN.Vector3 torque) => _torqueAccum += torque;

        /// <summary>Force at a world point: linear force plus the torque <c>(point - center) × force</c>.</summary>
        public void AddForceAtPosition(SN.Vector3 force, SN.Vector3 worldPoint)
        {
            _forceAccum += force;
            _torqueAccum += SN.Vector3.Cross(worldPoint - Transform.WorldPosition, force);
        }

        /// <summary>Instant impulse (N·s) at a world point: changes velocity by impulse/mass and spin through the inertia tensor.</summary>
        public void AddImpulseAtPosition(SN.Vector3 impulse, SN.Vector3 worldPoint)
        {
            if (IsKinematic) return;
            Velocity += impulse * InverseMassRaw;
            AngularVelocity += ApplyInverseInertia(SN.Vector3.Cross(worldPoint - Transform.WorldPosition, impulse));
            WakeUp();
        }

        /// <summary>Velocity of the body at a world point (linear + angular × r).</summary>
        public SN.Vector3 GetPointVelocity(SN.Vector3 worldPoint)
            => Velocity + SN.Vector3.Cross(AngularVelocity, worldPoint - Transform.WorldPosition);

        /// <summary>Teleport-free move for kinematic bodies (also updates the interpolation pose).</summary>
        public void MovePosition(SN.Vector3 worldPosition)
        {
            Transform.WorldPosition = worldPosition;
            _currPos = _shownPos = worldPosition;
            _showingInterpolated = false;
        }

        public void MoveRotation(SN.Quaternion worldRotation)
        {
            Transform.WorldRotation = worldRotation;
            _currRot = _shownRot = worldRotation;
            _showingInterpolated = false;
        }

        // ── Mass properties ──

        float EffectiveMass => Mass > 0.001f ? Mass : 0.001f;
        float InverseMassRaw => 1f / EffectiveMass;

        /// <summary>0 for kinematic bodies (infinite mass in contacts and joints).</summary>
        public float InverseMass => IsKinematic ? 0f : InverseMassRaw;

        /// <summary>Diagonal inertia tensor in the body's local frame, from the first collider's shape and world scale.</summary>
        public SN.Vector3 InertiaTensor
        {
            get
            {
                RefreshComponents();
                float m = EffectiveMass;
                if (_box != null)
                {
                    var s = SN.Vector3.Abs(new SN.Vector3((float)_box.Size.X, (float)_box.Size.Y, (float)_box.Size.Z) * Transform.LossyScale);
                    var s2 = s * s;
                    return new SN.Vector3(s2.Y + s2.Z, s2.X + s2.Z, s2.X + s2.Y) * (m / 12f);
                }
                if (_sphere != null)
                {
                    _sphere.GetWorldSphere(out _, out float r);
                    return new SN.Vector3(0.4f * m * r * r);
                }
                if (_capsule != null)
                {
                    float r = MathF.Max(0.01f, _capsule.Radius);
                    float h = MathF.Max(2f * r, _capsule.Height);
                    float side = m * (3f * r * r + h * h) / 12f;
                    return new SN.Vector3(side, 0.5f * m * r * r, side);
                }
                return new SN.Vector3(0.4f * m * 0.25f);
            }
        }

        /// <summary>World-space I⁻¹·v (zero when rotation is frozen or the body is kinematic).</summary>
        internal SN.Vector3 ApplyInverseInertia(SN.Vector3 worldVector)
        {
            if (FreezeRotation || IsKinematic) return SN.Vector3.Zero;
            var inertia = InertiaTensor;
            var rot = Transform.WorldRotation;
            var local = SN.Vector3.Transform(worldVector, SN.Quaternion.Inverse(rot));
            local = new SN.Vector3(
                inertia.X > 1e-8f ? local.X / inertia.X : 0f,
                inertia.Y > 1e-8f ? local.Y / inertia.Y : 0f,
                inertia.Z > 1e-8f ? local.Z / inertia.Z : 0f);
            return SN.Vector3.Transform(local, rot);
        }

        /// <summary>Velocity change this body will receive from gravity and accumulated forces in its next FixedUpdate (joint solver prediction).</summary>
        internal SN.Vector3 PendingVelocityDelta(float dt)
        {
            if (IsKinematic) return SN.Vector3.Zero;
            var dv = _forceAccum * InverseMassRaw * dt + _impulseAccum;
            if (UseGravity && PlanetTerrain.ActivePlanets.Count == 0)
                dv += Physics.Physics.Gravity * GravityScale * dt;
            return dv;
        }

        void RefreshComponents()
        {
            var go = gameObject;
            if (go == null) { _collider = null; _capsule = null; _box = null; _sphere = null; return; }
            if (ReferenceEquals(go, _componentOwner) && go.BehaviorVersion == _componentVersion) return;
            _componentOwner = go;
            _componentVersion = go.BehaviorVersion;
            _collider = null; _capsule = null; _box = null; _sphere = null;
            var list = go.Behaviors;
            for (int i = 0; i < list.Count; i++)
            {
                var b = list[i];
                if (b is Collider c && _collider == null) _collider = c;
                if (b is CapsuleCollider cap && _capsule == null) _capsule = cap;
                else if (b is BoxCollider box && _box == null) _box = box;
                else if (b is SphereCollider sph && _sphere == null) _sphere = sph;
            }
            _playerMotorResolved = false;
        }

        Collider? CachedCollider { get { RefreshComponents(); return _collider; } }

        // ── Interpolation ──

        internal void ShiftCachedWorld(SN.Vector3 delta)
        {
            _prevPos += delta;
            _currPos += delta;
            _sleepPos += delta;
            if (_showingInterpolated) _shownPos = Transform.WorldPosition;
            else _shownPos += delta;
        }

        /// <summary>Drop interpolation and accumulated forces after the body was teleported.</summary>
        internal void ResetAfterTeleport(SN.Vector3 up)
        {
            _hasPose = false;
            _showingInterpolated = false;
            _prevPos = _currPos = _shownPos = _sleepPos = Transform.WorldPosition;
            _forceAccum = _impulseAccum = _torqueAccum = SN.Vector3.Zero;
            AngularVelocity = SN.Vector3.Zero;
            IsSleeping = false;
            _sleepTimer = 0f;
            IsGrounded = false;
            LocalUp = up;
            GroundNormal = up;
        }

        /// <summary>Put interpolated bodies back on their simulated pose before fixed steps run (keeps script teleports).</summary>
        internal static void RestoreSimulatedPoses()
        {
            for (int i = 0; i < _all.Count; i++)
            {
                var rb = _all[i];
                if (!rb._showingInterpolated || rb.AbsorbScriptMove()) continue;
                rb._showingInterpolated = false;
                var t = rb.Transform;
                t.WorldPosition = rb._currPos;
                if (!rb.FreezeRotation) t.WorldRotation = rb._currRot;
            }
        }

        /// <summary>If a script moved the transform since the interpolated pose was shown, adopt it as the simulated pose.</summary>
        bool AbsorbScriptMove()
        {
            var t = Transform;
            var p = t.WorldPosition;
            var r = t.WorldRotation;
            bool moved = SN.Vector3.DistanceSquared(p, _shownPos) > 1e-10f
                || MathF.Abs(SN.Quaternion.Dot(r, _shownRot)) < 0.999999f;
            if (!moved) return false;
            _currPos = _prevPos = p;
            _currRot = _prevRot = r;
            _showingInterpolated = false;
            return true;
        }

        /// <summary>Render interpolated bodies at lerp(previous, current, <paramref name="alpha"/>).</summary>
        internal static void InterpolatePoses(float alpha)
        {
            for (int i = 0; i < _all.Count; i++)
            {
                var rb = _all[i];
                if (rb.Interpolation == RigidbodyInterpolation.None || !rb._hasPose || rb.IsKinematic) continue;
                if (rb._showingInterpolated && rb.AbsorbScriptMove()) continue;
                var t = rb.Transform;
                var p = SN.Vector3.Lerp(rb._prevPos, rb._currPos, alpha);
                var r = SN.Quaternion.Slerp(rb._prevRot, rb._currRot, alpha);
                t.WorldPosition = p;
                if (!rb.FreezeRotation) t.WorldRotation = r;
                rb._shownPos = t.WorldPosition;
                rb._shownRot = t.WorldRotation;
                rb._showingInterpolated = true;
            }
        }

        public override void FixedUpdate()
        {
            if (IsKinematic)
            {
                _hasPose = false;
                if (_contactsPrevious.Count > 0) EndContactStep();
                return;
            }

            float dt = (float)Time.fixedDeltaTime;
            if (dt <= 0f) return;

            RefreshComponents();
            if (PlayerMotor != null)
                IsSleeping = false;

            // Refresh shared physics cache (only rebuilds once per tick)
            PhysicsCache.RefreshFrame();

            // Wake up if forces applied, velocity was set, or a script moved the body.
            if (_forceAccum.LengthSquared() > 0.001f || _impulseAccum.LengthSquared() > 0.001f
                || _torqueAccum.LengthSquared() > 0.001f
                || (IsSleeping && (Velocity != SN.Vector3.Zero || AngularVelocity != SN.Vector3.Zero
                    || SN.Vector3.DistanceSquared(Transform.WorldPosition, _sleepPos) > 1e-8f)))
            {
                IsSleeping = false;
                _sleepTimer = 0f;
            }

            var startPos = Transform.WorldPosition;
            var startRot = Transform.WorldRotation;
            if (IsSleeping)
            {
                _prevPos = _currPos = startPos;
                _prevRot = _currRot = startRot;
                _hasPose = true;
                // Even sleeping bodies should check triggers
                CheckTriggersOnly();
                return;
            }

            // ── Underwater detection ──
            var pos0 = startPos;
            UnderwaterState? underwaterState;
            if (PlayerMotor != null && IsGrounded && PlayerMotor.IsPlanetSwimming != true)
            {
                IsUnderwater = false;
                UnderwaterDepth = 0f;
                underwaterState = null;
            }
            else
            {
                underwaterState = UnderwaterQuery.GetState(pos0);
                IsUnderwater = underwaterState.HasValue;
                UnderwaterDepth = underwaterState?.Depth ?? 0f;
            }

            // ── Planet detection ──
            var planet = FindNearestPlanet(pos0, out var planetCenter, out float planetSurfaceR);
            bool onPlanet = planet != null;

            if (onPlanet)
            {
                var toBody = pos0 - planetCenter;
                float dist = toBody.Length();
                LocalUp = dist > 1e-6f ? toBody / dist : SN.Vector3.UnitY;

                // RigidbodyPlayer already stood this frame. A second Spherecast
                // here was the 16ms / 1.7s spike (same density field, twice).
                if (PlayerMotor != null)
                {
                    if (PlayerMotor.IsPlanetSwimming)
                    {
                        IsUnderwater = PlayerMotor.IsPlanetSubmerged;
                        UnderwaterDepth = PlayerMotor.PlanetSubmergeDepth;
                        underwaterState = IsUnderwater ? UnderwaterQuery.GetState(pos0) : null;
                    }
                    else
                    {
                        // Player already classified the column this tick — do not
                        // re-run water / biome sampling from the rigidbody.
                        underwaterState = null;
                        IsUnderwater = false;
                        UnderwaterDepth = 0f;
                    }
                    _forceAccum = SN.Vector3.Zero;
                    _impulseAccum = SN.Vector3.Zero;
                    _torqueAccum = SN.Vector3.Zero;
                    _hasPose = false;
                    CheckTriggersOnly();
                    EndContactStep();
                    return;
                }

                float halfH = GetColliderHalfHeight();
                float radius = GetColliderRadius();

                // Islands sit inside the water sphere. Density stand is land so
                // buoyancy does not fight gravity on the crust.
                bool landStand = TryDensityGroundProbe(
                    planet!, pos0, LocalUp, radius,
                    halfH + PlanetWalkStepUp + PlanetWalkGroundSnap, out var landHit);
                if (landStand && !landHit.StartedInside)
                {
                    var landFeet = pos0 - LocalUp * halfH;
                    float landDiff = SN.Vector3.Dot(landFeet - landHit.Point, LocalUp);
                    if (landDiff >= -0.02f && landDiff <= PlanetWalkStepUp + 0.45f)
                        IsUnderwater = false;
                }
            }
            else
            {
                LocalUp = SN.Vector3.UnitY;
            }

            // Gravity (planet-relative or world -Y)
            float planetGravity = 9.81f;
            float planetAirDrag = 1f;
            if (onPlanet && planet!.Config is { PlanetPhysics.Length: > 0 } pCfg)
            {
                float normAlt = planet.BiomeMap != null
                    ? planet.BiomeMap.NormalizeAltitude((pos0 - planetCenter).Length() / MathF.Max(0.0001f, pCfg.WorldRadiusScale) - pCfg.Radius)
                    : 0.5f;
                planetGravity = pCfg.SampleSurfaceGravity(LocalUp, normAlt, planet.BiomeMap);
                planetAirDrag = pCfg.SampleAirDragMultiplier(LocalUp, normAlt, planet.BiomeMap);
            }

            if (UseGravity)
            {
                float gravityScale = (IsUnderwater ? 0.15f : 1f) * GravityScale;
                if (onPlanet)
                    Velocity += -LocalUp * (planetGravity * gravityScale) * dt;
                else
                    Velocity += Physics.Physics.Gravity * gravityScale * dt;
            }

            // Buoyancy: upward force when underwater, stronger the deeper you go
            if (IsUnderwater && underwaterState.HasValue)
            {
                var uw = underwaterState.Value;
                float buoyancy = uw.Buoyancy;
                float submersionFactor = MathF.Min(UnderwaterDepth / 2f, 1f);
                Velocity += LocalUp * buoyancy * submersionFactor * dt;

                if (UnderwaterDepth < 1.5f)
                {
                    float pullStrength = 2f * (1f - UnderwaterDepth / 1.5f);
                    Velocity += LocalUp * pullStrength * dt;
                }
            }

            // Apply accumulated forces (F = ma → a = F/m)
            if (Mass > 0.001f)
                Velocity += (_forceAccum / Mass) * dt;
            Velocity += _impulseAccum;
            if (_torqueAccum != SN.Vector3.Zero)
                AngularVelocity += ApplyInverseInertia(_torqueAccum) * dt;
            _forceAccum = SN.Vector3.Zero;
            _impulseAccum = SN.Vector3.Zero;
            _torqueAccum = SN.Vector3.Zero;

            // Drag (greatly increased underwater)
            float dragMultiplier = (underwaterState?.Drag ?? 1f) * planetAirDrag;
            Velocity *= (1f - Drag * dragMultiplier * dt);
            if (FreezeRotation)
                AngularVelocity = SN.Vector3.Zero;
            else
                AngularVelocity *= MathF.Max(0f, 1f - AngularDrag * dt);

            // Integrate position
            var pos = startPos;
            var newPos = pos + Velocity * dt;

            // Apply position constraints
            if (FreezePositionX) newPos.X = pos.X;
            if (FreezePositionY) newPos.Y = pos.Y;
            if (FreezePositionZ) newPos.Z = pos.Z;

            // Velocity before any contact response, for Collision.relativeVelocity.
            var preVelocity = Velocity;

            if (CollisionDetection == CollisionDetectionMode.Continuous)
                SweepContinuous(pos, ref newPos);

            // ── Ground collision ──
            IsGrounded = false;
            GroundNormal = LocalUp;

            if (onPlanet)
            {
                float halfHeight = GetColliderHalfHeight();
                float radius = GetColliderRadius();
                planet!.ResolveDensityPenetration(ref newPos, radius);

                var toNew = newPos - planetCenter;
                float distFromCenter = toNew.Length();
                var surfNorm = distFromCenter > 1e-6f ? toNew / distFromCenter : LocalUp;
                LocalUp = surfNorm;

                float probe = halfHeight + PlanetWalkStepUp + PlanetWalkGroundSnap;
                bool densityHit = TryDensityGroundProbe(
                    planet, newPos, surfNorm, radius, probe, out var hit);

                if (densityHit && !hit.StartedInside)
                {
                    var feet = newPos - surfNorm * halfHeight;
                    float diff = SN.Vector3.Dot(feet - hit.Point, surfNorm);
                    if (diff < 0.08f)
                    {
                        newPos = hit.Point + surfNorm * halfHeight;
                        var n = hit.Normal.LengthSquared() > 1e-8f
                            ? SN.Vector3.Normalize(hit.Normal)
                            : surfNorm;
                        float vDotN = SN.Vector3.Dot(Velocity, n);
                        if (vDotN < 0f)
                            Velocity -= n * vDotN;

                        IsGrounded = true;
                        GroundNormal = n;
                        RecordContact(planet, null, planet.gameObject, hit.Point, n, preVelocity, terrain: true);
                    }
                }
                else if (!densityHit && IsNearOuterHeightfield(planet, newPos, planetCenter, surfNorm, radialSlack: 1f))
                {
                    float actualSurfaceR = planet.SampleHeightfieldRadius(surfNorm);
                    float feetDist = distFromCenter - halfHeight;
                    if (feetDist < actualSurfaceR)
                    {
                        float vDotN = SN.Vector3.Dot(Velocity, surfNorm);
                        if (vDotN < 0f)
                            Velocity -= surfNorm * vDotN;

                        newPos = planetCenter + surfNorm * (actualSurfaceR + halfHeight);
                        IsGrounded = true;
                        GroundNormal = surfNorm;
                        RecordContact(planet, null, planet.gameObject, planetCenter + surfNorm * actualSurfaceR, surfNorm, preVelocity, terrain: true);
                    }
                }
            }
            else if (PhysicsCache.SampleTerrainHeight(newPos.X, newPos.Z, out float terrainY, out var terrainNormal, out var hitTerrain))
            {
                float halfHeight = GetColliderHalfHeight();
                float feetY = newPos.Y - halfHeight;

                if (feetY < terrainY && Velocity.Y <= 0f)
                {
                    newPos.Y = terrainY + halfHeight;

                    float vDotN = SN.Vector3.Dot(Velocity, terrainNormal);
                    if (vDotN < 0f)
                    {
                        float impactSpeed = MathF.Abs(vDotN);
                        var normalComponent = vDotN * terrainNormal;
                        var tangentComponent = Velocity - normalComponent;

                        const float ImpactThreshold = 0.5f;
                        if (impactSpeed > ImpactThreshold)
                            Velocity = tangentComponent * (1f - Friction) + (-normalComponent * Bounciness);
                        else
                            Velocity = tangentComponent;

                        if (MathF.Abs(Velocity.Y) < 0.1f)
                            Velocity = new SN.Vector3(Velocity.X, 0f, Velocity.Z);
                    }

                    IsGrounded = true;
                    GroundNormal = terrainNormal;
                    RecordContact((object?)hitTerrain ?? s_groundKey, null, hitTerrain?.gameObject,
                        new SN.Vector3(newPos.X, terrainY, newPos.Z), terrainNormal, preVelocity, terrain: true);
                }
            }
            else if (PhysicsSettings.FallbackGroundPlane)
            {
                // Fallback: Y=0 ground plane if no terrain or planet
                float halfHeight = GetColliderHalfHeight();
                float feetY = newPos.Y - halfHeight;
                if (feetY < 0f && Velocity.Y < 0f)
                {
                    newPos.Y = halfHeight;
                    float impactSpeed = MathF.Abs(Velocity.Y);

                    const float ImpactThreshold = 0.5f;
                    if (impactSpeed > ImpactThreshold)
                        Velocity = new SN.Vector3(Velocity.X * (1f - Friction), -Velocity.Y * Bounciness, Velocity.Z * (1f - Friction));
                    else
                        Velocity = new SN.Vector3(Velocity.X, 0f, Velocity.Z);

                    IsGrounded = true;
                    RecordContact(s_groundKey, null, null, new SN.Vector3(newPos.X, 0f, newPos.Z), SN.Vector3.UnitY, preVelocity, terrain: true);

                    if (MathF.Abs(Velocity.Y) < 0.1f)
                        Velocity = new SN.Vector3(Velocity.X, 0f, Velocity.Z);
                }
            }

            // ── Collision with non-mesh colliders: oriented boxes (SAT), spheres and capsules exactly, other shapes by AABB ──
            var myCollider = CachedCollider;
            if (myCollider != null)
            {
                var myAABB = myCollider.GetWorldAABB();
                var delta = newPos - pos;
                float radius = GetColliderRadius();
                float sphereR = MathF.Max(radius, 0.25f);

                for (int i = 0; i < PhysicsCache.NonMeshColliders.Count; i++)
                {
                    var other = PhysicsCache.NonMeshColliders[i];
                    if (other is PlanetCollider) continue;
                    if (ReferenceEquals(other, myCollider) || !other.IsActiveAndEnabled) continue;
                    if (other.gameObject == gameObject) continue; // skip own colliders
                    if (IsOwnedCollider(other.gameObject)) continue;
                    if (!PhysicsLayerMask.PassesCollision(CollisionLayerMask, gameObject!.Layer, other.gameObject.Layer)) continue;

                    if (!ContactSolver.TryComputePush(myCollider, delta, myAABB, other, out var push, out var contactPoint))
                        continue;
                    // Exactly touching faces give a zero push and no usable normal.
                    float pushLen = push.Length();
                    if (pushLen < 1e-6f) continue;
                    var normal = push / pushLen;

                    var otherRb = FindBody(other.gameObject);
                    bool otherDynamic = otherRb != null && !ReferenceEquals(otherRb, this) && !otherRb.IsKinematic && otherRb.IsActiveAndEnabled;
                    if (otherDynamic)
                    {
                        // Split the separation by inverse mass so the lighter body moves more.
                        float wa = InverseMassRaw, wb = otherRb!.InverseMassRaw;
                        float share = wa / (wa + wb);
                        otherRb.Transform.WorldPosition = otherRb.Transform.WorldPosition - push * (1f - share);
                        push *= share;
                        otherRb.WakeUp();
                    }
                    newPos += push;
                    delta = newPos - pos;

                    ResolveContactVelocity(normal, otherDynamic ? otherRb : null, otherRb != null && otherRb.IsKinematic ? otherRb.Velocity : SN.Vector3.Zero);

                    // If pushed up, could be grounded on this collider
                    if (normal.Y > 0.5f)
                    {
                        IsGrounded = true;
                        GroundNormal = normal;
                    }
                    RecordContact(other, other, other.gameObject, contactPoint, normal, preVelocity, terrain: false);
                }

                // Nearby triangles only — walking every building/terrain triangle was 80ms+/step.
                float expand = 1.0f;
                var queryMin = new SN.Vector3(
                    MathF.Min(myAABB.Min.X + delta.X, myAABB.Min.X) - expand,
                    MathF.Min(myAABB.Min.Y + delta.Y, myAABB.Min.Y) - expand,
                    MathF.Min(myAABB.Min.Z + delta.Z, myAABB.Min.Z) - expand);
                var queryMax = new SN.Vector3(
                    MathF.Max(myAABB.Max.X + delta.X, myAABB.Max.X) + expand,
                    MathF.Max(myAABB.Max.Y + delta.Y, myAABB.Max.Y) + expand,
                    MathF.Max(myAABB.Max.Z + delta.Z, myAABB.Max.Z) + expand);

                for (int mi = 0; mi < PhysicsCache.MeshColliders.Count; mi++)
                {
                    var mc = PhysicsCache.MeshColliders[mi];
                    if (mc.gameObject == gameObject) continue;
                    if (IsOwnedCollider(mc.gameObject)) continue;
                    if (!PhysicsLayerMask.PassesCollision(CollisionLayerMask, gameObject!.Layer, mc.gameObject.Layer)) continue;

                    var mcAABB = mc.GetWorldAABB();
                    if (!Overlaps(queryMin, queryMax, mcAABB.Min, mcAABB.Max))
                        continue;

                    foreach (var (mesh, W) in mc.EnumerateTargetMeshesWorld())
                    {
                        if (mesh?.Vertices == null || mesh.TriIndices == null) continue;
                        var vtx = mesh.Vertices;
                        var tri = mesh.TriIndices;

                        _meshTriScratch.Clear();
                        MeshSpatialIndex.For(mesh).QueryWorldAabb(W, queryMin, queryMax, _meshTriScratch);

                        for (int i = 0; i < _meshTriScratch.Count; i++)
                        {
                            int t = _meshTriScratch[i];
                            if ((uint)(t + 2) >= (uint)tri.Length) continue;
                            if (tri[t] >= vtx.Length || tri[t + 1] >= vtx.Length || tri[t + 2] >= vtx.Length)
                                continue;

                            var a = SN.Vector3.Transform(vtx[tri[t]], W);
                            var b = SN.Vector3.Transform(vtx[tri[t + 1]], W);
                            var c = SN.Vector3.Transform(vtx[tri[t + 2]], W);

                            var triNorm = SN.Vector3.Cross(b - a, c - a);
                            float len2 = triNorm.LengthSquared();
                            if (len2 < 1e-12f) continue;
                            triNorm /= MathF.Sqrt(len2);

                            float distToPlane = SN.Vector3.Dot(newPos - a, triNorm);
                            if (MathF.Abs(distToPlane) > sphereR) continue;

                            var projected = newPos - triNorm * distToPlane;
                            if (!PointInTriangleExpanded(projected, a, b, c, sphereR * 0.5f)) continue;

                            float penetration = sphereR - distToPlane;
                            if (penetration > 0f && SN.Vector3.Dot(Velocity, triNorm) < 0f)
                            {
                                newPos += triNorm * penetration;

                                float vDotN = SN.Vector3.Dot(Velocity, triNorm);
                                Velocity -= (1f + Bounciness) * vDotN * triNorm;

                                if (triNorm.Y > 0.5f)
                                {
                                    IsGrounded = true;
                                    GroundNormal = triNorm;
                                }

                                RecordContact(mc, mc, mc.gameObject, projected, triNorm, preVelocity, terrain: false);
                            }
                        }
                    }
                }

                // ── Trigger detection (happens AFTER position resolution) ──
                _currentTriggers.Clear();
                var finalMin = myAABB.Min + (newPos - pos);
                var finalMax = myAABB.Max + (newPos - pos);

                for (int i = 0; i < PhysicsCache.TriggerColliders.Count; i++)
                {
                    var trigger = PhysicsCache.TriggerColliders[i];
                    if (ReferenceEquals(trigger, myCollider)) continue;
                    if (trigger.gameObject == gameObject) continue;
                    if (!PhysicsLayerMask.PassesCollision(CollisionLayerMask, gameObject!.Layer, trigger.gameObject.Layer)) continue;

                    var trigAABB = trigger.GetWorldAABB();
                    if (Overlaps(finalMin, finalMax, trigAABB.Min, trigAABB.Max))
                        _currentTriggers.Add(trigger);
                }
            }

            // Process trigger events
            foreach (var t in _currentTriggers)
            {
                if (_previousTriggers.Contains(t))
                {
                    OnTriggerStay?.Invoke(t);
                    TriggerDispatcher.DispatchStay(myCollider, t);
                }
                else
                {
                    OnTriggerEnter?.Invoke(t);
                    TriggerDispatcher.DispatchEnter(myCollider, t);
                }
            }
            foreach (var t in _previousTriggers)
            {
                if (!_currentTriggers.Contains(t))
                {
                    OnTriggerExit?.Invoke(t);
                    TriggerDispatcher.DispatchExit(myCollider, t);
                }
            }
            _previousTriggers.Clear();
            foreach (var t in _currentTriggers) _previousTriggers.Add(t);

            // Apply new position
            if (SN.Vector3.DistanceSquared(newPos, pos) > 0f)
                Transform.WorldPosition = newPos;

            EndContactStep();

            // Apply rotation: integrate the world angular velocity on the orientation quaternion.
            var finalRot = startRot;
            if (!FreezeRotation && AngularVelocity.LengthSquared() > 1e-10f)
            {
                finalRot = IntegrateRotation(startRot, AngularVelocity, dt);
                Transform.WorldRotation = finalRot;
            }

            _prevPos = startPos;
            _prevRot = startRot;
            _currPos = newPos;
            _currRot = finalRot;
            _hasPose = true;

            // Sleep detection
            float linSleep = PhysicsSettings.SleepLinearThreshold;
            float angSleep = PhysicsSettings.SleepAngularThreshold * (MathF.PI / 180f);
            if (PlayerMotor == null && Velocity.LengthSquared() < linSleep * linSleep && AngularVelocity.LengthSquared() < angSleep * angSleep)
            {
                _sleepTimer += dt;
                if (_sleepTimer >= PhysicsSettings.SleepTime)
                {
                    IsSleeping = true;
                    Velocity = SN.Vector3.Zero;
                    AngularVelocity = SN.Vector3.Zero;
                    _sleepPos = newPos;
                }
            }
            else
            {
                _sleepTimer = 0f;
            }
        }

        /// <summary>q' = normalize(q + ½·dt·(ω,0)·q) — world-space angular velocity in rad/s.</summary>
        internal static SN.Quaternion IntegrateRotation(SN.Quaternion q, SN.Vector3 omega, float dt)
        {
            var w = new SN.Quaternion(omega.X, omega.Y, omega.Z, 0f);
            var dq = SN.Quaternion.Concatenate(q, w);
            var r = new SN.Quaternion(
                q.X + 0.5f * dt * dq.X,
                q.Y + 0.5f * dt * dq.Y,
                q.Z + 0.5f * dt * dq.Z,
                q.W + 0.5f * dt * dq.W);
            return SN.Quaternion.Normalize(r);
        }

        /// <summary>
        /// Contact impulse along <paramref name="normal"/> (pointing toward this body): restitution above a small impact speed,
        /// Coulomb friction, and momentum exchange by mass when the other side is a simulated body.
        /// </summary>
        void ResolveContactVelocity(SN.Vector3 normal, Rigidbody? otherDynamic, SN.Vector3 kinematicVelocity)
        {
            var otherVel = otherDynamic?.Velocity ?? kinematicVelocity;
            var rel = Velocity - otherVel;
            float vn = SN.Vector3.Dot(rel, normal);
            if (vn >= 0f) return;

            const float RestitutionThreshold = 0.5f;
            float e = otherDynamic != null ? MathF.Max(Bounciness, otherDynamic.Bounciness) : Bounciness;
            if (-vn < RestitutionThreshold) e = 0f;

            float invA = InverseMassRaw;
            float invB = otherDynamic?.InverseMassRaw ?? 0f;
            float j = -(1f + e) * vn / (invA + invB);
            Velocity += normal * (j * invA);
            if (otherDynamic != null)
                otherDynamic.Velocity -= normal * (j * invB);

            // Character motors set their own horizontal speed; contact friction would fight them.
            if (PlayerMotor != null) return;
            var vt = rel - normal * vn;
            float vtLen = vt.Length();
            if (vtLen < 1e-5f) return;
            float mu = otherDynamic != null ? MathF.Sqrt(MathF.Max(0f, Friction * otherDynamic.Friction)) : MathF.Max(0f, Friction);
            float jt = MathF.Min(vtLen / (invA + invB), mu * j);
            var t = vt / vtLen;
            Velocity -= t * (jt * invA);
            if (otherDynamic != null)
                otherDynamic.Velocity += t * (jt * invB);
        }

        /// <summary>
        /// Even sleeping bodies check trigger overlaps so that enter/exit events
        /// fire when another object moves into/out of them.
        /// </summary>
        private void CheckTriggersOnly()
        {
            var myCollider = CachedCollider;
            if (myCollider == null) return;

            _currentTriggers.Clear();
            var myAABB = myCollider.GetWorldAABB();

            for (int i = 0; i < PhysicsCache.TriggerColliders.Count; i++)
            {
                var trigger = PhysicsCache.TriggerColliders[i];
                if (ReferenceEquals(trigger, myCollider)) continue;
                if (trigger.gameObject == gameObject) continue;

                var trigAABB = trigger.GetWorldAABB();
                if (Overlaps(myAABB.Min, myAABB.Max, trigAABB.Min, trigAABB.Max))
                    _currentTriggers.Add(trigger);
            }

            foreach (var t in _currentTriggers)
            {
                if (_previousTriggers.Contains(t))
                {
                    OnTriggerStay?.Invoke(t);
                    TriggerDispatcher.DispatchStay(myCollider, t);
                }
                else
                {
                    // Wake the body when a trigger first overlaps
                    WakeUp();
                    OnTriggerEnter?.Invoke(t);
                    TriggerDispatcher.DispatchEnter(myCollider, t);
                }
            }
            foreach (var t in _previousTriggers)
            {
                if (!_currentTriggers.Contains(t))
                {
                    OnTriggerExit?.Invoke(t);
                    TriggerDispatcher.DispatchExit(myCollider, t);
                }
            }
            _previousTriggers.Clear();
            foreach (var t in _currentTriggers) _previousTriggers.Add(t);
        }

        /// <summary>Wake up a sleeping rigidbody.</summary>
        public void WakeUp()
        {
            IsSleeping = false;
            _sleepTimer = 0f;
        }

        // ── Collision contacts ──

        void RecordContact(object key, Collider? other, GameObject? otherGo, SN.Vector3 point, SN.Vector3 normal,
            SN.Vector3 preVelocity, bool terrain)
        {
            if (_contactsCurrent.ContainsKey(key)) return;

            Rigidbody? otherRb = terrain ? null : FindBody(otherGo);
            if (otherRb != null && !ReferenceEquals(otherRb, this))
            {
                // Two simulated bodies: whichever saw the pair first reports it, so neither side gets doubled messages.
                if (otherRb.TracksContactWith(gameObject)) return;
            }
            var otherVel = otherRb?.Velocity ?? SN.Vector3.Zero;
            _contactsCurrent[key] = new Collision(other, otherGo, otherRb, point, normal, otherVel - preVelocity, terrain);
        }

        bool TracksContactWith(GameObject? go)
        {
            if (go == null || !IsActiveAndEnabled || IsKinematic) return false;
            foreach (var c in _contactsPrevious.Values)
                if (ReferenceEquals(c.gameObject, go)) return true;
            return false;
        }

        static Rigidbody? FindBody(GameObject? go)
        {
            for (var cur = go; cur != null; cur = cur.Parent)
            {
                foreach (var b in cur.Behaviors)
                    if (b is Rigidbody rb) return rb;
            }
            return null;
        }

        /// <summary>Diffs this step's contacts with the last step's and raises Enter/Stay/Exit.</summary>
        void EndContactStep()
        {
            if (_contactsCurrent.Count == 0 && _contactsPrevious.Count == 0) return;

            List<Collision>? exits = null;
            foreach (var kv in _contactsPrevious)
                if (!_contactsCurrent.ContainsKey(kv.Key)) (exits ??= new()).Add(kv.Value);

            var current = new KeyValuePair<object, Collision>[_contactsCurrent.Count];
            int n = 0;
            foreach (var kv in _contactsCurrent) current[n++] = kv;
            var entered = new bool[current.Length];
            for (int i = 0; i < current.Length; i++)
                entered[i] = !_contactsPrevious.ContainsKey(current[i].Key);

            _contactsPrevious.Clear();
            foreach (var kv in current) _contactsPrevious[kv.Key] = kv.Value;
            _contactsCurrent.Clear();
            _contactsGeneration = s_sceneGeneration;

            if (exits != null)
                foreach (var c in exits) DispatchContact(c, ContactPhase.Exit, requireActive: false);
            for (int i = 0; i < current.Length; i++)
            {
                if (!IsActiveAndEnabled) break;
                DispatchContact(current[i].Value, entered[i] ? ContactPhase.Enter : ContactPhase.Stay, requireActive: true);
            }
        }

        /// <summary>Raises Exit for every live contact (disable/destroy). Skipped when the whole scene is being replaced.</summary>
        void ExitAllContacts()
        {
            _contactsCurrent.Clear();
            if (_contactsPrevious.Count == 0) return;
            var exits = new List<Collision>(_contactsPrevious.Values);
            _contactsPrevious.Clear();
            if (_contactsGeneration != s_sceneGeneration) return;
            foreach (var c in exits) DispatchContact(c, ContactPhase.Exit, requireActive: true);
        }

        void DispatchContact(Collision c, ContactPhase phase, bool requireActive)
        {
            try
            {
                switch (phase)
                {
                    case ContactPhase.Enter:
                        CollisionEntered?.Invoke(c);
#pragma warning disable CS0618
                        OnCollisionEnter?.Invoke(c.collider!, c.normal);
#pragma warning restore CS0618
                        break;
                    case ContactPhase.Stay: CollisionStayed?.Invoke(c); break;
                    default: CollisionExited?.Invoke(c); break;
                }
            }
            catch (Exception ex) { Log.Error(ex, $"Rigidbody.Collision{phase}"); }

            if (gameObject != null)
                TriggerDispatcher.DispatchCollision(gameObject, c, phase, requireActive);

            var otherGo = c.gameObject;
            if (otherGo != null && !ReferenceEquals(otherGo, gameObject) && !IsOwnedCollider(otherGo))
            {
                var mirrored = new Collision(CachedCollider, gameObject, this, c.point, -c.normal, -c.relativeVelocity, isTerrain: false);
                TriggerDispatcher.DispatchCollision(otherGo, mirrored, phase, requireActive);
            }
        }

        /// <summary>
        /// Continuous collision: when this step moves the collider more than half its smallest extent, sweep its AABB
        /// against box/capsule colliders and a sphere against mesh colliders, and stop just inside the first hit so the
        /// discrete pass below resolves the contact (normal, bounce, callbacks).
        /// </summary>
        void SweepContinuous(SN.Vector3 pos, ref SN.Vector3 newPos)
        {
            var myCollider = CachedCollider;
            if (myCollider == null || gameObject == null) return;
            var disp = newPos - pos;
            float len = disp.Length();
            if (len < 1e-6f) return;

            var aabb = myCollider.GetWorldAABB();
            var half = (aabb.Max - aabb.Min) * 0.5f;
            float minExtent = 2f * MathF.Min(half.X, MathF.Min(half.Y, half.Z));
            if (len <= MathF.Max(minExtent, 0.02f) * 0.5f) return;

            var dir = disp / len;
            var center = (aabb.Min + aabb.Max) * 0.5f;
            float bestT = float.MaxValue;
            var bestN = SN.Vector3.Zero;

            for (int i = 0; i < PhysicsCache.NonMeshColliders.Count; i++)
            {
                var other = PhysicsCache.NonMeshColliders[i];
                if (other is PlanetCollider || ReferenceEquals(other, myCollider) || !other.IsActiveAndEnabled) continue;
                if (other.gameObject == gameObject || IsOwnedCollider(other.gameObject)) continue;
                if (!PhysicsLayerMask.PassesCollision(CollisionLayerMask, gameObject.Layer, other.gameObject!.Layer)) continue;

                var o = other.GetWorldAABB();
                var emin = o.Min - half;
                var emax = o.Max + half;
                bool startsInside = center.X > emin.X && center.X < emax.X
                                 && center.Y > emin.Y && center.Y < emax.Y
                                 && center.Z > emin.Z && center.Z < emax.Z;
                if (startsInside) continue;
                if (GeometryQueries.RayAABB(center, dir, emin, emax, out float t, out var n) && t >= 0f && t <= len && t < bestT)
                {
                    bestT = t;
                    bestN = n;
                }
            }

            float sphereR = MathF.Max(GetColliderRadius(), 0.25f);
            var sweepMin = SN.Vector3.Min(pos, newPos) - new SN.Vector3(sphereR);
            var sweepMax = SN.Vector3.Max(pos, newPos) + new SN.Vector3(sphereR);
            for (int i = 0; i < PhysicsCache.MeshColliders.Count; i++)
            {
                var mc = PhysicsCache.MeshColliders[i];
                if (mc.gameObject == gameObject || IsOwnedCollider(mc.gameObject)) continue;
                if (!PhysicsLayerMask.PassesCollision(CollisionLayerMask, gameObject.Layer, mc.gameObject!.Layer)) continue;
                var mAabb = mc.GetWorldAABB();
                if (!Overlaps(sweepMin, sweepMax, mAabb.Min, mAabb.Max)) continue;
                if (ColliderQueries.SphereCast(mc, pos, dir, sphereR, len, out var hit) && hit.Distance >= 0f && hit.Distance < bestT)
                {
                    bestT = hit.Distance;
                    bestN = hit.Normal;
                }
            }

            if (bestT == float.MaxValue) return;
            const float Penetrate = 1e-3f;
            newPos = pos + dir * bestT;
            if (bestN.LengthSquared() > 1e-8f)
                newPos -= SN.Vector3.Normalize(bestN) * Penetrate;
        }

        bool IsOwnedCollider(GameObject? go)
        {
            if (go == null || gameObject == null) return false;
            for (GameObject? cur = go; cur != null; cur = cur.Parent)
            {
                if (ReferenceEquals(cur, gameObject))
                    return true;
            }
            return false;
        }

        // ── Collider size helpers ──

        /// <summary>
        /// CharacterController step/snap defaults. Short density probes use
        /// <c>capsuleH + StepUp + GroundSnap</c> so standing on outer crust cannot
        /// fall into a cave tens of meters below.
        /// </summary>
        internal const float PlanetWalkStepUp = 0.5f;
        internal const float PlanetWalkGroundSnap = 0.7f;
        internal const float PlanetSurfaceEnterSlack = 6f;
        internal const float PlanetSurfaceExitSlack = 10f;
        internal const float PlanetBindRecheckMeters = 48f;

        /// <summary>
        /// CameraBelowCrust-style hysteresis for outer-crust walking.
        /// Enter when radial &gt;= crustR - 6; leave when radial &lt; crustR - 10 or CameraBelowCrust.
        /// </summary>
        internal static void RefreshPlanetSurfaceMode(ref bool surfaceMode, float dist, float crustR, bool cameraBelowCrust)
        {
            if (cameraBelowCrust)
            {
                surfaceMode = false;
                return;
            }

            if (surfaceMode)
            {
                if (dist < crustR - PlanetSurfaceExitSlack)
                    surfaceMode = false;
            }
            else if (dist >= crustR - PlanetSurfaceEnterSlack)
            {
                surfaceMode = true;
            }
        }

        internal static PlanetTerrain? FindNearestPlanetCached(
            SN.Vector3 worldPos,
            ref PlanetTerrain? cached,
            ref SN.Vector3 cachedCenter,
            ref SN.Vector3 cachedQueryPos,
            ref int cachedPlanetCount,
            out SN.Vector3 center)
        {
            int count = PlanetTerrain.ActivePlanets.Count;
            float threshSq = PlanetBindRecheckMeters * PlanetBindRecheckMeters;
            bool movedFar = (worldPos - cachedQueryPos).LengthSquared() >= threshSq;
            bool countChanged = count != cachedPlanetCount;

            if (cached != null
                && !countChanged
                && !movedFar
                && cached.Config != null
                && cached.gameObject != null
                && PlanetTerrain.ActivePlanets.Contains(cached))
            {
                center = cached.GetWorldCenter();
                cachedCenter = center;
                return cached;
            }

            if (cached == null && !countChanged && !movedFar && cachedPlanetCount >= 0)
            {
                center = cachedCenter;
                return null;
            }

            cached = FindNearestPlanet(worldPos, out center, out _);
            cachedCenter = center;
            cachedQueryPos = worldPos;
            cachedPlanetCount = count;
            return cached;
        }

        internal static bool TryDensityGroundProbe(
            PlanetTerrain planet,
            SN.Vector3 pos,
            SN.Vector3 up,
            float capsuleRadius,
            float maxDistance,
            out PlanetDensityHit hit)
        {
            hit = default;
            float lift = MathF.Max(PlanetWalkStepUp, 0.2f) + 0.002f;
            var rayStart = pos + up * lift;
            float sphereR = MathF.Max(0.01f, capsuleRadius * 0.2f);
            return planet.SpherecastGameplay(rayStart, -up, sphereR, maxDistance, out hit)
                || planet.RaycastDensityGameplay(rayStart, -up, maxDistance, out hit);
        }

        internal static bool IsNearOuterHeightfield(
            PlanetTerrain planet,
            SN.Vector3 pos,
            SN.Vector3 center,
            SN.Vector3 up,
            float radialSlack = 6f)
        {
            float crustR = planet.SampleHeightfieldRadius(up);
            float dist = (pos - center).Length();
            return dist >= crustR - radialSlack;
        }

        /// <summary>Get the half-height from the object's collider (bottom to center).</summary>
        private float GetColliderHalfHeight()
        {
            RefreshComponents();
            if (_capsule != null) return _capsule.Height * 0.5f;
            if (_box != null) return (float)(_box.Size.Y * 0.5) * MathF.Abs(Transform.LossyScale.Y);
            if (_sphere != null) { _sphere.GetWorldSphere(out _, out float r); return r; }
            return 0f; // point object
        }

        /// <summary>Get the effective radius of the object's collider.</summary>
        private float GetColliderRadius()
        {
            RefreshComponents();
            if (_capsule != null) return _capsule.Radius;
            if (_box != null)
            {
                var s = Transform.LossyScale;
                return MathF.Max((float)_box.Size.X * MathF.Abs(s.X), (float)_box.Size.Z * MathF.Abs(s.Z)) * 0.5f;
            }
            if (_sphere != null) { _sphere.GetWorldSphere(out _, out float r); return r; }
            return 0.25f;
        }

        // ── Geometry helpers ──

        static bool Overlaps(SN.Vector3 aMin, SN.Vector3 aMax, SN.Vector3 bMin, SN.Vector3 bMax)
            => (aMin.X <= bMax.X && aMax.X >= bMin.X) &&
               (aMin.Y <= bMax.Y && aMax.Y >= bMin.Y) &&
               (aMin.Z <= bMax.Z && aMax.Z >= bMin.Z);

        static SN.Vector3 ComputeOverlap(SN.Vector3 aMin, SN.Vector3 aMax, SN.Vector3 bMin, SN.Vector3 bMax)
        {
            float ox1 = bMax.X - aMin.X;
            float ox2 = aMax.X - bMin.X;
            float oy1 = bMax.Y - aMin.Y;
            float oy2 = aMax.Y - bMin.Y;
            float oz1 = bMax.Z - aMin.Z;
            float oz2 = aMax.Z - bMin.Z;

            float minOx = MathF.Abs(ox1) < MathF.Abs(ox2) ? ox1 : -ox2;
            float minOy = MathF.Abs(oy1) < MathF.Abs(oy2) ? oy1 : -oy2;
            float minOz = MathF.Abs(oz1) < MathF.Abs(oz2) ? oz1 : -oz2;

            if (MathF.Abs(minOx) <= MathF.Abs(minOy) && MathF.Abs(minOx) <= MathF.Abs(minOz))
                return new SN.Vector3(minOx, 0, 0);
            if (MathF.Abs(minOy) <= MathF.Abs(minOz))
                return new SN.Vector3(0, minOy, 0);
            return new SN.Vector3(0, 0, minOz);
        }

        /// <summary>
        /// Check if a point is inside a triangle (with expansion for sphere radius).
        /// Uses barycentric coordinates with an epsilon for near-edge hits.
        /// </summary>
        static bool PointInTriangleExpanded(SN.Vector3 p, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, float expand)
        {
            var v0 = c - a;
            var v1 = b - a;
            var v2 = p - a;

            float dot00 = SN.Vector3.Dot(v0, v0);
            float dot01 = SN.Vector3.Dot(v0, v1);
            float dot02 = SN.Vector3.Dot(v0, v2);
            float dot11 = SN.Vector3.Dot(v1, v1);
            float dot12 = SN.Vector3.Dot(v1, v2);

            float inv = dot00 * dot11 - dot01 * dot01;
            if (MathF.Abs(inv) < 1e-10f) return false;
            inv = 1f / inv;

            float u = (dot11 * dot02 - dot01 * dot12) * inv;
            float v = (dot00 * dot12 - dot01 * dot02) * inv;

            float edgeLen = MathF.Max(MathF.Sqrt(dot00), MathF.Max(MathF.Sqrt(dot11), (b - c).Length()));
            float eps = edgeLen > 1e-6f ? expand / edgeLen : 0.1f;

            return u >= -eps && v >= -eps && (u + v) <= 1f + eps;
        }

        // ── Planet helpers (shared across physics components) ──

        /// <summary>
        /// Finds the nearest active PlanetTerrain and returns its center position
        /// and effective surface radius (base radius + max biome height amplitude).
        /// </summary>
        internal static PlanetTerrain? FindNearestPlanet(SN.Vector3 worldPos, out SN.Vector3 center, out float surfaceRadius)
        {
            center = SN.Vector3.Zero;
            surfaceRadius = 0f;
            PlanetTerrain? best = null;
            float bestScore = float.MaxValue;
            int count = PlanetTerrain.ActivePlanets.Count;

            for (int i = 0; i < count; i++)
            {
                var pt = PlanetTerrain.ActivePlanets[i];
                if (pt?.Config == null || pt.gameObject == null) continue;

                var pc = pt.GetWorldCenter();
                float d2 = (worldPos - pc).LengthSquared();
                // Compare distance in planet radii, so a body standing on a large planet is not
                // handed to a small moon whose center happens to be closer.
                float score = d2;
                if (count > 1)
                {
                    float r = MathF.Max(1f, pt.Config.Radius * pt.GetWorldRadiusScale());
                    score = d2 / (r * r);
                }
                if (score < bestScore)
                {
                    bestScore = score;
                    best = pt;
                    center = pc;

                    float maxAmp = DensityGenerator.MaxAmplitude(pt.Config);
                    surfaceRadius = (pt.Config.Radius + maxAmp) * pt.GetWorldRadiusScale();
                }
            }
            return best;
        }

        /// <summary>
        /// Computes the local "up" direction from a planet center to a position.
        /// Returns UnitY if no planet is active or position is at the center.
        /// </summary>
        internal static SN.Vector3 GetPlanetUp(SN.Vector3 worldPos)
        {
            var planet = FindNearestPlanet(worldPos, out var center, out _);
            if (planet == null) return SN.Vector3.UnitY;
            var up = worldPos - center;
            float len = up.Length();
            return len > 1e-6f ? up / len : SN.Vector3.UnitY;
        }
    }
}
