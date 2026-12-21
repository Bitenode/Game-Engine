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

        // ── Runtime state ──
        public SN.Vector3 Velocity { get; set; } = SN.Vector3.Zero;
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
        private float _sleepTimer;
        private const float SleepThreshold = 0.01f;
        private const float SleepDelay = 2f;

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

        /// <summary>Apply an instant impulse (not multiplied by dt).</summary>
        public void AddImpulse(SN.Vector3 impulse) => _impulseAccum += impulse;

        /// <summary>Apply force at a position (generates torque).</summary>
        public void AddForceAtPosition(SN.Vector3 force, SN.Vector3 worldPoint)
        {
            _forceAccum += force;
            if (!FreezeRotation)
            {
                var pos = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
                var r = worldPoint - pos;
                AngularVelocity += SN.Vector3.Cross(r, force) / Mass;
            }
        }

        public override void FixedUpdate()
        {
            if (IsKinematic)
            {
                if (_contactsPrevious.Count > 0) EndContactStep();
                return;
            }

            float dt = (float)Time.fixedDeltaTime;
            if (dt <= 0f) return;

            if (PlayerMotor != null)
                IsSleeping = false;

            // Refresh shared physics cache (only rebuilds once per tick)
            PhysicsCache.RefreshFrame();

            // Wake up if forces applied
            if (_forceAccum.LengthSquared() > 0.001f || _impulseAccum.LengthSquared() > 0.001f)
            {
                IsSleeping = false;
                _sleepTimer = 0f;
            }

            if (IsSleeping)
            {
                // Even sleeping bodies should check triggers
                CheckTriggersOnly();
                return;
            }

            // ── Underwater detection ──
            var pos0 = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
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
                float gravityScale = IsUnderwater ? 0.15f : 1f;
                var gravDir = onPlanet ? -LocalUp : new SN.Vector3(0, -1, 0);
                Velocity += gravDir * (planetGravity * gravityScale) * dt;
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
            _forceAccum = SN.Vector3.Zero;
            _impulseAccum = SN.Vector3.Zero;

            // Drag (greatly increased underwater)
            float dragMultiplier = (underwaterState?.Drag ?? 1f) * planetAirDrag;
            Velocity *= (1f - Drag * dragMultiplier * dt);
            if (!FreezeRotation)
                AngularVelocity *= (1f - AngularDrag * dt);

            // Integrate position
            var pos = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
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
            else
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

            // ── AABB collision with non-mesh colliders (BoxCollider, CapsuleCollider) ──
            var myCollider = GetComponent<Collider>();
            if (myCollider != null)
            {
                var myAABB = myCollider.GetWorldAABB();
                var delta = newPos - pos;
                float radius = GetColliderRadius();
                float sphereR = MathF.Max(radius, 0.25f);

                // Test against non-mesh colliders
                for (int i = 0; i < PhysicsCache.NonMeshColliders.Count; i++)
                {
                    var other = PhysicsCache.NonMeshColliders[i];
                    if (other is PlanetCollider) continue;
                    if (ReferenceEquals(other, myCollider) || !other.IsActiveAndEnabled) continue;
                    if (other.gameObject == gameObject) continue; // skip own colliders
                    if (IsOwnedCollider(other.gameObject)) continue;
                    if (!PhysicsLayerMask.PassesCollision(CollisionLayerMask, gameObject!.Layer, other.gameObject.Layer)) continue;

                    // Trunks are capsules tilted with the planet. Their world AABB is a large box,
                    // so a tree beside you would shove you from metres away. Test the capsule itself.
                    if (other is CapsuleCollider trunkCap && myCollider is CapsuleCollider bodyCap)
                    {
                        bodyCap.GetWorldCapsule(out var ba, out var bb, out var br);
                        trunkCap.GetWorldCapsule(out var ta, out var tb, out var tr);
                        ba += delta;
                        bb += delta;
                        if (ColliderQueries.TrySeparateCapsules(ba, bb, br, ta, tb, tr, out var push))
                        {
                            newPos += push;
                            delta = newPos - pos;
                            float pushLen = push.Length();
                            if (pushLen > 1e-6f)
                            {
                                var normal = push / pushLen;
                                float vDotN = SN.Vector3.Dot(Velocity, normal);
                                if (vDotN < 0f)
                                    Velocity -= (1f + Bounciness) * vDotN * normal;
                                if (normal.Y > 0.5f)
                                {
                                    IsGrounded = true;
                                    GroundNormal = normal;
                                }
                                RecordContact(other, other, other.gameObject, newPos - normal * br, normal, preVelocity, terrain: false);
                            }
                        }
                        continue;
                    }

                    var otherAABB = other.GetWorldAABB();
                    var testMin = myAABB.Min + delta;
                    var testMax = myAABB.Max + delta;

                    if (Overlaps(testMin, testMax, otherAABB.Min, otherAABB.Max))
                    {
                        // Simple collision response: push out along smallest overlap axis
                        var overlap = ComputeOverlap(testMin, testMax, otherAABB.Min, otherAABB.Max);
                        // Exactly touching faces give a zero push and no usable normal.
                        if (overlap.LengthSquared() < 1e-12f) continue;
                        newPos += overlap;
                        delta = newPos - pos;

                        // Reflect velocity along collision normal
                        var normal = SN.Vector3.Normalize(overlap);
                        float vDotN = SN.Vector3.Dot(Velocity, normal);
                        if (vDotN < 0f)
                            Velocity -= (1f + Bounciness) * vDotN * normal;

                        // If pushed up, could be grounded on this collider
                        if (normal.Y > 0.5f)
                        {
                            IsGrounded = true;
                            GroundNormal = normal;
                        }

                        var contactPoint = SN.Vector3.Clamp(newPos, otherAABB.Min, otherAABB.Max);
                        RecordContact(other, other, other.gameObject, contactPoint, normal, preVelocity, terrain: false);
                    }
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
            Transform.Position = new Vector3((float)newPos.X, (float)newPos.Y, (float)newPos.Z);

            EndContactStep();

            // Apply rotation
            if (!FreezeRotation && AngularVelocity.LengthSquared() > 0.0001f)
            {
                var rot = Transform.Rotation;
                var deg = AngularVelocity * (180f / MathF.PI) * dt;
                Transform.Rotation = new Vector3((float)(rot.X + deg.X), (float)(rot.Y + deg.Y), (float)(rot.Z + deg.Z));
            }

            // Sleep detection
            if (Velocity.LengthSquared() < SleepThreshold && AngularVelocity.LengthSquared() < SleepThreshold)
            {
                _sleepTimer += dt;
                if (_sleepTimer >= SleepDelay)
                {
                    IsSleeping = true;
                    Velocity = SN.Vector3.Zero;
                    AngularVelocity = SN.Vector3.Zero;
                }
            }
            else
            {
                _sleepTimer = 0f;
            }
        }

        /// <summary>
        /// Even sleeping bodies check trigger overlaps so that enter/exit events
        /// fire when another object moves into/out of them.
        /// </summary>
        private void CheckTriggersOnly()
        {
            var myCollider = GetComponent<Collider>();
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
                var mirrored = new Collision(GetComponent<Collider>(), gameObject, this, c.point, -c.normal, -c.relativeVelocity, isTerrain: false);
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
            var myCollider = GetComponent<Collider>();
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
            var capsule = GetComponent<CapsuleCollider>();
            if (capsule != null) return capsule.Height * 0.5f;

            var box = GetComponent<BoxCollider>();
            if (box != null) return (float)(box.Size.Y * 0.5);

            return 0f; // point object
        }

        /// <summary>Get the effective radius of the object's collider.</summary>
        private float GetColliderRadius()
        {
            var capsule = GetComponent<CapsuleCollider>();
            if (capsule != null) return capsule.Radius;

            var box = GetComponent<BoxCollider>();
            if (box != null) return MathF.Max((float)box.Size.X, (float)box.Size.Z) * 0.5f;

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
            float bestDist2 = float.MaxValue;

            for (int i = 0; i < PlanetTerrain.ActivePlanets.Count; i++)
            {
                var pt = PlanetTerrain.ActivePlanets[i];
                if (pt?.Config == null || pt.gameObject == null) continue;

                var pc = pt.GetWorldCenter();
                float d2 = (worldPos - pc).LengthSquared();
                if (d2 < bestDist2)
                {
                    bestDist2 = d2;
                    best = pt;
                    center = pc;

                    float maxAmp = 0f;
                    var biomes = pt.Config.Biomes;
                    if (biomes != null)
                    {
                        for (int b = 0; b < biomes.Length; b++)
                            maxAmp = Math.Max(maxAmp, biomes[b].HeightAmplitude);
                    }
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
