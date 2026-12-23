using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Game_Engine.Core;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class ColorSpaceRenderingTests : IDisposable
{
    readonly string _tempDir;
    readonly Project _project;

    public ColorSpaceRenderingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ColorSpace_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _project = new Project
        {
            Id = Guid.NewGuid(),
            Name = "ColorSpaceTest",
            RootPath = _tempDir
        };
        ProjectService.SetRuntime(_project);
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
    }

    public void Dispose()
    {
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
        ProjectRenderingSettings.Load(null);
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ── Setting persistence ──

    [Fact]
    public void Default_IsGamma()
    {
        Assert.Equal(RenderColorSpace.Gamma, new ProjectQualitySettings().ColorSpace);
        Assert.Equal(RenderColorSpace.Gamma, ProjectQualitySettings.CreatePreset(QualityLevel.Ultra).ColorSpace);
        Assert.False(ProjectQualitySettings.LinearActive);
    }

    [Fact]
    public void ExistingProject_WithoutColorSpaceKey_LoadsAsGamma()
    {
        var path = ProjectRenderingSettings.PathFor(_project)!;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ \"useDeferredRendering\": true, \"quality\": { \"level\": \"High\" } }");

        ProjectRenderingSettings.Load(_project);

        Assert.Equal(RenderColorSpace.Gamma, ProjectQualitySettings.Current.ColorSpace);
        Assert.False(ProjectQualitySettings.LinearActive);
    }

    [Fact]
    public void SaveQuality_ThenLoad_RoundTripsColorSpace()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        s.ColorSpace = RenderColorSpace.Linear;
        Assert.True(ProjectRenderingSettings.SaveQuality(_project, s));

        using (var doc = JsonDocument.Parse(File.ReadAllText(ProjectRenderingSettings.PathFor(_project)!)))
            Assert.Equal("Linear", doc.RootElement.GetProperty("quality").GetProperty("colorSpace").GetString());

        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Low));
        ProjectRenderingSettings.Load(_project);
        Assert.Equal(RenderColorSpace.Linear, ProjectQualitySettings.Current.ColorSpace);
        Assert.True(ProjectQualitySettings.LinearActive);

        s.ColorSpace = RenderColorSpace.Gamma;
        ProjectRenderingSettings.SaveQuality(_project, s);
        ProjectRenderingSettings.Load(_project);
        Assert.Equal(RenderColorSpace.Gamma, ProjectQualitySettings.Current.ColorSpace);
    }

    [Fact]
    public void Load_InvalidColorSpace_FallsBackToGamma()
    {
        var path = ProjectRenderingSettings.PathFor(_project)!;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ \"quality\": { \"level\": \"Medium\", \"colorSpace\": \"Bogus\" } }");

        ProjectRenderingSettings.Load(_project);
        Assert.Equal(RenderColorSpace.Gamma, ProjectQualitySettings.Current.ColorSpace);
    }

    [Fact]
    public void WriteNewProjectDefaults_SeedsLinearAndDeferred_ButNeverOverwrites()
    {
        Assert.True(ProjectRenderingSettings.WriteNewProjectDefaults(_project));
        ProjectRenderingSettings.Load(_project);
        Assert.Equal(RenderColorSpace.Linear, ProjectQualitySettings.Current.ColorSpace);
        Assert.True(ProjectRenderingSettings.UseDeferredRendering);
        Assert.Equal(QualityLevel.Medium, ProjectQualitySettings.Current.Level);

        var gamma = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        ProjectRenderingSettings.SaveQuality(_project, gamma);
        Assert.False(ProjectRenderingSettings.WriteNewProjectDefaults(_project));
        ProjectRenderingSettings.Load(_project);
        Assert.Equal(RenderColorSpace.Gamma, ProjectQualitySettings.Current.ColorSpace);
    }

    [Fact]
    public void ColorSpace_IsNotPresetControlled()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        s.ColorSpace = RenderColorSpace.Linear;
        s.ApplyPreset(QualityLevel.Low);
        Assert.Equal(RenderColorSpace.Linear, s.ColorSpace);
        s.RefreshLevelFromValues();
        Assert.Equal(QualityLevel.Low, s.Level);
    }

    // ── Color conversion helpers ──

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(1f, 1f)]
    [InlineData(0.5f, 0.21404f)]
    [InlineData(0.04045f, 0.0031308f)]
    public void SrgbToLinear_MatchesTransferFunction(float srgb, float linear)
    {
        Assert.Equal(linear, ProjectQualitySettings.SrgbToLinear(srgb), 4);
        Assert.Equal(srgb, ProjectQualitySettings.LinearToSrgb(linear), 4);
    }

    [Fact]
    public void ColorToShader_IdentityInGamma_DecodedInLinear_KeepsHdrIntensity()
    {
        var c = new SN.Vector3(0.5f, 0.25f, 1f);
        Assert.Equal(c, ProjectQualitySettings.ColorToShader(c, linear: false));

        var lin = ProjectQualitySettings.ColorToShader(c, linear: true);
        Assert.Equal(ProjectQualitySettings.SrgbToLinear(0.5f), lin.X, 5);
        Assert.Equal(ProjectQualitySettings.SrgbToLinear(0.25f), lin.Y, 5);
        Assert.Equal(1f, lin.Z, 5);

        var hdr = ProjectQualitySettings.ColorToShader(new SN.Vector3(4f, 2f, 0f), linear: true);
        Assert.Equal(4f, hdr.X, 4);
        Assert.Equal(4f * ProjectQualitySettings.SrgbToLinear(0.5f), hdr.Y, 4);
        Assert.Equal(0f, hdr.Z, 5);

        var bytes = ProjectQualitySettings.ColorToShader(255, 128, 0, linear: true);
        Assert.Equal(1f, bytes.X, 5);
        Assert.Equal(ProjectQualitySettings.SrgbToLinear(128 / 255f), bytes.Y, 5);
        Assert.Equal(new SN.Vector3(1f, 128 / 255f, 0f), ProjectQualitySettings.ColorToShader(255, 128, 0, linear: false));
    }

    [Fact]
    public void FrameUbo_HasRenderFlagsSlot()
    {
        Assert.Equal(GlobalUniforms.ExpectedFrameUboSize, Unsafe.SizeOf<FrameUboData>());
        // 368 bytes + previous/unjittered view-projection and the temporal params (motion vectors).
        Assert.Equal(512, GlobalUniforms.ExpectedFrameUboSize);
    }

    // ── TAA jitter ──

    static SN.Vector2 Ndc(SN.Vector3 p, in SN.Matrix4x4 m)
    {
        var c = SN.Vector4.Transform(new SN.Vector4(p, 1f), m);
        return new SN.Vector2(c.X / c.W, c.Y / c.W);
    }

    [Fact]
    public void ApplyClipJitter_ShiftsNdcXYByConstant_AndLeavesDepthAlone()
    {
        var proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(1.0f, 16f / 9f, 0.1f, 500f);
        var jittered = proj;
        GameRenderPipeline.ApplyClipJitter(ref jittered, 0.01f, -0.02f);

        foreach (var p in new[] { new SN.Vector3(0, 0, -1), new SN.Vector3(3, -2, -40), new SN.Vector3(-1, 5, -300) })
        {
            var a = Ndc(p, proj);
            var b = Ndc(p, jittered);
            Assert.Equal(0.01f, b.X - a.X, 4);
            Assert.Equal(-0.02f, b.Y - a.Y, 4);

            var ca = SN.Vector4.Transform(new SN.Vector4(p, 1f), proj);
            var cb = SN.Vector4.Transform(new SN.Vector4(p, 1f), jittered);
            Assert.Equal(ca.Z / ca.W, cb.Z / cb.W, 5);
        }
    }

    [Fact]
    public void PrepareTemporalAA_ReturnsUnjitteredViewProj_AndJittersProjOnly()
    {
        var view = SN.Matrix4x4.CreateLookAt(new SN.Vector3(0, 2, 10), SN.Vector3.Zero, SN.Vector3.UnitY);
        var projOrig = SN.Matrix4x4.CreatePerspectiveFieldOfView(1.0f, 1.5f, 0.1f, 500f);
        var proj = projOrig;
        int frame = 0;

        GameRenderPipeline.PrepareTemporalAA(true, ref frame, resetHistory: true, SN.Matrix4x4.Identity, in view, ref proj,
            1280, 720, out var vpNoJitter, out var invVp, out var prevVp);

        Assert.Equal(1, frame);
        Assert.Equal(view * projOrig, vpNoJitter);
        Assert.Equal(vpNoJitter, prevVp);
        Assert.NotEqual(projOrig, proj);
        Assert.True(SN.Matrix4x4.Invert(vpNoJitter, out var expectedInv));
        Assert.Equal(expectedInv, invVp);

        var prev = vpNoJitter;
        var proj2 = projOrig;
        GameRenderPipeline.PrepareTemporalAA(false, ref frame, resetHistory: false, in prev, in view, ref proj2,
            1280, 720, out _, out _, out var prevVp2);
        Assert.Equal(1, frame);
        Assert.Equal(projOrig, proj2);
        Assert.Equal(prev, prevVp2);
    }

    // ── Built-in shader sources ──

    static string Builtin(string path, bool es = false)
        => ShaderPreprocessor.PreprocessBuiltin(path, es ? ShaderCompileOptions.OpenGLES : ShaderCompileOptions.Desktop).Source;

    [Fact]
    public void AllBuiltinStages_PreprocessForDesktopAndEs()
    {
        var stages = ShaderPreprocessor.GetEmbeddedShaderPaths()
            .Where(p => p.EndsWith(".vert.glsl", StringComparison.OrdinalIgnoreCase)
                        || p.EndsWith(".frag.glsl", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(stages);
        foreach (var path in stages)
        {
            Assert.False(string.IsNullOrWhiteSpace(Builtin(path)), path);
            Assert.False(string.IsNullOrWhiteSpace(Builtin(path, es: true)), path);
        }
    }

    [Theory]
    [InlineData("Effects/Water.frag.glsl")]
    [InlineData("Planet/PlanetWater.frag.glsl")]
    public void WaterShaders_RespectHdrOutput(string path)
    {
        Assert.Contains("uHdrOutput", Builtin(path));
    }

    [Fact]
    public void PostProcess_NoLongerRunsFxaa_AndEncodesSrgb()
    {
        var post = Builtin("PostProcess/PostProcess.frag.glsl");
        Assert.DoesNotContain("uFXAAEnabled", post);
        Assert.Contains("uEncodeSrgb", post);
        Assert.Contains("FXAA", Builtin("PostProcess/Fxaa.frag.glsl"), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("PostProcess/SSAO.frag.glsl")]
    [InlineData("PostProcess/SSR.frag.glsl")]
    [InlineData("Core/DeferredLighting.frag.glsl")]
    public void GBufferReaders_UseSharedNormalDecode(string path)
    {
        Assert.Contains("DecodeGBufferNormal(", Builtin(path));
    }

    [Fact]
    public void GBufferWriter_UsesSharedNormalEncode()
    {
        Assert.Contains("EncodeGBufferNormal(", Builtin("Core/GBuffer.frag.glsl"));
    }

    [Fact]
    public void VolumetricFog_SupportsConfiguredStepsAndCascades()
    {
        var src = Builtin("PostProcess/VolumetricFog.frag.glsl");
        Assert.Contains("#define MAX_FOG_STEPS 64", src);
        Assert.Contains("uShadowVPs[4]", src);
        Assert.Contains("InterleavedGradientNoise", src);
    }

    [Fact]
    public void FrameGlobals_ExposesLinearColorSpaceFlag()
    {
        var src = Builtin("Core/Standard.frag.glsl");
        Assert.Contains("uRenderFlags", src);
        Assert.Contains("uLinearColorSpace", src);
    }
}
