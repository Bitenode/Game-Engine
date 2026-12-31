using System.Numerics;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Planet;
using Xunit;
using Xunit.Abstractions;

namespace Engine.Tests;

public class CaveCarveProbeTests
{
    readonly ITestOutputHelper _out;
    public CaveCarveProbeTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void CrustCavesOpenTunnelsAndMesh()
    {
        var biomes = new[]
        {
            new BiomeDefinition
            {
                Name = "Mountains",
                BiomeIndex = 0,
                CavesEnabled = true,
                CaveDensity = 0.7f,
                CaveDepth = 200f,
                HeightAmplitude = 30f,
                MinTemperature = 0f,
                MaxTemperature = 1f,
                MinMoisture = 0f,
                MaxMoisture = 1f,
                MinAltitude = 0f,
                MaxAltitude = 1f,
            }
        };
        var cfg = new PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            EnableCaves = true,
            CaveFrequency = 0.02f,
            CaveThreshold = 0.22f,
            CaveDepth = 200f,
            Biomes = biomes,
            ChunkSize = 32,
            VolumetricMaxCellSize = 80f,
            // Coarse chunks only mesh caves while the camera is underground (CaveCellLimit).
            CameraBelowCrust = true,
        };
        var map = new BiomeMap(42, biomes);
        var noise = PlanetNoiseCache.Create(cfg);
        var caves = new CrustCaveSampler(cfg, map, noise);
        var dir = Vector3.Normalize(new Vector3(0.3f, 0.9f, 0.2f));
        float col = caves.SampleColumnCaveDensity(dir);
        float surface = caves.SampleSurfaceRadius(dir);
        int air = 0;
        int samples = 0;
        float minOcc = 99f, maxOcc = -99f;
        for (int i = 0; i < 60; i++)
        {
            float below = 10f + i * 3f;
            var p = dir * (surface - below);
            float d = caves.SampleOccupancy(p);
            minOcc = MathF.Min(minOcc, d);
            maxOcc = MathF.Max(maxOcc, d);
            samples++;
            if (d > 0.05f) air++;
        }

        float minW = 99f, maxW = -99f;
        int ridgeLow = 0;
        for (int i = 0; i < 200; i++)
        {
            var p = dir * (surface - 40f) + new Vector3(i * 3f, i * 1.7f, i * 2.2f);
            float w = noise.CaveWormNoise.Sample3D(p.X * 0.0052f, p.Y * 0.0052f, p.Z * 0.0052f);
            minW = MathF.Min(minW, w);
            maxW = MathF.Max(maxW, w);
            if (w < 0.45f) ridgeLow++;
        }

        var gen = new PlanetMeshGenerator(cfg, map);
        var built = gen.Generate(0, 0.42f, 0.42f, 0.58f, 0.58f, 24);
        int caveTris = built.Cave?.Indices.Count / 3 ?? 0;
        int shellTris = built.Mesh.Indices.Count / 3;
        _out.WriteLine($"colDens={col:F3} surface={surface:F1} air={air}/{samples} occ=[{minOcc:F2},{maxOcc:F2}]");
        _out.WriteLine($"worm=[{minW:F3},{maxW:F3}] low={ridgeLow}/200 shellTris={shellTris} caveTris={caveTris}");
        Assert.True(col > 0.01f);
        float airFrac = air / (float)samples;
        Assert.InRange(airFrac, 0.08f, 0.7f);
        Assert.True(caveTris > 200);
    }
}
