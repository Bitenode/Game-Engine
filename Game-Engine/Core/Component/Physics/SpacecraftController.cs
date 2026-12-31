#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Input;
using Game_Engine.Core.Planet;
using GEInput = Game_Engine.Core.Input.Input;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>Current flight envelope regime for <see cref="SpacecraftController"/>.</summary>
public enum FlightRegime
{
    Landed,
    Atmospheric,
    OrbitalSpace
}

/// <summary>Normalized pilot control inputs passed to <see cref="SpacecraftController.StepFlight"/>.</summary>
public struct FlightInput
{
    /// <summary>Main forward/reverse throttle in [-1, 1].</summary>
    public float Thrust;
    /// <summary>Lateral left/right thruster in [-1, 1].</summary>
    public float Strafe;
    /// <summary>Vertical up/down thruster in [-1, 1].</summary>
    public float Vertical;
    /// <summary>Pitch command in [-1, 1].</summary>
    public float Pitch;
    /// <summary>Yaw command in [-1, 1].</summary>
    public float Yaw;
    /// <summary>Roll command in [-1, 1].</summary>
    public float Roll;
    /// <summary>Afterburner / boost modifier.</summary>
    public bool Boost;
    /// <summary>Active inertial braking.</summary>
    public bool Brake;
}

/// <summary>
/// Seamless spacecraft flight controller supporting surface takeoff, atmospheric flight,
/// zero-G interplanetary spaceflight, multi-planet inverse-square gravity capture/handoff,
/// atmospheric reentry drag, landing, and player boarding/disembarking.
/// </summary>
[ComponentCategory("Physics")]
public sealed class SpacecraftController : Behavior
{
    // ── Tuning parameters ──
    [Persist] public float MainThrust { get; set; } = 45f;
    [Persist] public float BoostMultiplier { get; set; } = 3.0f;
    [Persist] public float StrafeThrust { get; set; } = 22f;
    [Persist] public float PitchSpeed { get; set; } = 75f;
    [Persist] public float YawSpeed { get; set; } = 75f;
    [Persist] public float RollSpeed { get; set; } = 110f;
    [Persist] public float InertialDampening { get; set; } = 1.8f;
    [Persist] public float AtmosphereDragCoeff { get; set; } = 0.35f;
    [Persist] public float MaxSpaceSpeed { get; set; } = 650f;
    [Persist] public float MaxAtmosphereSpeed { get; set; } = 140f;
    [Persist] public float GravityCaptureMultiplier { get; set; } = 4.5f;
    [Persist] public float LandingGroundClearance { get; set; } = 2.0f;
    [Persist] public bool AutoAlignToHorizonInAtmosphere { get; set; } = true;

    // ── Boarding and camera ──
    /// <summary>Distance within which Interact (E / gamepad X) boards the ship.</summary>
    [Persist] public float BoardingRange { get; set; } = 10f;
    /// <summary>Take control of the first player as soon as one exists.</summary>
    [Persist] public bool BoardOnStart { get; set; } = false;
    /// <summary>Move the ship beside the player once they spawn (spawners may pick a different landing site).</summary>
    [Persist] public bool ParkNearPlayerOnStart { get; set; } = false;
    [Persist] public float MouseSensitivity { get; set; } = 0.5f;
    [Persist] public bool InvertPitch { get; set; } = false;
    [Persist] public float CameraDistance { get; set; } = 14f;
    [Persist] public float CameraHeight { get; set; } = 4f;
    /// <summary>Radius used for collision with scene colliders. 0 disables it.</summary>
    [Persist] public float HullRadius { get; set; } = 1.5f;
    /// <summary>Keep only the nearest planet's weather active while ships exist in a multi-planet scene.</summary>
    [Persist] public bool ManagePlanetWeather { get; set; } = true;

    /// <summary>The ship currently being flown, if any.</summary>
    public static SpacecraftController? Piloted { get; private set; }

    // ── Runtime flight state ──
    public SN.Vector3 Velocity { get; set; }
    public FlightRegime Regime { get; private set; } = FlightRegime.OrbitalSpace;
    public PlanetTerrain? DominantPlanet { get; private set; }
    public float CurrentAltitude { get; private set; } = float.PositiveInfinity;
    public float CurrentAtmosphereDensity { get; private set; }
    public bool DampenersEnabled { get; set; } = true;
    public bool IsPiloted => _pilot != null;
    public RigidbodyPlayer? Pilot => _pilot;

    RigidbodyPlayer? _pilot;
    FlightInput _frameInput;
    SN.Vector3 _cachedCameraWorldPos;
    bool _hasCachedCameraPos;
    SN.Vector3 _prevPos, _currPos;
    SN.Quaternion _prevRot = SN.Quaternion.Identity, _currRot = SN.Quaternion.Identity;
    bool _hasPose;
    float _poseAge;
    float _mousePitch, _mouseYaw;
    bool _settlePending = true;
    bool _startHandled;
    bool _promptShown;
    float _weatherTimer;
    Camera? _cam;
    bool _camWasOverride;
    SN.Vector3 _camSavedLocal;
    SN.Quaternion _camSavedRot;
    readonly List<Behavior> _suspended = new();
    readonly List<Collider> _shipColliders = new();
    static int s_lastToggleFrame = -1;
    static int s_weatherFrame = -1;
    static readonly List<PlanetWeatherController> s_pausedWeather = new();

    public override void OnDisable()
    {
        if (_pilot != null && !IsDestroyed) Disembark();
        base.OnDisable();
    }

    public override void OnDestroy()
    {
        if (_pilot != null)
            Disembark();
    }

    internal void ShiftCachedWorld(SN.Vector3 delta)
    {
        _cachedCameraWorldPos += delta;
        _prevPos += delta;
        _currPos += delta;
    }

    /// <summary>
    /// Computes normalized atmospheric density in [0, 1] at <paramref name="altitude"/> above
    /// <paramref name="planet"/>'s crust using its <see cref="PlanetAtmosphere"/> component
    /// (or a radius-scaled fallback scale height when no <see cref="PlanetAtmosphere"/> is attached).
    /// Returns 0 when an attached <see cref="PlanetAtmosphere"/> is explicitly disabled.
    /// </summary>
    public static float ComputeAtmosphereDensity(PlanetTerrain? planet, float altitude)
    {
        if (planet == null || !float.IsFinite(altitude))
            return 0f;

        float scale = planet.GetWorldRadiusScale();
        var atmo = planet.gameObject?.GetComponent<PlanetAtmosphere>();

        float atmoHeight;
        float falloff;
        if (atmo != null)
        {
            if (!atmo.Enabled)
                return 0f;
            atmoHeight = MathF.Max(1f, atmo.AtmosphereHeight * scale);
            falloff = MathF.Max(0.2f, atmo.DensityFalloff);
        }
        else
        {
            float baseRadius = MathF.Max(10f, (planet.Config?.Radius ?? planet.Radius) * scale);
            atmoHeight = MathF.Max(50f, baseRadius * 0.22f);
            falloff = 1.25f;
        }

        if (altitude <= 0f) return 1f;
        if (altitude >= atmoHeight) return 0f;

        float scaleHeight = atmoHeight / MathF.Max(1.5f, falloff * 3.0f);
        float expVal = MathF.Exp(-altitude / scaleHeight);
        float expTop = MathF.Exp(-atmoHeight / scaleHeight);
        float density = (expVal - expTop) / MathF.Max(1e-6f, 1f - expTop);
        return Math.Clamp(density, 0f, 1f);
    }

    /// <summary>
    /// Selects the planet exerting the strongest inverse-square gravitational pull at <paramref name="worldPos"/>
    /// within each planet's capture radius (<c>radius * gravityCaptureMultiplier</c>).
    /// </summary>
    public static (PlanetTerrain? Planet, SN.Vector3 GravityAccel, float Altitude, float AtmosphereDensity01)
        FindDominantPlanet(
            SN.Vector3 worldPos,
            IEnumerable<PlanetTerrain>? planets,
            float gravityCaptureMultiplier = 4.5f)
    {
        if (planets == null)
            return (null, SN.Vector3.Zero, float.PositiveInfinity, 0f);

        float captureMul = MathF.Max(1.05f, gravityCaptureMultiplier);

        PlanetTerrain? bestPlanet = null;
        float bestGMag = 0f;
        SN.Vector3 bestGravAccel = SN.Vector3.Zero;
        float bestAltitude = float.PositiveInfinity;
        float bestAtmoDensity = 0f;

        foreach (var planet in planets)
        {
            if (planet == null || !planet.Enabled || planet.gameObject == null)
                continue;

            var center = planet.GetWorldCenter();
            float scale = planet.GetWorldRadiusScale();
            float baseRadius = MathF.Max(1f, (planet.Config?.Radius ?? planet.Radius) * scale);
            float captureRadius = baseRadius * captureMul;

            var offset = worldPos - center;
            float dist = offset.Length();
            if (dist > captureRadius)
                continue;

            var radialDir = dist > 1e-5f ? offset / dist : SN.Vector3.UnitY;
            var localDir = PlanetSpace.WorldDirToLocal(radialDir, planet.GetWorldRotation());

            float g0 = planet.Config != null
                ? planet.Config.SampleSurfaceGravity(localDir)
                : 9.81f;

            float effDist = MathF.Max(baseRadius, dist);
            float ratio = baseRadius / effDist;
            float gMag = g0 * ratio * ratio;

            if (gMag <= bestGMag)
                continue;

            float surfaceR = SamplePlanetSurfaceWorldRadius(planet, localDir, scale, baseRadius);
            float altitude = dist - surfaceR;
            float atmoDensity = ComputeAtmosphereDensity(planet, MathF.Max(0f, altitude));

            bestPlanet = planet;
            bestGMag = gMag;
            bestGravAccel = -radialDir * gMag;
            bestAltitude = altitude;
            bestAtmoDensity = atmoDensity;
        }

        return (bestPlanet, bestGravAccel, bestAltitude, bestAtmoDensity);
    }

    static float SamplePlanetSurfaceWorldRadius(PlanetTerrain planet, SN.Vector3 localDir, float worldScale, float fallbackWorldRadius)
    {
        if (planet.Config != null)
        {
            // Same refined surface the walking player stands on (tracks LOD refinement on 10x planets).
            float stand = planet.SampleStandWorldRadius(localDir);
            if (!(stand > 1f) || !float.IsFinite(stand))
                stand = planet.SampleCollisionRadius(localDir);
            if (!(stand > 1f) || !float.IsFinite(stand))
                stand = planet.SampleLocalCrustRadius(localDir) * worldScale;
            if (stand > 1f && float.IsFinite(stand))
            {
                // Ships float on the sea instead of sinking to the seabed.
                if (planet.EnableWater && planet.Config.SeaLevel > 1f)
                    stand = MathF.Max(stand, planet.Config.SeaLevel * worldScale);
                return stand;
            }
        }
        return fallbackWorldRadius;
    }

    static RigidbodyPlayer? FindPlayerNear(SN.Vector3 pos, float range)
    {
        RigidbodyPlayer? best = null;
        float bestSq = range * range;
        var bodies = Rigidbody.All;
        for (int i = 0; i < bodies.Count; i++)
        {
            var player = bodies[i].GetComponent<RigidbodyPlayer>();
            if (player == null || !player.IsActiveAndEnabled) continue;
            float d = SN.Vector3.DistanceSquared(pos, player.Transform.WorldPosition);
            if (d <= bestSq) { bestSq = d; best = player; }
        }
        return best;
    }

    static bool InteractPressed()
        => GEInput.WorldInputEnabled && s_lastToggleFrame != Time.frameCount && GEInput.GetActionDown("Interact");

    public override void Update()
    {
        if (!SceneService.PlayMode)
            return;

        float dt = MathF.Max(0f, Time.deltaTime);
        _poseAge += dt;
        if (ManagePlanetWeather)
        {
            _weatherTimer -= dt;
            if (_weatherTimer <= 0f && s_weatherFrame != Time.frameCount)
            {
                _weatherTimer = 0.5f;
                s_weatherFrame = Time.frameCount;
                UpdateWeatherOwnership();
            }
        }

        if (!IsPiloted)
        {
            UpdateUnpiloted();
            return;
        }

        if (_pilot!.IsDestroyed || _pilot.gameObject == null)
        {
            _pilot = null;
            if (ReferenceEquals(Piloted, this)) Piloted = null;
            ReleaseCamera();
            RestoreShipColliders();
            return;
        }

        if (!GEInput.WorldInputEnabled)
        {
            _frameInput = default;
            _mousePitch = _mouseYaw = 0f;
            return;
        }

        if (GEInput.GetKeyDown(KeyCode.Z) || GEInput.GetGamepadButtonDown(GamepadButton.RightStick))
        {
            DampenersEnabled = !DampenersEnabled;
            LogInfo(DampenersEnabled ? "Inertial dampeners on." : "Inertial dampeners off.");
        }

        if (InteractPressed())
        {
            s_lastToggleFrame = Time.frameCount;
            Disembark();
            return;
        }

        bool up = GEInput.GetAction("Jump");
        bool down = GEInput.GetAction("Crouch") || GEInput.GetKey(KeyCode.C);
        // Positive roll banks left.
        bool rollLeft = GEInput.GetKey(KeyCode.Q) || GEInput.GetGamepadButton(GamepadButton.LeftShoulder);
        bool rollRight = GEInput.GetKey(KeyCode.R) || GEInput.GetGamepadButton(GamepadButton.RightShoulder);

        // Mouse Y grows downward; positive pitch lifts the nose. Accumulate so frames without a fixed step keep their input.
        float sens = MathF.Max(0f, MouseSensitivity);
        _mouseYaw = Math.Clamp(_mouseYaw - GEInput.GetAxis("Mouse X") * sens, -2f, 2f);
        _mousePitch = Math.Clamp(_mousePitch - GEInput.GetAxis("Mouse Y") * sens * (InvertPitch ? -1f : 1f), -2f, 2f);

        _frameInput = new FlightInput
        {
            Thrust = Math.Clamp(GEInput.GetAxis("Vertical"), -1f, 1f),
            Strafe = Math.Clamp(GEInput.GetAxis("Horizontal"), -1f, 1f),
            Vertical = (up ? 1f : 0f) - (down ? 1f : 0f),
            Roll = (rollLeft ? 1f : 0f) - (rollRight ? 1f : 0f),
            Boost = GEInput.GetAction("Sprint") || GEInput.GetGamepadButton(GamepadButton.RightTrigger),
            Brake = GEInput.GetKey(KeyCode.X) || GEInput.GetGamepadButton(GamepadButton.LeftTrigger)
        };
    }

    void UpdateUnpiloted()
    {
        if (Piloted != null) return;

        if (!_startHandled && (BoardOnStart || ParkNearPlayerOnStart))
        {
            if (FindPlayerNear(Transform.WorldPosition, 1e9f) is { } first)
            {
                _startHandled = true;
                if (ParkNearPlayerOnStart) ParkNear(first);
                if (BoardOnStart) { Board(first); return; }
            }
        }

        var nearby = FindPlayerNear(Transform.WorldPosition, BoardingRange);
        if (nearby != null)
        {
            if (!_promptShown)
            {
                _promptShown = true;
                LogInfo("Press E (gamepad X) to board.");
            }
            if (InteractPressed())
            {
                s_lastToggleFrame = Time.frameCount;
                Board(nearby);
            }
        }
        else if (_promptShown && FindPlayerNear(Transform.WorldPosition, BoardingRange * 1.5f) == null)
        {
            _promptShown = false;
        }
    }

    void ParkNear(RigidbodyPlayer player)
    {
        var pos = player.Transform.WorldPosition;
        var (planet, _, _, _) = FindDominantPlanet(pos, PlanetTerrain.ActivePlanets, GravityCaptureMultiplier);
        var up = planet != null ? PlanetSurfaceFrame.NormalizeOr(pos - planet.GetWorldCenter(), SN.Vector3.UnitY) : SN.Vector3.UnitY;
        var fwd = PlanetSurfaceFrame.Transport(player.Transform.Forward, up);
        var spot = pos + fwd * MathF.Max(5f, BoardingRange * 0.7f);
        if (planet != null)
        {
            var center = planet.GetWorldCenter();
            var dir = PlanetSurfaceFrame.NormalizeOr(spot - center, up);
            float scale = planet.GetWorldRadiusScale();
            float r = SamplePlanetSurfaceWorldRadius(planet, dir, scale, planet.Radius * scale);
            spot = center + dir * (r + MathF.Max(0.25f, LandingGroundClearance));
            up = dir;
            Regime = FlightRegime.Landed;
            DominantPlanet = planet;
            _settlePending = false;
        }
        Transform.WorldPosition = spot;
        ApplyWorldRotationQuaternion(TransformUtil.LookRotation(PlanetSurfaceFrame.Transport(fwd, up), up));
        Velocity = SN.Vector3.Zero;
        _hasPose = false;
    }

    /// <summary>Weather writes global fog, wind and precipitation, so only the nearest planet may drive it.</summary>
    internal static void UpdateWeatherOwnership()
    {
        var planets = PlanetTerrain.ActivePlanets;
        if (planets.Count < 2 && s_pausedWeather.Count == 0) return;
        SN.Vector3 observer;
        if (Piloted is { gameObject: not null } ship) observer = ship.Transform.WorldPosition;
        else if (FindPlayerNear(SN.Vector3.Zero, 1e9f) is { } player) observer = player.Transform.WorldPosition;
        else return;

        var owner = Rigidbody.FindNearestPlanet(observer, out _, out _);
        if (owner == null) return;
        for (int i = 0; i < planets.Count; i++)
        {
            var p = planets[i];
            if (ReferenceEquals(p, owner)) continue;
            var w = p?.GetComponent<PlanetWeatherController>();
            if (w == null || !w.EnableWeather) continue;
            w.EnableWeather = false;
            w.Update(); // restores baselines and clears precipitation
            s_pausedWeather.Add(w);
        }
        s_pausedWeather.RemoveAll(static w => w.IsDestroyed);
        var mine = owner.GetComponent<PlanetWeatherController>();
        if (mine != null && s_pausedWeather.Remove(mine))
            mine.EnableWeather = true;
    }

    public override void FixedUpdate()
    {
        if (!SceneService.PlayMode)
            return;

        if (!IsPiloted)
        {
            // Keep a landed/parked ship glued to the refined terrain surface as planet LOD chunks
            // stream in (on 10x planets, coarse LOD 1->6 refinement can shift the ground by 20-50 m).
            if (Regime == FlightRegime.Landed)
            {
                KeepLandedShipSeated();
                return;
            }
            if (_settlePending)
            {
                _settlePending = false;
                var (planet, _, alt, _) = FindDominantPlanet(Transform.WorldPosition, PlanetTerrain.ActivePlanets, GravityCaptureMultiplier);
                if (planet == null) { Velocity = SN.Vector3.Zero; return; }
                if (alt > 60f) return; // authored in orbit: leave it there
                _settling = true;
            }
            if (!_settling) return;
            if (DominantPlanet == null && Velocity.LengthSquared() < 0.01f && _hasPose) { _settling = false; Velocity = SN.Vector3.Zero; return; }
            StepFlight(Time.fixedDeltaTime, default, PlanetTerrain.ActivePlanets);
            _hasPose = true;
            _prevPos = _currPos = Transform.WorldPosition;
            _prevRot = _currRot = Transform.WorldRotation;
            return;
        }

        _prevPos = Transform.WorldPosition;
        _prevRot = Transform.WorldRotation;
        var input = _frameInput;
        input.Pitch = Math.Clamp(_mousePitch, -1f, 1f);
        input.Yaw = Math.Clamp(_mouseYaw, -1f, 1f);
        _mousePitch = (_mousePitch - input.Pitch) * 0.5f;
        _mouseYaw = (_mouseYaw - input.Yaw) * 0.5f;

        StepFlight(Time.fixedDeltaTime, input, PlanetTerrain.ActivePlanets);
        _currPos = Transform.WorldPosition;
        _currRot = Transform.WorldRotation;
        _hasPose = true;
        _poseAge = 0f;

        if (_pilot?.gameObject != null)
            _pilot.Transform.WorldPosition = _currPos;
    }

    bool _settling;
    float _reseatAccum;

    void KeepLandedShipSeated()
    {
        var planet = DominantPlanet;
        if (planet == null || !planet.IsActiveAndEnabled || planet.gameObject == null)
        {
            var (dom, _, _, _) = FindDominantPlanet(Transform.WorldPosition, PlanetTerrain.ActivePlanets, GravityCaptureMultiplier);
            planet = dom;
            DominantPlanet = dom;
        }
        if (planet == null || planet.Config == null || planet.Config.CameraIsFarFromPlanet)
            return;

        _reseatAccum += MathF.Max(0f, Time.fixedDeltaTime);
        if (_reseatAccum < 0.15f) return;
        _reseatAccum = 0f;

        var center = planet.GetWorldCenter();
        var pos = Transform.WorldPosition;
        var toShip = pos - center;
        float dist = toShip.Length();
        if (dist < 1f) return;

        var radialUp = toShip / dist;
        var localDir = PlanetSpace.WorldDirToLocal(radialUp, planet.GetWorldRotation());
        float scale = planet.GetWorldRadiusScale();
        float baseR = MathF.Max(1f, planet.Config.Radius * scale);
        float surfaceR = SamplePlanetSurfaceWorldRadius(planet, localDir, scale, baseR);
        float clearance = MathF.Max(0.25f, LandingGroundClearance);
        float targetR = surfaceR + clearance;

        if (MathF.Abs(dist - targetR) > 0.12f)
        {
            Transform.WorldPosition = center + radialUp * targetR;
            var curFwd = SN.Vector3.Transform(-SN.Vector3.UnitZ, Transform.WorldRotation);
            var tangentFwd = PlanetSurfaceFrame.Transport(curFwd, radialUp);
            ApplyWorldRotationQuaternion(TransformUtil.LookRotation(tangentFwd, radialUp));
            CurrentAltitude = clearance;
            _hasPose = false;
        }
    }

    public override void LateUpdate()
    {
        if (!SceneService.PlayMode || !IsPiloted || _cam == null) return;
        DriveCamera();
    }

    void DriveCamera()
    {
        if (_cam == null) return;
        var pos = Transform.WorldPosition;
        var rot = Transform.WorldRotation;
        if (_hasPose && Time.fixedDeltaTime > 0f)
        {
            float a = Math.Clamp(_poseAge / Time.fixedDeltaTime, 0f, 1f);
            pos = SN.Vector3.Lerp(_prevPos, _currPos, a);
            rot = SN.Quaternion.Slerp(_prevRot, _currRot, a);
        }
        var fwd = SN.Vector3.Transform(-SN.Vector3.UnitZ, rot);
        var up = SN.Vector3.Transform(SN.Vector3.UnitY, rot);
        var eye = pos - fwd * CameraDistance + up * CameraHeight;

        if (DominantPlanet is { gameObject: not null } planet && CurrentAltitude < CameraDistance + 20f)
        {
            var center = planet.GetWorldCenter();
            var radial = eye - center;
            float dist = radial.Length();
            var dir = PlanetSurfaceFrame.NormalizeOr(radial, up);
            float scale = planet.GetWorldRadiusScale();
            float minR = SamplePlanetSurfaceWorldRadius(planet, dir, scale, planet.Radius * scale) + 1f;
            if (dist < minR) eye = center + dir * minR;
        }

        _cachedCameraWorldPos = eye;
        _hasCachedCameraPos = true;
        var look = PlanetSurfaceFrame.NormalizeOr(pos + fwd * CameraDistance - eye, fwd);
        _cam.Transform.WorldPosition = eye;
        _cam.WorldUp = up;
        _cam.UseLookOverride = true;
        _cam.LookEye = eye;
        _cam.LookForward = look;
        _cam.LookUp = up;
    }

    void AcquireCamera(RigidbodyPlayer player)
    {
        _cam = GetComponentInChildren<Camera>() ?? player.PlayerCamera ?? CameraService.MainOrFirst();
        if (_cam == null) return;
        _camWasOverride = _cam.UseLookOverride;
        _camSavedLocal = _cam.Transform.LocalPosition;
        _camSavedRot = _cam.Transform.LocalRotation;
        ExtendFarClip(_cam, Transform.WorldPosition);
        DriveCamera();
        _cam.InvalidateTemporalHistory = true;
    }

    void ReleaseCamera()
    {
        if (_cam == null) return;
        _cam.UseLookOverride = _camWasOverride;
        _cam.Transform.LocalPosition = _camSavedLocal;
        _cam.Transform.SetRotationQuaternion(_camSavedRot);
        _cam.InvalidateTemporalHistory = true;
        _cam = null;
        _hasCachedCameraPos = false;
    }

    /// <summary>Player spawners size the far plane for one planet; widen it to cover the system.</summary>
    static void ExtendFarClip(Camera cam, SN.Vector3 from)
    {
        var planets = PlanetTerrain.ActivePlanets;
        if (planets.Count < 2) return;
        float far = cam.Far;
        for (int i = 0; i < planets.Count; i++)
        {
            var p = planets[i];
            if (p?.gameObject == null) continue;
            far = MathF.Max(far, SN.Vector3.Distance(from, p.GetWorldCenter()) + p.Radius * p.GetWorldRadiusScale() * 4f);
        }
        cam.Far = MathF.Min(far, MathF.Max(cam.Far, 200000f));
    }

    void Suspend(Behavior? b)
    {
        if (b == null || !b.Enabled) return;
        b.Enabled = false;
        _suspended.Add(b);
    }

    void RestoreShipColliders()
    {
        foreach (var c in _shipColliders) if (!c.IsDestroyed) c.Enabled = true;
        _shipColliders.Clear();
    }

    /// <summary>Stop the hull at scene colliders (buildings, landmarks, stations).</summary>
    SN.Vector3 SweepColliders(SN.Vector3 from, SN.Vector3 to)
    {
        var move = to - from;
        float len = move.Length();
        if (HullRadius <= 0f || len < 1e-5f || !SceneService.PlayMode) return to;
        var dir = move / len;
        if (!Game_Engine.Core.Physics.Physics.SphereCast(from, dir, HullRadius, out var hit, len)) return to;
        if (hit.Collider is PlanetCollider || hit.Distance <= 1e-4f) return to;
        var n = PlanetSurfaceFrame.NormalizeOr(hit.Normal, -dir);
        float into = SN.Vector3.Dot(Velocity, n);
        if (into < 0f) Velocity -= n * into;
        return from + dir * MathF.Max(0f, hit.Distance - 0.05f);
    }

    /// <summary>
    /// Advance spacecraft velocity, position, orientation, and flight regime by <paramref name="dt"/> seconds.
    /// Safe to invoke directly from deterministic unit tests outside Play mode.
    /// </summary>
    public void StepFlight(float dt, FlightInput input, IEnumerable<PlanetTerrain>? planets)
    {
        if (gameObject == null || dt <= 0f || !float.IsFinite(dt))
            return;

        dt = MathF.Min(dt, 0.1f);

        var pos = Transform.WorldPosition;
        var (planet, gravAccel, altitude, atmoDensity) = FindDominantPlanet(pos, planets, GravityCaptureMultiplier);
        DominantPlanet = planet;
        CurrentAltitude = altitude;
        CurrentAtmosphereDensity = atmoDensity;

        var q = PlanetSpace.SanitizeRotation(Transform.WorldRotation);

        // Handle landed state: stay anchored until pilot commands takeoff
        if (Regime == FlightRegime.Landed && planet != null)
        {
            var radialUp = PlanetSurfaceFrame.NormalizeOr(pos - planet.GetWorldCenter(), SN.Vector3.UnitY);
            bool wantsTakeoff = input.Vertical > 0.1f || input.Thrust > 0.25f;
            if (!wantsTakeoff)
            {
                Velocity = SN.Vector3.Zero;
                var localDir = PlanetSpace.WorldDirToLocal(radialUp, planet.GetWorldRotation());
                float scale = planet.GetWorldRadiusScale();
                float baseRadius = MathF.Max(1f, (planet.Config?.Radius ?? planet.Radius) * scale);
                float surfaceR = SamplePlanetSurfaceWorldRadius(planet, localDir, scale, baseRadius);
                float standR = surfaceR + MathF.Max(0.25f, LandingGroundClearance);
                Transform.WorldPosition = planet.GetWorldCenter() + radialUp * standR;
                CurrentAltitude = LandingGroundClearance;
                return;
            }

            // Lift off!
            Regime = atmoDensity > 0.01f ? FlightRegime.Atmospheric : FlightRegime.OrbitalSpace;
            Velocity += radialUp * MathF.Max(4f, StrafeThrust * 0.25f);
        }

        // 1. Pilot rotation (local pitch / yaw / roll)
        float pitchRad = TransformUtil.Deg2Rad(Math.Clamp(input.Pitch, -1f, 1f) * PitchSpeed * dt);
        float yawRad = TransformUtil.Deg2Rad(Math.Clamp(input.Yaw, -1f, 1f) * YawSpeed * dt);
        float rollRad = TransformUtil.Deg2Rad(Math.Clamp(input.Roll, -1f, 1f) * RollSpeed * dt);
        if (MathF.Abs(pitchRad) > 1e-7f || MathF.Abs(yawRad) > 1e-7f || MathF.Abs(rollRad) > 1e-7f)
        {
            var dq = SN.Quaternion.CreateFromYawPitchRoll(yawRad, pitchRad, rollRad);
            q = SN.Quaternion.Normalize(SN.Quaternion.Concatenate(dq, q));
        }

        // 2. Gentle horizon leveling while flying inside an atmosphere
        if (AutoAlignToHorizonInAtmosphere && planet != null && atmoDensity > 0.05f && MathF.Abs(input.Roll) < 0.05f)
        {
            var planetUp = PlanetSurfaceFrame.NormalizeOr(pos - planet.GetWorldCenter(), SN.Vector3.UnitY);
            var curFwd = SN.Vector3.Transform(-SN.Vector3.UnitZ, q);
            if (MathF.Abs(SN.Vector3.Dot(curFwd, planetUp)) < 0.98f)
            {
                var horizonQ = TransformUtil.LookRotation(curFwd, planetUp);
                float alignT = Math.Clamp(2.5f * atmoDensity * dt, 0f, 1f);
                q = SN.Quaternion.Normalize(SN.Quaternion.Slerp(q, horizonQ, alignT));
            }
        }

        // 3. Basis vectors from updated orientation (engine forward is -Z)
        var forward = SN.Vector3.Transform(-SN.Vector3.UnitZ, q);
        var right = SN.Vector3.Transform(SN.Vector3.UnitX, q);
        var up = SN.Vector3.Transform(SN.Vector3.UnitY, q);

        // 4. Thrust + gravity acceleration
        float boost = input.Boost ? MathF.Max(1f, BoostMultiplier) : 1f;
        float tCmd = Math.Clamp(input.Thrust, -1f, 1f);
        float sCmd = Math.Clamp(input.Strafe, -1f, 1f);
        float vCmd = Math.Clamp(input.Vertical, -1f, 1f);

        var thrustAccel = forward * (tCmd * MainThrust * boost)
                        + right * (sCmd * StrafeThrust)
                        + up * (vCmd * StrafeThrust);

        // Dampeners hold altitude, so a hovering ship does not sink.
        var gravity = DampenersEnabled && InertialDampening > 0f && IsPiloted ? SN.Vector3.Zero : gravAccel;
        Velocity += (thrustAccel + gravity) * dt;

        // 5. Atmospheric aerodynamic drag
        if (atmoDensity > 1e-4f && AtmosphereDragCoeff > 0f)
        {
            float dragFactor = MathF.Exp(-AtmosphereDragCoeff * atmoDensity * dt);
            Velocity *= dragFactor;
        }

        // 6. Active braking & inertial dampeners
        if (input.Brake)
        {
            float brakeRate = MathF.Max(4f, InertialDampening * 3f);
            Velocity *= MathF.Exp(-brakeRate * dt);
        }
        else if (DampenersEnabled && InertialDampening > 0f)
        {
            bool idleThrust = MathF.Abs(tCmd) < 0.05f && MathF.Abs(sCmd) < 0.05f && MathF.Abs(vCmd) < 0.05f;
            if (idleThrust)
            {
                Velocity *= MathF.Exp(-InertialDampening * dt);
            }
        }

        // 7. Regime-aware speed clamping (blends smoothly from space limit to atmospheric terminal limit)
        float maxSpace = MathF.Max(1f, MaxSpaceSpeed);
        float maxAtmo = MathF.Max(1f, MaxAtmosphereSpeed);
        float maxSpeed = maxSpace + (maxAtmo - maxSpace) * Math.Clamp(atmoDensity, 0f, 1f);
        float speedSq = Velocity.LengthSquared();
        if (speedSq > maxSpeed * maxSpeed)
        {
            Velocity = Velocity * (maxSpeed / MathF.Sqrt(speedSq));
        }

        // 8. Integrate position & check planet crust contact / landing
        var nextPos = SweepColliders(pos, pos + Velocity * dt);
        if (planet != null)
        {
            var center = planet.GetWorldCenter();
            var toShip = nextPos - center;
            float dist = toShip.Length();
            var radialUp = dist > 1e-5f ? toShip / dist : SN.Vector3.UnitY;
            var localDir = PlanetSpace.WorldDirToLocal(radialUp, planet.GetWorldRotation());
            float scale = planet.GetWorldRadiusScale();
            float baseRadius = MathF.Max(1f, (planet.Config?.Radius ?? planet.Radius) * scale);
            float surfaceR = SamplePlanetSurfaceWorldRadius(planet, localDir, scale, baseRadius);
            float clearance = MathF.Max(0.25f, LandingGroundClearance);
            float minR = surfaceR + clearance;

            CurrentAltitude = dist - surfaceR;
            CurrentAtmosphereDensity = ComputeAtmosphereDensity(planet, MathF.Max(0f, CurrentAltitude));

            if (dist <= minR)
            {
                nextPos = center + radialUp * minR;
                CurrentAltitude = clearance;

                float radialVel = SN.Vector3.Dot(Velocity, radialUp);
                if (radialVel < 0f)
                    Velocity -= radialUp * radialVel;

                bool gentleTouchdown = radialVel <= 2f && Velocity.Length() < 12f && vCmd <= 0.1f && tCmd <= 0.25f;
                if (gentleTouchdown)
                {
                    Velocity = SN.Vector3.Zero;
                    Regime = FlightRegime.Landed;
                    var tangentFwd = PlanetSurfaceFrame.Transport(forward, radialUp);
                    q = TransformUtil.LookRotation(tangentFwd, radialUp);
                }
                else
                {
                    Regime = CurrentAtmosphereDensity > 0.01f ? FlightRegime.Atmospheric : FlightRegime.OrbitalSpace;
                }
            }
            else
            {
                Regime = CurrentAtmosphereDensity > 0.01f ? FlightRegime.Atmospheric : FlightRegime.OrbitalSpace;
            }
        }
        else
        {
            Regime = FlightRegime.OrbitalSpace;
        }

        Transform.WorldPosition = nextPos;
        ApplyWorldRotationQuaternion(q);
    }

    void ApplyWorldRotationQuaternion(SN.Quaternion worldQ)
    {
        var q = PlanetSpace.SanitizeRotation(worldQ);
        var parent = gameObject?.Parent;
        if (parent != null)
            q = SN.Quaternion.Normalize(SN.Quaternion.Concatenate(q, SN.Quaternion.Inverse(parent.Transform.WorldRotation)));
        Transform.SetRotationQuaternion(q);
    }

    /// <summary>Board this spacecraft with <paramref name="player"/>, transferring control from foot locomotion to flight.</summary>
    public bool Board(RigidbodyPlayer player)
    {
        if (player == null || player.gameObject == null || _pilot != null || gameObject == null)
            return false;
        if (Piloted != null && !Piloted.IsDestroyed && Piloted.IsPiloted)
            return false;

        _pilot = player;
        Piloted = this;
        _frameInput = default;
        _mousePitch = _mouseYaw = 0f;
        _hasPose = false;
        _settling = false;
        _settlePending = false;
        _promptShown = false;

        _suspended.Clear();
        player.Enabled = false;
        if (player.GetComponent<Rigidbody>() is { } rb)
        {
            rb.Velocity = SN.Vector3.Zero;
            Suspend(rb);
        }
        Suspend(player.GetComponent<CapsuleCollider>());
        Suspend(player.GetComponent<PlanetTool>());
        Suspend(player.GetComponent<StructureBuilderBehavior>());
        foreach (var mr in player.gameObject.GetComponentsInChildren<MeshRenderer>())
            Suspend(mr);
        // The hull sweep must not hit the ship's own colliders.
        foreach (var c in gameObject.GetComponentsInChildren<Collider>())
        {
            if (!c.Enabled) continue;
            c.Enabled = false;
            _shipColliders.Add(c);
        }

        player.Transform.WorldPosition = Transform.WorldPosition;
        DominantPlanet = FindDominantPlanet(Transform.WorldPosition, PlanetTerrain.ActivePlanets, GravityCaptureMultiplier).Planet;
        if (SceneService.PlayMode)
        {
            AcquireCamera(player);
            LogInfo("Boarded. W/S thrust, A/D strafe, Space up, Ctrl/C down, mouse steer, Q/R roll, Shift boost, X brake, Z dampeners, E exit.");
        }
        return true;
    }

    /// <summary>
    /// Exit the spacecraft, placing the pilot safely beside the hull and aligning their
    /// upright frame to <see cref="PlanetSurfaceFrame"/> if on or near a planet.
    /// </summary>
    public RigidbodyPlayer? Disembark()
    {
        var player = _pilot;
        if (player == null)
            return null;

        _pilot = null;
        _frameInput = default;
        if (ReferenceEquals(Piloted, this)) Piloted = null;
        ReleaseCamera();
        RestoreShipColliders();
        _settling = Regime != FlightRegime.Landed;
        _hasPose = false;
        if (player.IsDestroyed || player.gameObject == null)
        {
            _suspended.Clear();
            return null;
        }

        var exitPos = Transform.WorldPosition + Transform.Right * MathF.Max(3.0f, HullRadius + 2f);
        var (planet, _, _, _) = FindDominantPlanet(exitPos, PlanetTerrain.ActivePlanets, GravityCaptureMultiplier);
        // Use the same planet the walking motor will bind to.
        planet = Rigidbody.FindNearestPlanet(exitPos, out _, out _) ?? planet;
        bool airborne = Regime != FlightRegime.Landed;

        if (planet != null)
        {
            var center = planet.GetWorldCenter();
            var radialUp = PlanetSurfaceFrame.NormalizeOr(exitPos - center, SN.Vector3.UnitY);
            var localDir = PlanetSpace.WorldDirToLocal(radialUp, planet.GetWorldRotation());
            float scale = planet.GetWorldRadiusScale();
            float baseRadius = MathF.Max(1f, (planet.Config?.Radius ?? planet.Radius) * scale);
            float surfaceR = SamplePlanetSurfaceWorldRadius(planet, localDir, scale, baseRadius);
            float dist = (exitPos - center).Length();
            float half = (player.GetComponent<CapsuleCollider>()?.Height ?? 2f) * 0.5f;
            float minStandR = surfaceR + half + 0.3f;
            if (dist < minStandR || Regime == FlightRegime.Landed)
            {
                exitPos = center + radialUp * minStandR;
                airborne = false;
            }

            var tangentForward = PlanetSurfaceFrame.Transport(Transform.Forward, radialUp);
            player.Transform.WorldPosition = exitPos;
            TransformUtil.AlignLocalUp(player.Transform, radialUp, tangentForward);
        }
        else
        {
            player.Transform.WorldPosition = exitPos;
            player.Transform.SetRotationQuaternion(PlanetSpace.SanitizeRotation(Transform.WorldRotation));
        }

        foreach (var b in _suspended)
            if (!b.IsDestroyed) b.Enabled = true;
        _suspended.Clear();
        if (player.GetComponent<Rigidbody>() is { } rb)
            rb.Velocity = SN.Vector3.Zero;
        if (planet != null)
        {
            player.GetComponent<PlanetTool>()?.BindPlanet(planet);
            if (SceneService.PlayMode && planet.GetComponent<PlanetCollider>() == null)
                planet.gameObject?.AddBehavior<PlanetCollider>();
        }
        player.Enabled = true;
        player.ResetAfterTeleport(airborne);
        if (ManagePlanetWeather && SceneService.PlayMode)
            UpdateWeatherOwnership();
        return player;
    }
}
