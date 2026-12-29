using Game_Engine.Core;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using Xunit;
using V = System.Numerics.Vector3;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class VoxelWaterTests : IDisposable
{
    public VoxelWaterTests() => SceneService.Clear();
    public void Dispose() => SceneService.Clear();

    [Fact]
    public void BiomeGraph_RoundTripsVoxelWaterOptions_AndPreservesDefaultHash()
    {
        var gDefault = BiomeGraph.CreateDefault();
        var resDefault = gDefault.Compile();
        Assert.False(resDefault.UseVoxelWater);
        Assert.Equal(16, resDefault.VoxelWaterResolution);
        Assert.True(resDefault.VoxelWaterFloodCaves);

        var output = gDefault.OutputNode!;
        output.UseVoxelWater = true;
        output.VoxelWaterResolution = 24;
        output.VoxelWaterFloodCaves = false;

        string tmp = Path.Combine(Path.GetTempPath(), $"ge_vw_{Guid.NewGuid():N}.biomegraph");
        try
        {
            gDefault.SaveToFile(tmp);
            var loaded = BiomeGraph.LoadFromFile(tmp);
            var res = loaded.Compile();

            Assert.True(res.UseVoxelWater);
            Assert.Equal(24, res.VoxelWaterResolution);
            Assert.False(res.VoxelWaterFloodCaves);
            Assert.NotEqual(resDefault.RecipeHash, res.RecipeHash);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    [Fact]
    public void VoxelWaterGenerator_Builds3DMeshOnOceanChunk_WithValidPackingAndOutwardNormals()
    {
        var ocean = new BiomeDefinition
        {
            BiomeIndex = 0,
            Name = "Ocean",
            SpawnWater = true,
            HeightAmplitude = 6f,
            NoiseFrequency = 0.002f,
            MinTemperature = 0f,
            MaxTemperature = 1f,
            MinMoisture = 0f,
            MaxMoisture = 1f,
            MinAltitude = -1f,
            MaxAltitude = 1f
        };

        var cfg = new PlanetConfig
        {
            Radius = 500f,
            Seed = 42,
            EnableCaves = false,
            UseVoxelWater = true,
            VoxelWaterResolution = 12,
            VoxelWaterFloodCaves = true,
            Biomes = [ocean],
            Continents = [new ContinentRecipe { Frequency = 1.2f, Threshold = 0.98f, Strength = 1f, Seed = 1 }],
            WaterBodies = [new PlanetWaterBody { Kind = PlanetWaterBodyKind.Ocean, FillFraction = 0.55f }],
            GeologyNoise = new SimplexNoise(42 + 11000)
        };
        cfg.SeaLevel = PlanetWaterSampler.GetOceanFillRadius(cfg);

        var bmap = new BiomeMap(cfg.Seed, cfg.Biomes, heightAmplitudeRef: cfg.MaxSurfaceRelief());
        var gen = new PlanetMeshGenerator(cfg, bmap);

        // Near-surface leaf (cellStep <= 140m) routes through PlanetVoxelWaterGenerator
        var waterMesh = gen.GenerateWaterPatch(face: 0, u0: 0.4f, v0: 0.4f, u1: 0.55f, v1: 0.55f, resolution: 16);
        if (waterMesh == null)
        {
            var d = CubeSphereMath.FaceUVToDirection(0, 0.475f, 0.475f);
            float tr = gen.Sampler.SampleEditedSurfaceRadius(d, 5f);
            float ur = gen.Sampler.SampleUndugSurfaceRadius(d, 5f);
            var ws = PlanetWaterSampler.SampleWaterSurface(d, cfg, bmap, ur, gen.Noise.RiverPrimary, gen.Noise.RiverMeander, _ => 0);
            Assert.Fail($"waterMesh was null! tr={tr:F2} ur={ur:F2} sea={cfg.SeaLevel:F2} oceanFill={PlanetWaterSampler.GetOceanFillRadius(cfg):F2} ws.Mask={ws.Mask:F2} ws.R={ws.Radius:F2} ws.Kind={ws.Kind}");
        }
        Assert.False(waterMesh!.IsEmpty);
        Assert.True(waterMesh.Positions.Count >= 12);
        Assert.True(waterMesh.Indices.Count >= 12);
        Assert.Equal(waterMesh.Positions.Count, waterMesh.Normals.Count);
        Assert.Equal(waterMesh.Positions.Count, waterMesh.UVs.Count);

        float oceanR = PlanetWaterSampler.GetOceanFillRadius(cfg);
        int outward = 0;
        for (int i = 0; i < waterMesh.Positions.Count; i++)
        {
            var p = waterMesh.Positions[i];
            float r = p.Length();
            Assert.InRange(r, oceanR - 25f, oceanR + 6f);
            var up = V.Normalize(p);
            if (V.Dot(waterMesh.Normals[i], up) > 0.25f) outward++;
            Assert.True(waterMesh.UVs[i].Y >= 0.04f, $"Expected positive water mask, got {waterMesh.UVs[i].Y}");
            int packedBody = (int)(waterMesh.UVs[i].X / 8f);
            Assert.InRange(packedBody, 0, 5); // Ocean, not lava (6)
        }
        Assert.True(outward > waterMesh.Positions.Count / 2, "Expected majority of voxel water vertices to face outward");
    }

    [Fact]
    public void VoxelWaterGenerator_ReturnsNullOnDryMountainChunk()
    {
        var highland = new BiomeDefinition
        {
            BiomeIndex = 0,
            Name = "Mountains",
            SpawnWater = false,
            HeightAmplitude = 60f,
            NoiseFrequency = 0.002f,
            MinTemperature = 0f,
            MaxTemperature = 1f,
            MinMoisture = 0f,
            MaxMoisture = 1f,
            MinAltitude = -1f,
            MaxAltitude = 1f
        };

        var cfg = new PlanetConfig
        {
            Radius = 500f,
            Seed = 7,
            EnableCaves = false,
            UseVoxelWater = true,
            VoxelWaterResolution = 10,
            VoxelWaterFloodCaves = false,
            Biomes = [highland],
            GeologyNoise = new SimplexNoise(7 + 11000)
        };
        cfg.SeaLevel = PlanetWaterSampler.ResolveSeaLevel(cfg, 0.1f);

        var bmap = new BiomeMap(cfg.Seed, cfg.Biomes, heightAmplitudeRef: cfg.MaxSurfaceRelief());
        var gen = new PlanetMeshGenerator(cfg, bmap);
        var waterMesh = gen.GenerateWaterPatch(face: 0, u0: 0.4f, v0: 0.4f, u1: 0.55f, v1: 0.55f, resolution: 16);
        Assert.Null(waterMesh);
    }

    [Fact]
    public void SolarSystemBuilder_CreateNewBiomeGraphWithVoxelWater_PersistsOption()
    {
        string prevDir = Directory.GetCurrentDirectory();
        string tmp = Path.Combine(Path.GetTempPath(), "ge_vw_ss_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            Directory.SetCurrentDirectory(tmp);
            var (_, abs) = SolarSystemBuilder.CreateNewBiomeGraphFile(
                "VoxelOceanTest", PlanetArchetype.TemperateOcean, useVoxelWater: true, voxelWaterResolution: 20, voxelWaterFloodCaves: true);
            var loaded = BiomeGraph.LoadFromFile(abs);
            var res = loaded.Compile();
            Assert.True(res.UseVoxelWater);
            Assert.Equal(20, res.VoxelWaterResolution);
            Assert.True(res.VoxelWaterFloodCaves);
        }
        finally
        {
            Directory.SetCurrentDirectory(prevDir);
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
