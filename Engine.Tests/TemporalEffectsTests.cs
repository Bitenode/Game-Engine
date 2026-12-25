using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Game_Engine.Core.Rendering.Temporal;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

public sealed class CameraRelativeTemporalTests
{
    static readonly SN.Matrix4x4 Proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 5000f);

    static SN.Matrix4x4 View(SN.Vector3 eye)
        => SN.Matrix4x4.CreateLookAt(eye, eye + new SN.Vector3(0, 0, -1), SN.Vector3.UnitY);

    // Double-precision NDC of world point w seen from a -Z looking camera at eye (identity rotation).
    static (double X, double Y) ReferenceNdc(SN.Vector3 w, SN.Vector3 eye)
    {
        double x = (double)w.X - eye.X, y = (double)w.Y - eye.Y, z = (double)w.Z - eye.Z;
        double cx = x * Proj.M11, cy = y * Proj.M22, cw = -z;
        return (cx / cw, cy / cw);
    }

    [Fact]
    public void CameraRelativeView_MatchesTheAbsoluteViewNearTheOrigin()
    {
        var eye = new SN.Vector3(3f, 2f, 7f);
        var view = SN.Matrix4x4.CreateLookAt(eye, new SN.Vector3(0, 1, 0), SN.Vector3.UnitY);
        var origin = TemporalMath.ViewOrigin(view);
        Assert.True((origin - eye).Length() < 1e-4f);

        var rel = TemporalMath.CameraRelativeView(view, origin);
        var w = new SN.Vector3(-1.5f, 0.25f, 2f);
        var a = SN.Vector3.Transform(w, view);
        var b = SN.Vector3.Transform(w - origin, rel);
        Assert.True((a - b).Length() < 1e-4f);
    }

    [Fact]
    public void PlanetScaleProjection_KeepsPrecisionCameraRelative()
    {
        var eye = new SN.Vector3(200000.3f, 1500.7f, -80000.1f);
        var view = View(eye);
        var w = eye + new SN.Vector3(0.3f, 0.2f, -10f);
        var origin = TemporalMath.ViewOrigin(view);
        var relVp = TemporalMath.CameraRelativeView(view, origin) * Proj;

        var c = SN.Vector4.Transform(new SN.Vector4(w - origin, 1f), relVp);
        var (rx, ry) = ReferenceNdc(w, eye);
        Assert.InRange(Math.Abs(c.X / c.W - rx), 0.0, 1e-4);
        Assert.InRange(Math.Abs(c.Y / c.W - ry), 0.0, 1e-4);
    }

    [Fact]
    public void Record_PrevRelViewProj_ReprojectsLastFrame_AndResetsToCurrent()
    {
        var state = new TemporalState(null!);
        var eyeA = new SN.Vector3(1f, 2f, 3f);
        var eyeB = eyeA + new SN.Vector3(0.5f, 0f, -0.25f);
        var viewA = View(eyeA);
        var viewB = View(eyeB);

        state.Record(true, 0, SN.Vector2.Zero, viewA * Proj, viewA * Proj, reset: true, viewA, Proj);
        Assert.Equal(state.RelViewProjNoJitter, state.PrevRelViewProj);

        state.Record(true, 1, SN.Vector2.Zero, viewB * Proj, viewA * Proj, reset: false, viewB, Proj);
        var w = new SN.Vector3(0.4f, 2.5f, -6f);
        var prevAbs = SN.Vector4.Transform(new SN.Vector4(w, 1f), viewA * Proj);
        var prevRel = SN.Vector4.Transform(new SN.Vector4(w - state.RelativeOrigin, 1f), state.PrevRelViewProj);
        Assert.Equal(prevAbs.X / prevAbs.W, prevRel.X / prevRel.W, 4);
        Assert.Equal(prevAbs.Y / prevAbs.W, prevRel.Y / prevRel.W, 4);

        // Camera-relative velocity equals the absolute one near the world origin.
        var vRel = TemporalMath.VelocityCameraRelative(w, w, state.RelativeOrigin, state.RelViewProjNoJitter, state.PrevRelViewProj);
        var vAbs = TemporalMath.Velocity(w, w, viewB * Proj, viewA * Proj);
        Assert.Equal(vAbs.X, vRel.X, 4);
        Assert.Equal(vAbs.Y, vRel.Y, 4);

        state.Record(true, 2, SN.Vector2.Zero, viewA * Proj, viewB * Proj, reset: true, viewA, Proj);
        Assert.Equal(state.RelViewProjNoJitter, state.PrevRelViewProj);
    }

    [Fact]
    public void PlanetScaleCameraMotion_VelocityMatchesDoubleReference()
    {
        var state = new TemporalState(null!);
        var eyeA = new SN.Vector3(250000.5f, 3200.25f, -120000.75f);
        var eyeB = eyeA + new SN.Vector3(0.5f, 0f, 0f);
        var viewA = View(eyeA);
        var viewB = View(eyeB);
        state.Record(true, 0, SN.Vector2.Zero, viewA * Proj, viewA * Proj, reset: true, viewA, Proj);
        state.Record(true, 1, SN.Vector2.Zero, viewB * Proj, viewA * Proj, reset: false, viewB, Proj);

        var w = eyeB + new SN.Vector3(1f, -0.5f, -12f);
        var v = TemporalMath.VelocityCameraRelative(w, w, state.RelativeOrigin, state.RelViewProjNoJitter, state.PrevRelViewProj);
        var (cx, cy) = ReferenceNdc(w, eyeB);
        var (px, py) = ReferenceNdc(w, eyeA);
        Assert.InRange(Math.Abs(v.X - (cx - px) * 0.5), 0.0, 2e-4);
        Assert.InRange(Math.Abs(v.Y - (cy - py) * 0.5), 0.0, 2e-4);

        // A static camera never reports motion for static geometry, however far from the origin.
        state.Record(true, 2, SN.Vector2.Zero, viewB * Proj, viewB * Proj, reset: false, viewB, Proj);
        var still = TemporalMath.VelocityCameraRelative(w, w, state.RelativeOrigin, state.RelViewProjNoJitter, state.PrevRelViewProj);
        Assert.InRange(still.Length(), 0f, 1e-5f);
    }

    [Fact]
    public void RebaseViewProj_IsIdentityForTheSameOrigin()
    {
        var vp = View(new SN.Vector3(5, 1, 2)) * Proj;
        var o = new SN.Vector3(5, 1, 2);
        Assert.Equal(vp, TemporalMath.RebaseViewProj(vp, o, o));
    }

    [Fact]
    public void LegacyYCoCg_InverseRoundTripsSaturatedColours()
    {
        foreach (var c in new[] { new SN.Vector3(1, 0, 0), new SN.Vector3(0, 1, 0), new SN.Vector3(0, 0, 1), new SN.Vector3(0.9f, 0.4f, 0.1f) })
        {
            var back = TemporalMath.YCoCgToRgb(TemporalMath.RgbToYCoCg(c));
            Assert.True((back - c).Length() < 1e-5f);
        }
        var src = ShaderPreprocessor.PreprocessBuiltin("PostProcess/TaaResolve.frag.glsl", ShaderCompileOptions.OpenGLES).Source;
        Assert.Contains("YCoCgToRGB(clamp(RGBToYCoCg(hist)", src);
    }
}

public sealed class FogLocalLightsTests
{
    [Fact]
    public void LightsPerSample_NeedsClusteredLightingAndReadyClusters()
    {
        var q = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        q.VolumetricFogLocalLights = 8;
        q.ClusteredLighting = false;
        Assert.Equal(0, FogLocalLights.LightsPerSample(q, clustersReady: true));
        q.ClusteredLighting = true;
        Assert.Equal(0, FogLocalLights.LightsPerSample(q, clustersReady: false));
        Assert.Equal(8, FogLocalLights.LightsPerSample(q, clustersReady: true));
        q.VolumetricFogLocalLights = 100;
        Assert.Equal(ProjectQualitySettings.MaxFogLocalLightsCap, FogLocalLights.LightsPerSample(q, true));
        q.VolumetricFogLocalLights = -3;
        Assert.Equal(0, FogLocalLights.LightsPerSample(q, true));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(4, 1)]
    [InlineData(16, 1)]
    [InlineData(17, 2)]
    [InlineData(32, 2)]
    [InlineData(64, 4)]
    public void Stride_CapsLightEvaluationsPerRay(int steps, int stride)
    {
        Assert.Equal(stride, FogLocalLights.Stride(steps));
        Assert.True((Math.Max(1, steps) + stride - 1) / stride <= FogLocalLights.MaxSamples);
    }

    [Fact]
    public void Shaders_HaveClusteredParticleAndFogPaths()
    {
        foreach (var opts in new[] { ShaderCompileOptions.Desktop, ShaderCompileOptions.OpenGLES })
        {
            var particle = ShaderPreprocessor.PreprocessBuiltin("Effects/Particle.frag.glsl", opts).Source;
            Assert.Contains("uClusteredLights", particle);
            Assert.Contains("ClusterLookup(", particle);

            var fog = ShaderPreprocessor.PreprocessBuiltin("PostProcess/VolumetricFog.frag.glsl", opts).Source;
            Assert.Contains("LocalInScatter(", fog);
            Assert.Contains("uFogLocalLights", fog);
            Assert.Contains("uJitterOffset", fog);
        }
    }

    [Fact]
    public void ForwardVelocityShader_IsEmbeddedAndPreprocesses()
    {
        Assert.Contains(ShaderSources.Paths.ForwardVelocityFrag, ShaderPreprocessor.GetEmbeddedShaderPaths());
        foreach (var opts in new[] { ShaderCompileOptions.Desktop, ShaderCompileOptions.OpenGLES })
        {
            var src = ShaderPreprocessor.PreprocessBuiltin(ShaderSources.Paths.ForwardVelocityFrag, opts).Source;
            Assert.Contains("void main", src);
            Assert.Contains("EncodeVelocity(", src);
        }
    }

    [Fact]
    public void OverlayVelocityShaders_AreEmbeddedAndPreprocess()
    {
        var xbox = new ShaderCompileOptions { IsES = false, IsXbox = true };
        string[] paths =
        {
            ShaderSources.Paths.OverlayVelocityFrag,
            ShaderSources.Paths.ReactiveVelocityFrag,
            ShaderSources.Paths.PlanetCloudsVelocityFrag,
            ShaderSources.Paths.PlanetGpuGrassVert,
            ShaderSources.Paths.PlanetForestCanopyVert,
            ShaderSources.Paths.PlanetWaterVert,
            ShaderSources.Paths.WaterVert,
        };
        foreach (var path in paths)
        {
            Assert.Contains(path, ShaderPreprocessor.GetEmbeddedShaderPaths());
            foreach (var opts in new[] { ShaderCompileOptions.Desktop, ShaderCompileOptions.OpenGLES, xbox })
            {
                var src = ShaderPreprocessor.PreprocessBuiltin(path, opts).Source;
                Assert.Contains("void main", src);
            }
        }

        var grassMv = ShaderPreprocessor.PreprocessBuiltin(ShaderSources.Paths.PlanetGpuGrassVert,
            new ShaderCompileOptions { Defines = new Dictionary<string, string?> { ["MOTION_VECTORS"] = null } }).Source;
        Assert.Contains("uPrevWindTime", grassMv);
        Assert.Contains("vPrevWorldPos", grassMv);

        var stdMv = ShaderPreprocessor.PreprocessBuiltin("Core/Standard.vert.glsl",
            new ShaderCompileOptions { Defines = new Dictionary<string, string?> { ["MOTION_VECTORS"] = null } }).Source;
        Assert.Contains("#ifdef MOTION_VECTORS", stdMv);
        Assert.Contains("uPrevWindTime", stdMv);
        Assert.Contains("WindOffset(vPrevWorldPos, uPrevWindTime)", stdMv);
    }
}

public sealed class ShaderPrewarmListTests
{
    static readonly ShaderVariantKey Mv = ShaderVariantKey.Of(("MOTION_VECTORS", null));

    static ProjectQualitySettings Modern()
    {
        var q = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        q.TemporalAA = TaaMode.MotionVectors;
        q.TaaForwardPath = true;
        q.AoMethod = AmbientOcclusionMethod.Gtao;
        q.SsrMode = SsrMode.HiZ;
        q.Upscaler = UpscaleFilter.Fsr1;
        q.DynamicResolution = true;
        q.GBufferDecals = true;
        return q;
    }

    static bool Has(System.Collections.Generic.List<ShaderPrewarmRequest> list, string frag, ShaderVariantKey? variant = null)
        => list.Any(r => r.FragPath == frag && (r.Variant ?? ShaderVariantKey.Empty).Equals(variant ?? ShaderVariantKey.Empty));

    [Fact]
    public void LegacyProject_PrewarmsOnlyTheCommonSet()
    {
        var list = ShaderPrewarmList.Build(ProjectQualitySettings.CreatePreset(QualityLevel.Medium), deferred: true, ScenePrewarmFeatures.Unknown);
        Assert.False(Has(list, ShaderSources.Paths.TaaResolveMVFrag));
        Assert.False(Has(list, ShaderSources.Paths.GtaoFrag));
        Assert.False(Has(list, ShaderSources.Paths.SSRHiZFrag));
        Assert.False(Has(list, ShaderSources.Paths.FsrEasuFrag));
        Assert.True(Has(list, ShaderSources.Paths.TerrainFrag, ShaderVariantKey.Of(("GBUFFER_PASS", null))));
        Assert.True(Has(list, EnvironmentLighting.FilterFragPath));
    }

    [Fact]
    public void ModernDeferred_UnknownScene_PrewarmsEveryEnabledFeature()
    {
        var list = ShaderPrewarmList.Build(Modern(), deferred: true, ScenePrewarmFeatures.Unknown);
        Assert.True(Has(list, ShaderSources.Paths.TaaResolveMVFrag));
        Assert.True(Has(list, ShaderSources.Paths.GBufferFrag, Mv));
        Assert.False(Has(list, ShaderSources.Paths.ForwardVelocityFrag, Mv));
        Assert.False(Has(list, ShaderSources.Paths.PlanetCloudsVelocityFrag));
        Assert.True(Has(list, ShaderSources.Paths.GtaoFrag) && Has(list, ShaderSources.Paths.GtaoTemporalFrag));
        Assert.True(Has(list, ShaderSources.Paths.HiZFrag) && Has(list, ShaderSources.Paths.SSRHiZFrag));
        Assert.True(Has(list, ShaderSources.Paths.SSRResolveFrag) && Has(list, ShaderSources.Paths.SSRResolveFrag, ShaderVariantKey.Of(("SSR_COMPOSITE", null))));
        Assert.True(Has(list, ShaderSources.Paths.FsrEasuFrag) && Has(list, ShaderSources.Paths.FsrRcasFrag));
        Assert.True(Has(list, ShaderSources.Paths.DecalGBufferFrag) && Has(list, ShaderSources.Paths.DecalGBufferFrag, ShaderVariantKey.Of(("DECAL_NORMAL_PASS", null))));
        Assert.Equal(list.Count, list.Distinct().Count());
    }

    [Fact]
    public void OverlayVelocity_IsPrewarmedOnlyWhenEnabled()
    {
        var q = Modern();
        q.MotionVectorOverlays = true;
        var list = ShaderPrewarmList.Build(q, deferred: true, ScenePrewarmFeatures.Unknown);
        Assert.True(Has(list, ShaderSources.Paths.ForwardVelocityFrag, Mv));
        Assert.True(Has(list, ShaderSources.Paths.PlanetCloudsVelocityFrag));
        Assert.True(Has(list, ShaderSources.Paths.ReactiveVelocityFrag));
        Assert.Equal(list.Count, list.Distinct().Count());
    }

    [Fact]
    public void ForwardPath_PrewarmsVelocityButNoDeferredPasses()
    {
        var list = ShaderPrewarmList.Build(Modern(), deferred: false, ScenePrewarmFeatures.Unknown);
        Assert.True(Has(list, ShaderSources.Paths.ForwardVelocityFrag, Mv));
        Assert.False(Has(list, ShaderSources.Paths.GBufferFrag, Mv));
        Assert.False(Has(list, ShaderSources.Paths.GtaoFrag));
        Assert.False(Has(list, ShaderSources.Paths.DecalGBufferFrag));
        Assert.DoesNotContain(list, r => r.FragPath == ShaderSources.Paths.TerrainFrag);
    }

    [Fact]
    public void KnownScene_NarrowsThePlanToWhatItUses()
    {
        var bare = ShaderPrewarmList.Build(Modern(), deferred: true, new ScenePrewarmFeatures(true));
        Assert.False(Has(bare, ShaderSources.Paths.TaaResolveMVFrag));
        Assert.False(Has(bare, ShaderSources.Paths.GtaoFrag));
        Assert.False(Has(bare, ShaderSources.Paths.DecalGBufferFrag));
        Assert.DoesNotContain(bare, r => r.FragPath == ShaderSources.Paths.TerrainFrag);

        var planet = ShaderPrewarmList.Build(Modern(), deferred: true,
            new ScenePrewarmFeatures(true, Planets: true, Taa: true, HalfResParticles: true));
        Assert.True(Has(planet, ShaderSources.Paths.TaaResolveMVFrag));
        Assert.True(Has(planet, ShaderSources.Paths.PlanetTerrainFrag, ShaderVariantKey.Of(("GBUFFER_PASS", null))));
        Assert.True(Has(planet, ShaderSources.Paths.PlanetGpuGrassFrag));
        Assert.True(Has(planet, SceneEffectTargets.ParticleCompositeFrag));
    }

    [Fact]
    public void EveryPlannedProgram_IsAnEmbeddedShader()
    {
        var embedded = ShaderPreprocessor.GetEmbeddedShaderPaths().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = ShaderPrewarmList.Build(Modern(), true, new ScenePrewarmFeatures(true, true, true, true, true, true, true, true));
        list.AddRange(ShaderPrewarmList.Build(Modern(), false, ScenePrewarmFeatures.Unknown));
        foreach (var r in list)
        {
            Assert.Contains(r.VertPath, embedded);
            Assert.Contains(r.FragPath, embedded);
        }
    }

    [Fact]
    public void TerrainGBufferVariant_MergesGBufferPass()
    {
        Assert.Equal(ShaderVariantKey.Of(("GBUFFER_PASS", null)), ViewRenderResources.TerrainGBufferVariant(ShaderVariantKey.Empty));
        var merged = ViewRenderResources.TerrainGBufferVariant(ShaderVariantKey.Of(("TERRAIN_UNITS", "8")));
        Assert.Equal(ShaderVariantKey.Of(("TERRAIN_UNITS", "8"), ("GBUFFER_PASS", null)), merged);
    }

    [Fact]
    public void SceneScan_FindsDecalsHalfResParticlesAndPostVolumes()
    {
        Assert.False(ScenePrewarmFeatures.Scan(Array.Empty<GameObject>()).Known);

        var root = new GameObject("Root");
        var child = new GameObject("Child");
        root.Children.Add(child);
        child.Behaviors.Add(new Decal());
        child.Behaviors.Add(new ParticleEmitter { HalfResolution = true });
        root.Behaviors.Add(new PostProcessVolume { TAAEnabled = true, SSREnabled = true });

        var f = ScenePrewarmFeatures.Scan(new[] { root });
        Assert.True(f.Known && f.Decals && f.HalfResParticles && f.Taa && f.Ssr);
        Assert.False(f.Ssao || f.Terrain || f.Planets);
    }

    [Fact]
    public void Scheduler_ReplansOnlyWhenInputsChange()
    {
        var s = new ShaderPrewarmScheduler();
        var q = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        Assert.True(s.UpdateInputs(1, q, true, 0, false));
        Assert.False(s.UpdateInputs(1, q, true, 0, false));
        Assert.True(s.UpdateInputs(1, q, true, 0, true));    // objects appeared in an empty scene
        Assert.False(s.UpdateInputs(1, q, true, 0, false));  // emptied without a reload: nothing new to compile
        Assert.True(s.UpdateInputs(2, q, true, 0, true));    // scene load
        Assert.True(s.UpdateInputs(2, q.Clone(), true, 0, true)); // new active settings
        Assert.True(s.UpdateInputs(2, q, false, 0, true));   // render path switch
        Assert.True(s.UpdateInputs(2, q, false, 1, true));   // shader hot reload
        Assert.False(s.UpdateInputs(2, q, false, 1, true));
    }
}

[Collection("EngineStaticState")]
public sealed class FogLocalLightsSettingsTests : IDisposable
{
    readonly string _tempDir;
    readonly Project _project;

    public FogLocalLightsSettingsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "M3Fog_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _project = new Project { Id = Guid.NewGuid(), Name = "M3FogTest", RootPath = _tempDir };
        ProjectService.SetRuntime(_project);
        ProjectQualitySettings.SetPreviewPlatform(QualityPlatform.Desktop);
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
    }

    public void Dispose()
    {
        ProjectQualitySettings.SetPreviewPlatform(QualityPlatform.Desktop);
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
        ProjectRenderingSettings.Load(null);
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    string RenderingJson => Path.Combine(_tempDir, "ProjectSettings", "rendering.json");

    [Fact]
    public void LegacyProjects_HaveNoFogLocalLights()
    {
        Assert.Equal(0, ProjectQualitySettings.CreatePreset(QualityLevel.Ultra).VolumetricFogLocalLights);
        Directory.CreateDirectory(Path.GetDirectoryName(RenderingJson)!);
        File.WriteAllText(RenderingJson, """{ "quality": { "level": "High", "clusteredLighting": true } }""");
        ProjectRenderingSettings.Load(_project);
        Assert.Equal(0, ProjectQualitySettings.Authored.VolumetricFogLocalLights);
    }

    [Fact]
    public void FogLocalLights_RoundTripsAndClamps()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        s.ClusteredLighting = true;
        s.VolumetricFogLocalLights = 6;
        Assert.True(ProjectRenderingSettings.SaveQuality(_project, s));
        ProjectRenderingSettings.Load(_project);
        Assert.Equal(6, ProjectQualitySettings.Authored.VolumetricFogLocalLights);
        using (var doc = JsonDocument.Parse(File.ReadAllText(RenderingJson)))
            Assert.Equal(6, doc.RootElement.GetProperty("quality").GetProperty("fogLocalLights").GetInt32());

        File.WriteAllText(RenderingJson, """{ "quality": { "fogLocalLights": 999 } }""");
        ProjectRenderingSettings.Load(_project);
        Assert.Equal(ProjectQualitySettings.MaxFogLocalLightsCap, ProjectQualitySettings.Authored.VolumetricFogLocalLights);
    }

    [Fact]
    public void NewProjects_GetFogLocalLights_ExceptAndroid_CappedOnXbox()
    {
        Assert.True(ProjectRenderingSettings.WriteNewProjectDefaults(_project));
        ProjectRenderingSettings.Load(_project);
        var a = ProjectQualitySettings.Authored;
        Assert.Equal(8, a.VolumetricFogLocalLights);
        Assert.Equal(0, a.ResolveFor(QualityPlatform.Android).VolumetricFogLocalLights);
        Assert.InRange(a.ResolveFor(QualityPlatform.Xbox).VolumetricFogLocalLights, 1, 4);
    }
}
