using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game_Engine.Core;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Component;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using Xunit;
using Xunit.Abstractions;
using SN = System.Numerics;

namespace Engine.Tests;

/// <summary>
/// Trees near the camera once the surface bake is in. The whole-planet build has a fixed number of
/// cells per cube face, which left a 10 km planet with next to no trees in view.
/// </summary>
[Collection("EngineStaticState")]
public sealed class PlanetTreePlantingTests : IDisposable
{
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    const float DrawRange = 280f;

    readonly bool _wasPlaying = SceneService.PlayMode;
    readonly ITestOutputHelper _out;
    readonly List<GameObject> _planets = new();

    public PlanetTreePlantingTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        foreach (var go in _planets)
            foreach (var b in go.Behaviors.ToArray())
                if (b is PlanetVegetationSystem or PlanetTerrain)
                    b.OnDestroy();
        SceneService.PlayMode = _wasPlaying;
    }

    static readonly SN.Vector3 Spot = SN.Vector3.Normalize(new SN.Vector3(0.31f, 0.83f, 0.22f));

    [Theory]
    [InlineData(1000f, true)]
    [InlineData(1000f, false)]
    [InlineData(10000f, true)]
    [InlineData(10000f, false)]
    public void TreesStandAroundTheCamera_AfterTheBake(float radius, bool play)
    {
        SceneService.PlayMode = play;
        var veg = MakePlanet(radius, groundHeight: 20f);
        StandAt(veg, Spot * (radius + 22f));

        var near = TreesNear(veg, Spot, radius, DrawRange);
        _out.WriteLine($"radius {radius}, play {play}: {near.Count} trees within {DrawRange} m");
        Assert.True(near.Count > 60, $"only {near.Count} trees within {DrawRange} m");
    }

    [Fact]
    public void WholePlanetBuild_IsTooSparseOnALargePlanet()
    {
        SceneService.PlayMode = false;
        var veg = MakePlanet(10000f, groundHeight: 20f);
        var terrain = (PlanetTerrain)typeof(PlanetVegetationSystem).GetField("_terrain", Hidden)!.GetValue(veg)!;
        typeof(PlanetVegetationSystem).GetField("_prebuildSliceDeadline", Hidden)!.SetValue(veg, long.MaxValue);
        var steps = (IEnumerator)typeof(PlanetVegetationSystem).GetMethod("PrebuildWholePlanetTreesSteps", Hidden)!
            .Invoke(veg, new object[] { terrain.SurfaceCubemap!, terrain.Config!, terrain.Config!.Biomes!, 0, 0, 0UL, 0UL })!;
        while (steps.MoveNext()) { }

        int near = TreesNear(veg, Spot, 10000f, DrawRange).Count;
        _out.WriteLine($"whole-planet build on 10 km: {Trees(veg).Count} trees, {near} within {DrawRange} m");
        Assert.True(near < 10);
        Assert.True(PlanetVegetationSystem.PlantsTreesAroundCamera(10000f, console: false));
        Assert.False(PlanetVegetationSystem.PlantsTreesAroundCamera(1000f, console: false));
    }

    [Fact]
    public void NeighbouringTrees_DoNotShareAPosition()
    {
        SceneService.PlayMode = true;
        var veg = MakePlanet(10000f, groundHeight: 20f);
        StandAt(veg, Spot * 10022f);

        var at = TreesNear(veg, Spot, 10000f, DrawRange);
        int stacked = 0;
        for (int i = 0; i < at.Count; i++)
            for (int j = i + 1; j < at.Count; j++)
                if (SN.Vector3.Distance(at[i], at[j]) < 0.5f) stacked++;
        Assert.NotEmpty(at);
        Assert.Equal(0, stacked);
    }

    [Fact]
    public void ComingBack_FindsTheSameTrees()
    {
        SceneService.PlayMode = true;
        var veg = MakePlanet(10000f, groundHeight: 20f);
        StandAt(veg, Spot * 10022f);
        var first = Trees(veg).Keys.ToHashSet();
        StandAt(veg, SN.Vector3.Normalize(Spot + new SN.Vector3(0.2f, 0f, 0f)) * 10022f);
        Assert.Empty(Trees(veg).Keys.Where(first.Contains));
        StandAt(veg, Spot * 10022f);
        Assert.True(first.SetEquals(Trees(veg).Keys), "other trees stand here after coming back");
    }

    [Fact]
    public void TreesAreDrawn_OnHighGround_AndNotFromOrbit()
    {
        SceneService.PlayMode = true;
        var veg = MakePlanet(10000f, groundHeight: 900f);
        Assert.True(veg.GetTier1TreeRenderRadiusLocal(Spot * 10902f) > 200f, "standing on a 900 m plateau");
        Assert.True(veg.GetTier1TreeRenderRadiusLocal(Spot * 11600f) < 0f, "700 m above the plateau");
    }

    PlanetVegetationSystem MakePlanet(float radius, float groundHeight)
    {
        var biome = new BiomeDefinition
        {
            Name = "Woods",
            BiomeIndex = 0,
            TreeDensity = 0.5f,
            MinAltitude = -10f,
            MaxAltitude = 10f,
            MinTemperature = 0f,
            MaxTemperature = 1f,
            MinMoisture = 0f,
            MaxMoisture = 1f,
        };
        var cfg = new PlanetConfig
        {
            Radius = radius,
            Seed = 42,
            EnableCaves = false,
            SeaLevel = 1f,
            GeologyNoise = new SimplexNoise(42 + 11000),
            Biomes = new[] { biome },
        };
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        map.BindClimateCoupling(cfg);
        var cube = new PlanetSurfaceCubemap(PlanetSurfaceCubemap.MinResolution, 1UL);
        for (int f = 0; f < 6; f++)
        {
            Array.Fill(cube.Height[f], groundHeight);
            for (int i = 0; i < cube.Splat0[f].Length; i += 4)
                cube.Splat0[f][i] = 1f;
        }
        cube.MarkBaseHeightsReady();

        var go = new GameObject("TreePlanet");
        _planets.Add(go);
        var terrain = new PlanetTerrain { Radius = radius, Seed = 42, EnableWater = false };
        go.AddBehaviorForDeserialization(terrain);
        typeof(PlanetTerrain).GetField("_config", Hidden)!.SetValue(terrain, cfg);
        typeof(PlanetTerrain).GetField("_biomeMap", Hidden)!.SetValue(terrain, map);
        typeof(PlanetTerrain).GetField("_surfaceCubemap", Hidden)!.SetValue(terrain, cube);
        var veg = new PlanetVegetationSystem();
        go.AddBehaviorForDeserialization(veg);
        typeof(PlanetVegetationSystem).GetField("_terrain", Hidden)!.SetValue(veg, terrain);
        return veg;
    }

    /// <summary>The tree part of a streaming tick, as many frames as it takes to fill the draw range.</summary>
    static void StandAt(PlanetVegetationSystem veg, SN.Vector3 camera)
    {
        var tick = typeof(PlanetVegetationSystem).GetMethod("TickLocalTrees", Hidden)!;
        var follows = typeof(PlanetVegetationSystem).GetProperty("TreesFollowCamera", Hidden)!;
        for (int frame = 0; frame < 600; frame++)
        {
            Time.BeginUpdate(1.0 / 60.0);
            veg.EnsurePrebuiltWholePlanetTrees();
            if ((bool)follows.GetValue(veg)!)
                tick.Invoke(veg, new object[] { camera, 1f / 60f });
        }
    }

    static Dictionary<int, SN.Vector3> Trees(PlanetVegetationSystem veg)
    {
        var records = (IDictionary)typeof(PlanetVegetationSystem).GetField("_gpuCarpetTrees", Hidden)!.GetValue(veg)!;
        var result = new Dictionary<int, SN.Vector3>();
        foreach (DictionaryEntry e in records)
            result[(int)e.Key] = (SN.Vector3)e.Value!.GetType().GetProperty("LocalPos")!.GetValue(e.Value)!;
        return result;
    }

    static List<SN.Vector3> TreesNear(PlanetVegetationSystem veg, SN.Vector3 dir, float radius, float meters)
        => Trees(veg).Values.Where(p => (SN.Vector3.Normalize(p) - dir).Length() * radius <= meters).ToList();
}
