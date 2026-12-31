using System.Numerics;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using Xunit;

namespace Engine.Tests;

/// <summary>
/// Digging near a stream on a 10 km planet lowers a wide patch of ground (a dig covers at
/// least three height texels). The stream has to follow it down: it used to stay at the
/// undug height, and its shoreline was then drawn as a wall down to the ground.
/// </summary>
public sealed class DugRiverMeshTests
{
    const float DigDepth = 15f;

    [Fact]
    public void RiverFollowsDugBed_WithoutFloatingOrWalls_OnTenKilometrePlanet()
    {
        var cfg = new PlanetConfig
        {
            Radius = 10000f,
            Seed = 42,
            EnableCaves = false,
            GeologyNoise = new SimplexNoise(42 + 11000),
            Biomes = BiomeDefinition.AllPresets,
            HasRiver = true,
            RiverWidth = 0.02f,
            RiverDepth = 3.5f,
            RiverFrequency = 0.0012f,
            RiverMeander = 0.65f,
        };
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        map.BindClimateCoupling(cfg);
        var gen = new PlanetMeshGenerator(cfg, map);
        var cube = new PlanetSurfaceCubemap(PlanetSurfaceCubemap.DefaultResolution, cfg.RecipeHash);
        gen.SetSurfaceCubemap(cube);

        Assert.True(TryFindRiver(cfg, map, gen, out var dir), "Expected an inland river on the test planet.");
        var (face, u, v) = CubeSphereMath.SphereToCubeExact(dir);
        const float w = 1f / (1 << 8);
        float u0 = MathF.Floor(u / w) * w;
        float v0 = MathF.Floor(v / w) * w;

        var before = Measure(gen, face, u0, v0, w);
        Assert.True(before.Tris > 0, "The river was not meshed before the dig.");

        cube.ApplyHeightBrush(dir * gen.Sampler.SampleUndugSurfaceRadius(dir), 40f, DigDepth, 0.25f);
        float dug = gen.Sampler.SampleUndugSurfaceRadius(dir) - gen.Sampler.SampleEditedSurfaceRadius(dir);
        Assert.True(dug > DigDepth * 0.8f, $"The dig only lowered the bed {dug:F1} m.");

        var after = Measure(gen, face, u0, v0, w);
        Assert.True(after.Tris > 0, "The river disappeared after the dig.");
        Assert.True(after.DeepVerts > 0, "No river water was meshed over the dug bed.");
        Assert.True(after.Gap < DigDepth * 0.5f, $"River floats {after.Gap:F1} m above the dug bed.");
        Assert.True(after.Span < DigDepth * 0.5f, $"A river face is {after.Span:F1} m tall.");
    }

    static bool TryFindRiver(PlanetConfig cfg, BiomeMap map, PlanetMeshGenerator gen, out Vector3 dir)
    {
        for (int i = 0; i < 6000; i++)
        {
            float z = 1f - 2f * (i + 0.5f) / 6000f;
            float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            float theta = i * 2.3999632f;
            dir = Vector3.Normalize(new Vector3(r * MathF.Cos(theta), z, r * MathF.Sin(theta)));
            if (PlanetSurfaceUtility.SampleContinentLand(cfg, dir) < 0.55f)
                continue;
            if (PlanetWaterSampler.SampleLegacyRiverMask(dir, cfg, gen.Noise.RiverPrimary, gen.Noise.RiverMeander, map) < 0.6f)
                continue;
            float bed = gen.Sampler.SampleUndugSurfaceRadius(dir);
            if (bed < PlanetWaterSampler.GetOceanFillRadius(cfg) + 30f)
                continue;
            var water = PlanetWaterSampler.SampleWaterSurface(
                dir, cfg, map, bed, gen.Noise.RiverPrimary, gen.Noise.RiverMeander, _ => 0);
            if (water.Kind == PlanetWaterKind.River)
                return true;
        }
        dir = default;
        return false;
    }

    static (int Tris, int DeepVerts, float Gap, float Span) Measure(
        PlanetMeshGenerator gen, int face, float u0, float v0, float w)
    {
        var mesh = gen.GenerateWaterPatch(face, u0, v0, u0 + w, v0 + w, 32);
        if (mesh == null)
            return default;
        int tris = 0, deep = 0;
        float gap = 0f, span = 0f;
        for (int i = 0; i + 2 < mesh.Indices.Count; i += 3)
        {
            if ((int)(mesh.UVs[mesh.Indices[i]].X / 8f) != 7)
                continue;
            tris++;
            float lo = float.MaxValue, hi = 0f;
            for (int k = 0; k < 3; k++)
            {
                var p = mesh.Positions[mesh.Indices[i + k]];
                float r = p.Length();
                var d = p / r;
                float bed = gen.Sampler.SampleEditedSurfaceRadius(d);
                if (gen.Sampler.SampleUndugSurfaceRadius(d) - bed > DigDepth * 0.6f)
                    deep++;
                gap = MathF.Max(gap, r - bed);
                lo = MathF.Min(lo, r);
                hi = MathF.Max(hi, r);
            }
            span = MathF.Max(span, hi - lo);
        }
        return (tris, deep, gap, span);
    }

    [Theory]
    [InlineData(1.2f)]
    [InlineData(3.5f)]
    [InlineData(6.0f)]
    public void RiverWaterSurface_StaysLevelInsideCarvedBanksAndNeverSpikesAboveRim(float depth)
    {
        const float bank = 10200f;
        float centerSurface = float.NaN;
        for (int i = 0; i <= 100; i++)
        {
            float mask = i / 100f;
            float s = mask * mask * (3f - 2f * mask);
            float bed = bank - depth * s;
            float fill = PlanetWaterSampler.RiverFillAboveBed(depth, mask);
            if (fill <= 0.05f)
            {
                // Outer bank rim stays dry (never creates a raised blue wall/spike above the bank).
                Assert.True(mask < 0.55f, $"Center mask {mask:F2} unexpectedly dry for depth {depth}");
                continue;
            }
            float surface = bed + fill;
            Assert.True(surface < bank - 0.1f, $"Water surface {surface:F2} rose near/above bank {bank:F2} at mask={mask:F2}");
            if (float.IsNaN(centerSurface))
                centerSurface = surface;
            else
                Assert.InRange(surface, centerSurface - 1e-3f, centerSurface + 1e-3f);
        }
        Assert.False(float.IsNaN(centerSurface), "Channel center must carry water.");
    }

    [Fact]
    public void StreamsDoNotCarveOrGenerateNearLandmarkBuildingPads()
    {
        var cfg = new PlanetConfig
        {
            Radius = 10000f,
            Seed = 42,
            EnableCaves = false,
            GeologyNoise = new SimplexNoise(42 + 11000),
            Biomes = BiomeDefinition.AllPresets,
            HasRiver = true,
            RiverWidth = 0.02f,
            RiverDepth = 3.5f,
            RiverFrequency = 0.0012f,
            RiverMeander = 0.65f,
        };
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        map.BindClimateCoupling(cfg);
        var gen = new PlanetMeshGenerator(cfg, map);

        Assert.True(TryFindRiver(cfg, map, gen, out var dir));
        float bedBefore = gen.Sampler.SampleUndugSurfaceRadius(dir);
        var waterBefore = PlanetWaterSampler.SampleWaterSurface(
            dir, cfg, map, bedBefore, gen.Noise.RiverPrimary, gen.Noise.RiverMeander, _ => 0);
        Assert.Equal(PlanetWaterKind.River, waterBefore.Kind);

        // Place a runtime building pad near the stream (30 m flat, 50 m outer ramp).
        cfg.SetRuntimeLandmarkPad(new PlanetConfig.RuntimeLandmarkPad("poi:test", dir, bedBefore - cfg.Radius, 30f / cfg.Radius, 50f / cfg.Radius));
        Assert.True(PlanetSurfaceUtility.InsideLandmarkPadZone(cfg, dir));

        // Stream must neither carve nor generate water inside the building's pad zone.
        float carved = PlanetWaterSampler.ApplyWaterCarving(200f, dir, cfg, map, gen.Noise.RiverPrimary, gen.Noise.RiverMeander);
        Assert.Equal(200f, carved, 3);
        var waterAfter = PlanetWaterSampler.SampleWaterSurface(
            dir, cfg, map, bedBefore, gen.Noise.RiverPrimary, gen.Noise.RiverMeander, _ => 0);
        Assert.NotEqual(PlanetWaterKind.River, waterAfter.Kind);
    }

    [Fact]
    public void UncarvedSurfaceRadius_IgnoresMicroReliefSoCarveAndWaterDownhillChecksAgree()
    {
        var cfg = new PlanetConfig
        {
            Radius = 10000f,
            Seed = 42,
            EnableCaves = false,
            GeologyNoise = new SimplexNoise(42 + 11000),
            Biomes = BiomeDefinition.AllPresets,
        };
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        map.BindClimateCoupling(cfg);
        var gen = new PlanetMeshGenerator(cfg, map);
        var cube = new PlanetSurfaceCubemap(PlanetSurfaceCubemap.MinResolution, cfg.RecipeHash);
        for (int f = 0; f < 6; f++) Array.Fill(cube.Height[f], 220f);
        cube.MarkBaseHeightsReady();
        gen.SetSurfaceCubemap(cube);

        var dir = Vector3.Normalize(new Vector3(0.3f, 0.85f, 0.2f));
        // Fine spacing (0.8 m) vs coarse spacing (20 m) must give the exact same uncarved radius (no micro-relief jitter).
        float fine = gen.Sampler.SampleUncarvedSurfaceRadius(dir, 0.8f);
        float coarse = gen.Sampler.SampleUncarvedSurfaceRadius(dir, 20f);
        Assert.Equal(10220f, fine, 3);
        Assert.Equal(fine, coarse, 3);
    }

    [Fact]
    public void ChannelFollowsDownhill_DoesNotLeaveUncarvedSpikesOnExactCenterLine()
    {
        const float radius = 10000f;
        var primary = new SimplexNoise(42 + 7000);
        var meander = new SimplexNoise(42 + 8000);
        var path = new PlanetWaterPath { Frequency = 0.004f, Width = 0.018f, Depth = 3.5f, Meander = 0.65f };

        // Bisect to an exact zero-crossing of the signed river field (dead center of the stream).
        Vector3 a = default, b = default;
        float fa = 0f, fb = 0f;
        bool bracketed = false;
        for (int i = 0; i < 400 && !bracketed; i++)
        {
            var d0 = Vector3.Normalize(new Vector3(0.3f + i * 0.001f, 0.85f, 0.2f));
            var d1 = Vector3.Normalize(new Vector3(0.3f + (i + 1) * 0.001f, 0.85f, 0.2f));
            float v0 = PlanetWaterSampler.SampleRiverSignedField(d0, path, primary, meander, radius);
            float v1 = PlanetWaterSampler.SampleRiverSignedField(d1, path, primary, meander, radius);
            if (v0 * v1 < 0f) { a = d0; b = d1; fa = v0; fb = v1; bracketed = true; }
        }
        Assert.True(bracketed, "Expected a river zero-crossing.");

        for (int iter = 0; iter < 30; iter++)
        {
            var mid = Vector3.Normalize(a + b);
            float fm = PlanetWaterSampler.SampleRiverSignedField(mid, path, primary, meander, radius);
            if (fa * fm <= 0f) { b = mid; fb = fm; } else { a = mid; fa = fm; }
        }
        var center = Vector3.Normalize(a + b);
        Assert.True(MathF.Abs(PlanetWaterSampler.SampleRiverSignedField(center, path, primary, meander, radius)) < 1e-4f);

        // Build a synthetic hill sloping strictly along the stream's true tangent at `center`.
        var e1 = Vector3.Normalize(Vector3.Cross(center, Vector3.UnitX));
        var e2 = Vector3.Cross(center, e1);
        float step = 2f / radius;
        float gx = PlanetWaterSampler.SampleRiverSignedField(Vector3.Normalize(center + e1 * step), path, primary, meander, radius)
                 - PlanetWaterSampler.SampleRiverSignedField(Vector3.Normalize(center - e1 * step), path, primary, meander, radius);
        float gy = PlanetWaterSampler.SampleRiverSignedField(Vector3.Normalize(center + e2 * step), path, primary, meander, radius)
                 - PlanetWaterSampler.SampleRiverSignedField(Vector3.Normalize(center - e2 * step), path, primary, meander, radius);
        var trueTangent = Vector3.Normalize(Vector3.Cross(center, e1 * gx + e2 * gy));

        // Ground descends at 25% slope along trueTangent: every point across the stream — INCLUDING dead center — must pass!
        float HillHeight(Vector3 d) => radius + 200f - Vector3.Dot(d - center, trueTangent) * radius * 0.25f;

        Assert.True(PlanetWaterSampler.ChannelFollowsDownhill(center, path, primary, meander, null, radius, HillHeight),
            "Stream center line failed ChannelFollowsDownhill (would leave an uncarved terrain spike in the middle of the stream).");
    }
}
