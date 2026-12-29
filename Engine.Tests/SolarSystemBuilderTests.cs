using Game_Engine.Core;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Component;
using Game_Engine.Core.Planet;
using Xunit;
using V = System.Numerics.Vector3;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class SolarSystemBuilderTests : IDisposable
{
    public SolarSystemBuilderTests() => SceneService.Clear();
    public void Dispose() => SceneService.Clear();

    [Fact]
    public void CreatePlanetMoonStarBelt_AreClassifiedByScanScene()
    {
        var star = SolarSystemBuilder.CreateStar("Sol", new V(-6000, 3000, -4000), LightType.Directional, 1.2f, 5800f);
        var planet = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "Terra",
            Archetype = PlanetArchetype.TemperateOcean,
            Radius = 1000f,
            Seed = 42,
            WorldPosition = V.Zero,
            AddAtmosphere = true,
            AddPlayerSpawner = true
        });
        var moonPos = SolarSystemBuilder.SuggestMoonPosition(planet, 250f);
        var moon = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "Luna",
            Archetype = PlanetArchetype.RockyMoon,
            Radius = 250f,
            Seed = 99,
            WorldPosition = moonPos,
            AddAtmosphere = false,
            AddWeather = false,
            AddVegetation = false,
            Parent = planet
        });
        var belt = SolarSystemBuilder.CreateAsteroidBelt("Belt", new V(4500, 0, 1200), count: 40, fieldRadius: 500f);

        var snap = SolarSystemBuilder.ScanScene();
        Assert.Contains(star, snap.Stars);
        Assert.Contains(planet, snap.Planets);
        Assert.Contains(moon, snap.Planets);
        Assert.Contains(belt, snap.AsteroidBelts);
        Assert.Single(snap.Spawners);
        Assert.True(V.Distance(SceneGraphUtil.AccumulateWorld(moon).Translation, V.Zero) > 2000f);
    }

    [Fact]
    public void SuggestNextOrbitPosition_AvoidsOverlappingExistingPlanets()
    {
        SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "Inner",
            Radius = 1000f,
            WorldPosition = V.Zero,
            AddAtmosphere = false,
            AddWeather = false,
            AddVegetation = false
        });
        var nextPos = SolarSystemBuilder.SuggestNextOrbitPosition(1200f);
        Assert.True(nextPos.Length() >= 1000f + 1200f + 1600f, $"Orbit position {nextPos} too close to inner planet");
    }

    [Fact]
    public void GeneratePresetSystem_PopulatesCompletePlayableSystem()
    {
        var created = SolarSystemBuilder.GeneratePresetSystem(SolarSystemPreset.BinaryHorizon, clearExistingBodies: true);
        Assert.NotEmpty(created);

        var snap = SolarSystemBuilder.ScanScene();
        Assert.Equal(2, snap.Stars.Count);
        Assert.True(snap.Planets.Count >= 3);
        Assert.Single(snap.AsteroidBelts);
        Assert.NotNull(snap.SkyboxObject);
        Assert.NotEmpty(snap.Cameras);
        Assert.NotEmpty(snap.Spawners);
        Assert.True(SolarSystemBuilder.ComputeRecommendedFarClip(snap) >= 8000f);
    }

    [Fact]
    public void PlaceObjectOnPlanetSurface_PositionsAtCrustAndAlignsUp()
    {
        var planet = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "OutpostWorld",
            Radius = 500f,
            WorldPosition = new V(1000, 0, 0),
            AddAtmosphere = false,
            AddWeather = false,
            AddVegetation = false
        });

        var outpost = SolarSystemBuilder.PlaceObjectOnPlanetSurface(
            planet, "Beacon", latitudeDeg: 30f, longitudeDeg: 45f, heightOffset: 2f, primitiveKind: "Cube");

        Assert.NotNull(outpost);
        Assert.Same(planet, outpost!.Parent);
        var localPos = new V((float)outpost.Transform.Position.X, (float)outpost.Transform.Position.Y, (float)outpost.Transform.Position.Z);
        Assert.True(localPos.Length() > 450f, $"Expected outpost on crust near R=500, got {localPos.Length()}");
        var localW = TransformUtil.WorldFromTransform(outpost.Transform);
        var localUp = V.Normalize(new V(localW.M21, localW.M22, localW.M23));
        float align = V.Dot(localUp, V.Normalize(localPos));
        Assert.True(align > 0.99f, $"Expected outpost up aligned with planet radial, dot={align}");
    }

    [Fact]
    public void CreateNewBiomeGraphFile_WritesValidLoadableGraph()
    {
        string prevDir = Directory.GetCurrentDirectory();
        string tmp = Path.Combine(Path.GetTempPath(), "ge_ss_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            Directory.SetCurrentDirectory(tmp);
            var (rel, abs) = SolarSystemBuilder.CreateNewBiomeGraphFile("TestVolcanic", PlanetArchetype.VolcanicWorld);
            Assert.True(File.Exists(abs));
            Assert.EndsWith(".biomegraph", rel, StringComparison.OrdinalIgnoreCase);

            var loaded = BiomeGraph.LoadFromFile(abs);
            var compiled = loaded.Compile();
            Assert.NotEmpty(compiled.Layers);
            Assert.NotEmpty(compiled.Volcanoes);
            Assert.NotEmpty(compiled.LavaRivers);
        }
        finally
        {
            Directory.SetCurrentDirectory(prevDir);
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void PlanetTerrainFields_SyncLiveConfigAndRebuildPreserveEdits()
    {
        var planet = SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "EditableWorld",
            Radius = 1000f,
            Seed = 42,
            AddAtmosphere = true,
            AddWeather = false,
            AddVegetation = false
        });
        var pt = planet.Behaviors.OfType<PlanetTerrain>().Single();
        var atmo = planet.Behaviors.OfType<PlanetAtmosphere>().Single();

        // Live lightweight config sync (LOD, chunks, water toggle)
        pt.MaxLodDepth = 8;
        pt.LodDistanceMultiplier = 6.5f;
        pt.MaxActiveChunks = 200;
        pt.EnableWater = false;
        pt.SyncLiveConfig(updateWater: true);

        Assert.Equal(8, pt.Config!.MaxLodDepth);
        Assert.Equal(6.5f, pt.Config.LodDistanceMultiplier);
        Assert.Equal(200, pt.Config.MaxActiveChunks);
        if (pt.WaterGO != null) Assert.False(pt.WaterGO.Enabled);

        // Full rebuild preserves edited Radius, Seed, RidgeStrength, TemperatureBias
        pt.Radius = 1400f;
        pt.Seed = 777;
        pt.RidgeStrength = 0.65f;
        pt.TemperatureBias = -0.35f;
        pt.RebuildFromSettings();

        Assert.Equal(1400f, pt.Config!.Radius);
        Assert.Equal(777, pt.Config.Seed);
        Assert.Equal(0.65f, pt.Config.RidgeStrength);
        Assert.Equal(-0.35f, pt.Config.TemperatureBias);

        // Atmosphere live preview updates sun direction from TimeOfDay outside Play mode
        atmo.EnableDayNightCycle = true;
        atmo.TimeOfDay = 0.0f;
        atmo.RefreshPreviewState();
        var sunNoon = new V(atmo.SunDirectionX, atmo.SunDirectionY, atmo.SunDirectionZ);
        atmo.TimeOfDay = 0.5f;
        atmo.RefreshPreviewState();
        var sunMidnight = new V(atmo.SunDirectionX, atmo.SunDirectionY, atmo.SunDirectionZ);
        Assert.True(V.Distance(sunNoon, sunMidnight) > 0.25f);
    }

    [Fact]
    public void PresetSystems_HaveNo3DOverlaps_AndResolveOverlapsSeparatesBodies()
    {
        foreach (var preset in Enum.GetValues<SolarSystemPreset>())
        {
            SceneService.Clear();
            SolarSystemBuilder.GeneratePresetSystem(preset, clearExistingBodies: true);
            var snap = SolarSystemBuilder.ScanScene();
            var overlaps = SolarSystemBuilder.FindOverlappingBodies(snap);
            Assert.True(overlaps.Count == 0, $"Preset {preset} had {overlaps.Count} overlapping bodies: {string.Join(", ", overlaps.Select(o => o.Name))}");

            // Parented moons must report world center including their parent planet's translation
            foreach (var p in snap.Planets)
            {
                var pt = p.Behaviors.OfType<PlanetTerrain>().Single();
                var expected = SceneGraphUtil.AccumulateWorld(p).Translation;
                Assert.True(V.Distance(pt.GetWorldCenter(), expected) < 0.01f,
                    $"Planet '{p.Name}' GetWorldCenter {pt.GetWorldCenter()} != AccumulateWorld {expected}");
            }
        }

        // Deliberately overlap two planets and confirm FindOverlappingBodies + ResolveAllOverlaps fixes it
        SceneService.Clear();
        SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "A", Radius = 1000f, WorldPosition = V.Zero, AddAtmosphere = true, AddWeather = false, AddVegetation = false
        });
        SolarSystemBuilder.CreatePlanet(new SolarSystemBuilder.PlanetCreateOptions
        {
            Name = "B", Radius = 1000f, WorldPosition = new V(500f, 0f, 0f), AddAtmosphere = true, AddWeather = false, AddVegetation = false
        });
        Assert.Equal(2, SolarSystemBuilder.FindOverlappingBodies().Count);
        int moved = SolarSystemBuilder.ResolveAllOverlaps(minGap: 500f);
        Assert.True(moved > 0);
        Assert.Empty(SolarSystemBuilder.FindOverlappingBodies());
    }
}
