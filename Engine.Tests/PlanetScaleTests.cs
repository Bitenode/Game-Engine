using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using Game_Engine.Core.Rendering;
using System.Numerics;
using Xunit;

namespace Engine.Tests;

public sealed class PlanetScaleTests
{
    [Theory]
    [InlineData(1000f, 32, 6)]
    [InlineData(10000f, 32, 10)]
    public void LodDepthForWorldRadius_KeepsMeterSpacing(float radius, int chunkSize, int expectedDepth)
    {
        Assert.Equal(expectedDepth, PlanetConfig.LodDepthForWorldRadius(radius, chunkSize));

        float faceArc = MathF.PI * 0.5f * radius;
        float spacing = faceArc / ((1 << expectedDepth) * chunkSize);
        Assert.InRange(spacing, 0.35f, PlanetConfig.TargetVertexSpacingMeters);
    }

    [Fact]
    public void PlaySurfaceLeafCap_KeepsReferencePlanetAndRaisesLargePlanet()
    {
        Assert.Equal(96, PlanetConfig.PlaySurfaceLeafCap(1000f, 64, xbox: false));
        Assert.Equal(64, PlanetConfig.PlaySurfaceLeafCap(1000f, 64, xbox: true));
        Assert.Equal(88, PlanetConfig.PlaySurfaceLeafCap(1000f, 88, xbox: true));
        Assert.InRange(PlanetConfig.PlaySurfaceLeafCap(10000f, 64, xbox: false), 240, 288);
        Assert.InRange(PlanetConfig.PlaySurfaceLeafCap(10000f, 64, xbox: true), 112, 128);
    }

    [Fact]
    public void EditorCoverDepth_KeepsLargePlanetOverviewFinerThanDepthTwo()
    {
        Assert.Equal(2, PlanetConfig.EditorCoverDepth(1000f, 32));
        Assert.Equal(4, PlanetConfig.EditorCoverDepth(10000f, 32));
        Assert.True(PlanetConfig.LeafCountAtUniformDepth(4) > PlanetConfig.LeafCountAtUniformDepth(2));
    }

    [Fact]
    public void BuildSubRangeProjection_PreservesFovAndJitterAndRestoresDepthPrecision()
    {
        var baseProj = Matrix4x4.CreatePerspectiveFieldOfView(70f * MathF.PI / 180f, 16f / 9f, 0.2f, 250000f);
        var jittered = baseProj;
        GameRenderPipeline.ApplyClipJitter(ref jittered, 0.0012f, -0.0008f);

        var farProj = GameRenderPipeline.BuildSubRangeProjection(in jittered, 4000f, 250000f);
        Assert.Equal(jittered.M11, farProj.M11, 5);
        Assert.Equal(jittered.M22, farProj.M22, 5);
        Assert.Equal(jittered.M31, farProj.M31, 6);
        Assert.Equal(jittered.M32, farProj.M32, 6);

        GameRenderPipeline.ExtractNearFar(in farProj, out float n, out float f);
        Assert.InRange(n, 3999f, 4001f);
        Assert.InRange(f, 249900f, 250100f);

        static float Depth24(in Matrix4x4 p, float dist)
        {
            var clip = Vector4.Transform(new Vector4(0f, 0f, -dist, 1f), p);
            float ndc = clip.Z / clip.W;
            return (0.5f * ndc + 0.5f) * 16777215f;
        }

        float deltaBase = MathF.Abs(Depth24(in baseProj, 30040f) - Depth24(in baseProj, 30000f));
        float deltaFar = MathF.Abs(Depth24(in farProj, 30040f) - Depth24(in farProj, 30000f));
        Assert.True(deltaBase < 0.2f, $"Expected severe 24-bit depth loss at 30 km with 0.2 m near plane, got {deltaBase}");
        Assert.True(deltaFar > 1000f, $"Expected >1000 depth ULPs across 40 m at 30 km with celestial near plane, got {deltaFar}");
    }

    [Fact]
    public void SkyShellHeight_ClearsBoostedMountainPeaks()
    {
        var cfg = MountainConfig(10000f);
        float shell = cfg.SkyShellHeight(220f);
        Assert.True(shell > cfg.MaxSurfaceRelief());
        Assert.True(shell > 220f + 1800f);
    }

    [Fact]
    public void BakeResolutionForRadius_RaisesDesktopDetailOnLargePlanets()
    {
        Assert.Equal(1024, PlanetSurfaceCubemap.BakeResolutionForRadius(1000f));
        Assert.Equal(PlanetSurfaceCubemap.MaxResolution, PlanetSurfaceCubemap.BakeResolutionForRadius(10000f));
    }

    [Fact]
    public void LeafCountAtUniformDepth_AllowsDepthNine()
    {
        Assert.Equal(6 * (1 << 18), PlanetConfig.LeafCountAtUniformDepth(9));
        Assert.Equal(6 * (1 << 20), PlanetConfig.LeafCountAtUniformDepth(10));
    }

    [Fact]
    public void MicroRelief_AddsNearDetailAndFadesOnCoarseChunks()
    {
        var cfg = new PlanetConfig
        {
            Radius = 1000f,
            GeologyNoise = new SimplexNoise(42 + 11000)
        };
        var dir = Vector3.Normalize(new Vector3(0.2f, 0.9f, 0.3f));
        float near = PlanetSurfaceUtility.SampleMicroRelief(cfg, dir, 0.8f);
        float far = PlanetSurfaceUtility.SampleMicroRelief(cfg, dir, 8f);
        Assert.InRange(MathF.Abs(near), 0.02f, 1.3f);
        Assert.Equal(0f, far);
    }

    [Fact]
    public void MountainDetail_CutsGulliesOnHighGroundAndFadesWhenCoarse()
    {
        var cfg = MountainConfig(1000f);
        var dir = Vector3.Normalize(new Vector3(0.25f, 0.82f, 0.41f));
        float low = PlanetSurfaceUtility.SampleMicroRelief(cfg, dir, 0.8f, 12f);
        float high = PlanetSurfaceUtility.SampleMicroRelief(cfg, dir, 0.8f, 160f);
        float coarse = PlanetSurfaceUtility.SampleMicroRelief(cfg, dir, 18f, 160f);
        Assert.True(MathF.Abs(high - low) > 0.35f, $"high {high:F2} low {low:F2}");
        Assert.InRange(MathF.Abs(coarse), 0f, 0.05f);
    }

    [Fact]
    public void HighlandStream_KeepsDownhillChannelsAndDropsCrossSlopeOnes()
    {
        var downhill = new Vector3(0f, 0f, -1f);
        Assert.True(PlanetWaterSampler.ChannelRunsDownhill(new Vector3(0.1f, 0f, -1f), downhill, 0.2f));
        Assert.False(PlanetWaterSampler.ChannelRunsDownhill(new Vector3(1f, 0f, 0f), downhill, 0.2f));
        Assert.True(PlanetWaterSampler.ChannelRunsDownhill(new Vector3(1f, 0f, 0f), downhill, 0.02f));
    }

    [Fact]
    public void MountainRanges_RiseWellAboveTheOldHillCap()
    {
        float peak1000 = SampleMountainPeak(1000f);
        float peak10000 = SampleMountainPeak(10000f);
        Assert.True(peak1000 > 180f, $"reference planet peak was {peak1000:F1} m");
        Assert.InRange(peak10000 / MathF.Max(1f, peak1000), 8f, 12f);
        Assert.True(DensityGenerator.MaxAmplitude(MountainConfig(1000f)) > peak1000);
        Assert.True(PlanetConfig.SurfaceShellMeters(1000f) > peak1000);
    }

    [Fact]
    public void MountainRanges_VaryHillAndPeakHeights()
    {
        var cfg = MountainConfig(1000f);
        int hills = 0, mid = 0, peaks = 0;
        float minRaised = 1f, maxRaised = 0f;
        const int samples = 960;
        for (int i = 0; i < samples; i++)
        {
            float z = 1f - 2f * (i + 0.5f) / samples;
            float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            float theta = i * 2.3999632f;
            var dir = Vector3.Normalize(new Vector3(r * MathF.Cos(theta), z, r * MathF.Sin(theta)));
            float ridge = PlanetSurfaceUtility.SampleMountainRangeRidgeMask(cfg, dir);
            if (ridge < 0.10f)
                continue;
            minRaised = MathF.Min(minRaised, ridge);
            maxRaised = MathF.Max(maxRaised, ridge);
            if (ridge < 0.34f) hills++;
            else if (ridge < 0.62f) mid++;
            else peaks++;
        }

        Assert.True(peaks >= 4, $"tall peaks sampled: {peaks}");
        Assert.True(hills + mid > peaks, $"hills {hills}, mid {mid}, peaks {peaks}");
        Assert.True(maxRaised - minRaised > 0.35f, $"ridge span was {maxRaised - minRaised:F2}");
    }

    [Fact]
    public void MountainRanges_KeepTheSameLayoutWhenThePlanetGrows()
    {
        var small = MountainConfig(1000f);
        var large = MountainConfig(10000f);
        float worst = 0f;
        for (int i = 0; i < 64; i++)
        {
            var dir = Vector3.Normalize(new Vector3(
                MathF.Cos(i * 0.37f),
                MathF.Sin(i * 0.19f),
                MathF.Cos(i * 0.53f)));
            float a = PlanetSurfaceUtility.SampleMountainRangeRidgeMask(small, dir);
            float b = PlanetSurfaceUtility.SampleMountainRangeRidgeMask(large, dir);
            worst = MathF.Max(worst, MathF.Abs(a - b));
        }
        Assert.InRange(worst, 0f, 0.02f);
    }

    [Fact]
    public void ContinentLayout_KeepsLandFractionOnALargerPlanet()
    {
        float land1000 = SampleLandFraction(1000f);
        float land10000 = SampleLandFraction(10000f);
        Assert.InRange(land1000, 0.18f, 0.72f);
        Assert.InRange(MathF.Abs(land10000 - land1000), 0f, 0.06f);
    }

    [Fact]
    public void LavaRiverSurface_DoesNotRequireCraterWalls()
    {
        var cfg = new PlanetConfig
        {
            Radius = 10000f,
            Seed = 42,
            GeologyNoise = new SimplexNoise(42 + 11000),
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

        bool found = false;
        for (int i = 0; i < 512 && !found; i++)
        {
            float lat = -1.1f + i * (2.2f / 511f);
            float lon = i * 0.73f;
            var dir = Vector3.Normalize(new Vector3(MathF.Cos(lat) * MathF.Cos(lon), MathF.Sin(lat), MathF.Cos(lat) * MathF.Sin(lon)));
            if (!PlanetSurfaceUtility.LavaRiverSurface(cfg, dir, null))
                continue;
            found = true;
            Assert.False(PlanetSurfaceUtility.CraterWallsHoldLava(cfg, dir, cfg.Radius + 4f, _ => cfg.Radius + 40f));
        }

        Assert.True(found);
    }

    [Theory]
    [InlineData(1000f)]
    [InlineData(10000f)]
    public void Volcano_KeepsItsSlopeWhenThePlanetGrows(float radius)
    {
        var cfg = VolcanoConfig(radius, 0.125f, 0.044f);
        var (center, rim, foot, lava) = MeasureVolcano(cfg, 0.125f);
        float scale = radius / 1000f;
        Assert.InRange(rim - foot, 45f * scale, 110f * scale);
        // The lake sits in the bowl: above its floor and below the rim.
        Assert.InRange(lava, center + 5f * scale, rim - 5f * scale);
        if (cfg.ScalesVolcanoes())
            Assert.True(rim < DensityGenerator.MaxAmplitude(cfg), $"rim {rim:F0} m is clipped");
    }

    [Fact]
    public void VolcanoWithARadiusInMeters_IsTheSameSizeOnEveryPlanet()
    {
        var recipe = VolcanoConfig(10000f, 125f, 44f).Volcanoes[0];
        Assert.Equal(75f, PlanetConfig.VolcanoHeightMeters(recipe, 10000f));
        Assert.False(VolcanoConfig(10000f, 125f, 44f).ScalesVolcanoes());
        Assert.False(VolcanoConfig(1000f, 0.125f, 0.044f).ScalesVolcanoes());
        Assert.True(VolcanoConfig(10000f, 0.125f, 0.044f).ScalesVolcanoes());
    }

    /// <summary>Heights at the highest volcano rim found, its bowl floor, its foot, and its lava lake.</summary>
    static (float Center, float Rim, float Foot, float Lava) MeasureVolcano(PlanetConfig cfg, float angRadius)
    {
        const int samples = 20000;
        for (int i = 0; i < samples; i++)
        {
            float z = 1f - 2f * (i + 0.5f) / samples;
            float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            float theta = i * 2.3999632f;
            var dir = new Vector3(r * MathF.Cos(theta), z, r * MathF.Sin(theta));
            // The lava mask is 1 at the very centre.
            if (!PlanetSurfaceUtility.TryGetLavaLake(cfg, dir, 0f, out float lavaR, out float mask) || mask < 0.75f)
                continue;
            float center = PlanetSurfaceUtility.ApplyGraphGeology(cfg, dir, 12f);
            var side = Vector3.Normalize(Vector3.Cross(dir, MathF.Abs(dir.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
            float rim = float.MinValue, foot = 0f;
            for (int k = 0; k <= 60; k++)
            {
                float a = angRadius * 1.02f * k / 60f;
                float h = PlanetSurfaceUtility.ApplyGraphGeology(cfg, dir * MathF.Cos(a) + side * MathF.Sin(a), 12f);
                rim = MathF.Max(rim, h);
                foot = h;
            }
            return (center, rim, foot, lavaR - cfg.Radius);
        }
        throw new Xunit.Sdk.XunitException("no volcano found");
    }

    static PlanetConfig VolcanoConfig(float radius, float volcanoRadius, float caldera) => new()
    {
        Radius = radius,
        Seed = 42,
        GeologyNoise = new SimplexNoise(42 + 11000),
        Volcanoes = [new VolcanoRecipe { Radius = volcanoRadius, Height = 75f, CalderaRadius = caldera, Density = 0.3f, Seed = 19 }]
    };

    static PlanetConfig MountainConfig(float radius) => new()
    {
        Radius = radius,
        Seed = 42,
        GeologyNoise = new SimplexNoise(42 + 11000),
        MountainRanges =
        [
            new MountainRangeRecipe
            {
                NodeId = "mountain_range1",
                Height = 78f,
                Frequency = 0.0017f,
                Sharpness = 1.55f,
                WarpStrength = 0.42f,
                RidgeCount = 4,
                Seed = 23
            }
        ]
    };

    static float SampleMountainPeak(float radius)
    {
        var cfg = MountainConfig(radius);
        float peak = 0f;
        const int samples = 720;
        for (int i = 0; i < samples; i++)
        {
            float z = 1f - 2f * (i + 0.5f) / samples;
            float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            float theta = i * 2.3999632f;
            var dir = Vector3.Normalize(new Vector3(r * MathF.Cos(theta), z, r * MathF.Sin(theta)));
            float height = PlanetSurfaceUtility.ApplyGraphGeology(cfg, dir, 12f);
            if (height > peak) peak = height;
        }
        return peak;
    }

    static float SampleLandFraction(float radius)
    {
        var cfg = new PlanetConfig
        {
            Radius = radius,
            Seed = 42,
            GeologyNoise = new SimplexNoise(42 + 11000),
            Continents =
            [
                new ContinentRecipe { Frequency = 0.0011f, Threshold = 0.54f, Strength = 1.05f, Seed = 7 }
            ]
        };

        int land = 0;
        const int samples = 480;
        for (int i = 0; i < samples; i++)
        {
            float z = 1f - 2f * (i + 0.5f) / samples;
            float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            float theta = i * 2.3999632f;
            var dir = new Vector3(r * MathF.Cos(theta), z, r * MathF.Sin(theta));
            if (PlanetSurfaceUtility.SampleContinentLand(cfg, dir) > 0.56f)
                land++;
        }
        return land / (float)samples;
    }
}
