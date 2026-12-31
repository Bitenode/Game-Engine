#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.AI;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class PlanetNavigationAiTests : IDisposable
{
    public PlanetNavigationAiTests()
    {
        SceneService.Clear();
        CollisionWorld.MarkStaticBroadphaseDirty();
    }

    public void Dispose()
    {
        SceneService.Clear();
        CollisionWorld.MarkStaticBroadphaseDirty();
    }

    static SN.Vector3 SpherePoint(PlanetNavGrid grid, float tx, float tz, float radius)
    {
        var dir = SN.Vector3.Normalize(grid.AnchorUp * grid.BaseRadius + grid.AnchorEast * tx + grid.AnchorNorth * tz);
        return grid.PlanetCenter + dir * radius;
    }

    static void ProjectToTangent(PlanetNavGrid grid, SN.Vector3 dir, out float tx, out float tz)
    {
        float uDot = MathF.Max(1e-4f, SN.Vector3.Dot(dir, grid.AnchorUp));
        float scale = grid.BaseRadius / uDot;
        tx = SN.Vector3.Dot(dir, grid.AnchorEast) * scale;
        tz = SN.Vector3.Dot(dir, grid.AnchorNorth) * scale;
    }

    [Fact]
    public void PlanetNavGrid_RoutesAroundSteepCliffBarrierOnCurvedSphere()
    {
        var center = new SN.Vector3(120f, -40f, 30f);
        var anchorUp = SN.Vector3.Normalize(new SN.Vector3(1f, 2f, -1f));
        const float radius = 120f;

        var grid = new PlanetNavGrid
        {
            GridSize = 25,
            CellSizeMeters = 2.0f,
            MaxWalkableSlopeDeg = 38f,
            AllowWater = false,
            AvoidLava = true
        };

        // Precompute basis using a dummy flat bake first, or use PlanetSurfaceFrame directly.
        var north = PlanetSurfaceFrame.SeedForward(anchorUp);
        var east = SN.Vector3.Normalize(SN.Vector3.Cross(north, anchorUp));
        north = SN.Vector3.Normalize(SN.Vector3.Cross(anchorUp, east));

        // Steep +15m cliff wall across X in [-2.5, +2.5] for Z in [-24, +10]; clear pass for Z > 10.
        bool IsCliff(SN.Vector3 dir)
        {
            float uDot = MathF.Max(1e-4f, SN.Vector3.Dot(dir, anchorUp));
            float scale = radius / uDot;
            float tx = SN.Vector3.Dot(dir, east) * scale;
            float tz = SN.Vector3.Dot(dir, north) * scale;
            return MathF.Abs(tx) <= 2.5f && tz <= 10.5f;
        }

        grid.BakeFromSampler(center, anchorUp, radius, dir =>
            new NavCellSample(IsCliff(dir) ? radius + 15f : radius));

        Assert.True(grid.IsBaked);

        var start = SpherePoint(grid, -14f, 0f, radius);
        var goal = SpherePoint(grid, 14f, 0f, radius);
        var waypoints = new List<SN.Vector3>();

        Assert.True(grid.TryFindPath(start, goal, waypoints));
        Assert.True(waypoints.Count >= 3, $"Expected detoured multi-waypoint path around cliff, got {waypoints.Count} waypoints.");

        bool wentThroughPass = false;
        for (int i = 0; i < waypoints.Count; i++)
        {
            var wp = waypoints[i];
            float distFromCenter = SN.Vector3.Distance(wp, center);
            Assert.InRange(distFromCenter, radius - 0.05f, radius + 0.05f);

            Assert.True(grid.TryWorldToGrid(wp, out int gx, out int gz));
            var cell = grid.GetCell(gx, gz);
            Assert.True(cell.IsWalkable, $"Waypoint ({gx},{gz}) landed on unwalkable cell ({cell.Flags}).");
            Assert.False(IsCliff(cell.Dir), $"Waypoint ({gx},{gz}) entered the cliff barrier.");

            ProjectToTangent(grid, cell.Dir, out _, out float tz);
            if (tz > 10.5f)
                wentThroughPass = true;
        }

        Assert.True(wentThroughPass, "Expected path to route through the Z > 10.5m pass around the cliff.");

        // An unbroken cliff barrier spanning the entire grid must fail pathfinding cleanly.
        var sealedGrid = new PlanetNavGrid { GridSize = 17, CellSizeMeters = 2.0f, MaxWalkableSlopeDeg = 38f };
        sealedGrid.BakeFromSampler(center, anchorUp, radius, dir =>
        {
            float uDot = MathF.Max(1e-4f, SN.Vector3.Dot(dir, anchorUp));
            float tx = SN.Vector3.Dot(dir, east) * (radius / uDot);
            return new NavCellSample(MathF.Abs(tx) <= 2.5f ? radius + 18f : radius);
        });
        var blockedPath = new List<SN.Vector3>();
        Assert.False(sealedGrid.TryFindPath(
            SpherePoint(sealedGrid, -10f, 0f, radius),
            SpherePoint(sealedGrid, 10f, 0f, radius),
            blockedPath));
    }

    [Fact]
    public void PlanetNavGrid_RoutesAroundWaterAndLavaForLand_AllowsWaterForAquatic()
    {
        var center = SN.Vector3.Zero;
        var anchorUp = SN.Vector3.UnitY;
        const float radius = 200f;

        var north = PlanetSurfaceFrame.SeedForward(anchorUp);
        var east = SN.Vector3.Normalize(SN.Vector3.Cross(north, anchorUp));
        north = SN.Vector3.Normalize(SN.Vector3.Cross(anchorUp, east));

        NavCellSample SampleHazards(SN.Vector3 dir)
        {
            float uDot = MathF.Max(1e-4f, SN.Vector3.Dot(dir, anchorUp));
            float scale = radius / uDot;
            float tx = SN.Vector3.Dot(dir, east) * scale;
            float tz = SN.Vector3.Dot(dir, north) * scale;

            // Lava island dead-center at X in [-3, 3], Z in [-3, 3]
            bool lava = MathF.Abs(tx) <= 3.0f && MathF.Abs(tz) <= 3.0f;
            // Water channel at X in [-3, 3] for Z <= 12 (dry bridge for Z > 12)
            bool water = !lava && MathF.Abs(tx) <= 3.0f && tz <= 12.5f;
            return new NavCellSample(radius, isWater: water, isLava: lava);
        }

        // Land agent: must avoid both water and lava by taking the dry bridge at Z > 12.5m.
        var landGrid = new PlanetNavGrid
        {
            GridSize = 25,
            CellSizeMeters = 2.0f,
            AllowWater = false,
            AvoidLava = true
        };
        landGrid.BakeFromSampler(center, anchorUp, radius, SampleHazards);

        var start = SpherePoint(landGrid, -12f, 0f, radius);
        var goal = SpherePoint(landGrid, 12f, 0f, radius);
        var landPath = new List<SN.Vector3>();
        Assert.True(landGrid.TryFindPath(start, goal, landPath));
        Assert.True(landPath.Count >= 3);

        float landLength = PathLength(landPath);
        bool landCrossedBridge = false;
        foreach (var wp in landPath)
        {
            Assert.True(landGrid.TryWorldToGrid(wp, out int gx, out int gz));
            var cell = landGrid.GetCell(gx, gz);
            Assert.False(cell.IsWater, "Land agent stepped into water.");
            Assert.False(cell.IsLava, "Land agent stepped into lava.");
            ProjectToTangent(landGrid, cell.Dir, out _, out float tz);
            if (tz > 12.5f) landCrossedBridge = true;
        }
        Assert.True(landCrossedBridge, "Land agent should have detoured across the dry bridge.");

        // Aquatic agent: can swim straight across the water channel around the small lava patch (shorter than land detour).
        var aquaticGrid = new PlanetNavGrid
        {
            GridSize = 25,
            CellSizeMeters = 2.0f,
            AllowWater = true,
            AvoidLava = true
        };
        aquaticGrid.BakeFromSampler(center, anchorUp, radius, SampleHazards);

        var aquaticPath = new List<SN.Vector3>();
        Assert.True(aquaticGrid.TryFindPath(start, goal, aquaticPath));
        Assert.True(aquaticPath.Count >= 2);

        float aquaticLength = PathLength(aquaticPath);
        bool touchedWater = false;
        for (int i = 0; i < aquaticPath.Count; i++)
        {
            var wp = aquaticPath[i];
            Assert.True(aquaticGrid.TryWorldToGrid(wp, out int gx, out int gz));
            var cell = aquaticGrid.GetCell(gx, gz);
            Assert.False(cell.IsLava, "Aquatic agent stepped into lava.");
            if (cell.IsWater) touchedWater = true;

            if (i + 1 < aquaticPath.Count)
            {
                // Pruned straight segments may have shoreline endpoints; verify interior samples cross water and never lava.
                var next = aquaticPath[i + 1];
                for (int s = 1; s <= 3; s++)
                {
                    var mid = SN.Vector3.Lerp(wp, next, s * 0.25f);
                    Assert.True(aquaticGrid.TryWorldToGrid(mid, out int mgx, out int mgz));
                    var midCell = aquaticGrid.GetCell(mgx, mgz);
                    Assert.False(midCell.IsLava, "Aquatic segment crossed through lava.");
                    if (midCell.IsWater) touchedWater = true;
                }
            }
        }

        Assert.True(touchedWater, "Aquatic agent should traverse through water cells when AllowWater=true.");
        Assert.True(aquaticLength < landLength - 2f,
            $"Expected aquatic path ({aquaticLength:F1}m) to be shorter than land detour ({landLength:F1}m).");
    }

    [Fact]
    public void PlanetNavGrid_RoutesAroundBoxColliderObstacleInCollisionWorld()
    {
        var center = SN.Vector3.Zero;
        var anchorUp = SN.Vector3.UnitY;
        const float radius = 150f;

        // Place a solid Block Studio-style building directly on the planet surface at the pole (0, radius, 0).
        var building = new GameObject("BlockStudioBuilding");
        building.Transform.Position = new Vector3(0, radius + 2.0, 0);
        var box = new BoxCollider { Size = new Vector3(6.0, 4.0, 6.0) };
        building.AddBehavior(box);
        SceneService.Add(building);

        // Also place a trigger volume off to the side — triggers must NOT block nav cells.
        var triggerGo = new GameObject("QuestTriggerZone");
        triggerGo.Transform.Position = new Vector3(0, radius + 1.0, 12.0);
        triggerGo.AddBehavior(new BoxCollider { Size = new Vector3(4.0, 3.0, 4.0), IsTrigger = true });
        SceneService.Add(triggerGo);

        CollisionWorld.MarkStaticBroadphaseDirty();

        var grid = new PlanetNavGrid
        {
            GridSize = 21,
            CellSizeMeters = 2.0f,
            ObstacleProbeRadius = 0.75f,
            ObstacleProbeHeight = 0.9f
        };
        grid.BakeFromSampler(center, anchorUp, radius, _ => new NavCellSample(radius), checkPhysicsObstacles: true);

        // Center cell overlaps the solid BoxCollider and must be marked Obstacle & unwalkable.
        var centerCell = grid.GetCell(grid.BakedSize / 2, grid.BakedSize / 2);
        Assert.True(centerCell.IsObstacle, "Expected center cell under BoxCollider to be marked Obstacle.");
        Assert.False(centerCell.IsWalkable);

        // Trigger zone cell must remain walkable.
        Assert.True(grid.TryWorldToGrid(new SN.Vector3(0f, radius, 12f), out int tgx, out int tgz));
        Assert.True(grid.GetCell(tgx, tgz).IsWalkable, "Trigger colliders must not block navigation cells.");

        var start = SpherePoint(grid, -12f, 0f, radius);
        var goal = SpherePoint(grid, 12f, 0f, radius);
        var waypoints = new List<SN.Vector3>();

        Assert.True(grid.TryFindPath(start, goal, waypoints));
        Assert.True(waypoints.Count >= 3, "Expected detoured path around BoxCollider building.");

        var aabb = box.GetWorldAABB();
        foreach (var wp in waypoints)
        {
            bool insideBoxXZ = wp.X > aabb.Min.X + 0.05f && wp.X < aabb.Max.X - 0.05f
                            && wp.Z > aabb.Min.Z + 0.05f && wp.Z < aabb.Max.Z - 0.05f;
            Assert.False(insideBoxXZ, $"Waypoint {wp} cut inside BoxCollider building AABB ({aabb.Min}..{aabb.Max}).");
        }
    }

    [Fact]
    public void PlanetNavGrid_NeedsRecenterTriggersBeyondThreshold()
    {
        var grid = new PlanetNavGrid
        {
            GridSize = 15,
            CellSizeMeters = 2.0f,
            RecenterDistanceMeters = 10f
        };
        var center = SN.Vector3.Zero;
        const float radius = 200f;
        Assert.True(grid.NeedsRecenter(new SN.Vector3(0f, radius, 0f)));

        grid.BakeFromSampler(center, SN.Vector3.UnitY, radius, _ => new NavCellSample(radius));
        Assert.False(grid.NeedsRecenter(new SN.Vector3(3f, radius, 2f)));
        Assert.True(grid.NeedsRecenter(new SN.Vector3(14f, radius, 0f)));
    }

    [Fact]
    public void HerbivoreHerd_PrioritizesFleeOverWaterNightCohesionAndGraze()
    {
        var tree = PlanetFaunaBehaviors.BuildTree(FaunaArchetype.HerbivoreHerd);
        var bb = new Blackboard();
        var self = new SN.Vector3(0f, 100f, 0f);
        var herd = new SN.Vector3(4f, 100f, 0f);
        var water = new SN.Vector3(0f, 100f, 20f);
        var shelter = new SN.Vector3(-15f, 100f, 0f);
        var threat = new SN.Vector3(5f, 100f, 0f);

        bb.Set(FaunaBlackboardKeys.SelfPosition, self);
        bb.Set(FaunaBlackboardKeys.SurfaceUp, SN.Vector3.UnitY);
        bb.Set(FaunaBlackboardKeys.HerdCenter, herd);
        bb.Set(FaunaBlackboardKeys.IsNight, false);
        bb.Set(FaunaBlackboardKeys.Hunger01, 0.2f);
        bb.Set(FaunaBlackboardKeys.ThreatPosition, threat);
        bb.Set(FaunaBlackboardKeys.ThreatDistance, 50f);

        // 1. Calm daytime near herd -> Graze
        Assert.Equal(BTStatus.Success, tree.Tick(bb, 0.2f));
        Assert.Equal(FaunaActions.Graze, bb.GetString(FaunaBlackboardKeys.CurrentAction));
        Assert.True(bb.GetFloat(FaunaBlackboardKeys.DesiredSpeedScale) > 0f);

        // 2. Distant from HerdCenter -> HerdCohesion
        bb.Set(FaunaBlackboardKeys.HerdCenter, new SN.Vector3(35f, 100f, 0f));
        Assert.Equal(BTStatus.Success, tree.Tick(bb, 0.2f));
        Assert.Equal(FaunaActions.HerdCohesion, bb.GetString(FaunaBlackboardKeys.CurrentAction));
        Assert.Equal(new SN.Vector3(35f, 100f, 0f), bb.GetVector3(FaunaBlackboardKeys.MoveTarget));

        // 3. Nighttime -> SeekShelter when far from shelter, Rest once at shelter
        bb.Set(FaunaBlackboardKeys.IsNight, true);
        bb.Set(FaunaBlackboardKeys.ShelterPosition, shelter);
        Assert.Equal(BTStatus.Success, tree.Tick(bb, 0.2f));
        Assert.Equal(FaunaActions.SeekShelter, bb.GetString(FaunaBlackboardKeys.CurrentAction));
        Assert.Equal(shelter, bb.GetVector3(FaunaBlackboardKeys.MoveTarget));

        bb.Set(FaunaBlackboardKeys.SelfPosition, shelter);
        Assert.Equal(BTStatus.Success, tree.Tick(bb, 0.2f));
        Assert.Equal(FaunaActions.Rest, bb.GetString(FaunaBlackboardKeys.CurrentAction));
        Assert.Equal(0f, bb.GetFloat(FaunaBlackboardKeys.DesiredSpeedScale));

        // 4. Thirsty/hungry with known water -> SeekWater
        bb.Set(FaunaBlackboardKeys.SelfPosition, self);
        bb.Set(FaunaBlackboardKeys.Hunger01, 0.85f);
        bb.Set(FaunaBlackboardKeys.WaterPosition, water);
        Assert.Equal(BTStatus.Success, tree.Tick(bb, 0.2f));
        Assert.Equal(FaunaActions.SeekWater, bb.GetString(FaunaBlackboardKeys.CurrentAction));
        Assert.Equal(water, bb.GetVector3(FaunaBlackboardKeys.MoveTarget));

        // 5. Threat approaches -> Flee overrides water, night, cohesion, and grazing!
        bb.Set(FaunaBlackboardKeys.ThreatDistance, 6f);
        Assert.Equal(BTStatus.Success, tree.Tick(bb, 0.2f));
        Assert.Equal(FaunaActions.Flee, bb.GetString(FaunaBlackboardKeys.CurrentAction));
        Assert.True(bb.GetFloat(FaunaBlackboardKeys.DesiredSpeedScale) > 1.3f);
        var fleeTarget = bb.GetVector3(FaunaBlackboardKeys.MoveTarget);
        Assert.True(SN.Vector3.Dot(fleeTarget - self, self - threat) > 0f,
            "Flee MoveTarget must move away from ThreatPosition.");
    }

    [Fact]
    public void Predator_Nocturnal_Aquatic_BehaviorTreesTransitionProperly()
    {
        // Predator: Patrol -> Chase -> Rest on low stamina
        var predTree = PlanetFaunaBehaviors.BuildTree(FaunaArchetype.Predator);
        var predBb = new Blackboard();
        var self = new SN.Vector3(0f, 100f, 0f);
        var prey = new SN.Vector3(10f, 100f, 0f);
        predBb.Set(FaunaBlackboardKeys.SelfPosition, self);
        predBb.Set(FaunaBlackboardKeys.SurfaceUp, SN.Vector3.UnitY);
        predBb.Set(FaunaBlackboardKeys.Stamina01, 0.9f);
        predBb.Set(FaunaBlackboardKeys.ThreatPosition, prey);
        predBb.Set(FaunaBlackboardKeys.ThreatDistance, 40f);

        Assert.Equal(BTStatus.Success, predTree.Tick(predBb, 0.2f));
        Assert.Equal(FaunaActions.Patrol, predBb.GetString(FaunaBlackboardKeys.CurrentAction));

        predBb.Set(FaunaBlackboardKeys.ThreatDistance, 10f);
        Assert.Equal(BTStatus.Success, predTree.Tick(predBb, 0.2f));
        Assert.Equal(FaunaActions.Chase, predBb.GetString(FaunaBlackboardKeys.CurrentAction));
        Assert.Equal(prey, predBb.GetVector3(FaunaBlackboardKeys.MoveTarget));

        predBb.Set(FaunaBlackboardKeys.Stamina01, 0.1f);
        Assert.Equal(BTStatus.Success, predTree.Tick(predBb, 0.2f));
        Assert.Equal(FaunaActions.Rest, predBb.GetString(FaunaBlackboardKeys.CurrentAction));
        Assert.Equal(0f, predBb.GetFloat(FaunaBlackboardKeys.DesiredSpeedScale));

        // Nocturnal: Day -> Shelter/Rest, Night -> Forage, Threat -> Flee
        var nocTree = PlanetFaunaBehaviors.BuildTree(FaunaArchetype.Nocturnal);
        var nocBb = new Blackboard();
        nocBb.Set(FaunaBlackboardKeys.SelfPosition, self);
        nocBb.Set(FaunaBlackboardKeys.SurfaceUp, SN.Vector3.UnitY);
        nocBb.Set(FaunaBlackboardKeys.ShelterPosition, new SN.Vector3(-12f, 100f, 0f));
        nocBb.Set(FaunaBlackboardKeys.IsNight, false);
        nocBb.Set(FaunaBlackboardKeys.ThreatDistance, 50f);

        Assert.Equal(BTStatus.Success, nocTree.Tick(nocBb, 0.2f));
        Assert.Equal(FaunaActions.SeekShelter, nocBb.GetString(FaunaBlackboardKeys.CurrentAction));

        nocBb.Set(FaunaBlackboardKeys.IsNight, true);
        Assert.Equal(BTStatus.Success, nocTree.Tick(nocBb, 0.2f));
        Assert.Equal(FaunaActions.Forage, nocBb.GetString(FaunaBlackboardKeys.CurrentAction));

        nocBb.Set(FaunaBlackboardKeys.ThreatPosition, prey);
        nocBb.Set(FaunaBlackboardKeys.ThreatDistance, 5f);
        Assert.Equal(BTStatus.Success, nocTree.Tick(nocBb, 0.2f));
        Assert.Equal(FaunaActions.Flee, nocBb.GetString(FaunaBlackboardKeys.CurrentAction));

        // Aquatic: Calm -> SwimPatrol, Far from water -> SeekWater, Threat -> Flee
        var aqTree = PlanetFaunaBehaviors.BuildTree(FaunaArchetype.Aquatic);
        var aqBb = new Blackboard();
        aqBb.Set(FaunaBlackboardKeys.SelfPosition, self);
        aqBb.Set(FaunaBlackboardKeys.SurfaceUp, SN.Vector3.UnitY);
        aqBb.Set(FaunaBlackboardKeys.WaterPosition, new SN.Vector3(2f, 100f, 0f));
        aqBb.Set(FaunaBlackboardKeys.ThreatDistance, 50f);

        Assert.Equal(BTStatus.Success, aqTree.Tick(aqBb, 0.2f));
        Assert.Equal(FaunaActions.SwimPatrol, aqBb.GetString(FaunaBlackboardKeys.CurrentAction));

        aqBb.Set(FaunaBlackboardKeys.WaterPosition, new SN.Vector3(45f, 100f, 0f));
        Assert.Equal(BTStatus.Success, aqTree.Tick(aqBb, 0.2f));
        Assert.Equal(FaunaActions.SeekWater, aqBb.GetString(FaunaBlackboardKeys.CurrentAction));

        aqBb.Set(FaunaBlackboardKeys.ThreatPosition, new SN.Vector3(-4f, 100f, 0f));
        aqBb.Set(FaunaBlackboardKeys.ThreatDistance, 4f);
        Assert.Equal(BTStatus.Success, aqTree.Tick(aqBb, 0.2f));
        Assert.Equal(FaunaActions.Flee, aqBb.GetString(FaunaBlackboardKeys.CurrentAction));
        Assert.True(aqBb.GetFloat(FaunaBlackboardKeys.DesiredSpeedScale) > 1.5f);
    }

    [Fact]
    public void ResolveArchetype_HandlesAquaticTagsAndOverridesWithoutHardcodedSpecies()
    {
        Assert.Equal(FaunaArchetype.Aquatic, PlanetFaunaBehaviors.ResolveArchetype(isAquatic: true, "Auto"));
        Assert.Equal(FaunaArchetype.HerbivoreHerd, PlanetFaunaBehaviors.ResolveArchetype(isAquatic: false, ""));
        // Only exact authored values count; partial matches and numbers are ignored.
        Assert.Null(PlanetFaunaBehaviors.ParseArchetype("ApexPredatorWolf"));
        Assert.Null(PlanetFaunaBehaviors.ParseArchetype("1"));
        // Aquatic hunters keep their aggression.
        Assert.Equal(FaunaArchetype.Predator, PlanetFaunaBehaviors.ResolveArchetype(
            isAquatic: true, "", explicitOverride: null, hasCombatAttack: true));
        Assert.Equal(FaunaArchetype.Predator, PlanetFaunaBehaviors.ResolveArchetype(isAquatic: false, "Predator"));
        Assert.Equal(FaunaArchetype.Nocturnal, PlanetFaunaBehaviors.ResolveArchetype(isAquatic: false, "Nocturnal"));
        Assert.Equal(FaunaArchetype.Predator, PlanetFaunaBehaviors.ResolveArchetype(
            isAquatic: false, "Zorgling", explicitOverride: FaunaArchetype.Predator));
        Assert.Equal(FaunaArchetype.Nocturnal, PlanetFaunaBehaviors.ResolveArchetype(
            isAquatic: false, "Zorgling", explicitOverride: null, isDiurnal: false));
    }

    static float PathLength(List<SN.Vector3> pts)
    {
        float sum = 0f;
        for (int i = 1; i < pts.Count; i++)
            sum += SN.Vector3.Distance(pts[i - 1], pts[i]);
        return sum;
    }
}
