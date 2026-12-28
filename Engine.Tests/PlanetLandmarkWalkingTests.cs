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
}
