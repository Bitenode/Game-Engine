using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public class MediaUpgradeTests
{
    // ── Forward light selection ──

    static LocalLightInfo Point(SN.Vector3 pos, float range, float intensity = 1f) => new()
    {
        Position = pos, Range = range, Color = SN.Vector3.One, Intensity = intensity, ShadowSlot = -1,
    };

    [Fact]
    public void ForwardLights_OutOfRangeHasNoInfluence()
    {
        var l = Point(new SN.Vector3(10, 0, 0), 5f);
        Assert.Equal(0f, ForwardLightSelector.Influence(in l, SN.Vector3.Zero, 1f));
        // Bounding sphere reaching into range counts even though the center is outside.
        Assert.True(ForwardLightSelector.Influence(in l, SN.Vector3.Zero, 6f) > 0f);
    }

    [Fact]
    public void ForwardLights_SpotConeRejectsSpheresBehindTheLight()
    {
        var spot = Point(SN.Vector3.Zero, 20f);
        spot.IsSpot = true;
        spot.Direction = SN.Vector3.UnitZ;
        spot.CosInner = MathF.Cos(0.3f);
        spot.CosOuter = MathF.Cos(0.4f);
        Assert.True(ForwardLightSelector.Influence(in spot, new SN.Vector3(0, 0, 5), 0.5f) > 0f);
        Assert.Equal(0f, ForwardLightSelector.Influence(in spot, new SN.Vector3(0, 0, -5), 0.5f));
    }

    [Fact]
    public void ForwardLights_SelectKeepsStrongestFirstAndCapsCount()
    {
        var lights = new LocalLightInfo[12];
        for (int i = 0; i < lights.Length; i++)
            lights[i] = Point(new SN.Vector3(i, 0, 0), 30f, intensity: 1f + i);
        Span<int> idx = stackalloc int[ForwardLightSelector.MaxPerObject];
        Span<float> w = stackalloc float[ForwardLightSelector.MaxPerObject];
        int n = ForwardLightSelector.Select(lights, SN.Vector3.Zero, 0.5f, idx, w);
        Assert.Equal(ForwardLightSelector.MaxPerObject, n);
        for (int i = 1; i < n; i++)
            Assert.True(w[i - 1] >= w[i]);
        Assert.Equal(11, idx[0]);
    }

    // ── Local shadow atlas planning ──

    [Fact]
    public void ShadowPlanner_PointsTakeSixContiguousTilesThenSpots()
    {
        var cands = new[]
        {
            new LocalShadowCandidate { IsPoint = false, Score = 5f },
            new LocalShadowCandidate { IsPoint = true, Score = 1f },
            new LocalShadowCandidate { IsPoint = true, Score = 9f },
            new LocalShadowCandidate { IsPoint = true, Score = 3f },
            new LocalShadowCandidate { IsPoint = false, Score = 7f },
        };
        Span<int> slots = stackalloc int[cands.Length];
        int used = LocalShadowPlanner.Plan(cands, maxSpot: 4, maxPoint: 2, slots);
        Assert.Equal(0, slots[2]);   // strongest point first
        Assert.Equal(6, slots[3]);
        Assert.Equal(-1, slots[1]);  // third point over budget
        Assert.Equal(12, slots[4]);  // spots after the point blocks, strongest first
        Assert.Equal(13, slots[0]);
        Assert.Equal(14, used);
    }

    [Fact]
    public void ShadowPlanner_TileOriginAndScore()
    {
        Assert.Equal(new SN.Vector2(0.25f, 0.5f), LocalShadowPlanner.TileOrigin(9));
        Assert.True(LocalShadowPlanner.Score(1f, 10f, 5f) > LocalShadowPlanner.Score(1f, 10f, 50f));
    }

    [Theory]
    [InlineData(false, 2048, 0, 0, 0)]
    [InlineData(true, 512, 1, 0, 256)]
    [InlineData(true, 1024, 2, 1, 512)]
    [InlineData(true, 2048, 4, 2, 512)]
    [InlineData(true, 4096, 4, 2, 1024)]
    public void ShadowBudget_FollowsQualitySettings(bool enabled, int cap, int spot, int point, int res)
    {
        var q = new ProjectQualitySettings { ShadowsEnabled = enabled, ShadowResolutionCap = cap };
        q.LocalShadowBudget(out int s, out int p, out int r);
        Assert.Equal((spot, point, res), (s, p, r));
    }

    [Fact]
    public void Light_HasShadowBiasAndStrengthDefaults()
    {
        var l = new Light();
        Assert.True(l.CastShadows);
        Assert.Equal(0.05f, l.ShadowBias);
        Assert.Equal(1f, l.ShadowStrength);
    }

    // ── Bloom / exposure / grading ──

    [Fact]
    public void Bloom_LevelCountHonorsIterationsAndSize()
    {
        Assert.Equal(5, BloomChain.LevelCount(1920, 1080, 5));
        Assert.Equal(BloomChain.MaxLevels, BloomChain.LevelCount(4096, 4096, 50));
        Assert.Equal(1, BloomChain.LevelCount(1920, 1080, 0));
        Assert.True(BloomChain.LevelCount(16, 16, 8) <= 3);
    }

    [Fact]
    public void Exposure_AdaptationRateIsFrameRateIndependent()
    {
        Assert.Equal(1f, BloomChain.AdaptationRate(0f, 0.016f));
        float oneStep = BloomChain.AdaptationRate(2f, 0.1f);
        float twoSteps = 1f - (1f - BloomChain.AdaptationRate(2f, 0.05f)) * (1f - BloomChain.AdaptationRate(2f, 0.05f));
        Assert.Equal(oneStep, twoSteps, 4);
    }

    [Fact]
    public void PostProcessSettings_BlendsNewGradingAndExposureFields()
    {
        var baseVol = new PostProcessVolume { ColorGradingEnabled = true, AutoExposureKey = 0.2f, BloomKnee = 0.2f };
        var other = new PostProcessVolume
        {
            ColorGradingEnabled = true,
            Lift = new SN.Vector3(0.2f, 0f, 0f),
            Gain = new SN.Vector3(2f, 2f, 2f),
            ColorFilter = new SN.Vector3(1f, 0.5f, 0.5f),
            AutoExposureEnabled = true,
            AutoExposureKey = 0.6f,
            BloomKnee = 0.8f,
        };
        var s = PostProcessSettings.FromVolume(baseVol);
        Assert.Equal(SN.Vector3.One, s.Gamma);
        s.BlendWith(other, 0.5f);
        Assert.Equal(0.1f, s.Lift.X, 4);
        Assert.Equal(1.5f, s.Gain.Y, 4);
        Assert.Equal(0.75f, s.ColorFilter.Y, 4);
        Assert.Equal(0.4f, s.AutoExposureKey, 4);
        Assert.Equal(0.5f, s.BloomKnee, 4);
        Assert.True(s.AutoExposureEnabled);
    }

    // ── Reflection probes ──

    [Fact]
    public void ReflectionProbe_InfluenceFadesOutsideBox()
    {
        var min = new SN.Vector3(-1, -1, -1);
        var max = new SN.Vector3(1, 1, 1);
        Assert.Equal(1f, ReflectionProbe.Influence(SN.Vector3.Zero, min, max, 2f));
        Assert.Equal(0.5f, ReflectionProbe.Influence(new SN.Vector3(2, 0, 0), min, max, 2f), 4);
        Assert.Equal(0f, ReflectionProbe.Influence(new SN.Vector3(5, 0, 0), min, max, 2f));
    }

    [Fact]
    public void ReflectionProbe_BlendWeightAndSelectionPreferContainingBox()
    {
        Assert.Equal(0f, ReflectionProbe.BlendWeight(0f, 0f));
        Assert.Equal(0.5f, ReflectionProbe.BlendWeight(1f, 1f), 4);
        Assert.Equal(1f, ReflectionProbe.BlendWeight(0f, 1f), 4);

        var p = new SN.Vector3(0, 0, 0);
        float inside = ReflectionProbe.SelectionScore(1f, p, new SN.Vector3(-5), new SN.Vector3(5), new SN.Vector3(4, 0, 0));
        float outside = ReflectionProbe.SelectionScore(1f, p, new SN.Vector3(1, -1, -1), new SN.Vector3(3, 1, 1), new SN.Vector3(2, 0, 0));
        Assert.True(inside > outside);
    }

    // ── Decals ──

    [Fact]
    public void Decal_LifetimeFadeAndAngleFade()
    {
        Assert.Equal(0.8f, Decal.ComputeOpacity(0.8f, 0f, 100f, 1f));
        Assert.Equal(0.8f, Decal.ComputeOpacity(0.8f, 10f, 2f, 1f));
        Assert.Equal(0.4f, Decal.ComputeOpacity(0.8f, 10f, 9.5f, 1f), 4);
        Assert.Equal(0f, Decal.ComputeOpacity(0.8f, 10f, 11f, 1f));

        Assert.Equal(1f, Decal.AngleFadeFactor(1f, 60f));
        Assert.Equal(1f, Decal.AngleFadeFactor(-1f, 60f));           // either side of the projection axis
        Assert.Equal(0.5f, Decal.AngleFadeFactor(0.25f, 60f), 3);    // cos 60° = 0.5
        Assert.Equal(1f, Decal.AngleFadeFactor(0.1f, 0f));            // disabled
    }

    [Fact]
    public void DecalCube_IsClosedAndWoundCounterClockwiseOutward()
    {
        float[] v = DecalRenderer.BuildCube();
        Assert.Equal(36 * 3, v.Length);
        for (int t = 0; t < 12; t++)
        {
            var a = new SN.Vector3(v[t * 9 + 0], v[t * 9 + 1], v[t * 9 + 2]);
            var b = new SN.Vector3(v[t * 9 + 3], v[t * 9 + 4], v[t * 9 + 5]);
            var c = new SN.Vector3(v[t * 9 + 6], v[t * 9 + 7], v[t * 9 + 8]);
            var n = SN.Vector3.Cross(b - a, c - a);
            var centroid = (a + b + c) / 3f;
            Assert.True(SN.Vector3.Dot(n, centroid) > 0f, $"triangle {t} faces inward");
            Assert.All(new[] { a, b, c }, p => Assert.True(MathF.Abs(p.X) <= 0.5f && MathF.Abs(p.Y) <= 0.5f && MathF.Abs(p.Z) <= 0.5f));
        }
    }

    [Fact]
    public void TexturePathCache_RemembersMisses()
    {
        TexturePathCache.Clear();
        Assert.Null(TexturePathCache.Get("definitely_missing_decal_texture_" + Guid.NewGuid().ToString("N") + ".png"));
        Assert.Equal(1, TexturePathCache.Count);
        Assert.Null(TexturePathCache.Get(""));
        Assert.Equal(1, TexturePathCache.Count);
        TexturePathCache.Clear();
    }

    // ── Particles ──

    [Fact]
    public void ParticleCurve_LinearIsIdentityAndKeysInterpolate()
    {
        foreach (float t in new[] { 0f, 0.1f, 0.5f, 0.9f, 1f })
            Assert.Equal(t, ParticleCurve.Evaluate(ParticleCurve.Linear, t), 5);
        var keys = new SN.Vector4(0f, 1f, 1f, 0f);
        Assert.Equal(0.5f, ParticleCurve.Evaluate(keys, 1f / 6f), 4);
        Assert.Equal(1f, ParticleCurve.Evaluate(keys, 0.5f), 4);
        Assert.Equal(0f, ParticleCurve.Evaluate(keys, 2f), 4);
    }

    [Fact]
    public void ParticleCollision_PlaneBouncesAndClampsPosition()
    {
        var pos = new SN.Vector3(0, -0.2f, 0);
        var vel = new SN.Vector3(1, -4, 0);
        Assert.True(ParticleCollision.ResolvePlane(ref pos, ref vel, SN.Vector3.UnitY, 0f, 0.5f));
        Assert.Equal(0f, pos.Y, 5);
        Assert.Equal(2f, vel.Y, 4);
        Assert.Equal(1f, vel.X, 4);

        var above = new SN.Vector3(0, 1, 0);
        var v2 = new SN.Vector3(0, -1, 0);
        Assert.False(ParticleCollision.ResolvePlane(ref above, ref v2, SN.Vector3.UnitY, 0f, 0.5f));
    }

    [Fact]
    public void ParticleSort_OrdersFarthestFirst()
    {
        var pos = new[] { new SN.Vector3(1, 0, 0), new SN.Vector3(10, 0, 0), new SN.Vector3(5, 0, 0) };
        var order = new int[3];
        var keys = new float[3];
        ParticleSort.BackToFront(pos, SN.Vector3.Zero, order, keys);
        Assert.Equal(new[] { 1, 2, 0 }, order);
    }

    [Fact]
    public void ParticleEmitter_EmitBurstAndDefaultsMatchLegacyLook()
    {
        var go = new GameObject("MediaParticles");
        var pe = go.AddBehavior<ParticleEmitter>();
        pe.Stop();
        pe.Clear();
        pe.MaxParticles = 16;

        Assert.Equal(5, pe.Emit(5, new SN.Vector3(1, 2, 3)));
        Assert.Equal(5, pe.ActiveParticleCount);
        Assert.Equal(11, pe.Emit(100));
        Assert.Equal(16, pe.ActiveParticleCount);

        // Default curves reproduce the old start→end lerp.
        pe.EvaluateOverLifetime(0.5f, out float size, out var color);
        Assert.Equal((pe.StartSize + pe.EndSize) * 0.5f, size, 4);
        var legacy = SN.Vector4.Lerp(pe.StartColor, pe.EndColor, 0.5f);
        Assert.Equal(legacy.X, color.X, 4);
        Assert.Equal(legacy.W, color.W, 4);

        Assert.Equal(ParticleBlendMode.Alpha, pe.EffectiveBlendMode);
        pe.Look = ParticleLook.Flame;
        Assert.Equal(ParticleBlendMode.Additive, pe.EffectiveBlendMode);
        pe.BlendMode = ParticleBlendMode.Premultiplied;
        Assert.Equal(ParticleBlendMode.Premultiplied, pe.EffectiveBlendMode);

        Assert.False(pe.IsWeatherEmitter);
        pe.IsWeather = true;
        Assert.True(pe.IsWeatherEmitter);
        var legacyWeather = new GameObject("BiomeWeatherPrecipitation_0").AddBehavior<ParticleEmitter>();
        Assert.True(legacyWeather.IsWeatherEmitter);
    }

    [Fact]
    public void ParticleEmitter_FillInstancedDataSortsBackToFront()
    {
        var go = new GameObject("MediaParticlesSort");
        var pe = go.AddBehavior<ParticleEmitter>();
        pe.Stop();
        pe.Clear();
        pe.MaxParticles = 8;
        pe.Shape = EmitterShape.Sphere;
        pe.ShapeRadius = 0f;
        pe.Emit(1, new SN.Vector3(0, 0, -1));
        pe.Emit(1, new SN.Vector3(0, 0, -20));
        pe.Emit(1, new SN.Vector3(0, 0, -5));

        var dst = new float[8 * 12];
        int n = pe.FillInstancedData(dst, 8, SN.Vector3.Zero);
        Assert.Equal(3, n);
        Assert.Equal(-20f, dst[0 * 12 + 2], 3);
        Assert.Equal(-5f, dst[1 * 12 + 2], 3);
        Assert.Equal(-1f, dst[2 * 12 + 2], 3);
    }
}
