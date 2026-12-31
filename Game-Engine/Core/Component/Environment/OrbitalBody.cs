#nullable enable
using System;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// Drives runtime Keplerian orbital motion and axial spin for planets, moons, and stations.
/// Supports hierarchical parent orbits, named <see cref="HostBodyName"/> orbits, or
/// system-origin orbits (compatible with <see cref="FloatingOrigin"/> rebasing).
/// </summary>
[ComponentCategory("Environment")]
public sealed class OrbitalBody : Behavior
{
    [Persist] public string HostBodyName { get; set; } = "";
    [Persist] public float SemiMajorAxis { get; set; } = 0f;
    [Persist, Range(0f, 0.95f)] public float Eccentricity { get; set; } = 0f;
    [Persist] public float InclinationDeg { get; set; } = 0f;
    [Persist] public float LongitudeOfAscendingNodeDeg { get; set; } = 0f;
    [Persist] public float OrbitalPeriodSeconds { get; set; } = 0f;
    [Persist] public float InitialPhaseDeg { get; set; } = 0f;
    [Persist] public float AxialTiltDeg { get; set; } = 0f;
    [Persist] public float RotationPeriodSeconds { get; set; } = 0f;
    [Persist] public float TimeScale { get; set; } = 1f;
    /// <summary>
    /// During Play, keep the planet the player occupies fixed and move the rest of the system around it
    /// through <see cref="FloatingOrigin"/>. When off, nearby objects are carried along with the planet.
    /// </summary>
    [Persist] public bool AnchorOccupiedPlanet { get; set; } = false;
    /// <summary>Root objects within this many planet radii travel with a moving planet.</summary>
    [Persist] public float CarryRadiusMultiplier { get; set; } = 2f;
    /// <summary>Runtime-only opt-in for tooling and tests. Never saved, so an edited scene cannot drift.</summary>
    public bool SimulateInEditMode { get; set; } = false;

    /// <summary>Accumulated scaled orbital simulation time in seconds.</summary>
    public double ElapsedSeconds { get; private set; }

    GameObject? _cachedHost;
    string? _cachedHostName;
    int _hostRetry;
    bool _dayNightBound;
    float _startTimeOfDay;

    /// <summary>
    /// Evaluate a 3D Keplerian orbital offset in the engine's XZ ecliptic frame (+Y up)
    /// by solving Kepler's equation <c>M = E - e * sin(E)</c> via Newton-Raphson iteration.
    /// At <c>meanAnomalyRad = 0</c> the body is at periapsis (<c>r = a * (1 - e)</c>);
    /// at <c>meanAnomalyRad = pi</c> the body is at apoapsis (<c>r = a * (1 + e)</c>).
    /// </summary>
    public static SN.Vector3 EvaluateKeplerPosition(
        double meanAnomalyRad,
        float semiMajorAxis,
        float eccentricity,
        float inclinationDeg,
        float ascendingNodeDeg)
    {
        double a = Math.Max(0.0, semiMajorAxis);
        if (a <= 1e-9 || !double.IsFinite(a) || !double.IsFinite(meanAnomalyRad))
            return SN.Vector3.Zero;

        double e = Math.Clamp(eccentricity, 0.0, 0.95);

        // Normalize mean anomaly M into [-pi, pi] for rapid, stable Newton-Raphson convergence.
        const double twoPi = 2.0 * Math.PI;
        double m = meanAnomalyRad % twoPi;
        if (m > Math.PI) m -= twoPi;
        else if (m < -Math.PI) m += twoPi;

        double E;
        if (Math.Abs(m) < 1e-12)
        {
            E = 0.0;
        }
        else if (Math.Abs(Math.Abs(m) - Math.PI) < 1e-12)
        {
            E = m >= 0.0 ? Math.PI : -Math.PI;
        }
        else
        {
            E = e < 0.8 ? m + e * Math.Sin(m) : (m >= 0.0 ? Math.PI : -Math.PI);
            for (int iter = 0; iter < 16; iter++)
            {
                double f = E - e * Math.Sin(E) - m;
                if (Math.Abs(f) < 1e-10) break;
                double fp = 1.0 - e * Math.Cos(E);
                if (Math.Abs(fp) < 1e-12) break;
                E -= f / fp;
            }
        }

        // Orbital plane position (XZ ecliptic)
        double cosE = Math.Cos(E);
        double sinE = Math.Sin(E);
        double xOrb = a * (cosE - e);
        double zOrb = a * Math.Sqrt(Math.Max(0.0, 1.0 - e * e)) * sinE;

        // Tilt orbital plane by inclination around X-axis (line of nodes)
        double inc = inclinationDeg * (Math.PI / 180.0);
        double cosI = Math.Cos(inc);
        double sinI = Math.Sin(inc);
        double x1 = xOrb;
        double y1 = zOrb * sinI;
        double z1 = zOrb * cosI;

        // Rotate by longitude of ascending node around +Y
        double omega = ascendingNodeDeg * (Math.PI / 180.0);
        double cosO = Math.Cos(omega);
        double sinO = Math.Sin(omega);
        double x = x1 * cosO - z1 * sinO;
        double y = y1;
        double z = x1 * sinO + z1 * cosO;

        return new SN.Vector3((float)x, (float)y, (float)z);
    }

    public override void FixedUpdate()
    {
        if (!SceneService.PlayMode || !FloatingOrigin.AutomaticShiftAllowed) return;
        StepOrbit(Time.fixedDeltaTime);
    }

    public override void Update()
    {
        if (SceneService.PlayMode || !SimulateInEditMode) return;
        float dt = Time.deltaTime > 0f ? Time.deltaTime : (1f / 60f);
        StepOrbit(dt);
    }

    /// <summary>Advance orbital position and axial rotation by <paramref name="dt"/> seconds.</summary>
    public void StepOrbit(float dt)
    {
        if (gameObject == null || dt <= 0f || !float.IsFinite(dt))
            return;

        double scaledDt = dt * TimeScale;
        if (!double.IsFinite(scaledDt))
            return;

        ElapsedSeconds += scaledDt;
        ApplyOrbitalState();
    }

    /// <summary>Reset accumulated orbital clock to zero and snap back to initial phase.</summary>
    public void ResetOrbitTime()
    {
        ElapsedSeconds = 0.0;
        ApplyOrbitalState();
    }

    void ApplyOrbitalState()
    {
        if (gameObject == null) return;

        var planet = GetComponent<PlanetTerrain>();

        // 1. Orbital translation
        if (MathF.Abs(OrbitalPeriodSeconds) > 1e-4f && SemiMajorAxis > 1e-4f)
        {
            double initialRad = InitialPhaseDeg * (Math.PI / 180.0);
            double meanAnomaly = initialRad + (ElapsedSeconds / OrbitalPeriodSeconds) * (2.0 * Math.PI);
            var offset = EvaluateKeplerPosition(
                meanAnomaly,
                SemiMajorAxis,
                Eccentricity,
                InclinationDeg,
                LongitudeOfAscendingNodeDeg);

            var before = Transform.WorldPosition;
            SN.Vector3 target;
            if (gameObject.Parent != null && string.IsNullOrWhiteSpace(HostBodyName))
                target = gameObject.Parent.Transform.TransformPoint(offset);
            else
            {
                var host = string.IsNullOrWhiteSpace(HostBodyName) ? null : ResolveHostBody();
                target = (host != null ? host.Transform.WorldPosition : FloatingOrigin.AbsoluteToWorld(0.0, 0.0, 0.0)) + offset;
            }

            var delta = target - before;
            if (delta.LengthSquared() > 1e-10f)
                MoveBody(delta, planet);
        }

        // 2. Axial spin + axial tilt
        if (MathF.Abs(RotationPeriodSeconds) > 1e-4f && planet != null)
        {
            // Planet space is axis-aligned throughout the engine, so spin moves the sun instead.
            DriveDayNight(planet);
        }
        else if (MathF.Abs(RotationPeriodSeconds) > 1e-4f)
        {
            double spinDeg = (ElapsedSeconds / RotationPeriodSeconds) * 360.0;
            spinDeg %= 360.0;
            if (spinDeg < 0.0) spinDeg += 360.0;
            Transform.Rotation = new Vector3(0.0, spinDeg, AxialTiltDeg);
        }
    }

    void MoveBody(SN.Vector3 delta, PlanetTerrain? planet)
    {
        var go = gameObject!;
        var occupied = SceneService.PlayMode ? FindOccupiedPlanet() : null;

        if (AnchorOccupiedPlanet && SceneService.PlayMode && occupied?.gameObject != null
            && IsUnder(occupied.gameObject, go))
        {
            // Reference frame: the occupied body stays put and everything else moves the other way.
            // Shifting the origin keeps orbit math, saves and scene files consistent.
            FloatingOrigin.Rebase(-delta);
            Transform.WorldPosition += delta;
            InvalidateSubtree(go);
            return;
        }

        if (planet == null)
        {
            Transform.WorldPosition += delta;
            return;
        }

        // Fast path for distant orbital planets (> 2.2x radius from camera): move transform
        // cleanly without scanning all roots or blowing away the static physics BVH 60x/sec.
        if (planet.Config is { CameraIsFarFromPlanet: true }
            && (occupied == null || !ReferenceEquals(occupied, planet)))
        {
            Transform.WorldPosition += delta;
            InvalidateSubtree(go);
            FloatingOrigin.ShiftCachedState(go, delta);
            return;
        }

        // Choose occupants before moving, using the pre-move centers.
        var carried = s_carry;
        carried.Clear();
        var roots = SceneService.Root;
        for (int i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            if (root == null || IsUnder(go, root) || !IsCarryable(root)) continue;
            var owner = OwnerOf(root.Transform.WorldPosition, CarryRadiusMultiplier);
            // A player bound to this planet keeps travelling with it even high above the surface.
            if (owner == null && root.GetComponent<RigidbodyPlayer>() is { IsActiveAndEnabled: true, BoundPlanet: { } bound })
                owner = bound;
            if (owner?.gameObject != null && IsUnder(owner.gameObject, go))
                carried.Add(root);
        }

        Transform.WorldPosition += delta;
        InvalidateSubtree(go);
        FloatingOrigin.ShiftCachedState(go, delta);
        PlanetLifeStreaming.ShiftRoofs(delta, go);
        if (occupied?.gameObject != null && IsUnder(occupied.gameObject, go)
            && planet.LastCameraPosition.LengthSquared() > 1e-6f)
            planet.LastCameraPosition += delta;
        for (int i = 0; i < carried.Count; i++)
            FloatingOrigin.CarryRoot(carried[i], delta);
        carried.Clear();
        Game_Engine.Core.Physics.CollisionWorld.MarkStaticBroadphaseDirty();
        Game_Engine.Core.Physics.PhysicsCache.Invalidate();
    }

    static readonly System.Collections.Generic.List<GameObject> s_carry = new();

    static void InvalidateSubtree(GameObject go)
    {
        var planets = PlanetTerrain.ActivePlanets;
        for (int i = 0; i < planets.Count; i++)
            if (planets[i]?.gameObject is { } p && IsUnder(p, go))
                planets[i].InvalidateWorldTransformCache();
        go.GetComponent<PlanetTerrain>()?.InvalidateWorldTransformCache();
    }

    static bool IsUnder(GameObject node, GameObject ancestor)
    {
        for (var p = node; p != null; p = p.Parent)
            if (ReferenceEquals(p, ancestor)) return true;
        return false;
    }

    static bool IsCarryable(GameObject root)
    {
        var list = root.Behaviors;
        for (int i = 0; i < list.Count; i++)
        {
            switch (list[i])
            {
                case PlanetTerrain or OrbitalBody or AsteroidField or Skybox: return false;
                case Light { Type: LightType.Directional }: return false;
                case Game_Engine.Core.Component.UI.Canvas: return false;
            }
        }
        return true;
    }

    static float WorldRadius(PlanetTerrain p) => MathF.Max(1f, (p.Config?.Radius ?? p.Radius) * p.GetWorldRadiusScale());

    /// <summary>The planet whose frame of reference <paramref name="pos"/> is in.</summary>
    static PlanetTerrain? OwnerOf(SN.Vector3 pos, float radiusMultiplier)
    {
        PlanetTerrain? best = null;
        float bestScore = MathF.Max(1.1f, radiusMultiplier);
        var planets = PlanetTerrain.ActivePlanets;
        for (int i = 0; i < planets.Count; i++)
        {
            var p = planets[i];
            if (p?.gameObject == null) continue;
            float score = SN.Vector3.Distance(pos, p.gameObject.Transform.WorldPosition) / WorldRadius(p);
            if (score < bestScore) { bestScore = score; best = p; }
        }
        return best;
    }

    static bool TryGetObserver(out SN.Vector3 pos)
    {
        if (SpacecraftController.Piloted is { gameObject: not null } ship)
        {
            pos = ship.Transform.WorldPosition;
            return true;
        }
        var bodies = Rigidbody.All;
        for (int i = 0; i < bodies.Count; i++)
        {
            if (bodies[i].GetComponent<RigidbodyPlayer>() is { IsActiveAndEnabled: true } player)
            {
                pos = player.Transform.WorldPosition;
                return true;
            }
        }
        pos = default;
        return false;
    }

    static PlanetTerrain? FindOccupiedPlanet()
        => TryGetObserver(out var pos) ? OwnerOf(pos, 2f) : null;

    void DriveDayNight(PlanetTerrain planet)
    {
        var atmo = GetComponent<PlanetAtmosphere>();
        if (atmo == null) return;
        if (!_dayNightBound)
        {
            _dayNightBound = true;
            _startTimeOfDay = atmo.TimeOfDay;
            atmo.BindExternalDayNight(AxialTiltDeg);
        }
        double t = _startTimeOfDay + ElapsedSeconds / RotationPeriodSeconds;
        t -= Math.Floor(t);
        atmo.SetExternalTimeOfDay((float)t);

        // Terrain lighting comes from the scene's directional light; turn it with the occupied planet's sun.
        if (SceneService.PlayMode && atmo.UseDirectionalLight)
        {
            var occupied = FindOccupiedPlanet();
            bool drives = occupied != null
                ? ReferenceEquals(occupied, planet)
                : PlanetTerrain.ActivePlanets.Count > 0 && ReferenceEquals(PlanetTerrain.ActivePlanets[0], planet);
            if (drives && Light.FindMainLight() is { Type: LightType.Directional, gameObject.Parent: null } light)
            {
                // Light.GetWorldDirection is the travel direction: (-sin yaw cos pitch, -sin pitch, -cos yaw cos pitch).
                var d = -atmo.SunDirectionOverride;
                float pitch = MathF.Asin(Math.Clamp(-d.Y, -1f, 1f)) * (180f / MathF.PI);
                float yaw = MathF.Atan2(-d.X, -d.Z) * (180f / MathF.PI);
                light.Transform.Rotation = new Vector3(pitch, yaw, 0);
            }
        }
    }

    GameObject? ResolveHostBody()
    {
        string target = HostBodyName.Trim();
        if (string.IsNullOrEmpty(target))
        {
            _cachedHost = null;
            _cachedHostName = null;
            return null;
        }

        bool sameName = string.Equals(_cachedHostName, target, StringComparison.Ordinal);
        if (sameName && _cachedHost != null && string.Equals(_cachedHost.Name, target, StringComparison.Ordinal))
            return _cachedHost;
        if (sameName && _cachedHost == null && SceneService.PlayMode && --_hostRetry > 0)
            return null;
        _hostRetry = 60;

        _cachedHostName = target;
        _cachedHost = FindByNameRecursive(target);
        return _cachedHost;
    }

    static GameObject? FindByNameRecursive(string name)
    {
        static GameObject? Walk(GameObject go, string target)
        {
            if (string.Equals(go.Name, target, StringComparison.Ordinal))
                return go;
            var children = go.Children;
            for (int i = 0; i < children.Count; i++)
            {
                var found = Walk(children[i], target);
                if (found != null) return found;
            }
            return null;
        }

        var roots = SceneService.Root;
        for (int i = 0; i < roots.Count; i++)
        {
            var found = Walk(roots[i], name);
            if (found != null) return found;
        }
        return null;
    }
}
