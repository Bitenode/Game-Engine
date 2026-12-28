using System.Numerics;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using Xunit;

namespace Engine.Tests;

public sealed class LavaRiverMeshTests
{
    static PlanetConfig RiverConfig() => new()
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
                Width = 0.018f,
                Depth = 6f,
                Frequency = 0.004f,
                Meander = 0.55f,
                TargetBiome = "",
                Seed = 163
            }
        ]
    };

    static bool TryFindRiver(PlanetConfig cfg, BiomeMap map, float minMask, out Vector3 dir)
    {
        dir = default;
        for (int i = 0; i < 2500; i++)
        {
            float z = 1f - 2f * (i + 0.5f) / 2500f;
            float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            float theta = i * 2.3999632f;
            var sample = Vector3.Normalize(new Vector3(r * MathF.Cos(theta), z, r * MathF.Sin(theta)));
            if (PlanetSurfaceUtility.SampleLavaRiverMask(cfg, sample, map) < minMask)
                continue;
            if (PlanetSurfaceUtility.SampleContinentLand(cfg, sample) < 0.55f)
                continue;
            dir = sample;
            return true;
        }
        return false;
    }

    [Fact]
    public void LavaRiverPatch_KeepsTheChannelInsteadOfOneCorner()
    {
        var cfg = RiverConfig();
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        map.BindClimateCoupling(cfg);

        Assert.True(TryFindRiver(cfg, map, 0.45f, out var riverDir), "Expected a lava-river sample on the test planet.");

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

    [Fact]
    public void LavaRiverChannel_IsWideEnoughToHoldAVisibleRibbon()
    {
        var cfg = RiverConfig();
        cfg.Radius = 10000f;
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        map.BindClimateCoupling(cfg);
        Assert.True(TryFindRiver(cfg, map, 0.45f, out var dir), "Expected a lava-river sample.");

        var axis = MathF.Abs(dir.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var side = Vector3.Normalize(Vector3.Cross(dir, axis));
        int inside = 0;
        for (int s = -20; s <= 20; s++)
        {
            var sample = Vector3.Normalize(dir * cfg.Radius + side * s);
            if (PlanetSurfaceUtility.SampleLavaRiverMask(cfg, sample, map) > 0.12f)
                inside++;
        }

        Assert.True(inside >= 8, $"Lava river was only {inside} m wide.");
    }

    [Fact]
    public void LavaRiverFill_SitsAboveTheBedAndBelowTheBank()
    {
        var cfg = RiverConfig();
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        map.BindClimateCoupling(cfg);
        Assert.True(TryFindRiver(cfg, map, 0.55f, out var dir), "Expected a lava-river center.");

        var gen = new PlanetMeshGenerator(cfg, map);
        float terrain = gen.Sampler.SampleEditedSurfaceRadius(dir);
        var water = PlanetWaterSampler.SampleWaterSurface(dir, cfg, map, terrain, null, null, _ => 0);
        Assert.Equal(PlanetWaterKind.Lava, water.Kind);
        float fill = water.Radius - terrain;
        Assert.InRange(fill, 0.9f, 4.5f);
    }

    [Fact]
    public void StreamMouth_StaysWaterWhereALavaChannelCrossesIt()
    {
        var cfg = RiverConfig();
        cfg.HasRiver = true;
        cfg.RiverWidth = 0.02f;
        cfg.RiverDepth = 6f;
        cfg.RiverFrequency = 0.0012f;
        cfg.RiverMeander = 0.65f;
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        map.BindClimateCoupling(cfg);
        var gen = new PlanetMeshGenerator(cfg, map);

        Vector3 hit = default;
        bool found = false;
        for (int i = 0; i < 6000 && !found; i++)
        {
            float z = 1f - 2f * (i + 0.5f) / 6000f;
            float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            float theta = i * 2.3999632f;
            var dir = Vector3.Normalize(new Vector3(r * MathF.Cos(theta), z, r * MathF.Sin(theta)));
            if (PlanetSurfaceUtility.SampleContinentLand(cfg, dir) < 0.55f)
                continue;
            if (PlanetSurfaceUtility.SampleLavaRiverMask(cfg, dir, map) < 0.35f)
                continue;
            float river = PlanetWaterSampler.SampleLegacyRiverMask(dir, cfg, gen.Noise.RiverPrimary, gen.Noise.RiverMeander, map);
            if (river < 0.2f)
                continue;
            hit = dir;
            found = true;
        }

        Assert.True(found, "Expected a stream and lava channel to cross.");
        float terrain = gen.Sampler.SampleUndugSurfaceRadius(hit);
        var water = PlanetWaterSampler.SampleWaterSurface(
            hit, cfg, map, terrain, gen.Noise.RiverPrimary, gen.Noise.RiverMeander, _ => 0);
        Assert.Equal(PlanetWaterKind.River, water.Kind);
    }

    [Fact]
    public void PlanetWaterShader_UsesFlatBodyIdSoRiverToLakeNeverInterpolatesThroughLava()
    {
        string vert = Game_Engine.Core.Rendering.GPU.ShaderSources.PlanetWaterVert;
        string frag = Game_Engine.Core.Rendering.GPU.ShaderSources.PlanetWaterFrag;

        Assert.Contains("flat out int vBodyIdx;", vert);
        Assert.Contains("flat in int vBodyIdx;", frag);
        Assert.DoesNotContain("vUV.x / 8.0", frag);
        Assert.DoesNotContain("mod(vUV.x, 8.0)", frag);
        Assert.Contains("evalLifelikeLava", frag);
        Assert.Contains("lavaVoronoi3", frag);
        Assert.Contains("lavaBlackbody", frag);

        var esVert = Game_Engine.Core.Rendering.GPU.ShaderPreprocessor.PreprocessBuiltin(
            Game_Engine.Core.Rendering.GPU.ShaderSources.Paths.PlanetWaterVert,
            new Game_Engine.Core.Rendering.GPU.ShaderCompileOptions { IsES = true });
        var esFrag = Game_Engine.Core.Rendering.GPU.ShaderPreprocessor.PreprocessBuiltin(
            Game_Engine.Core.Rendering.GPU.ShaderSources.Paths.PlanetWaterFrag,
            new Game_Engine.Core.Rendering.GPU.ShaderCompileOptions { IsES = true });
        Assert.Contains("flat out int vBodyIdx;", esVert.Source);
        Assert.Contains("evalLifelikeLava", esFrag.Source);
    }
}
