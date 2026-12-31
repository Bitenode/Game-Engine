using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Planet;
using Xunit;
using Q = System.Numerics.Quaternion;
using V = System.Numerics.Vector3;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class SolarSystemGameplayTests : IDisposable
{
    public SolarSystemGameplayTests()
    {
        SceneService.Clear();
        FloatingOrigin.Reset();
    }

    public void Dispose()
    {
        SceneService.Clear();
        FloatingOrigin.Reset();
    }

    // ── 1. Rotation-Aware PlanetSpace ────────────────────────────────────────

    [Fact]
    public void PlanetSpace_RotationAwareRoundtrip_PointsAndDirections()
    {
        var center = new V(1250f, -430f, 890f);
        const float scale = 2.5f;
        var euler = new Vector3(23.5, 67.25, -14.0);
        var rot = PlanetSpace.EulerDegToQuaternion(euler);

        // Verify EulerDegToQuaternion matches Transform.GetRotationQuaternion exactly
        var go = new GameObject("SpinningPlanet");
        go.Transform.Rotation = euler;
        var fromTransform = PlanetSpace.GetWorldRotation(go.Transform);
        Assert.True(MathF.Abs(Q.Dot(rot, fromTransform)) > 0.99999f);

        // Point roundtrip: World -> Local -> World
        var worldPt = new V(1800f, 120f, 1420f);
        var localPt = PlanetSpace.WorldToLocal(worldPt, center, scale, rot);
        var backWorld = PlanetSpace.LocalToWorld(localPt, center, scale, rot);
        Assert.True(V.Distance(worldPt, backWorld) < 1e-3f,
            $"Point roundtrip drifted: expected {worldPt}, got {backWorld}");

        // Direction roundtrip: WorldDir -> LocalDir -> WorldDir (unit length preserved)
        var worldDir = V.Normalize(new V(0.3f, 0.8f, -0.5f));
        var localDir = PlanetSpace.WorldDirToLocal(worldDir, rot);
        Assert.InRange(localDir.Length(), 0.9999f, 1.0001f);
        var backDir = PlanetSpace.LocalDirToWorld(localDir, rot);
        Assert.True(V.Distance(worldDir, backDir) < 1e-5f,
            $"Direction roundtrip drifted: expected {worldDir}, got {backDir}");

        // Identity rotation matches 3-argument overload
        var local3 = PlanetSpace.WorldToLocal(worldPt, center, scale);
        var local4 = PlanetSpace.WorldToLocal(worldPt, center, scale, Q.Identity);
        Assert.True(V.Distance(local3, local4) < 1e-5f);
    }

    // ── 2. Floating Origin / World Rebasing ──────────────────────────────────

    [Fact]
    public void FloatingOrigin_RebasesAboveThreshold_PreservesDoublePrecisionAndNotifies()
    {
        var ship = new GameObject("Ship");
        ship.Transform.Position = new Vector3(1200, 0, 0);
        SceneService.Add(ship);

        var planet = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "AnchorWorld",
            Radius = 500f,
            WorldPosition = new V(0f, 0f, 0f),
            AddAtmosphere = false,
            AddWeather = false,
            AddVegetation = false,
            AddCollider = false,
            AddLifeStreaming = false
        });
        var pt = planet.Behaviors.OfType<PlanetTerrain>().Single();
        pt.OnEnable();

        var receivedDeltas = new List<V>();
        void OnRebase(V d) => receivedDeltas.Add(d);
        FloatingOrigin.OriginRebased += OnRebase;
        try
        {
            // Below default 2500m threshold -> no rebase
            Assert.False(FloatingOrigin.TryRebase(ship.Transform.WorldPosition));
            Assert.Equal(0, FloatingOrigin.RebaseCount);

            var initialPlanetAbs = FloatingOrigin.WorldToAbsolute(pt.GetWorldCenter());

            // Perform 4 successive 3000.25m jumps along +X (total 12001m in absolute space)
            double expectedShipAbsX = 1200.0;
            for (int step = 0; step < 4; step++)
            {
                ship.Transform.Position = new Vector3(
                    ship.Transform.Position.X + 3000.25,
                    ship.Transform.Position.Y,
                    ship.Transform.Position.Z);
                expectedShipAbsX += 3000.25;

                bool rebased = FloatingOrigin.TryRebase(ship.Transform.WorldPosition);
                Assert.True(rebased, $"Expected rebase on step {step}");
                Assert.True(ship.Transform.WorldPosition.Length() < 2f,
                    $"Ship should be near origin after rebase, got {ship.Transform.WorldPosition}");
            }

            Assert.Equal(4, FloatingOrigin.RebaseCount);
            Assert.Equal(4, receivedDeltas.Count);

            // Absolute coordinates preserved to sub-millimeter precision
            var shipAbs = FloatingOrigin.WorldToAbsolute(ship.Transform.WorldPosition);
            Assert.InRange(Math.Abs(shipAbs.X - expectedShipAbsX), 0.0, 1e-3);

            // Roundtrip AbsoluteToWorld matches current world transform
            var shipWorldAgain = FloatingOrigin.AbsoluteToWorld(shipAbs);
            Assert.True(V.Distance(shipWorldAgain, ship.Transform.WorldPosition) < 1e-3f);

            // Planet world center shifted seamlessly and kept exact absolute origin (0,0,0)
            var planetAbsAfter = FloatingOrigin.WorldToAbsolute(pt.GetWorldCenter());
            Assert.InRange(Math.Abs(planetAbsAfter.X - initialPlanetAbs.X), 0.0, 1e-3);
            Assert.True(pt.GetWorldCenter().X < -10000f);

            // Tracker component delegates cleanly
            var tracker = new FloatingOriginTracker { RebaseThreshold = 500f };
            ship.AddBehavior(tracker);
            ship.Transform.Position = new Vector3(600, 0, 0);
            Assert.True(tracker.CheckRebase());
            Assert.Equal(5, FloatingOrigin.RebaseCount);
        }
        finally
        {
            FloatingOrigin.OriginRebased -= OnRebase;
        }
    }

    // ── 3. Keplerian Orbits & Axial Spin ─────────────────────────────────────

    [Fact]
    public void OrbitalBody_EvaluateKeplerPosition_CircularEllipticalAndInclined()
    {
        // Circular orbit (e = 0): constant radius across full 0..2pi
        const float circularA = 4000f;
        for (int deg = 0; deg < 360; deg += 30)
        {
            double m = deg * (Math.PI / 180.0);
            var p = OrbitalBody.EvaluateKeplerPosition(m, circularA, 0f, 0f, 0f);
            Assert.InRange(p.Length(), circularA - 1e-2f, circularA + 1e-2f);
            Assert.InRange(MathF.Abs(p.Y), 0f, 1e-4f);
        }

        // Elliptical orbit (e = 0.6): exact periapsis a*(1-e) and apoapsis a*(1+e)
        const float ellA = 5000f;
        const float ecc = 0.6f;
        var periapsis = OrbitalBody.EvaluateKeplerPosition(0.0, ellA, ecc, 0f, 0f);
        var apoapsis = OrbitalBody.EvaluateKeplerPosition(Math.PI, ellA, ecc, 0f, 0f);
        Assert.InRange(periapsis.Length(), ellA * (1f - ecc) - 1e-2f, ellA * (1f - ecc) + 1e-2f);
        Assert.InRange(apoapsis.Length(), ellA * (1f + ecc) - 1e-2f, ellA * (1f + ecc) + 1e-2f);

        // Inclined orbit (30 deg): raises Y at M = pi/2 while preserving distance
        var flatQ = OrbitalBody.EvaluateKeplerPosition(Math.PI * 0.5, circularA, 0f, 0f, 0f);
        var inclinedQ = OrbitalBody.EvaluateKeplerPosition(Math.PI * 0.5, circularA, 0f, 30f, 0f);
        Assert.InRange(inclinedQ.Length(), flatQ.Length() - 1e-2f, flatQ.Length() + 1e-2f);
        Assert.InRange(inclinedQ.Y, circularA * 0.5f - 1f, circularA * 0.5f + 1f);
    }

    [Fact]
    public void OrbitalBody_StepOrbit_AdvancesOrbitAndSpin_AndPresetAttachesOrbits()
    {
        var host = new GameObject("Star");
        SceneService.Add(host);

        var body = new GameObject("OrbitingPlanet");
        host.AddChild(body);
        var orbit = SolarSystemBuilder.AttachOrbitalBody(
            body,
            semiMajorAxis: 2000f,
            orbitalPeriodSeconds: 100f,
            eccentricity: 0f,
            initialPhaseDeg: 0f,
            axialTiltDeg: 23.4f,
            rotationPeriodSeconds: 40f);

        orbit.StepOrbit(25f); // Quarter orbit (90 deg), 5/8 axial spin (225 deg)
        var pos = body.Transform.LocalPosition;
        Assert.InRange(pos.Length(), 1999f, 2001f);
        Assert.True(MathF.Abs(pos.X) < 1f && pos.Z > 1999f, $"Expected quarter-orbit at (0,0,2000), got {pos}");
        Assert.InRange(body.Transform.Rotation.Y, 224.5, 225.5);
        Assert.InRange(body.Transform.Rotation.Z, 23.3, 23.5);

        // GeneratePresetSystem with attachOrbits=true populates OrbitalBody components
        SceneService.Clear();
        var created = SolarSystemBuilder.GeneratePresetSystem(
            SolarSystemPreset.EarthAndMoon, clearExistingBodies: true, attachOrbits: true);
        var orbitalBodies = created.SelectMany(g => g.Behaviors.OfType<OrbitalBody>()).ToList();
        Assert.True(orbitalBodies.Count >= 2);
        Assert.All(orbitalBodies, o => Assert.False(o.SimulateInEditMode));
    }

    // ── 4. SpacecraftController: Multi-Planet Gravity, Atmo Drag, Zero-G, Boarding ──

    [Fact]
    public void SpacecraftController_FindDominantPlanet_HandsOffBetweenPlanetsAndDeepSpace()
    {
        var planetAGo = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "PlanetA",
            Radius = 1000f,
            WorldPosition = V.Zero,
            AddAtmosphere = true,
            AddWeather = false,
            AddVegetation = false,
            AddCollider = false,
            AddLifeStreaming = false
        });
        var planetBGo = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "PlanetB",
            Radius = 1000f,
            WorldPosition = new V(6000f, 0f, 0f),
            AddAtmosphere = true,
            AddWeather = false,
            AddVegetation = false,
            AddCollider = false,
            AddLifeStreaming = false
        });

        var ptA = planetAGo.Behaviors.OfType<PlanetTerrain>().Single();
        var ptB = planetBGo.Behaviors.OfType<PlanetTerrain>().Single();
        var planets = new[] { ptA, ptB };

        // Near Planet A -> dominated by A, gravity pulls toward -X
        var nearA = SpacecraftController.FindDominantPlanet(new V(1500f, 0f, 0f), planets);
        Assert.Same(ptA, nearA.Planet);
        Assert.True(nearA.GravityAccel.X < -1f);

        // Cross midpoint toward Planet B -> hands off cleanly to B, gravity pulls toward +X
        var nearB = SpacecraftController.FindDominantPlanet(new V(4500f, 0f, 0f), planets);
        Assert.Same(ptB, nearB.Planet);
        Assert.True(nearB.GravityAccel.X > 1f);

        // Far outside capture radius of both planets -> zero-G deep space
        var deepSpace = SpacecraftController.FindDominantPlanet(new V(50000f, 0f, 0f), planets);
        Assert.Null(deepSpace.Planet);
        Assert.Equal(V.Zero, deepSpace.GravityAccel);
        Assert.Equal(0f, deepSpace.AtmosphereDensity01);
    }

    [Fact]
    public void SpacecraftController_ComputeAtmosphereDensity_ExponentialFalloff()
    {
        var planetGo = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "AtmoWorld",
            Radius = 1000f,
            WorldPosition = V.Zero,
            AddAtmosphere = true,
            AddWeather = false,
            AddVegetation = false,
            AddCollider = false,
            AddLifeStreaming = false
        });
        var pt = planetGo.Behaviors.OfType<PlanetTerrain>().Single();
        var atmo = planetGo.Behaviors.OfType<PlanetAtmosphere>().Single();
        atmo.AtmosphereHeight = 200f;
        atmo.DensityFalloff = 1.25f;

        float d0 = SpacecraftController.ComputeAtmosphereDensity(pt, 0f);
        float d50 = SpacecraftController.ComputeAtmosphereDensity(pt, 50f);
        float d120 = SpacecraftController.ComputeAtmosphereDensity(pt, 120f);
        float d200 = SpacecraftController.ComputeAtmosphereDensity(pt, 200f);
        float d300 = SpacecraftController.ComputeAtmosphereDensity(pt, 300f);

        Assert.Equal(1f, d0, 4);
        Assert.True(d0 > d50 && d50 > d120 && d120 > d200,
            $"Expected strictly decreasing atmosphere density, got {d0}, {d50}, {d120}, {d200}");
        Assert.Equal(0f, d200, 4);
        Assert.Equal(0f, d300, 4);

        // Explicitly disabled atmosphere produces vacuum
        atmo.Enabled = false;
        Assert.Equal(0f, SpacecraftController.ComputeAtmosphereDensity(pt, 10f));
    }

    [Fact]
    public void SpacecraftController_ZeroGFlight_AndAtmosphericDragClamping()
    {
        var planetGo = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "DragWorld",
            Radius = 1000f,
            WorldPosition = V.Zero,
            AddAtmosphere = true,
            AddWeather = false,
            AddVegetation = false,
            AddCollider = false,
            AddLifeStreaming = false
        });
        var pt = planetGo.Behaviors.OfType<PlanetTerrain>().Single();
        var atmo = planetGo.Behaviors.OfType<PlanetAtmosphere>().Single();
        atmo.AtmosphereHeight = 300f;
        var planets = new[] { pt };

        var shipGo = new GameObject("Starfighter");
        var ship = new SpacecraftController
        {
            MainThrust = 80f,
            BoostMultiplier = 2f,
            MaxSpaceSpeed = 500f,
            MaxAtmosphereSpeed = 100f,
            AtmosphereDragCoeff = 0.8f,
            DampenersEnabled = false
        };
        shipGo.AddBehavior(ship);
        SceneService.Add(shipGo);

        // 1. Deep space zero-G acceleration & Newtonian coasting
        shipGo.Transform.WorldPosition = new V(20000f, 0f, 0f);
        for (int i = 0; i < 60; i++)
            ship.StepFlight(1f / 30f, new FlightInput { Thrust = 1f, Boost = true }, planets);

        Assert.Equal(FlightRegime.OrbitalSpace, ship.Regime);
        Assert.True(ship.Velocity.Length() > 250f, $"Expected high space velocity, got {ship.Velocity.Length()}");
        Assert.True(ship.Velocity.Length() <= ship.MaxSpaceSpeed + 0.01f);

        float coastSpeedBefore = ship.Velocity.Length();
        for (int i = 0; i < 30; i++)
            ship.StepFlight(1f / 30f, default, planets);
        Assert.InRange(ship.Velocity.Length(), coastSpeedBefore - 1e-3f, coastSpeedBefore + 1e-3f);

        // 2. Enter low atmosphere at high speed -> atmospheric drag & regime speed clamp bring speed under MaxAtmosphereSpeed
        float surfaceR = pt.SampleLocalCrustRadius(V.UnitY) * pt.GetWorldRadiusScale();
        shipGo.Transform.WorldPosition = new V(0f, surfaceR + 30f, 0f);
        ship.Velocity = new V(350f, 0f, 0f); // High reentry speed
        for (int i = 0; i < 30; i++)
            ship.StepFlight(1f / 30f, default, planets);

        Assert.Equal(FlightRegime.Atmospheric, ship.Regime);
        Assert.True(ship.CurrentAtmosphereDensity > 0.3f);
        Assert.True(ship.Velocity.Length() <= ship.MaxAtmosphereSpeed * 1.6f,
            $"Expected reentry velocity clamped/dragged down in atmosphere, got {ship.Velocity.Length()}");
        Assert.True(ship.Velocity.Length() < 200f);
    }

    [Fact]
    public void SpacecraftController_BoardAndDisembark_AlignsPlayerToPlanetSurfaceFrame()
    {
        var planetGo = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "LandingWorld",
            Radius = 500f,
            WorldPosition = V.Zero,
            AddAtmosphere = false,
            AddWeather = false,
            AddVegetation = false,
            AddCollider = false,
            AddLifeStreaming = false
        });
        var pt = planetGo.Behaviors.OfType<PlanetTerrain>().Single();
        pt.OnEnable();

        var shipGo = new GameObject("Lander");
        var ship = new SpacecraftController();
        shipGo.AddBehavior(ship);
        shipGo.Transform.WorldPosition = new V(520f, 0f, 0f); // +X equator
        SceneService.Add(shipGo);

        var playerGo = new GameObject("Pilot");
        var player = new RigidbodyPlayer();
        playerGo.AddBehavior(player);
        playerGo.Transform.WorldPosition = new V(525f, 0f, 0f);
        SceneService.Add(playerGo);

        Assert.True(ship.Board(player));
        Assert.True(ship.IsPiloted);
        Assert.False(player.Enabled);

        var exited = ship.Disembark();
        Assert.Same(player, exited);
        Assert.False(ship.IsPiloted);
        Assert.True(player.Enabled);

        var radialUp = V.Normalize(player.Transform.WorldPosition);
        var playerUp = V.Normalize(player.Transform.Up);
        Assert.True(V.Dot(playerUp, radialUp) > 0.99f,
            $"Disembarked player up {playerUp} should align with planet radial {radialUp}");
    }

    [Fact]
    public void SpacecraftController_InteractBoardsAfterParkNearPlayer_AndReboardsAfterBoardOnStartDisembark()
    {
        bool prevPlay = SceneService.PlayMode;
        Game_Engine.Core.Input.Input.ResetToEngineDefaults();
        SceneService.PlayMode = true;
        try
        {
            var playerGo = new GameObject("Pilot");
            var rb = new Rigidbody();
            var player = new RigidbodyPlayer();
            playerGo.AddBehavior(rb);
            playerGo.AddBehavior(player);
            playerGo.Transform.WorldPosition = new V(100f, 0f, 0f);
            SceneService.Add(playerGo);
            rb.OnEnable();
            player.OnEnable();

            // Case 1: ParkNearPlayerOnStart = true, BoardOnStart = false -> Interact must still board on later frames
            var parkedGo = new GameObject("ParkedShip");
            var parkedShip = new SpacecraftController
            {
                ParkNearPlayerOnStart = true,
                BoardOnStart = false,
                BoardingRange = 12f,
                ManagePlanetWeather = false
            };
            parkedGo.AddBehavior(parkedShip);
            parkedGo.Transform.WorldPosition = new V(500f, 0f, 0f);
            SceneService.Add(parkedGo);

            Time.BeginUpdate(1.0 / 60.0);
            Game_Engine.Core.Input.Input.NewFrame(1f / 60f);
            parkedShip.Update(); // parks near player and marks start handled
            Assert.False(parkedShip.IsPiloted);
            Assert.True(V.Distance(parkedShip.Transform.WorldPosition, playerGo.Transform.WorldPosition) <= parkedShip.BoardingRange);

            Time.BeginUpdate(1.0 / 60.0);
            Game_Engine.Core.Input.Input.NewFrame(1f / 60f);
            Game_Engine.Core.Input.Input.FeedKeyDown(Game_Engine.Core.Input.KeyCode.E);
            parkedShip.Update();
            Assert.True(parkedShip.IsPiloted, "Player should be able to board with Interact after ParkNearPlayerOnStart");

            // Disembark on next frame
            Time.BeginUpdate(1.0 / 60.0);
            Game_Engine.Core.Input.Input.NewFrame(1f / 60f);
            Game_Engine.Core.Input.Input.FeedKeyUp(Game_Engine.Core.Input.KeyCode.E);
            Game_Engine.Core.Input.Input.FeedKeyDown(Game_Engine.Core.Input.KeyCode.E);
            parkedShip.Update();
            Assert.False(parkedShip.IsPiloted);
            parkedGo.Enabled = false;

            // Case 2: BoardOnStart = true -> Disembark -> Interact must allow re-boarding
            var autoGo = new GameObject("AutoBoardShip");
            var autoShip = new SpacecraftController
            {
                BoardOnStart = true,
                ParkNearPlayerOnStart = false,
                BoardingRange = 12f,
                ManagePlanetWeather = false
            };
            autoGo.AddBehavior(autoShip);
            autoGo.Transform.WorldPosition = playerGo.Transform.WorldPosition + new V(3f, 0f, 0f);
            SceneService.Add(autoGo);

            Time.BeginUpdate(1.0 / 60.0);
            Game_Engine.Core.Input.Input.NewFrame(1f / 60f);
            Game_Engine.Core.Input.Input.FeedKeyUp(Game_Engine.Core.Input.KeyCode.E);
            autoShip.Update();
            Assert.True(autoShip.IsPiloted, "BoardOnStart should board the player");

            Time.BeginUpdate(1.0 / 60.0);
            Game_Engine.Core.Input.Input.NewFrame(1f / 60f);
            Game_Engine.Core.Input.Input.FeedKeyDown(Game_Engine.Core.Input.KeyCode.E);
            autoShip.Update();
            Assert.False(autoShip.IsPiloted, "Interact should disembark from BoardOnStart ship");

            Time.BeginUpdate(1.0 / 60.0);
            Game_Engine.Core.Input.Input.NewFrame(1f / 60f);
            Game_Engine.Core.Input.Input.FeedKeyUp(Game_Engine.Core.Input.KeyCode.E);
            Game_Engine.Core.Input.Input.FeedKeyDown(Game_Engine.Core.Input.KeyCode.E);
            autoShip.Update();
            Assert.True(autoShip.IsPiloted, "Player should be able to re-board with Interact after disembarking");
        }
        finally
        {
            Game_Engine.Core.Input.Input.FeedKeyUp(Game_Engine.Core.Input.KeyCode.E);
            SceneService.PlayMode = prevPlay;
        }
    }
}
