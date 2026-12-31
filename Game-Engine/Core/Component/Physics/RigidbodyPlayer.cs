#nullable enable
using System;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Physics;
using Game_Engine.Core.Planet;
using GEInput = Game_Engine.Core.Input.Input;
using GEPhysics = Game_Engine.Core.Physics.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Physics-based player movement using Rigidbody instead of CharacterController.
    /// Gives a momentum-based feel: sliding on slopes, natural pushing of other objects,
    /// and inertia when stopping/turning. Drop-in alternative to PlayerMovement.
    ///
    /// Attach to a GameObject with a Rigidbody and CapsuleCollider.
    /// The [Require] attribute auto-adds these if missing.
    /// </summary>
    [ComponentCategory("Physics")]
    [Require(typeof(Rigidbody), typeof(CapsuleCollider))]
    public sealed class RigidbodyPlayer : Behavior
    {
        // ── Movement ──
        [Persist] public float MoveForce { get; set; } = 50f;
        [Persist] public float MaxSpeed { get; set; } = 7f;
        [Persist] public float SprintMultiplier { get; set; } = 1.75f;
        [Persist] public float JumpImpulse { get; set; } = 5f;
        [Persist] public float AirControlFactor { get; set; } = 0.3f;
        [Persist] public float GroundDrag { get; set; } = 5f;
        [Persist] public float AirDrag { get; set; } = 0.5f;

        // ── Swimming ──
        [Persist] public float SwimForce { get; set; } = 30f;
        [Persist] public float SwimMaxSpeed { get; set; } = 4.5f;
        [Persist] public float SwimVerticalSpeed { get; set; } = 8f;
        [Persist] public float SwimDrag { get; set; } = 3.2f;
        [Persist] public float PlanetSurfaceSwimSpeed { get; set; } = 6.5f;

        // ── Look / camera ──
        [Persist] public float LookSensitivity { get; set; } = 90f;
        [Persist] public bool FirstPerson { get; set; } = true;
        [Persist] public Vector3 FirstPersonOffset { get; set; } = new Vector3(0, 1.7, 0);
        [Persist] public Vector3 ThirdPersonOffset { get; set; } = new Vector3(0, 1.7, -3.5);
        [Persist] public float CameraFollowLerp { get; set; } = 12f;
        /// <summary>
        /// Keep a child camera's authored local position in first-person mode.
        /// The player still supplies yaw and pitch, but does not overwrite the
        /// scene's camera height/forward offset every frame.
        /// </summary>
        [Persist] public bool PreserveCameraLocalPosition { get; set; } = false;
        [Persist] public float MaxLookPitch { get; set; } = 89f;
        [Persist] public bool AvoidCameraGroundClip { get; set; } = true;
        [Persist] public float CameraCollisionPadding { get; set; } = 0.2f;
        [Persist] public float CameraCollisionStartOffset { get; set; } = 0.05f;
        [Persist] public float CameraUpSmoothing { get; set; } = 10f;

        // ── Body facing ──
        [Persist] public bool RotateBodyWithLook { get; set; } = true;
        [Persist] public bool TurnBodyWhileMoving { get; set; } = false;

        // ── Jump buffering ──
        [Persist] public float JumpBufferSeconds { get; set; } = 0.12f;

        /// <summary>Runtime speed scale from gameplay  1 = normal. Not serialized.</summary>
        public float ExternalSpeedMultiplier { get; set; } = 1f;
        /// <summary>When false, sprint input is ignored.</summary>
        public bool AllowSprint { get; set; } = true;
        /// <summary>When false, jump input is ignored.</summary>
        public bool AllowJump { get; set; } = true;
        /// <summary>When false, wish movement is cleared.</summary>
        public bool AllowMove { get; set; } = true;
        /// <summary>When false, mouse / stick look is ignored.</summary>
        public bool AllowLook { get; set; } = true;
        /// <summary>When false, this motor does not write body yaw/pitch.</summary>
        public bool AllowBodyFacing { get; set; } = true;

        // ── Planet density grounding (matches CharacterController) ──
        [Persist] public float StepUpMax { get; set; } = 0.5f;
        [Persist] public float GroundSnapDistance { get; set; } = 0.7f;

        /// <summary>
        /// Chunks in every direction used for player collision. Surface stand
        /// uses the heightfield (one sample). Cave probes never march farther
        /// than this neighborhood — the whole planet collider is not scanned.
        /// </summary>
        [Persist] public int NearbyChunkRadius { get; set; } = 2;

        /// <summary>
        /// Optional world-meter cap on that neighborhood. 0 = from chunk size only.
        /// </summary>
        [Persist] public float NearbyCollisionRadius { get; set; } = 32f;

        public bool IsPlanetSwimming { get; private set; }
        /// <summary>True when the player is actively diving below the surface (underwater post FX).</summary>
        public bool IsPlanetSubmerged { get; private set; }
        public float PlanetSubmergeDepth { get; private set; }

        /// <summary>
        /// Latched outer-crust walking: StandRadiusGrid only, zero density marches.
        /// Enter when radial &gt;= crustR - 6; leave when radial &lt; crustR - 10 or CameraBelowCrust.
        /// </summary>
        public bool SurfaceMode => _surfaceMode;

        bool _planetInWater;
        bool _planetDiving;
        bool _planetWasDiving;
        bool _planetSubmergedLatch;
        bool _diveHeld;
        bool _jumpHeld;
        Rigidbody? _rb;
        CapsuleCollider? _capsule;
        Camera? _cam;
        Transform? _camTr;
        SN.Vector3 _tpCamWorld;
        bool _tpCamWorldValid;
        PlanetTerrain? _planet;
        SN.Vector3 _planetCenter;
        float _neighborhoodM;
        int _neighborhoodFrame = -1;

        bool _surfaceMode = true;
        SN.Vector3 _planetCachePos;
        int _activePlanetCount = -1;

        float _yawDeg;
        float _pitchDeg;
        float _surfaceYawDelta;
        SN.Vector2 _wishLocal;
        bool _sprintHeld;
        float _jumpBuf;
        SN.Vector3 _cameraUp = SN.Vector3.UnitY;
        SN.Vector3 _lastMoveForward = new(0f, 0f, -1f);
        SN.Vector3 _surfaceForward = new(0f, 0f, -1f);
        bool _surfaceFrameValid;
        bool _airborne;
        float _verticalVel;
        float _swimRadialVel;
        SN.Vector3 _swimPlanarVel;
        SN.Vector3 _lastAlignUp;
        float _lastAlignYaw = float.NaN;

        float _collisionCacheTime = float.NegativeInfinity;
        SN.Vector3 _collisionCacheDir = new(float.NaN);
        float _collisionCacheR;
        float _cachedStandCrustR;
        float _cachedStandWaterR;
        /// <summary>While set, FP eye may run cheap density push (hills / dig walls).</summary>
        float _steepSurfaceUntil;

        // Last resolved standing pose. Reused while idle so the dig-wall capsule solve
        // (hundreds of heightfield samples) does not run every fixed step.
        bool _restValid;
        SN.Vector3 _restPos;
        SN.Vector3 _restUp;
        float _restCrustR;
        bool _restSteep;

        // Radial offset that eases the body onto ground that jumped under it
        // (chunk LOD swap or an unstitched seam) instead of snapping in one step.
        float _standEase;
        bool _easeValid;
        SN.Vector3 _easeUp;
        float _easeCrustR;

        /// <summary>Clear stand-radius cache after digs so the next sample hits the live cubemap.</summary>
        public void InvalidateCollisionCache()
        {
            _restValid = false;
            _collisionCacheTime = float.NegativeInfinity;
            _collisionCacheDir = new SN.Vector3(float.NaN);
            _collisionCacheR = 0f;
            _cachedStandCrustR = 0f;
            _cachedStandWaterR = 0f;
            // Remesh lag: keep steep eye clearance armed briefly after a dig.
            _steepSurfaceUntil = MathF.Max(Time.time, Time.fixedTime) + 0.75f;
        }

        public override void Awake()
        {
            _rb = GetComponent<Rigidbody>();
            _capsule = GetComponent<CapsuleCollider>();
            ResolveCamera();

            _yawDeg = (float)Transform.Rotation.Y;
            _pitchDeg = 0f;

            if (GEInput.MouseSensitivity < 0.15f)
                GEInput.MouseSensitivity = 0.25f;

            if (_rb != null)
            {
                _rb.FreezeRotation = true;
                _rb.Drag = 0f;
                _rb.Bounciness = 0f;
            }

            var leftoverCc = GetComponent<CharacterController>();
            if (leftoverCc != null && leftoverCc.Enabled)
                leftoverCc.Enabled = false;

            var spawnPos = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
            var spawnPlanet = Rigidbody.FindNearestPlanet(spawnPos, out var spawnCenter, out _);
            if (spawnPlanet != null)
            {
                var radial = spawnPos - spawnCenter;
                _cameraUp = radial.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(radial) : SN.Vector3.UnitY;
                ApplyPlanetCamera(_cameraUp, true, 0f, spawnPlanet);
            }
            else
                _cameraUp = SN.Vector3.UnitY;
        }

        public override void OnDisable()
        {
            if (_cam != null)
                _cam.UseLookOverride = false;
            UnderwaterQuery.UnregisterPlayer(this);
            base.OnDisable();
        }

        public override void OnEnable()
        {
            UnderwaterQuery.RegisterPlayer(this);
            ResolveCamera();
        }

        void ResolveCamera()
        {
            _cam = null; _camTr = null;

            if (gameObject != null)
            {
                foreach (var c in gameObject.Children)
                {
                    var cc = c.Behaviors?.OfType<Camera>().FirstOrDefault();
                    if (cc != null && cc.Enabled) { _cam = cc; _camTr = cc.Transform; break; }
                }
            }
            if (_cam == null) { _cam = GetComponent<Camera>(); _camTr = _cam?.Transform; }
            if (_cam == null)
            {
                var cams = SceneQuery.FindBehaviors<Camera>();
                _cam = cams.FirstOrDefault(c => c.IsMain) ?? cams.FirstOrDefault();
                _camTr = _cam?.Transform;
            }
        }

        public override void Update()
        {
            float dt = Math.Max(0.0001f, Time.deltaTime);

            // ── Look ──
            _surfaceYawDelta = 0f;
            if (AllowLook)
            {
                float lookX = GEInput.GetAxis("Mouse X");
                float lookY = GEInput.GetAxis("Mouse Y");
                float yawBefore = _yawDeg;
                _yawDeg = Normalize180(_yawDeg - lookX * LookSensitivity * dt);
                _surfaceYawDelta = Normalize180(_yawDeg - yawBefore);
                float maxPitch = Clamp(MaxLookPitch, 10f, 89f);
                _pitchDeg = Clamp(_pitchDeg - lookY * LookSensitivity * dt, -maxPitch, maxPitch);
            }

            // ── Move intent ──
            float axisV = GEInput.GetAxis("Vertical");
            float axisH = GEInput.GetAxis("Horizontal");
            var local = new SN.Vector2(axisH, -axisV);
            float m2 = local.X * local.X + local.Y * local.Y;
            if (m2 > 1f)
            {
                float inv = 1f / MathF.Sqrt(m2);
                local.X *= inv; local.Y *= inv;
                m2 = 1f;
            }
            _wishLocal = AllowMove ? local : SN.Vector2.Zero;

            _sprintHeld = AllowSprint && AllowMove && GEInput.GetAction("Sprint");

            _jumpHeld = AllowJump && GEInput.GetAction("Jump");
            _diveHeld = GEInput.GetAction("Crouch");

            if (AllowJump && GEInput.GetActionDown("Jump"))
                _jumpBuf = JumpBufferSeconds;
            else if (_jumpHeld)
                _jumpBuf = Math.Max(_jumpBuf, 0.04f);

            var posNow = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
            var planet = BindPlanet(posNow);
            bool onPlanet = planet != null;
            var planetUp = SN.Vector3.UnitY;
            if (onPlanet)
            {
                var radial = posNow - _planetCenter;
                planetUp = radial.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(radial) : SN.Vector3.UnitY;
            }

            // Planet locomotion runs in FixedUpdate (60 Hz). Update only samples input + camera.
            if (!onPlanet)
            {
                IsPlanetSwimming = false;
                IsPlanetSubmerged = false;
                PlanetSubmergeDepth = 0f;
                _planetInWater = false;
                _planetDiving = false;
                _planetSubmergedLatch = false;
                _swimPlanarVel = SN.Vector3.Zero;
                _surfaceMode = false;
                _surfaceFrameValid = false;
            }
            else
            {
                UpdateSurfaceFrame(planetUp, _surfaceYawDelta);
            }

            if (AllowBodyFacing && (RotateBodyWithLook || (TurnBodyWhileMoving && m2 > 1e-6f) || onPlanet))
            {
                if (onPlanet && IsPlanetSwimming)
                {
                    // Pose applied inside SwimOnPlanet (horizontal swim, not upright stand).
                }
                else if (onPlanet)
                {
                    bool yawMoved = float.IsNaN(_lastAlignYaw) || MathF.Abs(_yawDeg - _lastAlignYaw) > 0.2f;
                    bool upMoved = _lastAlignUp.LengthSquared() < 1e-8f || SN.Vector3.Dot(_lastAlignUp, planetUp) < 0.9995f;
                    if (yawMoved || upMoved)
                    {
                        TransformUtil.AlignLocalUp(Transform, planetUp, SurfaceForward(planetUp));
                        _lastAlignYaw = _yawDeg;
                        _lastAlignUp = planetUp;
                    }
                }
                else
                {
                    var rE = Transform.Rotation; rE.Y = _yawDeg; Transform.Rotation = rE;
                }
            }

            var cameraPos = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
            ApplyPlanetCamera(planetUp, onPlanet, dt, planet, cameraPos);
        }

        void ApplyPlanetSwimPose(SN.Vector3 radialUp, SN.Vector3 swimAxis, SN.Vector3 poseHint)
        {
            if (swimAxis.LengthSquared() < 1e-8f)
                BuildTangentBasis(radialUp, SurfaceForward(radialUp), out swimAxis, out _);

            TransformUtil.AlignLocalUp(Transform, SN.Vector3.Normalize(swimAxis), poseHint);
            _lastAlignYaw = _yawDeg;
            _lastAlignUp = swimAxis;
        }

        /// <summary>Planet this player is currently walking on.</summary>
        public PlanetTerrain? BoundPlanet => _planet;

        internal Camera? PlayerCamera
        {
            get
            {
                if (_cam == null || !_cam.IsActiveAndEnabled) ResolveCamera();
                return _cam;
            }
        }

        internal void ShiftCachedWorld(SN.Vector3 delta)
        {
            _tpCamWorld += delta;
            _planetCenter += delta;
            _planetCachePos += delta;
            _restPos += delta;
        }

        /// <summary>Rebind to the planet under the player after a teleport (leaving a spacecraft).</summary>
        internal void ResetAfterTeleport(bool airborne)
        {
            _rb ??= GetComponent<Rigidbody>();
            _capsule ??= GetComponent<CapsuleCollider>();
            _planet = null;
            _activePlanetCount = -1;
            _neighborhoodFrame = -1;
            _surfaceMode = true;
            _surfaceFrameValid = false;
            _tpCamWorldValid = false;
            _lastAlignYaw = float.NaN;
            _lastAlignUp = SN.Vector3.Zero;
            _airborne = airborne;
            _verticalVel = 0f;
            _jumpBuf = 0f;
            _wishLocal = SN.Vector2.Zero;
            _pitchDeg = 0f;
            _planetInWater = _planetDiving = _planetWasDiving = _planetSubmergedLatch = false;
            IsPlanetSwimming = IsPlanetSubmerged = false;
            PlanetSubmergeDepth = 0f;
            _swimRadialVel = 0f;
            _swimPlanarVel = SN.Vector3.Zero;
            InvalidateCollisionCache();
            ResetStandEase();

            var pos = Transform.LocalPosition;
            var planet = BindPlanet(pos);
            _cameraUp = planet != null ? SafeNormalize(pos - _planetCenter, SN.Vector3.UnitY) : SN.Vector3.UnitY;
            _rb?.ResetAfterTeleport(_cameraUp);
            if (planet != null)
            {
                UpdateSurfaceFrame(_cameraUp, 0f);
                planet.UpdateLOD(pos);
            }
            if (SceneService.PlayMode && PlayerCamera != null)
            {
                ApplyPlanetCamera(_cameraUp, planet != null, 0f, planet, pos);
                _cam!.InvalidateTemporalHistory = true;
            }
        }

        PlanetTerrain? BindPlanet(SN.Vector3 pos)
        {
            _planet = Rigidbody.FindNearestPlanetCached(
                pos, ref _planet, ref _planetCenter, ref _planetCachePos, ref _activePlanetCount,
                out _planetCenter);
            return _planet;
        }

        void UpdateSurfaceMode(PlanetTerrain planet, SN.Vector3 pos, float crustR)
        {
            // Only the body itself, not a probe through the roof. Probing downward
            // dropped you into a cave you were standing on and stuck the collider.
            if (planet.ContainsTunnelAir(pos))
            {
                _surfaceMode = false;
                return;
            }
            // Already walking a cave under the roof: do not snap back to the shell
            // just because the cave floor is within the surface-enter slack.
            if (!_surfaceMode && planet.IsUnderShell(pos, 1f))
                return;

            var radial = pos - _planetCenter;
            float dist = radial.Length();
            bool belowCrust = planet.Config != null && planet.Config.CameraBelowCrust;
            // Cave-LOD latch must not force density walking while the body is on the shell.
            if (belowCrust && dist >= crustR - Rigidbody.PlanetSurfaceEnterSlack)
                belowCrust = false;
            Rigidbody.RefreshPlanetSurfaceMode(ref _surfaceMode, dist, crustR, belowCrust);
            // Stay in surface mode. The stand radius itself is the cave floor when
            // this column is a shaft, so the body is placed on that floor. Leaving
            // surface mode here made the density ray hit the solid lid and stop the drop.
        }

        float GetNeighborhoodRadius(PlanetTerrain planet, SN.Vector3 sphereDir)
        {
            int frame = Time.frameCount;
            if (frame == _neighborhoodFrame && _neighborhoodM > 0f)
                return _neighborhoodM;

            float chunkM = 24f;
            var leaf = planet.ChunkManager?.FindLeafAtDirection(sphereDir);
            if (leaf != null && planet.Config != null)
                chunkM = MathF.Max(8f, leaf.WorldSize(planet.Config.Radius) * planet.GetWorldRadiusScale());

            int chunks = Math.Clamp(NearbyChunkRadius, 1, 12);
            float fromChunks = chunks * chunkM;
            _neighborhoodM = NearbyCollisionRadius > 1f
                ? MathF.Min(fromChunks, NearbyCollisionRadius)
                : fromChunks;
            _neighborhoodM = Math.Clamp(_neighborhoodM, 8f, 256f);
            _neighborhoodFrame = frame;
            return _neighborhoodM;
        }

        void ApplyPlanetCamera(SN.Vector3 planetUp, bool onPlanet, float dt, PlanetTerrain? planet, SN.Vector3? postMovePos = null)
        {
            if (_cam == null)
                ResolveCamera();
            if (_cam == null) return;

            if (onPlanet)
            {
                var desiredUp = planetUp;
                if (postMovePos.HasValue && _planet != null)
                {
                    var radial = postMovePos.Value - _planetCenter;
                    if (radial.LengthSquared() > 1e-8f)
                        desiredUp = SN.Vector3.Normalize(radial);
                }
                if (IsPlanetSwimming)
                {
                    float upLerp = 1f - MathF.Exp(-MathF.Max(0f, CameraUpSmoothing) * dt);
                    _cameraUp = SafeNormalize(SN.Vector3.Lerp(_cameraUp, desiredUp, upLerp), desiredUp);
                }
                else
                    _cameraUp = desiredUp;
            }
            else if (dt > 0f)
            {
                var desired = _rb != null ? SafeNormalize(_rb.LocalUp, SN.Vector3.UnitY) : SN.Vector3.UnitY;
                float upLerp = 1f - MathF.Exp(-MathF.Max(0f, CameraUpSmoothing) * dt);
                _cameraUp = SafeNormalize(SN.Vector3.Lerp(_cameraUp, desired, upLerp), desired);
            }

            _cam.WorldUp = _cameraUp;
            if (_camTr != null)
            {
                if (FirstPerson)
                {
                    _tpCamWorldValid = false;
                    DriveCameraFirstPerson(_cameraUp, planet, onPlanet);
                }
                else DriveCameraThirdPerson(Math.Max(dt, 0.0001f), _cameraUp, onPlanet);
            }
        }

        void WalkOnPlanetSurface(float dt, SN.Vector3 planetUp, PlanetTerrain planet, SN.Vector3 center)
        {
            _rb ??= GetComponent<Rigidbody>();
            _capsule ??= GetComponent<CapsuleCollider>();

            var pos = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
            var movedFrom = pos;

            var up = pos - center;
            if (up.LengthSquared() < 1e-8f) up = planetUp;
            else up = SN.Vector3.Normalize(up);

            BuildTangentBasis(up, SurfaceForward(up), out var fwd, out var right);

            var wish = right * _wishLocal.X + fwd * (-_wishLocal.Y);
            wish -= up * SN.Vector3.Dot(wish, up);
            float speed = MathF.Max(1f, MaxSpeed) * (_sprintHeld ? MathF.Max(1f, SprintMultiplier) : 1f) * MathF.Max(0f, ExternalSpeedMultiplier);

            float radius = 0.4f;
            float capsuleH = 1f;
            if (_capsule != null)
            {
                radius = MathF.Max(0.05f, _capsule.Radius);
                capsuleH = MathF.Max(radius, _capsule.Height * 0.5f);
            }

            const float stepUp = Rigidbody.PlanetWalkStepUp;
            float neighborhood = 32f;
            float probeDist = capsuleH + stepUp + Rigidbody.PlanetWalkGroundSnap;
            if (!_surfaceMode || _airborne)
            {
                neighborhood = GetNeighborhoodRadius(planet, up);
                probeDist = MathF.Min(probeDist, neighborhood);
            }

            bool hitTerrainWall = false;
            float crustR = 0f;
            bool haveStepCrust = false;

            if (wish.LengthSquared() > 1e-8f)
            {
                wish = SN.Vector3.Normalize(wish);
                if (_surfaceMode)
                {
                    hitTerrainWall = StepSurfaceHorizontal(
                        center,
                        ref pos,
                        ref up,
                        wish,
                        speed * dt,
                        radius,
                        capsuleH,
                        stepUp,
                        _airborne,
                        dir => planet.SampleStandWorldRadius(dir),
                        (a, b) => planet.StepEntersTunnel(a, b),
                        out bool intoTunnel,
                        out crustR);
                    haveStepCrust = true;
                    if (intoTunnel)
                        _surfaceMode = false;
                }
                else
                {
                    pos += wish * speed * dt;
                    RefreshRadialUp(pos, center, ref up);
                }
            }

            if (!haveStepCrust)
                crustR = SampleCollisionRadiusCached(planet, up);
            else
                WriteCollisionRadiusCache(up, crustR);
            UpdateSurfaceMode(planet, pos, crustR);
            var hit = default(PlanetDensityHit);
            bool densityHit = false;
            bool onContact = false;
            var standNormal = up;

            // The stand under the body fell away by more than a step (dig mouth opened
            // onto a cave): drop instead of teleporting onto the cave floor.
            if (_surfaceMode && !_airborne
                && (pos - center).Length() - (crustR + capsuleH) > 2.5f)
            {
                _airborne = true;
                _verticalVel = 0f;
            }

            if (_surfaceMode && !_airborne)
            {
                float stand = crustR + capsuleH;
                pos = center + up * stand;
                bool idle = wish.LengthSquared() <= 1e-8f;
                if (ResolveStandPose(planet, center, ref pos, ref up, radius, capsuleH, idle, out crustR))
                    MarkSteepSurface();
                WriteCollisionRadiusCache(up, crustR);
                onContact = true;
                hit.Point = center + up * crustR;
                hit.Normal = up;
            }
            else if (!_surfaceMode)
            {
                planet.ResolveDensityPenetration(ref pos, radius, 4);
                RefreshRadialUp(pos, center, ref up);
                densityHit = Rigidbody.TryDensityGroundProbe(
                    planet, pos, up, radius, probeDist, out hit);

                bool standable = densityHit && !hit.StartedInside;
                if (standable)
                {
                    var n = hit.Normal.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(hit.Normal) : up;
                    float minSlope = MathF.Cos(55f * (MathF.PI / 180f));
                    if (SN.Vector3.Dot(n, up) < minSlope * 0.5f)
                        standable = false;
                    else
                        standNormal = n;
                }

                float feetDiff = float.PositiveInfinity;
                if (standable)
                    feetDiff = SN.Vector3.Dot((pos - up * capsuleH) - hit.Point, up);
                onContact = standable && feetDiff >= -0.02f && feetDiff <= stepUp + 0.02f;
            }

            if (!_airborne && _jumpBuf > 0f && onContact)
            {
                _airborne = true;
                _verticalVel = JumpImpulse;
                _jumpBuf = 0f;
                onContact = false;
            }

            if (_airborne)
            {
                _verticalVel -= 9.81f * dt;
                pos += up * (_verticalVel * dt);
                RefreshRadialUp(pos, center, ref up);

                crustR = SampleCollisionRadiusCached(planet, up);
                UpdateSurfaceMode(planet, pos, crustR);
                float stand = crustR + capsuleH;
                float dist = (pos - center).Length();

                if (_surfaceMode && _verticalVel <= 0f && dist <= stand + 0.02f)
                {
                    pos = center + up * stand;
                    if (ResolveStandPose(planet, center, ref pos, ref up, radius, capsuleH, false, out crustR))
                        MarkSteepSurface();
                    WriteCollisionRadiusCache(up, crustR);
                    _airborne = false;
                    _verticalVel = 0f;
                    onContact = true;
                    standNormal = up;
                }
                else if (!_surfaceMode)
                {
                    bool wasInside = planet.ResolveDensityPenetration(ref pos, radius, 4);
                    RefreshRadialUp(pos, center, ref up);

                    var landStart = pos + up * 0.02f;
                    float landProbe = MathF.Min(capsuleH + 0.05f, neighborhood);
                    bool landHit = false;
                    PlanetDensityHit land = default;
                    if (!wasInside)
                    {
                        if (planet.SpherecastGameplay(landStart, -up, radius * 0.25f, landProbe, out land))
                            landHit = true;
                        else if (planet.RaycastDensityGameplay(landStart, -up, landProbe, out land))
                            landHit = true;
                    }
                    if (landHit && !land.StartedInside && land.Distance < capsuleH)
                    {
                        pos = land.Point + up * capsuleH;
                        if (_verticalVel < 0f) _verticalVel = 0f;
                        _airborne = false;
                        onContact = true;
                        standNormal = land.Normal.LengthSquared() > 1e-8f
                            ? SN.Vector3.Normalize(land.Normal)
                            : up;
                    }
                }
            }
            else if (onContact)
            {
                _jumpBuf = Math.Max(0f, _jumpBuf - dt);
            }
            else if (!_surfaceMode && densityHit && hit.StartedInside)
            {
                planet.ResolveDensityPenetration(ref pos, radius, 4);
                _jumpBuf = Math.Max(0f, _jumpBuf - dt);
            }
            else if (!_surfaceMode && densityHit)
            {
                _airborne = true;
                _jumpBuf = Math.Max(0f, _jumpBuf - dt);
            }
            else if (_surfaceMode)
            {
                pos = center + up * (crustR + capsuleH);
                if (ResolveStandPose(planet, center, ref pos, ref up, radius, capsuleH, wish.LengthSquared() <= 1e-8f, out crustR))
                    MarkSteepSurface();
                WriteCollisionRadiusCache(up, crustR);
                onContact = true;
                _jumpBuf = Math.Max(0f, _jumpBuf - dt);
            }
            else
            {
                _airborne = true;
                _jumpBuf = Math.Max(0f, _jumpBuf - dt);
            }

            if (_surfaceMode && !_airborne && onContact)
            {
                if (hitTerrainWall)
                {
                    MarkSteepSurface();
                    if (_standEase < 0f)
                        _standEase = 0f;
                }
                // A cave mouth is a real drop, not a mesh seam. The 2 m ease cap
                // was holding the body on the deleted roof.
                if (_easeValid && crustR < _easeCrustR - 3f)
                    ResetStandEase();
                EaseStandHeight(planet, ref pos, up, crustR, dt);
            }
            else
                ResetStandEase();

            pos = !_airborne && onContact
                ? MoveGroundedOnPlanet(movedFrom, pos, center, radius, capsuleH)
                : SweepAgainstWorld(movedFrom, pos, center, radius, capsuleH);
            RefreshRadialUp(pos, center, ref up);

            var tan = wish.LengthSquared() > 1e-8f ? wish * speed : SN.Vector3.Zero;
            if (_rb != null)
            {
                _rb.Velocity = tan + up * _verticalVel;
                _rb.ApplyPlayerPlanetStand(!_airborne && onContact, standNormal, up);
            }

            Transform.Position = new Vector3(pos.X, pos.Y, pos.Z);
            _cachedStandCrustR = crustR;
        }

        /// <summary>
        /// The stand is the visible chunk mesh. When that mesh is swapped for a finer or
        /// coarser one, or the body crosses a seam the stitch missed, the crust under the
        /// feet jumps between fixed steps. Snapping to it every step is the mini hop.
        /// Fold the jump into an offset that decays over a few frames instead.
        /// </summary>
        void EaseStandHeight(PlanetTerrain planet, ref SN.Vector3 pos, SN.Vector3 up, float crustR, float dt)
        {
            if (_easeValid)
            {
                // Same foothold, current mesh: any change is the mesh, not the walk.
                float swap = planet.SampleStandWorldRadius(_easeUp) - _easeCrustR;
                float walk = crustR - (_easeCrustR + swap);
                float moved = (up - _easeUp).Length() * MathF.Max(crustR, 1f);
                float plausible = MathF.Max(0.12f, moved * 2.5f);
                float seam = MathF.Abs(walk) > plausible ? walk - MathF.CopySign(plausible, walk) : 0f;
                float jump = swap + seam;
                if (MathF.Abs(jump) > 0.015f)
                    _standEase = Math.Clamp(_standEase - jump, -0.55f, 0.85f);
            }
            _easeUp = up;
            _easeCrustR = crustR;
            _easeValid = true;

            if (_standEase == 0f)
                return;
            _standEase *= MathF.Exp(-MathF.Max(0f, dt) / 0.1f);
            if (MathF.Abs(_standEase) < 0.003f)
                _standEase = 0f;
            pos += up * _standEase;
        }

        void ResetStandEase()
        {
            _standEase = 0f;
            _easeValid = false;
        }

        static bool TryQueryPlanetWater(
            PlanetTerrain planet,
            SN.Vector3 worldPos,
            SN.Vector3 center,
            out SN.Vector3 up,
            out float bodyDist,
            out float waterSurfaceR,
            out float crustR,
            out PlanetWaterSurfaceSample waterSample)
        {
            up = SN.Vector3.UnitY;
            bodyDist = waterSurfaceR = crustR = 0f;
            waterSample = PlanetWaterSurfaceSample.Empty;

            var toBody = worldPos - center;
            bodyDist = toBody.Length();
            if (bodyDist < 1e-6f)
                return false;

            up = toBody / bodyDist;
            return planet.TryGetWaterColumn(up, bodyDist, out waterSurfaceR, out crustR, out waterSample);
        }

        static UnderwaterState BuildPlanetWaterFeel(PlanetTerrain planet, float depth)
        {
            var b = planet.OceanBiome;
            return new UnderwaterState
            {
                Depth = MathF.Max(0.05f, depth),
                Tint = planet.CustomizeUnderwater
                    ? planet.UnderwaterTint
                    : new SN.Vector3(b.UnderwaterTintR, b.UnderwaterTintG, b.UnderwaterTintB),
                FogDensity = planet.CustomizeUnderwater ? planet.UnderwaterFogDensity : b.UnderwaterFogDensity,
                CausticStrength = planet.CustomizeUnderwater ? planet.UnderwaterCausticStrength : b.UnderwaterCausticStrength,
                CausticScale = planet.UnderwaterCausticScale,
                CausticSpeed = planet.UnderwaterCausticSpeed,
                Distortion = planet.CustomizeUnderwater ? planet.UnderwaterDistortion : b.UnderwaterDistortion,
                Absorption = planet.UnderwaterAbsorption,
                GodRays = planet.UnderwaterGodRays,
                Particles = planet.UnderwaterParticles,
                Vignette = planet.UnderwaterVignette,
                Chromatic = planet.UnderwaterChromatic,
                Buoyancy = b.UnderwaterBuoyancy,
                Drag = b.UnderwaterDrag
            };
        }

        /// <summary>
        /// Decide whether the player should be in planet swim mode given the local water table,
        /// crust height, body radial distance, and capsule half-height. Requires real waist-deep
        /// water to enter and exits cleanly on shallow shores / dry land so digging near water
        /// never traps the player swimming across land.
        /// </summary>
        internal static bool ShouldPlanetSwim(
            bool wasInWater,
            float waterSurfaceR,
            float crustR,
            float bodyDist,
            float capsuleHalfH)
        {
            float halfH = MathF.Max(0.4f, capsuleHalfH);
            float waterDepth = waterSurfaceR - crustR;
            // Enter only in genuinely swimmable water (~waist deep); exit cleanly on shallow banks.
            float enterDepth = MathF.Max(0.85f, halfH * 0.72f);
            float exitDepth = MathF.Max(0.45f, halfH * 0.42f);
            if (waterDepth < (wasInWater ? exitDepth : enterDepth))
                return false;

            float maxAboveWater = wasInWater ? MathF.Max(0.9f, halfH * 0.65f) : MathF.Max(0.45f, halfH * 0.35f);
            if (bodyDist > waterSurfaceR + maxAboveWater)
                return false;

            return true;
        }

        void ExitPlanetSwim(SN.Vector3 up, float dt)
        {
            bool wasSwimming = IsPlanetSwimming || _planetInWater;
            _planetInWater = false;
            _planetDiving = false;
            _planetWasDiving = false;
            IsPlanetSwimming = false;
            IsPlanetSubmerged = false;
            PlanetSubmergeDepth = 0f;
            _planetSubmergedLatch = false;
            _swimPlanarVel = SN.Vector3.Zero;
            _swimRadialVel *= MathF.Max(0f, 1f - dt * 5f);
            _cachedStandWaterR = 0f;
            if (wasSwimming)
            {
                // Force upright re-alignment immediately — ApplyPlanetSwimPose laid the body flat
                // and Update() would otherwise skip AlignLocalUp if the mouse yaw didn't move.
                _lastAlignYaw = float.NaN;
                _lastAlignUp = SN.Vector3.Zero;
                var uprightUp = up.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(up) : SN.Vector3.UnitY;
                TransformUtil.AlignLocalUp(Transform, uprightUp, SurfaceForward(uprightUp));
            }
        }

        void SwimOnPlanet(
            float dt,
            PlanetTerrain planet,
            SN.Vector3 center,
            SN.Vector3 up,
            float dist,
            float waterSurfaceR,
            float crustR,
            PlanetWaterSurfaceSample waterSample,
            bool diving)
        {
            _ = waterSample;
            _rb ??= GetComponent<Rigidbody>();
            _capsule ??= GetComponent<CapsuleCollider>();
            IsPlanetSwimming = true;

            var pos = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
            var movedFrom = pos;

            float capsuleH = 1f;
            float radius = 0.4f;
            if (_capsule != null)
            {
                radius = MathF.Max(0.05f, _capsule.Radius);
                capsuleH = MathF.Max(radius, _capsule.Height * 0.5f);
            }

            float depth = waterSurfaceR - dist;
            var uw = BuildPlanetWaterFeel(planet, MathF.Max(0.05f, depth));

            // Chest on the water line, head above — default rest pose.
            float surfaceFloatR = waterSurfaceR - MathF.Max(0.12f, capsuleH * 0.22f);

            BuildTangentBasis(up, SurfaceForward(up), out var fwd, out var right);

            float pitchRad = Deg2Rad(_pitchDeg);
            float cp = MathF.Cos(pitchRad), sp = MathF.Sin(pitchRad);
            var lookFwd = fwd * cp + up * sp;
            if (lookFwd.LengthSquared() > 1e-8f)
                lookFwd = SN.Vector3.Normalize(lookFwd);

            // Space always wins over Ctrl so you can surface while diving.
            bool wantsDive = diving && !_jumpHeld;
            bool wantsSurface = _jumpHeld || _jumpBuf > 0f;

            var wish = SN.Vector3.Zero;
            if (_wishLocal.LengthSquared() > 1e-6f)
            {
                wish = lookFwd * (-_wishLocal.Y) + right * _wishLocal.X;
                if (!wantsDive)
                    wish -= up * SN.Vector3.Dot(wish, up);
                if (wish.LengthSquared() > 1e-8f)
                    wish = SN.Vector3.Normalize(wish);
            }

            float swimSpeed = (wantsDive ? SwimMaxSpeed : PlanetSurfaceSwimSpeed) * (_sprintHeld ? SprintMultiplier : 1f) * MathF.Max(0f, ExternalSpeedMultiplier);
            if (wish.LengthSquared() > 1e-8f)
            {
                float accel = SwimForce * dt;
                _swimPlanarVel += wish * accel;
                float planarSpeed = _swimPlanarVel.Length();
                if (planarSpeed > swimSpeed)
                    _swimPlanarVel = _swimPlanarVel * (swimSpeed / planarSpeed);
            }
            else
            {
                _swimPlanarVel *= MathF.Max(0f, 1f - SwimDrag * 0.65f * dt);
            }

            if (_swimPlanarVel.LengthSquared() > 1e-8f)
            {
                var move = _swimPlanarVel * dt;
                pos += move;
                float alt = (pos - center).Length();
                if (alt > 1e-6f)
                {
                    var movedDir = SN.Vector3.Normalize(pos - center);
                    pos = center + movedDir * alt;
                }
            }

            RefreshRadialUp(pos, center, ref up);
            dist = (pos - center).Length();
            depth = waterSurfaceR - dist;

            float buoyancy = MathF.Max(1f, uw.Buoyancy);
            float targetR = dist;
            float springK = 0f;
            if (wantsSurface)
            {
                targetR = surfaceFloatR;
                springK = 18f * buoyancy;
                _swimRadialVel += SwimVerticalSpeed * 1.35f * dt;
            }
            else if (wantsDive)
            {
                targetR = dist;
                springK = 0f;
                _swimRadialVel -= SwimVerticalSpeed * 1.35f * dt;
            }
            else if (depth <= 1.15f)
            {
                // Already at the surface: stay lying on the water.
                // Releasing Ctrl while deep does not pull you up — only Space does.
                targetR = surfaceFloatR;
                springK = 14f * buoyancy;
            }
            else
            {
                targetR = dist;
                springK = 0f;
                _swimRadialVel *= MathF.Max(0f, 1f - SwimDrag * 1.8f * dt);
            }

            _planetWasDiving = wantsDive;

            float radialError = targetR - dist;
            if (springK > 0f)
                _swimRadialVel += radialError * springK * dt;
            _swimRadialVel *= MathF.Max(0f, 1f - SwimDrag * (wantsDive ? 0.28f : 0.55f) * dt);
            if (!wantsDive && !wantsSurface)
                _swimRadialVel = Math.Clamp(_swimRadialVel, -6f, 8f);

            pos += up * (_swimRadialVel * dt);
            RefreshRadialUp(pos, center, ref up);
            dist = (pos - center).Length();
            depth = waterSurfaceR - dist;

            // Re-sample crust height at the NEW post-move column so swimming onto dry land
            // or a dug shoreline never clamps the player under the rising terrain!
            float liveCrustR = SampleCollisionRadiusCached(planet, up);
            if (liveCrustR > 1f)
                crustR = liveCrustR;

            float exitDepth = MathF.Max(0.45f, capsuleH * 0.42f);
            if (waterSurfaceR - crustR < exitDepth)
            {
                // Swam onto shallow shore / dry land — stand upright on the crust and exit swim!
                float standR = crustR + capsuleH;
                pos = center + up * MathF.Max(dist, standR);
                pos = SweepAgainstWorld(movedFrom, pos, center, radius, capsuleH);
                Transform.Position = new Vector3(pos.X, pos.Y, pos.Z);
                ExitPlanetSwim(up, dt);
                if (_rb != null)
                {
                    _rb.Velocity = SN.Vector3.Zero;
                    _rb.ApplyPlayerPlanetStand(true, up, up);
                }
                return;
            }

            float bedR = crustR + radius;
            float minR = bedR;
            float maxR = MathF.Max(minR, wantsDive ? waterSurfaceR + 0.35f : waterSurfaceR + 1.35f);
            float clampedDist = Math.Clamp(dist, minR, maxR);
            if (MathF.Abs(clampedDist - dist) > 1e-4f)
            {
                pos = center + up * clampedDist;
                dist = clampedDist;
                depth = waterSurfaceR - dist;
                if (clampedDist <= minR + 0.05f)
                    _swimRadialVel = MathF.Max(0f, _swimRadialVel);
                if (!wantsDive && clampedDist >= maxR - 0.05f)
                    _swimRadialVel = MathF.Min(0f, _swimRadialVel * 0.25f);
            }

            // Head vs the water table. Surface swim keeps the chest on the
            // waterline and the eyes above — do not count Ctrl or body depth.
            float eyeR = dist + MathF.Max((float)FirstPersonOffset.Y * 0.92f, capsuleH * 0.75f);
            if (_cam is { UseLookOverride: true } && (_cam.LookEye - center).LengthSquared() > 1f)
                eyeR = (_cam.LookEye - center).Length();
            float eyeDepth = waterSurfaceR - eyeR;
            if (eyeDepth >= 0.30f)
                _planetSubmergedLatch = true;
            else if (eyeDepth <= 0.10f)
                _planetSubmergedLatch = false;

            IsPlanetSubmerged = _planetSubmergedLatch;
            PlanetSubmergeDepth = MathF.Max(0f, eyeDepth);

            _airborne = false;
            _verticalVel = _swimRadialVel;
            if (wantsSurface) _jumpBuf = 0f;
            else _jumpBuf = Math.Max(0f, _jumpBuf - dt);

            bool underwaterBody = wantsDive || depth > 1.35f;
            var poseFwd = _swimPlanarVel.LengthSquared() > 0.25f ? _swimPlanarVel : wish;
            if (poseFwd.LengthSquared() < 1e-8f)
                poseFwd = fwd;
            poseFwd -= up * SN.Vector3.Dot(poseFwd, up);
            if (underwaterBody && wish.LengthSquared() > 1e-8f)
                poseFwd = wish;
            if (poseFwd.LengthSquared() > 1e-8f)
                ApplyPlanetSwimPose(up, poseFwd, underwaterBody ? up : -up);
            else
                ApplyPlanetSwimPose(up, fwd, underwaterBody ? up : -up);

            pos = SweepAgainstWorld(movedFrom, pos, center, radius, capsuleH);

            if (_rb != null)
            {
                var vel = _swimPlanarVel + up * _swimRadialVel;
                _rb.Velocity = vel;
                _rb.ApplyPlayerPlanetStand(false, up, up);
            }

            Transform.Position = new Vector3(pos.X, pos.Y, pos.Z);
        }

        const float LandmarkFootClearance = 0.015f;

        static bool SkipNonLandmarks(Collider c) => !LandmarkSolid.IsOn(c.gameObject);

        SN.Vector3 MoveGroundedOnPlanet(SN.Vector3 from, SN.Vector3 terrainStand, SN.Vector3 center, float radius, float capsuleH)
        {
            var up = SN.Vector3.Normalize(from - center);
            float half = MathF.Max(0f, capsuleH - radius);
            float maxStep = MathF.Max(0f, StepUpMax);
            float groundDelta = SN.Vector3.Dot(terrainStand - from, up);
            var target = terrainStand;
            if (groundDelta < 0f && CollisionWorld.CapsuleCast(from + up * half, from - up * half,
                    radius, -up, 2f * LandmarkFootClearance, out var support,
                    ignore: _capsule, skip: SkipNonLandmarks) && SN.Vector3.Dot(support.Normal, up) >= 0.65f)
            {
                // Walk across the floor before dropping back to the planet after the exit.
                target -= up * groundDelta;
            }

            var pos = SweepAgainstWorld(from, target, center, radius, capsuleH, maxStep);
            float drop = SN.Vector3.Dot(pos - terrainStand, up);
            if (drop <= LandmarkFootClearance || (target == terrainStand && drop > maxStep + LandmarkFootClearance))
                return pos;

            if (CollisionWorld.CapsuleCast(pos + up * half, pos - up * half, radius, -up, drop,
                    out var floor, ignore: _capsule, skip: SkipNonLandmarks))
                drop = MathF.Max(0f, floor.Distance - LandmarkFootClearance);
            return pos - up * drop;
        }

        /// <summary>
        /// Planet motion writes the transform and returns before the rigidbody collider pass.
        /// Sweep the body with the same capsule cast the rest of the world uses.
        /// </summary>
        SN.Vector3 SweepAgainstWorld(SN.Vector3 from, SN.Vector3 to, SN.Vector3 center, float radius, float capsuleH,
            float maxStep = 0f)
        {
            var remain = to - from;
            float len = remain.Length();
            if (len < 1e-5f)
                return to;

            float bodyR = MathF.Max(0.05f, radius);
            float half = MathF.Max(0f, capsuleH - bodyR);
            const float skin = 0.08f;
            var pos = from;
            var up = to - center;
            up = up.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(up) : SN.Vector3.UnitY;

            for (int iter = 0; iter < 4; iter++)
            {
                float step = remain.Length();
                if (step < 1e-5f)
                    break;
                var dir = remain / step;
                var a = pos + up * half;
                var b = pos - up * half;
                // Landmark casts respect the real capsule and all faces, including door lintels.
                if (!CollisionWorld.CapsuleCast(a, b, bodyR, dir, step + skin, out var hit,
                        ignore: _capsule,
                        slopeUp: up,
                        walkableSlopeDot: 0.82f))
                {
                    pos += remain;
                    break;
                }

                bool building = hit.Collider != null && LandmarkSolid.IsOn(hit.Collider.gameObject);
                float clearance = building ? LandmarkFootClearance : skin;
                float advance = Math.Clamp(hit.Distance - clearance, 0f, step);
                if (building && maxStep > LandmarkFootClearance
                    && TryStepOntoLandmark(pos, remain, up, bodyR, half, capsuleH, maxStep, hit.Distance, out var stepped))
                    return stepped;

                if (advance <= 0.001f && !building)
                {
                    // Already inside the hull. Shove out along the wall instead of freezing.
                    var push = hit.Normal - up * SN.Vector3.Dot(hit.Normal, up);
                    if (push.LengthSquared() < 1e-8f)
                        push = -dir;
                    else
                        push = SN.Vector3.Normalize(push);
                    pos += push * (skin + 0.06f);
                    RefreshRadialUp(pos, center, ref up);
                    remain = to - pos;
                    continue;
                }

                pos += dir * advance;
                RefreshRadialUp(pos, center, ref up);

                var left = remain - dir * advance;
                var n = hit.Normal - up * SN.Vector3.Dot(hit.Normal, up);
                if (n.LengthSquared() < 1e-8f)
                    break;
                n = SN.Vector3.Normalize(n);
                float into = SN.Vector3.Dot(left, n);
                if (into < 0f)
                    left -= n * into;
                remain = left;
            }

            return pos;
        }

        bool TryStepOntoLandmark(SN.Vector3 pos, SN.Vector3 move, SN.Vector3 up, float radius, float half,
            float capsuleH, float maxStep, float hitDistance, out SN.Vector3 stepped)
        {
            stepped = pos;
            var horizontal = move - up * SN.Vector3.Dot(move, up);
            float travel = horizontal.Length();
            if (travel < 1e-5f) return false;
            var dir = horizontal / travel;

            // Look just beyond the capsule's leading edge, where the sill is, even
            // when the player's centre cannot reach it during this physics tick.
            var probe = pos + dir * (MathF.Min(hitDistance, travel) + radius + LandmarkFootClearance)
                + up * (maxStep - capsuleH + LandmarkFootClearance);
            var hits = CollisionWorld.RaycastAll(probe, -up, maxStep + LandmarkFootClearance,
                queryTriggers: QueryTriggerInteraction.Ignore);
            float rise = float.PositiveInfinity;
            foreach (var hit in hits)
            {
                if (!LandmarkSolid.IsOn(hit.Collider.gameObject) || SN.Vector3.Dot(hit.Normal, up) < 0.65f)
                    continue;
                rise = MathF.Min(rise, maxStep + 2f * LandmarkFootClearance - hit.Distance);
            }
            if (!float.IsFinite(rise)) return false;

            if (CollisionWorld.CapsuleCast(pos + up * half, pos - up * half, radius, up, rise,
                    out _, ignore: _capsule))
                return false;
            var raised = pos + up * rise;
            if (CollisionWorld.CapsuleCast(raised + up * half, raised - up * half, radius, dir, travel,
                    out _, ignore: _capsule))
                return false;
            stepped = raised + horizontal;
            return true;
        }

        float SampleCollisionRadiusCached(PlanetTerrain planet, SN.Vector3 dir)
        {
            float now = MathF.Max(Time.time, Time.fixedTime);
            if (now - _collisionCacheTime < 1f / 60f && SN.Vector3.Dot(_collisionCacheDir, dir) > 0.9995f)
                return _collisionCacheR;
            _collisionCacheTime = now;
            _collisionCacheDir = dir;
            _collisionCacheR = planet.SampleStandWorldRadius(dir);
            return _collisionCacheR;
        }

        void WriteCollisionRadiusCache(SN.Vector3 dir, float radius)
        {
            _collisionCacheTime = MathF.Max(Time.time, Time.fixedTime);
            _collisionCacheDir = dir;
            _collisionCacheR = radius;
        }

        void MarkSteepSurface(float seconds = 0.75f)
        {
            _steepSurfaceUntil = MathF.Max(Time.time, Time.fixedTime) + MathF.Max(0.2f, seconds);
        }

        bool NeedsSteepEyeClearance()
            => MathF.Max(Time.time, Time.fixedTime) <= _steepSurfaceUntil;

        /// <summary>
        /// Signed height above the live stand radius at this world point.
        /// Negative = buried inside a taller heightfield column (dig wall / hillside).
        /// </summary>
        static float HeightfieldGap(PlanetTerrain planet, SN.Vector3 center, SN.Vector3 worldPt)
        {
            var to = worldPt - center;
            float r = to.Length();
            if (r < 1e-5f)
                return 0f;
            return r - planet.SampleStandWorldRadius(to / r);
        }

        /// <summary>
        /// True when this column (or a neighbor) sits in a height dig — undug crust
        /// rises above the live stand.
        /// </summary>
        static bool DetectDigDepression(
            PlanetTerrain planet,
            SN.Vector3 up,
            float standR,
            float capsuleRadius)
        {
            // Shell radius sits below the cubemap in valleys. That is the hill,
            // not a dug floor — treating it as a pit ran the wall shove every step.
            const float dug = 0.75f;
            float undug = planet.SampleUndugStandWorldRadius(up);
            float edited = planet.SampleEditedCubemapWorldRadius(up);
            if (undug - edited > dug)
                return true;

            var seed = MathF.Abs(up.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
            var t0 = SN.Vector3.Normalize(SN.Vector3.Cross(seed, up));
            var t1 = SN.Vector3.Cross(up, t0);
            float ang = MathF.Max(capsuleRadius, 0.55f) * 1.6f / MathF.Max(standR, 1f);
            for (int i = 0; i < 4; i++)
            {
                float a = i * (MathF.PI * 0.5f);
                var tangent = t0 * MathF.Cos(a) + t1 * MathF.Sin(a);
                var dir = SN.Vector3.Normalize(up + tangent * ang);
                float nUndug = planet.SampleUndugStandWorldRadius(dir);
                float nEdited = planet.SampleEditedCubemapWorldRadius(dir);
                if (nUndug - nEdited > dug)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Seat the capsule on the stand and clear dig walls / steep hills. While idle the
        /// previous solution is reused (one stand sample to detect terrain changes) instead
        /// of re-running the probe solve every fixed step. Skips the dense solve while the
        /// surface bake is pending, when every stand sample is a full live-noise evaluation.
        /// </summary>
        bool ResolveStandPose(
            PlanetTerrain planet,
            SN.Vector3 center,
            ref SN.Vector3 pos,
            ref SN.Vector3 up,
            float capsuleRadius,
            float capsuleH,
            bool idle,
            out float crustR)
        {
            if (!planet.HasBakedStandSurface)
            {
                _restValid = false;
                RefreshRadialUp(pos, center, ref up);
                crustR = planet.SampleStandWorldRadius(up);
                pos = center + up * (crustR + capsuleH);
                return false;
            }

            if (idle && _restValid && SN.Vector3.Dot(up, _restUp) > 0.999999f)
            {
                float liveR = planet.SampleStandWorldRadius(_restUp);
                if (MathF.Abs(liveR - _restCrustR) < 0.01f)
                {
                    pos = _restPos;
                    up = _restUp;
                    crustR = _restCrustR;
                    return _restSteep;
                }
            }

            bool steep = ResolveDigWallCapsule(planet, center, ref pos, ref up, capsuleRadius, capsuleH, out crustR);
            _restValid = true;
            _restPos = pos;
            _restUp = up;
            _restCrustR = crustR;
            _restSteep = steep;
            return steep;
        }

        /// <summary>
        /// Keep the capsule (waist → head) out of steep heightfield faces. Dig walls are
        /// neighbor columns, not volumetric solids — probe world points and shove until clear.
        /// </summary>
        static bool ResolveDigWallCapsule(
            PlanetTerrain planet,
            SN.Vector3 center,
            ref SN.Vector3 pos,
            ref SN.Vector3 up,
            float capsuleRadius,
            float capsuleH,
            out float cachedCrustR)
        {
            const int iters = 5;
            const int ring = 8;
            float skin = MathF.Max(0.1f, capsuleRadius * 0.4f);
            float maxStep = MathF.Max(0.35f, Rigidbody.PlanetWalkStepUp);
            bool steep = false;
            float rBody = MathF.Max(0.22f, capsuleRadius);
            bool inDepression = false;
            bool depressionChecked = false;

            for (int it = 0; it < iters; it++)
            {
                RefreshRadialUp(pos, center, ref up);
                float crustR = planet.SampleStandWorldRadius(up);
                pos = center + up * (crustR + capsuleH);

                if (!depressionChecked)
                {
                    inDepression = DetectDigDepression(planet, up, crustR, capsuleRadius);
                    depressionChecked = true;
                }
                var seed = MathF.Abs(up.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
                var t0 = SN.Vector3.Normalize(SN.Vector3.Cross(seed, up));
                var t1 = SN.Vector3.Cross(up, t0);

                // Smooth hills stay on the stand. Steep mountain faces still need the
                // capsule cleared, or the body sinks into the uphill slope.
                bool steepFace = false;
                if (!inDepression)
                {
                    float probeAng = MathF.Max(rBody, 1.1f) / MathF.Max(crustR, 1f);
                    float steepRise = MathF.Max(maxStep * 2.2f, rBody * 1.6f);
                    for (int si = 0; si < 4 && !steepFace; si++)
                    {
                        float a = si * (MathF.PI * 0.5f);
                        var tangent = t0 * MathF.Cos(a) + t1 * MathF.Sin(a);
                        var sampleDir = SN.Vector3.Normalize(up + tangent * probeAng);
                        if (planet.SampleStandWorldRadius(sampleDir) - crustR > steepRise)
                            steepFace = true;
                    }
                }
                if (!inDepression && !steepFace)
                    break;

                var push = SN.Vector3.Zero;
                float pushMag = 0f;

                // A smooth hill rises into the uphill neighbor. That is the ground,
                // not a dig wall — pushing it made the body hop instead of staying planted.
                // Only shove when a sample sticks up above the fitted slope.
                float ang = rBody / MathF.Max(crustR, 1f);
                float dist = ang * MathF.Max(crustR, 1f);
                Span<float> rises = stackalloc float[ring];
                float g0 = 0f, g1 = 0f;
                for (int i = 0; i < ring; i++)
                {
                    float a = i * (MathF.PI * 2f / ring);
                    float c = MathF.Cos(a), s = MathF.Sin(a);
                    var tangent = t0 * c + t1 * s;
                    var sampleDir = SN.Vector3.Normalize(up + tangent * ang);
                    float rise = planet.SampleStandWorldRadius(sampleDir) - crustR;
                    rises[i] = rise;
                    if (dist > 1e-4f)
                    {
                        g0 += (rise / dist) * c;
                        g1 += (rise / dist) * s;
                    }
                }
                float gradScale = ring * 0.5f;
                g0 /= gradScale;
                g1 /= gradScale;
                for (int i = 0; i < ring; i++)
                {
                    float a = i * (MathF.PI * 2f / ring);
                    float expected = (g0 * MathF.Cos(a) + g1 * MathF.Sin(a)) * dist;
                    float excess = rises[i] - expected;
                    if (excess <= maxStep)
                        continue;
                    float over = excess - maxStep;
                    var tangent = t0 * MathF.Cos(a) + t1 * MathF.Sin(a);
                    push -= tangent * over;
                    pushMag = MathF.Max(pushMag, over);
                }

                bool needVolume = inDepression || steepFace;

                if (needVolume)
                {
                    for (int hi = 0; hi < 3; hi++)
                    {
                        float height = hi == 0 ? 0f : (hi == 1 ? capsuleH * 0.55f : capsuleH * 1.05f);
                        var probeOrigin = pos + up * height;
                        for (int ri = 0; ri < 2; ri++)
                        {
                            float reach = rBody * (1f + ri * 0.9f);
                            for (int i = 0; i < ring; i++)
                            {
                                float a = i * (MathF.PI * 2f / ring);
                                var tangent = t0 * MathF.Cos(a) + t1 * MathF.Sin(a);
                                var samplePt = probeOrigin + tangent * reach;
                                float gap = HeightfieldGap(planet, center, samplePt);
                                if (gap >= skin)
                                    continue;
                                float penetrate = skin - gap;
                                push -= tangent * penetrate;
                                pushMag = MathF.Max(pushMag, penetrate);
                            }
                        }
                    }
                }

                if (pushMag < 1e-4f || push.LengthSquared() < 1e-8f)
                    break;

                steep = true;
                push = SN.Vector3.Normalize(push);
                float step = MathF.Min(pushMag, rBody);
                if (step < 0.02f)
                    break;
                pos += push * step;
            }

            RefreshRadialUp(pos, center, ref up);
            cachedCrustR = planet.SampleStandWorldRadius(up);
            pos = center + up * (cachedCrustR + capsuleH);
            if (!steep && inDepression)
                steep = true;
            return steep;
        }

        static void RefreshRadialUp(SN.Vector3 pos, SN.Vector3 center, ref SN.Vector3 up)
        {
            var radial = pos - center;
            if (radial.LengthSquared() > 1e-8f)
                up = SN.Vector3.Normalize(radial);
        }

        /// <summary>
        /// Sub-steps horizontal planet-shell motion so sprinting at a sheer cliff or rock wall
        /// blocks and slides along the wall face instead of leaping into the wall at the old
        /// altitude and falsely tripping cave/density mode.
        /// Hills and climbable mountain slopes (up to ~68 deg) pass straight through.
        /// </summary>
        internal static bool StepSurfaceHorizontal(
            SN.Vector3 center,
            ref SN.Vector3 pos,
            ref SN.Vector3 up,
            SN.Vector3 wishDir,
            float moveDist,
            float radius,
            float capsuleH,
            float stepUp,
            bool airborne,
            Func<SN.Vector3, float> sampleStandRadius,
            Func<SN.Vector3, SN.Vector3, bool>? stepEntersTunnel,
            out bool enteredTunnel,
            out float finalStandR)
        {
            enteredTunnel = false;
            RefreshRadialUp(pos, center, ref up);
            float curStandR = sampleStandRadius(up);
            float curDist = (pos - center).Length();
            if (moveDist <= 1e-5f || wishDir.LengthSquared() <= 1e-8f)
            {
                finalStandR = curStandR;
                return false;
            }

            float bodyR = MathF.Max(0.22f, radius);
            float maxSub = MathF.Max(0.25f, bodyR * 0.65f);
            int steps = Math.Clamp((int)MathF.Ceiling(moveDist / maxSub), 1, 16);
            float subLen = moveDist / steps;
            // tan(68 deg) ≈ 2.475 — steep mountains stay climbable; sheer walls/cliffs block.
            const float maxClimbSlope = 2.45f;
            float wallStepUp = MathF.Max(0.35f, stepUp);
            bool hitAnyWall = false;
            var moveDir = wishDir;

            bool TryAdvance(SN.Vector3 curPos, SN.Vector3 curUp, SN.Vector3 dir, float dist, out SN.Vector3 nextUp, out float nextR)
            {
                var stepped = curPos + dir * dist;
                var toNext = stepped - center;
                nextUp = toNext.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(toNext) : curUp;
                nextR = sampleStandRadius(nextUp);

                float leadAng = bodyR / MathF.Max(curStandR, 1f);
                var leadDir = SN.Vector3.Normalize(nextUp + dir * leadAng);
                float leadR = sampleStandRadius(leadDir);

                if (airborne)
                {
                    float feetR = curDist - capsuleH;
                    float stepOver = nextR - feetR;
                    float leadOver = leadR - feetR;
                    bool blocked = (stepOver > wallStepUp && stepOver > dist * maxClimbSlope)
                        || (leadOver > wallStepUp + 0.35f && leadOver > (dist + bodyR) * maxClimbSlope);
                    return !blocked;
                }
                else
                {
                    float stepRise = nextR - curStandR;
                    float leadRise = leadR - curStandR;
                    float stepAllow = MathF.Max(wallStepUp, dist * maxClimbSlope);
                    float leadAllow = MathF.Max(wallStepUp + 0.35f, (dist + bodyR) * maxClimbSlope);
                    bool blocked = (stepRise > stepAllow && stepRise > wallStepUp)
                        || (leadRise > leadAllow && leadRise > capsuleH * 0.95f);
                    return !blocked;
                }
            }

            for (int s = 0; s < steps; s++)
            {
                moveDir -= up * SN.Vector3.Dot(moveDir, up);
                if (moveDir.LengthSquared() <= 1e-8f)
                    break;
                moveDir = SN.Vector3.Normalize(moveDir);

                var candidate = pos + moveDir * subLen;
                if (!airborne && stepEntersTunnel != null && stepEntersTunnel(pos, candidate))
                {
                    pos = candidate;
                    RefreshRadialUp(pos, center, ref up);
                    enteredTunnel = true;
                    finalStandR = sampleStandRadius(up);
                    return hitAnyWall;
                }

                if (TryAdvance(pos, up, moveDir, subLen, out var nextUp, out float nextR))
                {
                    up = nextUp;
                    curStandR = nextR;
                    if (airborne)
                    {
                        pos = center + up * curDist;
                    }
                    else
                    {
                        curDist = curStandR + capsuleH;
                        pos = center + up * curDist;
                    }
                    continue;
                }

                hitAnyWall = true;

                // Estimate outward wall normal from local stand gradient and slide along it.
                var seed = MathF.Abs(up.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
                var t0 = SN.Vector3.Normalize(SN.Vector3.Cross(seed, up));
                var t1 = SN.Vector3.Cross(up, t0);
                float probeAng = MathF.Max(bodyR, 0.55f) / MathF.Max(curStandR, 1f);
                float rPos0 = sampleStandRadius(SN.Vector3.Normalize(up + t0 * probeAng));
                float rNeg0 = sampleStandRadius(SN.Vector3.Normalize(up - t0 * probeAng));
                float rPos1 = sampleStandRadius(SN.Vector3.Normalize(up + t1 * probeAng));
                float rNeg1 = sampleStandRadius(SN.Vector3.Normalize(up - t1 * probeAng));
                var grad = t0 * (rPos0 - rNeg0) + t1 * (rPos1 - rNeg1);
                if (grad.LengthSquared() > 1e-8f)
                {
                    var wallOut = -SN.Vector3.Normalize(grad);
                    float into = SN.Vector3.Dot(moveDir, wallOut);
                    if (into < 0f)
                    {
                        var slide = moveDir - wallOut * into;
                        float slideFrac = slide.Length();
                        if (slideFrac > 0.08f)
                        {
                            var slideDir = slide / slideFrac;
                            if (TryAdvance(pos, up, slideDir, subLen * slideFrac, out nextUp, out nextR))
                            {
                                up = nextUp;
                                curStandR = nextR;
                                if (airborne)
                                    pos = center + up * curDist;
                                else
                                {
                                    curDist = curStandR + capsuleH;
                                    pos = center + up * curDist;
                                }
                                continue;
                            }
                        }
                    }
                }
                break;
            }

            finalStandR = curStandR;
            return hitAnyWall;
        }

        public override void FixedUpdate()
        {
            _rb ??= GetComponent<Rigidbody>();
            if (_rb == null) return;

            float dt = Time.fixedDeltaTime;
            if (dt <= 0f) dt = 0.02f;
            if (dt > 0.25f) dt = 0.25f;

            var pos = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
            var planet = BindPlanet(pos);
            if (planet != null)
            {
                var radial = pos - _planetCenter;
                var planetUp = radial.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(radial) : SN.Vector3.UnitY;

                if (TryQueryPlanetWater(planet, pos, _planetCenter,
                        out var waterUp, out float bodyDist, out float waterSurfaceR, out float crustR, out var waterSample))
                {
                    bool wantsDive = _diveHeld && !_jumpHeld;
                    bool wasInWater = _planetInWater;
                    float capsuleHalfH = _capsule != null
                        ? MathF.Max(MathF.Max(0.05f, _capsule.Radius), _capsule.Height * 0.5f)
                        : 1f;
                    bool inWater = ShouldPlanetSwim(wasInWater, waterSurfaceR, crustR, bodyDist, capsuleHalfH);

                    if (inWater)
                    {
                        if (!wasInWater)
                        {
                            _swimRadialVel = 0f;
                            _swimPlanarVel = SN.Vector3.Zero;
                            _verticalVel = 0f;
                            _airborne = false;
                            _jumpBuf = 0f;
                        }
                        _planetInWater = true;
                        _planetDiving = wantsDive;
                        ResetStandEase();
                        _cachedStandCrustR = crustR;
                        _cachedStandWaterR = waterSurfaceR;
                        SwimOnPlanet(dt, planet, _planetCenter, waterUp, bodyDist, waterSurfaceR, crustR, waterSample, _planetDiving);
                    }
                    else
                    {
                        ExitPlanetSwim(planetUp, dt);
                        WalkOnPlanetSurface(dt, planetUp, planet, _planetCenter);
                    }
                }
                else
                {
                    ExitPlanetSwim(planetUp, dt);
                    WalkOnPlanetSurface(dt, planetUp, planet, _planetCenter);
                }
                return;
            }

            bool grounded = _rb.IsGrounded;
            bool underwater = _rb.IsUnderwater && !grounded;

            if (underwater && !_airborne)
            {
                FixedUpdateSwimming(dt);
                return;
            }

            // ── Flat-world physics ──
            float r = Deg2Rad(_yawDeg);
            float c = MathF.Cos(r), s = MathF.Sin(r);
            var wishWorld = new SN.Vector3(
                _wishLocal.X * c + _wishLocal.Y * s,
                0f,
                -_wishLocal.X * s + _wishLocal.Y * c);

            float ext = MathF.Max(0f, ExternalSpeedMultiplier);
            float body = BodyScale();
            float stepDt = MathF.Min(dt, 0.05f);
            float speed = MoveForce * body * (_sprintHeld ? SprintMultiplier : 1f) * ext;
            float control = grounded ? 1f : AirControlFactor;
            var horizVel = new SN.Vector3(_rb.Velocity.X, 0, _rb.Velocity.Z);
            float currentSpeed = SN.Vector3.Dot(horizVel, wishWorld);
            float maxSpd = MaxSpeed * body * (_sprintHeld ? SprintMultiplier : 1f) * ext;

            if (wishWorld.LengthSquared() > 1e-6f)
            {
                float addSpeed = maxSpd - currentSpeed;
                if (addSpeed > 0f)
                {
                    float accel = MathF.Min(speed * control * stepDt, addSpeed);
                    _rb.AddForce(wishWorld * accel / MathF.Max(stepDt, 0.001f));
                }
            }

            float dragFactor = MathF.Max(0f, 1f - (grounded ? GroundDrag : AirDrag) * stepDt);
            var vel = _rb.Velocity;
            _rb.Velocity = new SN.Vector3(vel.X * dragFactor, vel.Y, vel.Z * dragFactor);

            if (_jumpBuf > 0f && grounded)
            {
                var vel2 = _rb.Velocity;
                _rb.Velocity = new SN.Vector3(vel2.X, MathF.Max(vel2.Y, 0f), vel2.Z);
                _rb.AddImpulse(SN.Vector3.UnitY * (JumpImpulse * body));
                _jumpBuf = 0f;
            }
            else
            {
                _jumpBuf = Math.Max(0f, _jumpBuf - dt);
            }
        }

        /// <summary>
        /// Swimming physics: 3D movement following camera direction.
        /// </summary>
        void FixedUpdateSwimming(float dt)
        {
            if (_rb == null) return;

            float yawRad = Deg2Rad(_yawDeg);
            float pitchRad = Deg2Rad(_pitchDeg);

            float cosPitch = MathF.Cos(pitchRad);
            float sinPitch = MathF.Sin(pitchRad);
            float cosYaw = MathF.Cos(yawRad);
            float sinYaw = MathF.Sin(yawRad);

            var forward = new SN.Vector3(
                sinYaw * cosPitch,
                -sinPitch,
                cosYaw * cosPitch);
            if (forward.LengthSquared() > 1e-6f)
                forward = SN.Vector3.Normalize(forward);

            var right = new SN.Vector3(cosYaw, 0f, -sinYaw);

            var wishDir = SN.Vector3.Zero;
            if (_wishLocal.LengthSquared() > 1e-6f)
            {
                wishDir = right * _wishLocal.X + forward * _wishLocal.Y;
                if (wishDir.LengthSquared() > 1e-6f)
                    wishDir = SN.Vector3.Normalize(wishDir);
            }

            bool jumpHeld = GEInput.GetAction("Jump");
            if (jumpHeld)
                wishDir += SN.Vector3.UnitY * SwimVerticalSpeed * 0.5f;

            float swimSpeed = SwimForce * (_sprintHeld ? SprintMultiplier : 1f) * MathF.Max(0f, ExternalSpeedMultiplier);
            float maxSwimSpd = SwimMaxSpeed * (_sprintHeld ? SprintMultiplier : 1f) * MathF.Max(0f, ExternalSpeedMultiplier);

            var vel = _rb.Velocity;
            if (wishDir.LengthSquared() > 1e-6f)
            {
                wishDir = SN.Vector3.Normalize(wishDir);
                float currentSpeed = SN.Vector3.Dot(vel, wishDir);
                float addSpeed = maxSwimSpd - currentSpeed;
                if (addSpeed > 0f)
                    vel += wishDir * MathF.Min(swimSpeed * dt, addSpeed);
            }

            float dragFactor = MathF.Max(0f, 1f - SwimDrag * dt);
            vel *= dragFactor;

            var pos = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
            pos += vel * dt;
            _rb.Velocity = vel;
            Transform.Position = new Vector3(pos.X, pos.Y, pos.Z);

            _jumpBuf = 0f;
        }

        /// <summary>
        ///  capsule is ~6.8m for the starter mesh. Authored MaxSpeed/JumpImpulse
        /// are 1.8m-human values, so scale them to the collider or jumps feel like hops.
        /// </summary>
        float BodyScale()
        {
            _capsule ??= GetComponent<CapsuleCollider>();
            float h = _capsule != null ? _capsule.Height : 1.8f;
            return Math.Clamp(h / 1.8f, 1f, 5f);
        }

        // ── Camera helpers ──

        void DriveCameraFirstPerson(SN.Vector3 localUp, PlanetTerrain? planet, bool onPlanet)
        {
            var pos = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
            var heading = onPlanet ? SurfaceForward(localUp) : PlanetSurfaceFrame.WorldYawForward(_yawDeg);
            BuildTangentBasis(localUp, heading, out var fwd, out var right);

            bool nested = _cam.gameObject?.Parent == gameObject;
            var authored = nested && PreserveCameraLocalPosition
                ? _camTr!.Position
                : FirstPersonOffset;
            var off = new SN.Vector3((float)authored.X, (float)authored.Y, (float)authored.Z);
            float pitchRad = Deg2Rad(_pitchDeg);
            float cp = MathF.Cos(pitchRad), sp = MathF.Sin(pitchRad);
            var lookFwd = fwd * cp + localUp * sp;
            if (lookFwd.LengthSquared() > 1e-8f)
                lookFwd = SN.Vector3.Normalize(lookFwd);
            var eye = pos + right * off.X + localUp * off.Y + fwd * off.Z;
            if (AvoidCameraGroundClip)
                eye = ResolveFirstPersonEye(eye, pos, localUp, fwd, lookFwd, planet, PreserveCameraLocalPosition);

            if (nested)
            {
                if (!PreserveCameraLocalPosition)
                {
                    var d = eye - pos;
                    _camTr!.Position = new Vector3(
                        SN.Vector3.Dot(d, right),
                        SN.Vector3.Dot(d, localUp),
                        SN.Vector3.Dot(d, fwd));
                }
                var cr = _camTr.Rotation;
                cr.X = _pitchDeg;
                cr.Y = 0;
                cr.Z = 0;
                _camTr.Rotation = cr;
            }
            else
            {
                _camTr!.Position = new Vector3(eye.X, eye.Y, eye.Z);
                var cr = _camTr.Rotation;
                cr.X = _pitchDeg;
                cr.Y = _yawDeg;
                cr.Z = 0;
                _camTr.Rotation = cr;
            }

            _cam.WorldUp = localUp;
            _cam.UseLookOverride = true;
            _cam.LookEye = eye;
            _cam.LookForward = lookFwd;
            _cam.LookUp = localUp;
        }

        void DriveCameraThirdPerson(float dt, SN.Vector3 localUp, bool onPlanet)
        {
            var heading = onPlanet ? SurfaceForward(localUp) : PlanetSurfaceFrame.WorldYawForward(_yawDeg);
            BuildTangentBasis(localUp, heading, out var fwd, out var right);

            var off = new SN.Vector3((float)ThirdPersonOffset.X, (float)ThirdPersonOffset.Y, (float)ThirdPersonOffset.Z);
            var desired = right * off.X + localUp * off.Y + (-fwd) * MathF.Abs(off.Z);

            var target = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
            var lookAt = target + localUp * (float)FirstPersonOffset.Y;
            var desiredPos = target + desired;
            if (IsPlanetSwimming && !_planetDiving && _cachedStandWaterR > 1f)
            {
                float bodyR = SN.Vector3.Dot(target - _planetCenter, localUp);
                if (bodyR > _cachedStandWaterR - 1.25f)
                    desiredPos = LiftEyeAboveWater(desiredPos, localUp, _planet);
            }
            if (AvoidCameraGroundClip)
                desiredPos = ResolveThirdPersonCameraObstruction(lookAt, desiredPos);

            if (!_tpCamWorldValid)
            {
                _tpCamWorld = desiredPos;
                _tpCamWorldValid = true;
            }
            else if (CameraFollowLerp <= 0f)
                _tpCamWorld = desiredPos;
            else
            {
                var t = 1f - (float)Math.Exp(-CameraFollowLerp * dt);
                _tpCamWorld += (desiredPos - _tpCamWorld) * t;
            }

            bool nested = _cam.gameObject?.Parent == gameObject;
            if (nested)
            {
                var d = _tpCamWorld - target;
                _camTr!.Position = new Vector3(
                    SN.Vector3.Dot(d, right),
                    SN.Vector3.Dot(d, localUp),
                    SN.Vector3.Dot(d, fwd));
            }
            else
                _camTr!.Position = new Vector3(_tpCamWorld.X, _tpCamWorld.Y, _tpCamWorld.Z);

            var dir = lookAt - _tpCamWorld;
            if (dir.LengthSquared() > 1e-6f)
                dir = SN.Vector3.Normalize(dir);
            else
                dir = fwd;

            _cam.WorldUp = localUp;
            _cam.UseLookOverride = true;
            _cam.LookEye = _tpCamWorld;
            _cam.LookForward = dir;
            _cam.LookUp = localUp;
        }

        // ── Helpers ──
        static float Deg2Rad(float d) => (float)(Math.PI / 180.0) * d;
        static float Normalize180(float a)
        {
            while (a > 180f) a -= 360f;
            while (a < -180f) a += 360f;
            return a;
        }
        static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);
        static SN.Vector3 SafeNormalize(SN.Vector3 v, SN.Vector3 fallback)
        {
            float lenSq = v.LengthSquared();
            if (lenSq <= 1e-10f) return fallback;
            return v / MathF.Sqrt(lenSq);
        }

        void UpdateSurfaceFrame(SN.Vector3 up, float yawDelta)
        {
            up = SafeNormalize(up, SN.Vector3.UnitY);
            if (!_surfaceFrameValid)
            {
                var hint = TransformUtil.ForwardFrom(Transform);
                if (!PlanetSurfaceFrame.TryProject(hint, up, out _surfaceForward)
                    && !PlanetSurfaceFrame.TryProject(_lastMoveForward, up, out _surfaceForward))
                    _surfaceForward = PlanetSurfaceFrame.Transport(PlanetSurfaceFrame.WorldYawForward(_yawDeg), up);
                _surfaceFrameValid = true;
            }
            else
            {
                _surfaceForward = PlanetSurfaceFrame.Transport(_surfaceForward, up);
            }

            if (MathF.Abs(yawDelta) > 1e-6f)
                _surfaceForward = PlanetSurfaceFrame.RotateYaw(_surfaceForward, up, yawDelta);

            _lastMoveForward = _surfaceForward;
        }

        SN.Vector3 SurfaceForward(SN.Vector3 up)
        {
            UpdateSurfaceFrame(up, 0f);
            return _surfaceForward;
        }

        void BuildTangentBasis(SN.Vector3 localUp, SN.Vector3 preferredForward, out SN.Vector3 forward, out SN.Vector3 right)
        {
            localUp = SafeNormalize(localUp, SN.Vector3.UnitY);
            forward = preferredForward - localUp * SN.Vector3.Dot(preferredForward, localUp);
            if (forward.LengthSquared() <= 1e-8f)
                forward = _lastMoveForward - localUp * SN.Vector3.Dot(_lastMoveForward, localUp);
            if (forward.LengthSquared() <= 1e-8f)
            {
                var seed = MathF.Abs(localUp.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
                forward = SN.Vector3.Cross(seed, localUp);
            }
            forward = SafeNormalize(forward, SN.Vector3.UnitZ);

            right = SN.Vector3.Cross(forward, localUp);
            if (right.LengthSquared() <= 1e-8f)
                right = SN.Vector3.Cross(MathF.Abs(localUp.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX, localUp);
            right = SafeNormalize(right, SN.Vector3.UnitX);

            forward = SafeNormalize(SN.Vector3.Cross(localUp, right), forward);
            _lastMoveForward = forward;
        }

        SN.Vector3 LiftEyeAboveWater(SN.Vector3 eye, SN.Vector3 up, PlanetTerrain planet)
        {
            _ = planet;
            up = SafeNormalize(up, SN.Vector3.UnitY);
            float waterR = _cachedStandWaterR;
            if (waterR < 1f)
                return eye;

            // Near-surface waves are ~0.08; keep the near plane above the mesh.
            float minEyeR = waterR + 0.35f;
            float radial = SN.Vector3.Dot(eye - _planetCenter, up);
            if (radial >= minEyeR)
                return eye;

            var tangent = eye - _planetCenter - up * radial;
            return _planetCenter + up * minEyeR + tangent;
        }

        /// <summary>
        /// Dig walls / crater rims are heightfield columns. Keep a near-plane sphere
        /// around the eye above the crust, shoving laterally until probes are clear.
        /// </summary>
        SN.Vector3 ResolveHeightfieldEyeClearance(
            PlanetTerrain planet,
            SN.Vector3 eye,
            SN.Vector3 lookFwd,
            float nearPad)
        {
            var center = _planetCenter;
            bool disturbed = false;
            float skin = MathF.Max(0.28f, nearPad);
            float eyeKeep = MathF.Max(skin, MathF.Max(0.55f, (float)FirstPersonOffset.Y * 0.35f));

            for (int iter = 0; iter < 12; iter++)
            {
                var toEye = eye - center;
                float eyeR = toEye.Length();
                if (eyeR < 1e-4f)
                    break;
                var up = toEye / eyeR;
                float stand = planet.SampleStandWorldRadius(up);
                float minR = stand + eyeKeep;
                if (eyeR < minR)
                {
                    eyeR = minR;
                    eye = center + up * eyeR;
                    disturbed = true;
                }

                var seed = MathF.Abs(up.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
                var t0 = SN.Vector3.Normalize(SN.Vector3.Cross(seed, up));
                var t1 = SN.Vector3.Cross(up, t0);

                var push = SN.Vector3.Zero;
                float pushMag = 0f;
                const int ring = 8;

                // Near-plane shell: center + ring at skin and 1.7*skin.
                for (int ri = 0; ri < 2; ri++)
                {
                    float reach = skin * (ri == 0 ? 1f : 1.7f);
                    for (int i = 0; i < ring; i++)
                    {
                        float a = i * (MathF.PI * 2f / ring);
                        var tangent = t0 * MathF.Cos(a) + t1 * MathF.Sin(a);
                        // Blend outward with a bit of look so forward walls register first.
                        var offset = tangent;
                        if (lookFwd.LengthSquared() > 1e-8f)
                        {
                            var lookTan = lookFwd - up * SN.Vector3.Dot(lookFwd, up);
                            if (lookTan.LengthSquared() > 1e-8f)
                                offset = SN.Vector3.Normalize(tangent * 0.75f + SN.Vector3.Normalize(lookTan) * 0.35f);
                        }
                        var samplePt = eye + offset * reach;
                        float gap = HeightfieldGap(planet, center, samplePt);
                        if (gap >= skin)
                            continue;
                        float penetrate = skin - gap;
                        push -= offset * penetrate;
                        pushMag = MathF.Max(pushMag, penetrate);
                    }
                }

                // Also test the eye itself.
                {
                    float gap = HeightfieldGap(planet, center, eye);
                    if (gap < eyeKeep)
                    {
                        float lift = eyeKeep - gap;
                        eye += up * lift;
                        pushMag = MathF.Max(pushMag, lift);
                        disturbed = true;
                    }
                }

                if (pushMag < 1e-4f || push.LengthSquared() < 1e-8f)
                    break;

                push = SN.Vector3.Normalize(push);
                eye += push * MathF.Min(MathF.Max(0.18f, pushMag * 0.65f), skin * 3.5f);
                disturbed = true;
            }

            // Look occlusion: march through the near frustum and pull back on hit.
            if (lookFwd.LengthSquared() > 1e-8f)
            {
                var look = SN.Vector3.Normalize(lookFwd);
                float step = MathF.Max(0.08f, skin * 0.28f);
                float maxLook = skin * 4.5f;
                for (float t = step; t <= maxLook; t += step)
                {
                    var probe = eye + look * t;
                    float gap = HeightfieldGap(planet, center, probe);
                    if (gap >= skin * 0.85f)
                        continue;

                    float pull = MathF.Min(t, (skin * 0.85f - gap) + step);
                    eye -= look * pull;
                    var toEye = eye - center;
                    float eyeR = toEye.Length();
                    if (eyeR > 1e-4f)
                    {
                        var up = toEye / eyeR;
                        float stand = planet.SampleStandWorldRadius(up);
                        if (eyeR < stand + eyeKeep)
                            eye = center + up * (stand + eyeKeep);
                    }
                    disturbed = true;
                    break;
                }
            }

            if (disturbed && _cam != null)
                _cam.InvalidateTemporalHistory = true;
            return eye;
        }

        /// <summary>
        /// Camera only. Body stay on the heightfield stand. The visible transvoxel
        /// crust sits above that field on slopes, so the authored eye lands in dirt
        /// and the near plane punches through — which also wrecks water / TAA.
        /// </summary>
        SN.Vector3 ResolveFirstPersonEye(
            SN.Vector3 eye,
            SN.Vector3 bodyPos,
            SN.Vector3 up,
            SN.Vector3 fwd,
            SN.Vector3 lookFwd,
            PlanetTerrain? planet,
            bool preserveAuthoredHeight = false)
        {
            if (planet == null)
                return eye;

            // Surface swim: never snap to the crust stand. That stand is the
            // seabed / slope, so the eye lands under the water table.
            if (IsPlanetSwimming)
            {
                if (!_planetDiving)
                {
                    float bodyR = SN.Vector3.Dot(bodyPos - _planetCenter, up);
                    if (_cachedStandWaterR > 1f && bodyR > _cachedStandWaterR - 1.25f)
                        eye = LiftEyeAboveWater(eye, up, planet);
                }
                return eye;
            }

            // Surface mode: seat on the heightfield stand, then clear dig walls with
            // stand-radius samples. Density penetration is radial-only so it cannot
            // push the eye out of a taller neighboring dig-rim column.
            if (_surfaceMode)
            {
                float crustR = _cachedStandCrustR > 1f
                    ? _cachedStandCrustR
                    : SampleCollisionRadiusCached(planet, up);
                float eyeHeight = MathF.Max(0.5f, (float)FirstPersonOffset.Y);
                float standEyeR = crustR + eyeHeight;
                float radial = SN.Vector3.Dot(eye - _planetCenter, up);
                if (radial < standEyeR)
                    eye = _planetCenter + up * standEyeR;
                else if (!preserveAuthoredHeight && radial > standEyeR + 0.35f && !_airborne)
                    eye = _planetCenter + up * standEyeR + (eye - _planetCenter - up * radial);

                // Bake pending: each heightfield sample is a full live-noise evaluation, so
                // the probe shell would cost tens of ms per frame. Radial seat only until then.
                if (!planet.HasBakedStandSurface)
                    return eye;

                float nearPad = MathF.Max(0.45f, (_cam?.Near ?? 0.1f) + MathF.Max(0.25f, CameraCollisionPadding));
                eye = ResolveHeightfieldEyeClearance(planet, eye, lookFwd, nearPad);
                return eye;
            }

            const float clearance = 0.16f;
            const float maxLift = 1.6f;
            float lifted = 0f;
            bool disturbed = false;

            if (_rb != null && _rb.IsGrounded)
            {
                var gn = SafeNormalize(_rb.GroundNormal, up);
                float steep = Math.Clamp((0.92f - SN.Vector3.Dot(gn, up)) / 0.92f, 0f, 1f);
                if (steep > 0f)
                {
                    float extra = steep * 0.45f;
                    eye += up * extra;
                    lifted += extra;
                }
            }

            float probe = _cam != null
                ? MathF.Max(0.22f, _cam.Near + MathF.Max(0.12f, CameraCollisionPadding))
                : 0.28f;
            var probePt = eye + lookFwd * probe;
            if (!planet.TrySampleWorldDensity(eye, out float dEye) || dEye >= clearance)
            {
                if (!planet.TrySampleWorldDensity(probePt, out float dAir) || dAir >= clearance)
                    return eye;
            }

            var e = eye;
            if (planet.ResolveDensityPenetration(ref e, clearance, 4))
            {
                eye = e;
                disturbed = true;
            }

            if (planet.TrySampleWorldDensity(eye, out dEye) && dEye < clearance)
            {
                for (int i = 0; i < 10 && lifted < maxLift; i++)
                {
                    eye += up * 0.12f;
                    lifted += 0.12f;
                    disturbed = true;
                    if (!planet.TrySampleWorldDensity(eye, out dEye) || dEye >= clearance)
                        break;
                }
            }

            probePt = eye + lookFwd * probe;
            if (planet.TrySampleWorldDensity(probePt, out float dProbe) && dProbe < clearance)
            {
                for (int i = 0; i < 10 && lifted < maxLift; i++)
                {
                    eye += up * 0.1f;
                    lifted += 0.1f;
                    disturbed = true;
                    probePt = eye + lookFwd * probe;
                    if (!planet.TrySampleWorldDensity(probePt, out dProbe) || dProbe >= clearance)
                        break;
                }

                if (dProbe < clearance)
                {
                    eye -= fwd * 0.22f;
                    disturbed = true;
                    planet.ResolveDensityPenetration(ref eye, clearance, 4);
                }
            }

            if (disturbed && _cam != null)
                _cam.InvalidateTemporalHistory = true;

            return eye;
        }

        SN.Vector3 ResolveThirdPersonCameraObstruction(SN.Vector3 anchor, SN.Vector3 desiredPos)
        {
            var toCam = desiredPos - anchor;
            float dist = toCam.Length();
            if (dist <= 1e-4f) return desiredPos;

            var dir = toCam / dist;
            float startOffset = MathF.Max(0f, CameraCollisionStartOffset);
            var rayOrigin = anchor + dir * startOffset;
            float maxDist = MathF.Max(0f, dist - startOffset);
            if (maxDist <= 1e-4f) return desiredPos;

            var hits = GEPhysics.RaycastAll(rayOrigin, dir, maxDist);
            float nearest = float.PositiveInfinity;
            for (int i = 0; i < hits.Count; i++)
            {
                var c = hits[i].Collider;
                var hitGo = c?.gameObject;
                if (hitGo == null) continue;
                if (IsSelfOrDescendant(hitGo)) continue;
                if (hits[i].Distance < nearest) nearest = hits[i].Distance;
            }

            if (float.IsPositiveInfinity(nearest)) return desiredPos;

            float pad = MathF.Max(0.02f, CameraCollisionPadding);
            float safeDist = MathF.Max(0.05f, nearest - pad);
            return rayOrigin + dir * safeDist;
        }

        bool IsSelfOrDescendant(GameObject go)
        {
            if (gameObject == null) return false;
            for (GameObject? cur = go; cur != null; cur = cur.Parent)
            {
                if (ReferenceEquals(cur, gameObject))
                    return true;
            }
            return false;
        }
    }
}
