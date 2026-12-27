using System.Numerics;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using Xunit;

namespace Engine.Tests;

public sealed class LavaRiverMeshTests
{
    [Fact]
    public void LavaRiverPatch_KeepsTheChannelInsteadOfOneCorner()
    {
        var cfg = new PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            EnableCaves = false,
            GeologyNoise = new SimplexNoise(42 + 11000),
            Biomes = BiomeDefinition.AllPresets,
            LavaRivers =
            [
                new LavaRiverRecipe
                {
                    Width = 0.028f,
                    Depth = 6f,
                    Frequency = 0.004f,
                    Meander = 0.55f,
                    TargetBiome = "",
                    Seed = 163
                }
            ]
        };
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        map.BindClimateCoupling(cfg);

        Vector3 riverDir = default;
        bool found = false;
        for (int i = 0; i < 2500 && !found; i++)
        {
            float z = 1f - 2f * (i + 0.5f) / 2500f;
            float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            float theta = i * 2.3999632f;
            var dir = Vector3.Normalize(new Vector3(r * MathF.Cos(theta), z, r * MathF.Sin(theta)));
            if (PlanetSurfaceUtility.SampleLavaRiverMask(cfg, dir, map) < 0.45f)
                continue;
            if (PlanetSurfaceUtility.SampleContinentLand(cfg, dir) < 0.55f)
                continue;
            riverDir = dir;
            found = true;
        }

        Assert.True(found, "Expected a lava-river sample on the test planet.");

        var (face, u, v) = CubeSphereMath.SphereToCubeExact(riverDir);
        float w = 1f / (1 << 6);
        float u0 = Math.Clamp(MathF.Floor(u / w) * w, 0f, 1f - w);
        float v0 = Math.Clamp(MathF.Floor(v / w) * w, 0f, 1f - w);

        var gen = new PlanetMeshGenerator(cfg, map);
        var water = gen.GenerateWaterPatch(face, u0, v0, u0 + w, v0 + w, 32);
        Assert.NotNull(water);

        int lavaTris = 0;
        var lavaVerts = new HashSet<int>();
        for (int i = 0; i + 2 < water!.Indices.Count; i += 3)
        {
            int ia = water.Indices[i];
            int ib = water.Indices[i + 1];
            int ic = water.Indices[i + 2];
            if ((int)(water.UVs[ia].X / 8f) != 6)
                continue;
            lavaTris++;
            lavaVerts.Add(ia);
            lavaVerts.Add(ib);
            lavaVerts.Add(ic);
        }

        Assert.True(lavaTris >= 8, $"Lava river collapsed to {lavaTris} triangles.");
        Assert.True(lavaVerts.Count >= 8, $"Lava river collapsed to {lavaVerts.Count} vertices.");
    }
}
