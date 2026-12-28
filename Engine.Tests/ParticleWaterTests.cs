using System;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class ParticleWaterTests : IDisposable
{
    public ParticleWaterTests()
        => ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));

    public void Dispose()
        => ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));

    static void SetColorSpace(RenderColorSpace cs)
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        s.ColorSpace = cs;
        ProjectQualitySettings.SetCurrent(s);
    }

    // ── Flipbook ──

    [Fact]
    public void Flipbook_FrameIndexAndBlendFollowAge()
    {
        ParticleFlipbook.Evaluate(0f, 2, 2, blend: true, out int f0, out int f1, out float w);
        Assert.Equal((0, 1, 0f), (f0, f1, w));

        ParticleFlipbook.Evaluate(0.375f, 2, 2, blend: true, out f0, out f1, out w);
        Assert.Equal(1, f0);
        Assert.Equal(2, f1);
        Assert.Equal(0.5f, w, 4);

        ParticleFlipbook.Evaluate(0.375f, 2, 2, blend: false, out f0, out f1, out w);
        Assert.Equal(1, f0);
        Assert.Equal(0f, w);

        // Last frame holds (no blend back to frame 0), age past 1 clamps.
        ParticleFlipbook.Evaluate(1.5f, 2, 2, blend: true, out f0, out f1, out w);
        Assert.Equal((3, 3, 0f), (f0, f1, w));

        ParticleFlipbook.Evaluate(0.7f, 1, 1, blend: true, out f0, out f1, out w);
        Assert.Equal((0, 0, 0f), (f0, f1, w));

        ParticleFlipbook.Evaluate(0.5f, 0, -3, blend: true, out f0, out _, out _);
        Assert.Equal(0, f0);
    }

    [Fact]
    public void Flipbook_CellOffsetsAreRowMajor()
    {
        Assert.Equal(new SN.Vector2(0f, 0f), ParticleFlipbook.CellOffset(0, 2, 2));
        Assert.Equal(new SN.Vector2(0.5f, 0f), ParticleFlipbook.CellOffset(1, 2, 2));
        Assert.Equal(new SN.Vector2(0f, 0.5f), ParticleFlipbook.CellOffset(2, 2, 2));
        Assert.Equal(new SN.Vector2(0.5f, 0.5f), ParticleFlipbook.CellOffset(3, 2, 2));
        Assert.Equal(new SN.Vector2(0.75f, 0.5f), ParticleFlipbook.CellOffset(7, 4, 2));
    }

    // ── Soft particles ──

    [Fact]
    public void SoftFade_RampsOverFadeDistance()
    {
        Assert.Equal(0.5f, ParticleSoftFade.Evaluate(10f, 9.75f, 0.5f), 4);
        Assert.Equal(1f, ParticleSoftFade.Evaluate(10f, 5f, 0.5f));
        Assert.Equal(0f, ParticleSoftFade.Evaluate(10f, 10f, 0.5f));
        Assert.Equal(0f, ParticleSoftFade.Evaluate(10f, 12f, 0.5f));
        Assert.Equal(1f, ParticleSoftFade.Evaluate(10f, 10f, 0f));
    }

    // ── Water optics ──

    [Fact]
    public void Absorption_IsBeerLambertPerChannel()
    {
        var a = new SN.Vector3(0.45f, 0.09f, 0.06f);
        Assert.Equal(SN.Vector3.One, WaterOptics.Transmittance(a, 0f));
        Assert.Equal(SN.Vector3.One, WaterOptics.Transmittance(a, -3f));

        var t = WaterOptics.Transmittance(a, 2f);
        Assert.Equal(MathF.Exp(-0.9f), t.X, 5);
        Assert.Equal(MathF.Exp(-0.18f), t.Y, 5);
        Assert.Equal(MathF.Exp(-0.12f), t.Z, 5);
        Assert.True(t.X < t.Y && t.Y < t.Z, "red is absorbed first");

        // Doubling the distance squares the transmittance.
        var t4 = WaterOptics.Transmittance(a, 4f);
        Assert.Equal(t.X * t.X, t4.X, 5);

        var scene = new SN.Vector3(1f, 0.5f, 0.25f);
        var scatter = new SN.Vector3(0.02f, 0.1f, 0.2f);
        Assert.Equal(scene, WaterOptics.WaterBody(scene, scatter, a, 0f));
        var deep = WaterOptics.WaterBody(scene, scatter, a, 1000f);
        Assert.Equal(scatter.X, deep.X, 4);
        Assert.Equal(scatter.Z, deep.Z, 4);
    }

    [Fact]
    public void Fresnel_ShoreFade_AndGgx()
    {
        Assert.Equal(WaterOptics.F0, WaterOptics.FresnelSchlick(1f), 5);
        Assert.Equal(1f, WaterOptics.FresnelSchlick(0f), 5);
        Assert.True(WaterOptics.FresnelSchlick(0.3f) > WaterOptics.FresnelSchlick(0.8f));

        Assert.Equal(0.5f, WaterOptics.ShoreFade(0.2f, 0.4f), 5);
        Assert.Equal(0f, WaterOptics.ShoreFade(0f, 0.4f));
        Assert.Equal(1f, WaterOptics.ShoreFade(3f, 0.4f));
        Assert.Equal(1f, WaterOptics.ShoreFade(0f, 0f));

        float r = 0.3f, a = r * r;
        Assert.Equal(1f / (MathF.PI * a * a), WaterOptics.GgxDistribution(1f, r), 2);
        Assert.True(WaterOptics.GgxDistribution(1f, 0.1f) > WaterOptics.GgxDistribution(0.9f, 0.1f));
    }

    // ── Settings: defaults, Auto resolution, persistence ──

    [Fact]
    public void FeatureMode_AutoFollowsColorSpace()
    {
        Assert.False(ParticleFeature.Resolve(ParticleFeatureMode.Auto, linearColorSpace: false));
        Assert.True(ParticleFeature.Resolve(ParticleFeatureMode.Auto, linearColorSpace: true));
        Assert.True(ParticleFeature.Resolve(ParticleFeatureMode.On, linearColorSpace: false));
        Assert.False(ParticleFeature.Resolve(ParticleFeatureMode.Off, linearColorSpace: true));

        Assert.False(WaterOptics.ResolvePhysicallyBased(WaterShading.Auto, linearColorSpace: false));
        Assert.True(WaterOptics.ResolvePhysicallyBased(WaterShading.Auto, linearColorSpace: true));
        Assert.True(WaterOptics.ResolvePhysicallyBased(WaterShading.PhysicallyBased, linearColorSpace: false));
        Assert.False(WaterOptics.ResolvePhysicallyBased(WaterShading.Legacy, linearColorSpace: true));
    }

    [Fact]
    public void ParticleEmitter_DefaultsKeepGammaLookAndEnableInLinear()
    {
        var pe = new GameObject("FxDefaults").AddBehavior<ParticleEmitter>();
        Assert.Equal(ParticleFeatureMode.Auto, pe.SoftParticles);
        Assert.Equal(ParticleFeatureMode.Auto, pe.FlipbookBlending);
        Assert.Equal(0.5f, pe.SoftParticleDistance);
        Assert.False(pe.HalfResolution);
        Assert.False(pe.Lit);

        SetColorSpace(RenderColorSpace.Gamma);
        Assert.False(pe.EffectiveSoftParticles);
        Assert.False(pe.EffectiveFlipbookBlending);

        SetColorSpace(RenderColorSpace.Linear);
        Assert.True(pe.EffectiveSoftParticles);
        Assert.True(pe.EffectiveFlipbookBlending);
        pe.SoftParticles = ParticleFeatureMode.Off;
        Assert.False(pe.EffectiveSoftParticles);
    }

    [Fact]
    public void Water_DefaultsKeepGammaLookAndEnableInLinear()
    {
        var water = new GameObject("WaterDefaults").AddBehavior<Water>();
        Assert.Equal(WaterShading.Auto, water.Shading);
        Assert.True(water.Refraction);
        Assert.True(water.ScreenSpaceReflections);
        Assert.Equal((0.45, 0.09, 0.06), (water.Absorption.X, water.Absorption.Y, water.Absorption.Z));

        SetColorSpace(RenderColorSpace.Gamma);
        Assert.False(water.EffectivePhysicallyBased);
        SetColorSpace(RenderColorSpace.Linear);
        Assert.True(water.EffectivePhysicallyBased);
        water.Shading = WaterShading.Legacy;
        Assert.False(water.EffectivePhysicallyBased);
    }

    [Fact]
    public void NewSettings_RoundTripThroughSceneJson()
    {
        var go = new GameObject("FxPersist");
        var pe = go.AddBehavior<ParticleEmitter>();
        pe.SoftParticles = ParticleFeatureMode.On;
        pe.SoftParticleDistance = 1.25f;
        pe.FlipbookBlending = ParticleFeatureMode.Off;
        pe.HalfResolution = true;
        var water = go.AddBehavior<Water>();
        water.Shading = WaterShading.PhysicallyBased;
        water.Refraction = false;
        water.Absorption = new Vector3(0.3, 0.2, 0.1);
        water.ShoreFadeDistance = 1.5f;
        water.Roughness = 0.2f;

        var json = SceneSerialization.SerializeGameObjectToJson(go);
        var back = SceneSerialization.DeserializeGameObjectFromJson(json)!;
        var pe2 = back.Behaviors.OfType<ParticleEmitter>().Single();
        Assert.Equal(ParticleFeatureMode.On, pe2.SoftParticles);
        Assert.Equal(1.25f, pe2.SoftParticleDistance);
        Assert.Equal(ParticleFeatureMode.Off, pe2.FlipbookBlending);
        Assert.True(pe2.HalfResolution);
        var w2 = back.Behaviors.OfType<Water>().Single();
        Assert.Equal(WaterShading.PhysicallyBased, w2.Shading);
        Assert.False(w2.Refraction);
        Assert.Equal((0.3, 0.2, 0.1), (w2.Absorption.X, w2.Absorption.Y, w2.Absorption.Z));
        Assert.Equal(1.5f, w2.ShoreFadeDistance);
        Assert.Equal(0.2f, w2.Roughness);
    }

    [Fact]
    public void OldScenes_WithoutNewKeys_LoadAsAuto()
    {
        var peType = typeof(ParticleEmitter).AssemblyQualifiedName;
        var waterType = typeof(Water).AssemblyQualifiedName;
        var json = $$"""
            { "name": "Old", "behaviors": [
              { "type": "{{peType}}", "properties": { "EmissionRate": 5 } },
              { "type": "{{waterType}}", "properties": { "Reflectivity": 0.7 } } ] }
            """;
        var go = SceneSerialization.DeserializeGameObjectFromJson(json)!;
        var pe = go.Behaviors.OfType<ParticleEmitter>().Single();
        Assert.Equal(5f, pe.EmissionRate);
        Assert.Equal(ParticleFeatureMode.Auto, pe.SoftParticles);
        Assert.Equal(ParticleFeatureMode.Auto, pe.FlipbookBlending);
        Assert.False(pe.HalfResolution);
        var water = go.Behaviors.OfType<Water>().Single();
        Assert.Equal(WaterShading.Auto, water.Shading);
    }

    // ── Shader sources ──

    static string Builtin(string path, bool es = false)
        => ShaderPreprocessor.PreprocessBuiltin(path, es ? ShaderCompileOptions.OpenGLES : ShaderCompileOptions.Desktop).Source;

    [Fact]
    public void Shaders_ExposeNewFeatureUniforms()
    {
        var particleFrag = Builtin("Effects/Particle.frag.glsl");
        Assert.Contains("uSoftFadeDistance", particleFrag);
        Assert.Contains("uFlipbookBlend", particleFrag);
        Assert.Contains("EvaluateAmbientSH", particleFrag);
        Assert.Contains("uFlipbookBlend", Builtin("Effects/Particle.vert.glsl"));
        Assert.Contains("uParticles", Builtin(SceneEffectTargets.ParticleCompositeFrag, es: true));

        var water = Builtin("Effects/Water.frag.glsl");
        Assert.Contains("uWaterPbr", water);
        Assert.Contains("SampleReflectionProbes", water);
        Assert.Contains("uOpaqueDepth", water);

        Assert.DoesNotContain("noise3(", Builtin("Planet/PlanetClouds.frag.glsl").Replace("cloudNoise3(", ""));

        // Upgraded PlanetWater + customizable Underwater post-process (Desktop + OpenGL ES).
        var pwVert = Builtin("Planet/PlanetWater.vert.glsl");
        var pwFrag = Builtin("Planet/PlanetWater.frag.glsl");
        Assert.Contains("uWaterWaveSpeed", pwVert);
        Assert.Contains("vWaveCrest", pwVert);
        Assert.Contains("evalWaterDetailNormal", pwFrag);
        Assert.Contains("evalWaterGgxSpec", pwFrag);
        Assert.Contains("evalWaterFoam", pwFrag);
        Assert.Contains("uWaterRippleStrength", pwFrag);
        Assert.Contains("uWaterRoughness", pwFrag);
        Assert.Contains("uWaterScatterStrength", pwFrag);
        Assert.DoesNotContain("43758.5453", pwFrag);
        Assert.Contains("evalWaterDetailNormal", Builtin("Planet/PlanetWater.frag.glsl", es: true));

        var postFrag = Builtin("PostProcess/PostProcess.frag.glsl");
        Assert.Contains("UwVoronoiCaustic", postFrag);
        Assert.Contains("UwGodRays", postFrag);
        Assert.Contains("UwParticles", postFrag);
        Assert.Contains("uUnderwaterCausticScale", postFrag);
        Assert.Contains("uUnderwaterCausticSpeed", postFrag);
        Assert.Contains("uUnderwaterAbsorption", postFrag);
        Assert.Contains("uUnderwaterGodRays", postFrag);
        Assert.Contains("uUnderwaterParticles", postFrag);
        Assert.Contains("uUnderwaterVignette", postFrag);
        Assert.Contains("uUnderwaterChromatic", postFrag);
        Assert.Contains("UwVoronoiCaustic", Builtin("PostProcess/PostProcess.frag.glsl", es: true));
    }

    [Fact]
    public void CustomizableWaterAndUnderwaterProperties_HaveSensibleDefaults()
    {
        var planet = new PlanetTerrain();
        Assert.Equal(1.0f, planet.WaterWaveScale);
        Assert.Equal(1.0f, planet.WaterWaveSpeed);
        Assert.Equal(1.0f, planet.WaterRippleStrength);
        Assert.Equal(0.08f, planet.WaterRoughness);
        Assert.True(planet.WaterFoamEnabled);
        Assert.False(planet.CustomizeUnderwater);
        Assert.True(planet.UnderwaterGodRays > 0f);
        Assert.True(planet.UnderwaterParticles > 0f);
        Assert.True(planet.UnderwaterAbsorption > 0f);

        var water = new Water();
        Assert.Equal(1.0f, water.UnderwaterCausticScale);
        Assert.Equal(1.0f, water.UnderwaterCausticSpeed);
        Assert.Equal(1.0f, water.UnderwaterAbsorption);
        Assert.True(water.UnderwaterGodRays > 0f);
        Assert.True(water.UnderwaterParticles > 0f);
        Assert.True(water.UnderwaterVignette > 0f);
    }

    [Fact]
    public void WeatherPrecipitation_IsSuppressedWhileUnderwater()
    {
        var waterGo = new GameObject("TestPool");
        waterGo.Transform.Position = new Vector3(0, 10, 0);
        var water = waterGo.AddBehavior<Water>();
        water.Width = 40f;
        water.Length = 40f;
        water.WaveAmplitude = 0f;
        water.Wave2Amplitude = 0f;
        water.OnEnable();
        try
        {
            var weather = new PlanetWeatherController();
            var sheltered = typeof(PlanetWeatherController).GetMethod(
                "IsPrecipitationSheltered",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            Assert.True((bool)sheltered.Invoke(weather, new object[] { new SN.Vector3(0f, 5f, 0f) })!);
            Assert.False((bool)sheltered.Invoke(weather, new object[] { new SN.Vector3(0f, 15f, 0f) })!);
        }
        finally
        {
            water.OnDisable();
        }
    }

    [Fact]
    public void WeatherFogColor_TracksLocalDayAndNightOnThePlanet()
    {
        var day = PlanetWeatherController.ComputeWeatherFogColor(PlanetWeatherState.Snow, sunElevation: 0.7f, ambient: 0.35f);
        var night = PlanetWeatherController.ComputeWeatherFogColor(PlanetWeatherState.Snow, sunElevation: -0.5f, ambient: 0.12f);

        Assert.True(day.X > 0.5f && day.Z > 0.6f, $"Expected bright daytime snow mist, got {day}");
        Assert.True(night.X < 0.05f && night.Y < 0.05f && night.Z < 0.08f,
            $"Night fog should stay dark instead of glowing white against the night sky, got {night}");
        Assert.True(night.Z > night.X, "Night fog should lean cool dark navy.");
    }
}
