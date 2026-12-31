using System.Reflection;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using Xunit;
using V = System.Numerics.Vector3;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class PlanetLandmarkWalkingTests : IDisposable
{
    const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static readonly MethodInfo Move = typeof(RigidbodyPlayer).GetMethod("MoveGroundedOnPlanet", Hidden)!;
    static readonly MethodInfo Bind = typeof(PlanetLifeStreaming).GetMethod("EnsureLandmarkColliders", Hidden)!;
    static readonly MethodInfo FaunaBlocked = typeof(PlanetFaunaTableBehavior).GetMethod("LandmarkBlocksMove", Hidden)!;

    public PlanetLandmarkWalkingTests() => SceneService.Clear();
    public void Dispose() => SceneService.Clear();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StepsThroughDoorBothWaysWhileWallsAndGlassStaySolid(bool tilted)
    {
        var (world, center) = AddHouse(2.26f, tilted);
        var controller = new RigidbodyPlayer { StepUpMax = 0.5f };
        var inside = Walk(controller, world, center, new V(0, 1, -0.75f), 0.06f, 35);
        Assert.True(inside.Z > 1f, $"Did not cross the sill: {inside}");
        Assert.InRange(inside.Y, 1.18f, 1.23f);
        inside = Walk(controller, world, center, inside, 0f, 12);
        Assert.InRange(inside.Y, 1.18f, 1.23f);
        var outside = Walk(controller, world, center, inside, -0.06f, 40);
        Assert.True(outside.Z < -0.7f, $"Did not exit: {outside}");
        Assert.InRange(outside.Y, 0.997f, 1.003f);

        foreach (float x in new[] { -2f, 2f })
        {
            var blocked = Walk(controller, world, center, new V(x, 1, -0.75f), 0.2f, 12);
            Assert.True(blocked.Z < -0.35f, $"Passed through {(x < 0f ? "wall" : "glass")}: {blocked}");
            Assert.InRange(blocked.Y, 0.997f, 1.023f);
        }
    }

    [Theory]
    [InlineData(2.16f, 0.50f)] // The head cannot fit once the capsule is on the raised floor.
    [InlineData(2.26f, 0.10f)] // The sill exceeds the player's configured climb height.
    public void DoesNotStepThroughLowLintelOrOversizeSill(float lintel, float maxStep)
    {
        var (world, center) = AddHouse(lintel, tilted: false);
        var blocked = Walk(new RigidbodyPlayer { StepUpMax = maxStep }, world, center, new V(0, 1, -0.75f), 0.06f, 40);
        Assert.True(blocked.Z < 0f, $"Entered without enough clearance: {blocked}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FaunaCapsuleCannotCrossLandmarkWallsOrGlass(bool tilted)
    {
        var (world, _) = AddHouse(2.26f, tilted);
        bool Blocked(V localFrom, V localTo, float radius, float height, float centerHeight)
        {
            var from = V.Transform(localFrom, world);
            var to = V.Transform(localTo, world);
            var up = V.Normalize(V.TransformNormal(V.UnitY, world));
            return (bool)FaunaBlocked.Invoke(null, [from, to, up, radius, height, centerHeight])!;
        }

        Assert.True(Blocked(new(-2f, 0, -0.75f), new(-2f, 0, 0.75f), 0.4f, 1.1f, 0.5f));
        Assert.True(Blocked(new(2f, 0, -0.75f), new(2f, 0, 0.75f), 0.4f, 1.1f, 0.5f));
        // Fauna do not navigate interiors; even a small animal turns at the raised entry sill.
        Assert.True(Blocked(new(0, 0, -0.75f), new(0, 0, 0.75f), 0.3f, 1.1f, 0.55f));
        Assert.True(Blocked(new(0, 0, -0.75f), new(0, 0, 0.75f), 0.75f, 2.4f, 1.1f));
    }

    static V Walk(RigidbodyPlayer controller, System.Numerics.Matrix4x4 world, V center, V local, float delta, int ticks)
    {
        Assert.True(System.Numerics.Matrix4x4.Invert(world, out var inv));
        V pos = V.Transform(local, world);
        for (int i = 0; i < ticks; i++)
        {
            var stand = V.Transform(new V(local.X, 1f, local.Z + delta), world);
            pos = (V)Move.Invoke(controller, [pos, stand, center, 0.4f, 1f])!;
            local = V.Transform(pos, inv);
        }
        return local;
    }

    static (System.Numerics.Matrix4x4 World, V Center) AddHouse(float lintel, bool tilted)
    {
        var house = new GameObject("Streamed house");
        if (tilted)
        {
            house.Transform.Position = new Vector3(250f, 400f, 160f);
            house.Transform.Rotation = new Vector3(28f, 0f, 42f);
        }
        var v = new List<V>();
        var tris = new List<int>();
        void Quad(V a, V b, V c, V d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            tris.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        void Facade(float x0, float x1, float y0, float y1) =>
            Quad(new(x0, y0, 0), new(x1, y0, 0), new(x1, y1, 0), new(x0, y1, 0));
        const float sill = 0.19f;
        Facade(-30, 30, -0.35f, sill);
        Facade(-30, -0.62f, sill, 5);
        Facade(-0.62f, 0.62f, lintel, 5);
        Facade(0.62f, 1.4f, sill, 5);
        Facade(2.6f, 30, sill, 5);
        Quad(new(-30, sill, 0), new(30, sill, 0), new(30, sill, 5), new(-30, sill, 5));
        house.AddBehavior(new MeshFilter { Mesh = new Mesh(v.ToArray(), [], tris.ToArray()) });
        v.Clear();
        tris.Clear();
        Facade(1.4f, 2.6f, sill, 5);
        house.AddBehavior(new MeshFilter { Mesh = new Mesh(v.ToArray(), [], tris.ToArray()) });
        Bind.Invoke(null, [house]);
        SceneService.Add(house);
        Assert.Equal(2, house.Behaviors.OfType<MeshCollider>().Single().EnumerateTargetMeshesWorld().Count());
        var world = SceneGraphUtil.AccumulateWorld(house);
        return (world, V.Transform(new V(0, -5000, 0), world));
    }

    [Fact]
    public void LandmarkPoiAnchors_FillInlandSlotsWhenContinentsExist()
    {
        var poi = new Game_Engine.Core.Biome.Graph.LandmarkPoiRecipe
        {
            PoiId = "TestHouse",
            MaxCount = 24,
            MinSpacing = 120f,
            FlattenRadius = 60f,
            Seed = 1001
        };

        // Without continents: exact deterministic count
        var cfgNoCont = new Game_Engine.Core.Planet.PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            GeologyNoise = new Game_Engine.Core.Noise.SimplexNoise(42 + 11000)
        };
        var plainAnchors = Game_Engine.Core.Planet.PlanetSurfaceUtility.GetLandmarkPoiAnchors(cfgNoCont, poi, 0);
        Assert.Equal(24, plainAnchors.Length);

        // With continents: ocean anchors are replaced with inland anchors so authored MaxCount lands on continents
        var cfgCont = new Game_Engine.Core.Planet.PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            GeologyNoise = new Game_Engine.Core.Noise.SimplexNoise(42 + 11000),
            Continents =
            [
                new Game_Engine.Core.Biome.Graph.ContinentRecipe
                {
                    Frequency = 1.6f,
                    Threshold = 0.45f,
                    Strength = 1.0f,
                    Seed = 7
                }
            ]
        };
        var inlandAnchors = Game_Engine.Core.Planet.PlanetSurfaceUtility.GetLandmarkPoiAnchors(cfgCont, poi, 0);
        Assert.Equal(24, inlandAnchors.Length);
        int inlandCount = inlandAnchors.Count(d => !Game_Engine.Core.Planet.PlanetSurfaceUtility.IsOceanBasinColumn(cfgCont, d));
        Assert.Equal(24, inlandCount);

        // Every original inland anchor from the primary scatter is preserved so existing baked pads remain aligned
        var primaryInland = plainAnchors.Where(d => !Game_Engine.Core.Planet.PlanetSurfaceUtility.IsOceanBasinColumn(cfgCont, d)).ToArray();
        Assert.NotEmpty(primaryInland);
        for (int i = 0; i < primaryInland.Length; i++)
            Assert.True(V.Distance(primaryInland[i], inlandAnchors[i]) < 1e-5f);
    }

    [Fact]
    public void LandmarkPoi_SelfHealsRecipeFromPlanetConfigAndMarksRuntimeGenerated()
    {
        var poi = new Game_Engine.Core.Biome.Graph.LandmarkPoiRecipe
        {
            PoiId = "TestPoi",
            PrefabPath = "nonexistent_poi_test.fbx",
            MaxCount = 8,
            Seed = 42
        };
        var planetGo = new GameObject("TestPlanet");
        var pt = new PlanetTerrain { Radius = 500f, Seed = 42, EnableWater = false };
        planetGo.AddBehaviorForDeserialization(pt);
        // Set up minimal Config on PlanetTerrain without baking a cubemap
        var cfgField = typeof(PlanetTerrain).GetField("_config", Hidden)!;
        var cfg = new Game_Engine.Core.Planet.PlanetConfig
        {
            Radius = 500f,
            Seed = 42,
            LandmarkPois = [poi],
            GeologyNoise = new Game_Engine.Core.Noise.SimplexNoise(42 + 11000)
        };
        cfgField.SetValue(pt, cfg);

        var life = new PlanetLifeStreaming();
        planetGo.AddBehavior(life);
        // OnEnable should self-sync _landmarkPois from PlanetTerrain.Config even when BindRecipe was never called
        Assert.Equal(1, life.BoundPoiCount);
        Assert.Equal(0, life.ActivePoiCount);

        // Scene serialization must always skip IsRuntimeGenerated children (used for streamed POIs)
        var runtimePoi = new GameObject("TestPoi_0_0") { IsRuntimeGenerated = true };
        planetGo.AddChild(runtimePoi);
        Assert.True(SceneSerialization.IsGeneratedChild(runtimePoi));
    }

    [Fact]
    public void FaunaCapsule_IsMeasuredDynamicallyFromMeshBoundsWithoutSpeciesNames()
    {
        static GameObject MakeBoxModel(string name, float sx, float sy, float sz, float scale = 1f)
        {
            var go = new GameObject(name);
            go.Transform.Scale = new Vector3(scale, scale, scale);
            float hx = sx * 0.5f, hz = sz * 0.5f;
            var verts = new[]
            {
                new V(-hx, 0f, -hz), new V(hx, 0f, -hz), new V(hx, sy, -hz), new V(-hx, sy, -hz),
                new V(-hx, 0f,  hz), new V(hx, 0f,  hz), new V(hx, sy,  hz), new V(-hx, sy,  hz),
            };
            go.AddBehavior(new MeshFilter { Mesh = new Mesh(verts, [], [0, 1, 2, 4, 5, 6]) });
            return go;
        }

        // Small custom creature vs large custom creature — both use non-real species names.
        var small = MakeBoxModel("Zorgling", 0.4f, 0.5f, 0.6f);
        Assert.True(PlanetFaunaTableBehavior.MeasureModelCapsule(small, out float sr, out float sh, out float sc));
        Assert.InRange(sr, 0.15f, 0.35f);
        Assert.InRange(sh, 0.45f, 0.7f);
        Assert.InRange(sc, 0.2f, 0.4f);

        var large = MakeBoxModel("GoliathBeast", 1.8f, 3.0f, 2.4f);
        Assert.True(PlanetFaunaTableBehavior.MeasureModelCapsule(large, out float lr, out float lh, out float lc));
        Assert.True(lr > sr * 3f, $"Expected large creature radius ({lr}) >> small ({sr})");
        Assert.InRange(lh, 2.8f, 3.2f);
        Assert.InRange(lc, 1.3f, 1.7f);

        // Scaling the model scales the fitted capsule automatically.
        var scaled = MakeBoxModel("ScaledCritter", 0.5f, 0.8f, 0.5f, scale: 3f);
        Assert.True(PlanetFaunaTableBehavior.MeasureModelCapsule(scaled, out float xr, out float xh, out _));
        Assert.InRange(xr, 0.7f, 0.9f);
        Assert.InRange(xh, 2.2f, 2.6f);
    }

    [Fact]
    public void FaunaAquaticHabitat_ResolvesDynamicallyFromBiomeSpawnWaterAndOverride()
    {
        var customBiomes = new[]
        {
            new Game_Engine.Core.Biome.BiomeDefinition { Name = "AlienSea", SpawnWater = true },
            new Game_Engine.Core.Biome.BiomeDefinition { Name = "PurpleSteppe", SpawnWater = false },
        };

        // Custom creature targeting a custom water biome is automatically aquatic (no hardcoded species names)
        var seaLayer = new Game_Engine.Core.Biome.Graph.FaunaLayerRecipe
        {
            SpeciesId = "SpaceLeviathan",
            TargetBiome = "AlienSea",
            BiomeMask = "AlienSea"
        };
        Assert.True(PlanetFaunaTableBehavior.ResolveIsAquatic(seaLayer, ["AlienSea"], customBiomes));

        // Same creature with explicit Land override stays land
        seaLayer.Habitat = "Land";
        Assert.False(PlanetFaunaTableBehavior.ResolveIsAquatic(seaLayer, ["AlienSea"], customBiomes));

        // Custom creature on land biome is not aquatic unless Habitat = "Aquatic"
        var landLayer = new Game_Engine.Core.Biome.Graph.FaunaLayerRecipe
        {
            SpeciesId = "SharkWalker", // contains "shark", but lives on a land biome -> must NOT be forced aquatic!
            TargetBiome = "PurpleSteppe",
            BiomeMask = "PurpleSteppe"
        };
        Assert.False(PlanetFaunaTableBehavior.ResolveIsAquatic(landLayer, ["PurpleSteppe"], customBiomes));
        landLayer.Habitat = "Aquatic";
        Assert.True(PlanetFaunaTableBehavior.ResolveIsAquatic(landLayer, ["PurpleSteppe"], customBiomes));
    }

    [Fact]
    public void LandmarkColliders_RespectDynamicPassThroughTokensAndTriggers()
    {
        var bindTokens = typeof(PlanetLifeStreaming).GetMethod("EnsureLandmarkCollidersForTokens", Hidden)!;
        var root = new GameObject("Ruins");
        var wall = new GameObject("Wall");
        wall.AddBehavior(new MeshFilter { Mesh = Mesh.CreateCube() });
        var archway = new GameObject("StoneArchway");
        archway.AddBehavior(new MeshFilter { Mesh = Mesh.CreateCube() });
        var triggerZone = new GameObject("PortalFrame");
        triggerZone.AddBehavior(new MeshFilter { Mesh = Mesh.CreateCube() });
        triggerZone.AddBehavior(new BoxCollider { IsTrigger = true });
        root.AddChild(wall);
        root.AddChild(archway);
        root.AddChild(triggerZone);
        SceneService.Add(root);

        bindTokens.Invoke(null, [root, "door, archway"]);

        Assert.Contains(wall.Behaviors, b => b is MeshCollider);
        Assert.DoesNotContain(archway.Behaviors, b => b is MeshCollider);
        Assert.DoesNotContain(triggerZone.Behaviors, b => b is MeshCollider);
        Assert.True(LandmarkSolid.IsOn(root));
    }

    [Fact]
    public void FaunaSurfaceBiomes_ExcludesWaterBiomesOnDryLandAndKeepsLandTransitionBiomes()
    {
        var ocean = new Game_Engine.Core.Biome.BiomeDefinition { Name = "Ocean", BiomeIndex = 0, SpawnWater = true };
        var beach = new Game_Engine.Core.Biome.BiomeDefinition { Name = "Beach", BiomeIndex = 1, SpawnWater = false };
        var grass = new Game_Engine.Core.Biome.BiomeDefinition { Name = "Grassland", BiomeIndex = 2, SpawnWater = false };
        var forest = new Game_Engine.Core.Biome.BiomeDefinition { Name = "Forest", BiomeIndex = 3, SpawnWater = false };

        var blends = new[]
        {
            new Game_Engine.Core.Biome.BiomeBlend { Biome = ocean, Weight = 0.55f },
            new Game_Engine.Core.Biome.BiomeBlend { Biome = beach, Weight = 0.25f },
            new Game_Engine.Core.Biome.BiomeBlend { Biome = grass, Weight = 0.14f },
            new Game_Engine.Core.Biome.BiomeBlend { Biome = forest, Weight = 0.06f },
        };

        var dry = new List<Game_Engine.Core.Biome.BiomeDefinition>();
        PlanetFaunaTableBehavior.CollectFilteredBlends(blends, allowUnderwater: false, dry);
        Assert.DoesNotContain(ocean, dry);
        Assert.Contains(beach, dry);
        Assert.Contains(grass, dry);
        Assert.Contains(forest, dry); // 0.06 / 0.45 = 13.3% >= 12% of non-water weight

        var wet = new List<Game_Engine.Core.Biome.BiomeDefinition>();
        PlanetFaunaTableBehavior.CollectFilteredBlends(blends, allowUnderwater: true, wet);
        Assert.Equal(ocean, wet[0]);
    }

    [Fact]
    public void FaunaStreamingCells_ScaleWithPlanetRadiusToKeepConsistentCellSize()
    {
        Assert.Equal(18, PlanetFaunaTableBehavior.ResolveStreamingCellsPerEdge(18, 1000f));
        Assert.Equal(180, PlanetFaunaTableBehavior.ResolveStreamingCellsPerEdge(18, 10000f));
        float cell1k = (MathF.PI * 0.5f * 1000f) / PlanetFaunaTableBehavior.ResolveStreamingCellsPerEdge(18, 1000f);
        float cell10k = (MathF.PI * 0.5f * 10000f) / PlanetFaunaTableBehavior.ResolveStreamingCellsPerEdge(18, 10000f);
        Assert.InRange(MathF.Abs(cell10k - cell1k), 0f, 1f);
    }

    [Fact]
    public void LandmarkBiomeAllowed_AcceptsConfirmedDryLandWhenOceanBlendsAtLowAltitude()
    {
        var ocean = new Game_Engine.Core.Biome.BiomeDefinition { Name = "Ocean", BiomeIndex = 0, SpawnWater = true };
        var grass = new Game_Engine.Core.Biome.BiomeDefinition { Name = "Grassland", BiomeIndex = 2, SpawnWater = false };
        var blends = new[]
        {
            new Game_Engine.Core.Biome.BiomeBlend { Biome = ocean, Weight = 0.60f },
            new Game_Engine.Core.Biome.BiomeBlend { Biome = grass, Weight = 0.40f },
        };

        Assert.False(PlanetLifeStreaming.LandmarkBiomeAllowed("", blends, confirmedDryLand: false));
        Assert.True(PlanetLifeStreaming.LandmarkBiomeAllowed("", blends, confirmedDryLand: true));
        Assert.True(PlanetLifeStreaming.LandmarkBiomeAllowed("Grassland", blends, confirmedDryLand: true));
        Assert.False(PlanetLifeStreaming.LandmarkBiomeAllowed("Desert", blends, confirmedDryLand: true));
    }

    [Fact]
    public void LargePlanetPoiCells_ActivateAboveReferenceRadiusAndAreDeterministic()
    {
        var small = new Game_Engine.Core.Planet.PlanetConfig { Radius = 1000f };
        var large = new Game_Engine.Core.Planet.PlanetConfig { Radius = 10000f };
        Assert.False(PlanetLifeStreaming.UsesLargePlanetPoiCells(small));
        Assert.True(PlanetLifeStreaming.UsesLargePlanetPoiCells(large));

        var house = new Game_Engine.Core.Biome.Graph.LandmarkPoiRecipe { PoiId = "House", MaxCount = 28, MinSpacing = 120f, Seed = 1001 };
        var rare = new Game_Engine.Core.Biome.Graph.LandmarkPoiRecipe { PoiId = "Temple", MaxCount = 4, MinSpacing = 120f, Seed = 2002 };
        float houseCell = PlanetLifeStreaming.PoiCellSpacingMeters(house);
        float rareCell = PlanetLifeStreaming.PoiCellSpacingMeters(rare);
        Assert.InRange(houseCell, 480f, 620f);
        Assert.True(rareCell > houseCell * 2f);

        int edge = PlanetLifeStreaming.PoiCellsPerEdge(10000f, houseCell);
        var a0 = PlanetLifeStreaming.PoiCellCandidateDir(0, house.Seed, 2, 10, 12, edge, 0);
        var a0Repeat = PlanetLifeStreaming.PoiCellCandidateDir(0, house.Seed, 2, 10, 12, edge, 0);
        var a1 = PlanetLifeStreaming.PoiCellCandidateDir(0, house.Seed, 2, 10, 12, edge, 1);
        var neighbor = PlanetLifeStreaming.PoiCellCandidateDir(0, house.Seed, 2, 11, 12, edge, 0);

        Assert.Equal(a0, a0Repeat);
        Assert.InRange(a0.Length(), 0.999f, 1.001f);
        Assert.NotEqual(a0, a1);
        Assert.NotEqual(a0, neighbor);
    }

    [Theory]
    [InlineData(-4f, 0f)]   // center-pivoted mesh
    [InlineData(5f, 1.8f)]  // mesh whose lowest vertex sits above its pivot + slope sink
    public void SeatLandmarkOnCrust_IsIdempotentAcrossRepeatedLodReseats(float meshMinY, float extraSink)
    {
        var go = new GameObject("House") { IsRuntimeGenerated = true, HideInHierarchy = true };
        var verts = new[]
        {
            new V(-5f, meshMinY, -5f), new V(5f, meshMinY, -5f),
            new V(5f, meshMinY + 8f, 5f), new V(-5f, meshMinY + 8f, 5f)
        };
        go.AddBehavior(new MeshFilter { Mesh = new Mesh(verts, [], [0, 1, 2, 0, 2, 3]) });

        var up = V.UnitY;
        var crust1 = new V(0f, 10020f, 0f);
        PlanetLifeStreaming.SeatLandmarkOnCrust(go, crust1, up, extraSink);
        double firstY = go.Transform.Position.Y;

        // Re-seating at the same or slightly refined crust must keep the lowest vertex at crust - 0.35 - extraSink.
        PlanetLifeStreaming.SeatLandmarkOnCrust(go, crust1, up, extraSink);
        Assert.InRange(go.Transform.Position.Y, firstY - 1e-3, firstY + 1e-3);
        Assert.InRange(go.Transform.Position.Y + meshMinY, 10020.0 - 0.35 - extraSink - 1e-3, 10020.0 - 0.35 - extraSink + 1e-3);

        var crust2 = new V(0f, 10019.2f, 0f);
        PlanetLifeStreaming.SeatLandmarkOnCrust(go, crust2, up, extraSink);
        Assert.InRange(go.Transform.Position.Y + meshMinY, 10019.2 - 0.35 - extraSink - 1e-3, 10019.2 - 0.35 - extraSink + 1e-3);

        // Hidden runtime POIs must not appear in the parent's Hierarchy tree.
        var planet = new GameObject("Planet");
        planet.AddChild(go);
        Assert.DoesNotContain(go, planet.HierarchyChildren);
    }

    [Fact]
    public void RuntimeLandmarkPad_FlattensSlopedTerrainAroundBuildingAndBlendsSmoothly()
    {
        var cfg = new Game_Engine.Core.Planet.PlanetConfig { Radius = 10000f, Seed = 42 };
        var center = V.Normalize(new V(0.2f, 0.9f, 0.35f));
        var tangent = V.Normalize(V.Cross(V.UnitX, center));

        var (flatM, outerM) = PlanetLifeStreaming.ComputeLandmarkPadRadii(18f, 160f);
        Assert.InRange(flatM, 25f, 70f);
        Assert.True(outerM > flatM * 1.4f);

        float flatAng = flatM / cfg.Radius;
        float outerAng = outerM / cfg.Radius;
        const float padH = 250f;
        cfg.SetRuntimeLandmarkPad(new Game_Engine.Core.Planet.PlanetConfig.RuntimeLandmarkPad("poi:0:c", center, padH, flatAng, outerAng));
        Assert.Equal(1, cfg.RuntimeLandmarkPads.Length);
        Assert.Equal(1, cfg.RuntimeLandmarkPadVersion);

        // Inside the flat pad (e.g. 20 m uphill/downhill from center), any sloped terrain flattens to exact padH.
        var uphill = V.Normalize(center + tangent * (20f / cfg.Radius));
        var downhill = V.Normalize(center - tangent * (20f / cfg.Radius));
        Assert.Equal(padH, Game_Engine.Core.Planet.PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(cfg, center, 250f), 3);
        Assert.Equal(padH, Game_Engine.Core.Planet.PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(cfg, uphill, 258f), 3);
        Assert.Equal(padH, Game_Engine.Core.Planet.PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(cfg, downhill, 242f), 3);

        // Mid-transition between flatM and outerM blends smoothly between padH and surrounding hillside.
        var mid = V.Normalize(center + tangent * ((flatM + outerM) * 0.5f / cfg.Radius));
        float blended = Game_Engine.Core.Planet.PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(cfg, mid, 260f);
        Assert.InRange(blended, 252f, 258f);

        // Outside outerM is untouched.
        var far = V.Normalize(center + tangent * ((outerM + 20f) / cfg.Radius));
        Assert.Equal(270f, Game_Engine.Core.Planet.PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(cfg, far, 270f), 3);

        // Removing the pad restores original height and bumps version.
        Assert.True(cfg.RemoveRuntimeLandmarkPad("poi:0:c"));
        Assert.Empty(cfg.RuntimeLandmarkPads);
        Assert.Equal(2, cfg.RuntimeLandmarkPadVersion);
        Assert.Equal(258f, Game_Engine.Core.Planet.PlanetSurfaceUtility.ApplyRuntimeLandmarkPads(cfg, uphill, 258f), 3);
    }
}
