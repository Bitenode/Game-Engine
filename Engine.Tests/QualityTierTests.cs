using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class QualityTierTests : IDisposable
{
    readonly string _tempDir;
    readonly Project _project;

    public QualityTierTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "QualityTier_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _project = new Project { Id = Guid.NewGuid(), Name = "QualityTierTest", RootPath = _tempDir };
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

    void WriteRenderingJson(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RenderingJson)!);
        File.WriteAllText(RenderingJson, json);
    }

    // ── Defaults and back-compat ──

    [Fact]
    public void NewFields_DefaultToCurrentBehaviour()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        Assert.Equal(1, s.MsaaSamples);
        Assert.Equal(0f, s.ShadowDistance);
        Assert.Equal(160f, s.EffectiveShadowDistance(QualityPlatform.Desktop));
        Assert.Equal(120f, s.EffectiveShadowDistance(QualityPlatform.Xbox));
        Assert.False(s.LimitsTextures);
        Assert.Equal(0, s.TextureSkipLevels(4096, 4096, 13));
        Assert.Equal(10f, s.LodDistance(10f));
        Assert.Equal(ForwardLightSelector.MaxPerObject, s.EffectiveLightsPerObject(ForwardLightSelector.MaxPerObject));
        Assert.Equal(SsaoQuality.High, s.Ssao);
        Assert.True(s.AllowSsr && s.AllowBloom && s.AllowVolumetricFog && s.AllowTaa && s.AllowPostProcessing);
        Assert.Empty(s.OverriddenPlatforms);
    }

    [Fact]
    public void LegacyRenderingJson_WithoutTierKeys_LoadsUnchangedOnEveryPlatform()
    {
        WriteRenderingJson("""
            { "useDeferredRendering": true,
              "quality": { "level": "High", "shadowsEnabled": true, "shadowResolutionCap": 2048, "maxCascades": 4,
                           "renderScale": 1.0, "vSync": true, "targetFrameRate": 0 } }
            """);
        ProjectRenderingSettings.Load(_project);
        var authored = ProjectQualitySettings.Authored;
        Assert.Equal(QualityLevel.High, authored.Level);
        Assert.Empty(authored.OverriddenPlatforms);
        foreach (var p in Enum.GetValues<QualityPlatform>())
        {
            var r = authored.ResolveFor(p);
            Assert.Equal(2048, r.ShadowResolutionCap);
            Assert.Equal(SsaoQuality.High, r.Ssao);
            Assert.Equal(1f, r.LodBias);
            Assert.Equal(0, r.MaxTextureSize);
        }
    }

    [Fact]
    public void SaveAndLoad_RoundTripsTierFieldsAndOverrides()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        s.ColorSpace = RenderColorSpace.Linear;
        s.ShadowDistance = 250f;
        s.MsaaSamples = 4;
        s.MaxTextureSize = 4096;
        s.TextureMipLimit = 1;
        s.LodBias = 1.5f;
        s.MaxLightsPerObject = 6;
        s.MaxShadowedSpotLights = 3;
        s.MaxShadowedPointLights = 1;
        s.Ssao = SsaoQuality.Medium;
        s.AllowSsr = false;
        s.AllowBloom = false;
        s.AllowVolumetricFog = false;
        s.VolumetricFogMaxSteps = 24;
        s.AllowTaa = false;
        s.AllowPostProcessing = false;
        var android = ProjectQualitySettings.CreatePlatformDefaults(QualityPlatform.Android, s);
        android.RenderScale = 0.7f;
        s.SetOverride(QualityPlatform.Android, android);

        Assert.True(ProjectRenderingSettings.SaveQuality(_project, s));
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Low));
        ProjectRenderingSettings.Load(_project);

        var a = ProjectQualitySettings.Authored;
        Assert.Equal(250f, a.ShadowDistance, 2);
        Assert.Equal(4, a.MsaaSamples);
        Assert.Equal(4096, a.MaxTextureSize);
        Assert.Equal(1, a.TextureMipLimit);
        Assert.Equal(1.5f, a.LodBias, 3);
        Assert.Equal(6, a.MaxLightsPerObject);
        Assert.Equal(3, a.MaxShadowedSpotLights);
        Assert.Equal(1, a.MaxShadowedPointLights);
        Assert.Equal(SsaoQuality.Medium, a.Ssao);
        Assert.False(a.AllowSsr || a.AllowBloom || a.AllowVolumetricFog || a.AllowTaa || a.AllowPostProcessing);
        Assert.Equal(24, a.VolumetricFogMaxSteps);

        var t = a.GetOverride(QualityPlatform.Android);
        Assert.NotNull(t);
        Assert.Equal(0.7f, t!.RenderScale, 3);
        Assert.Equal(60f, t.ShadowDistance, 2);
        Assert.Equal(RenderColorSpace.Linear, t.ColorSpace);
        Assert.Null(a.GetOverride(QualityPlatform.Xbox));

        using var doc = JsonDocument.Parse(File.ReadAllText(RenderingJson));
        var q = doc.RootElement.GetProperty("quality");
        Assert.Equal("Medium", q.GetProperty("ssao").GetString());
        var platforms = q.GetProperty("platforms");
        Assert.True(platforms.TryGetProperty("android", out var androidJson));
        Assert.False(androidJson.TryGetProperty("colorSpace", out _));
        Assert.False(platforms.TryGetProperty("xbox", out _));
    }

    [Fact]
    public void PlatformOverride_InheritsMissingKeysFromBase()
    {
        WriteRenderingJson("""
            { "quality": { "level": "Custom", "shadowResolutionCap": 2048, "lodBias": 1.25, "ssao": "Medium",
                           "platforms": { "android": { "renderScale": 0.8, "ssao": "Off" }, "nonsense": { "renderScale": 2 } } } }
            """);
        ProjectRenderingSettings.Load(_project);
        var android = ProjectQualitySettings.Authored.ResolveFor(QualityPlatform.Android);
        Assert.Equal(0.8f, android.RenderScale, 3);
        Assert.Equal(SsaoQuality.Off, android.Ssao);
        Assert.Equal(2048, android.ShadowResolutionCap);
        Assert.Equal(1.25f, android.LodBias, 3);

        var desktop = ProjectQualitySettings.Authored.ResolveFor(QualityPlatform.Desktop);
        Assert.Equal(1f, desktop.RenderScale, 3);
        Assert.Equal(SsaoQuality.Medium, desktop.Ssao);
        Assert.Single(ProjectQualitySettings.Authored.OverriddenPlatforms);
    }

    [Fact]
    public void PreviewPlatform_SwitchesCurrentToThatTier_AndRaisesChanged()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        s.SetOverride(QualityPlatform.Android, ProjectQualitySettings.CreatePlatformDefaults(QualityPlatform.Android, s));
        ProjectQualitySettings.SetCurrent(s);
        Assert.Equal(QualityPlatform.Desktop, ProjectQualitySettings.ActivePlatform);
        Assert.Equal(2048, ProjectQualitySettings.Current.ShadowResolutionCap);

        int changed = 0;
        void OnChanged() => changed++;
        ProjectQualitySettings.Changed += OnChanged;
        try
        {
            ProjectQualitySettings.SetPreviewPlatform(QualityPlatform.Android);
            Assert.Equal(1, changed);
            Assert.Equal(1024, ProjectQualitySettings.Current.ShadowResolutionCap);
            Assert.Equal(SsaoQuality.Low, ProjectQualitySettings.Current.Ssao);
            Assert.Empty(ProjectQualitySettings.Current.OverriddenPlatforms);

            ProjectQualitySettings.SetPreviewPlatform(QualityPlatform.Xbox);
            Assert.Equal(2048, ProjectQualitySettings.Current.ShadowResolutionCap); // no Xbox tier: base values
            Assert.Single(ProjectQualitySettings.Authored.OverriddenPlatforms);
        }
        finally
        {
            ProjectQualitySettings.Changed -= OnChanged;
        }
    }

    [Fact]
    public void PlatformDefaults_AndroidIsLighter_XboxMirrorsRuntimeClamps()
    {
        var baseline = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        var android = ProjectQualitySettings.CreatePlatformDefaults(QualityPlatform.Android, baseline);
        Assert.True(android.RenderScale < 1f);
        Assert.Equal(2, android.MaxCascades);
        Assert.True(android.ShadowDistance < 160f);
        Assert.False(android.AllowSsr);
        Assert.False(android.AllowVolumetricFog);
        Assert.False(android.AllowTaa);
        Assert.True(android.MaxLightsPerObject < ForwardLightSelector.MaxPerObject);
        Assert.True(android.MaxTextureSize is > 0 and <= 2048);

        var xbox = ProjectQualitySettings.CreatePlatformDefaults(QualityPlatform.Xbox, baseline);
        Assert.Equal(512, xbox.ShadowResolutionCap);
        Assert.Equal(2, xbox.MaxCascades);
        Assert.Equal(120f, xbox.ShadowDistance);
        Assert.Equal(SsaoQuality.Medium, xbox.Ssao);
        Assert.Equal(1, xbox.MaxShadowedSpotLights);
        Assert.Equal(0, xbox.MaxShadowedPointLights);
        Assert.True(xbox.AllowSsr && xbox.AllowTaa && xbox.AllowVolumetricFog);
        Assert.True(xbox.TaaOnPlanets && xbox.TaaForwardPath && xbox.MotionVectorOverlays);
        Assert.Equal(UpscaleFilter.Fsr1, xbox.Upscaler);
        Assert.True(xbox.DynamicResolution);
        Assert.Equal(1f, xbox.RenderScale, 3);

        // Presets still apply to the preset fields only.
        Assert.True(baseline.MatchesPreset(QualityLevel.High));
        baseline.LodBias = 2f;
        Assert.True(baseline.MatchesPreset(QualityLevel.High));
    }

    [Fact]
    public void NewProjectDefaults_SeedAndroidAndXboxTiers()
    {
        Assert.True(ProjectRenderingSettings.WriteNewProjectDefaults(_project));
        ProjectRenderingSettings.Load(_project);
        var a = ProjectQualitySettings.Authored;
        Assert.Equal(QualityLevel.Medium, ProjectQualitySettings.Current.Level);
        Assert.NotNull(a.GetOverride(QualityPlatform.Android));
        Assert.NotNull(a.GetOverride(QualityPlatform.Xbox));
        Assert.Null(a.GetOverride(QualityPlatform.Desktop));
    }

    // ── Application helpers ──

    [Fact]
    public void ApplyPostLimits_DisablesAndCapsEffects()
    {
        var p = new PostProcessSettings
        {
            BloomEnabled = true, SSAOEnabled = true, SSAOSamples = 32, SSREnabled = true, TAAEnabled = true,
            VolumetricFogEnabled = true, VolumetricFogSteps = 64, DepthOfFieldEnabled = true
        };
        var tier = new ProjectQualitySettings { Ssao = SsaoQuality.Low, AllowSsr = false, VolumetricFogMaxSteps = 16 };
        tier.ApplyPostLimits(p);
        Assert.True(p.BloomEnabled);
        Assert.True(p.SSAOEnabled);
        Assert.Equal(8, p.SSAOSamples);
        Assert.False(p.SSREnabled);
        Assert.True(p.TAAEnabled);
        Assert.Equal(16, p.VolumetricFogSteps);

        new ProjectQualitySettings { Ssao = SsaoQuality.Off }.ApplyPostLimits(p);
        Assert.False(p.SSAOEnabled);

        new ProjectQualitySettings { AllowPostProcessing = false }.ApplyPostLimits(p);
        Assert.False(p.BloomEnabled || p.TAAEnabled || p.VolumetricFogEnabled || p.DepthOfFieldEnabled);

        var untouched = new PostProcessSettings { SSAOEnabled = true, SSAOSamples = 32, BloomEnabled = true };
        ProjectQualitySettings.CreatePreset(QualityLevel.Medium).ApplyPostLimits(untouched);
        Assert.Equal(32, untouched.SSAOSamples);
        Assert.True(untouched.BloomEnabled);
        ProjectQualitySettings.CreatePreset(QualityLevel.Medium).ApplyPostLimits(null);
    }

    [Theory]
    [InlineData(0, 0, 4096, 4096, 13, 0)]
    [InlineData(1, 0, 4096, 4096, 13, 1)]
    [InlineData(0, 1024, 4096, 2048, 13, 2)]
    [InlineData(1, 2048, 4096, 4096, 13, 1)]
    [InlineData(3, 0, 4, 4, 3, 2)]
    [InlineData(0, 2048, 1024, 1024, 11, 0)]
    public void TextureSkipLevels_AppliesMipLimitThenSizeCap(int mipLimit, int maxSize, int w, int h, int levels, int expected)
    {
        var s = new ProjectQualitySettings { TextureMipLimit = mipLimit, MaxTextureSize = maxSize };
        Assert.Equal(expected, s.TextureSkipLevels(w, h, levels));
    }

    [Fact]
    public void LodBias_ScalesSelectionDistance_AndLightLimitClamps()
    {
        var s = new ProjectQualitySettings { LodBias = 2f, MaxLightsPerObject = 3 };
        Assert.Equal(50f, s.LodDistance(100f), 3);
        Assert.Equal(3, s.EffectiveLightsPerObject(8));
        Assert.Equal(2, s.EffectiveLightsPerObject(2));
    }

    [Fact]
    public void LocalShadowBudget_HonoursExplicitCounts()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        s.LocalShadowBudget(out int spot, out int point, out _);
        Assert.Equal(4, spot);
        Assert.Equal(2, point);
        s.MaxShadowedSpotLights = 1;
        s.MaxShadowedPointLights = 0;
        s.LocalShadowBudget(out spot, out point, out _);
        Assert.Equal(1, spot);
        Assert.Equal(0, point);
    }

    [Fact]
    public void Normalize_ClampsHandEditedTierValues()
    {
        var s = new ProjectQualitySettings
        {
            MsaaSamples = 3, ShadowDistance = -5f, MaxTextureSize = 10, TextureMipLimit = 9, LodBias = float.NaN,
            MaxLightsPerObject = 99, MaxShadowedSpotLights = -7, VolumetricFogMaxSteps = 1000
        };
        s.Normalize();
        Assert.Equal(2, s.MsaaSamples);
        Assert.Equal(0f, s.ShadowDistance);
        Assert.Equal(ProjectQualitySettings.MinTextureSizeCap, s.MaxTextureSize);
        Assert.Equal(ProjectQualitySettings.MaxMipLimit, s.TextureMipLimit);
        Assert.Equal(1f, s.LodBias);
        Assert.Equal(ForwardLightSelector.MaxPerObject, s.MaxLightsPerObject);
        Assert.Equal(-1, s.MaxShadowedSpotLights);
        Assert.Equal(ProjectQualitySettings.MaxVolumetricFogSteps, s.VolumetricFogMaxSteps);
    }

    [Fact]
    public void Clone_IsDeep_ForOverrides()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        s.SetOverride(QualityPlatform.Android, ProjectQualitySettings.CreatePlatformDefaults(QualityPlatform.Android));
        var c = s.Clone();
        c.GetOverride(QualityPlatform.Android)!.RenderScale = 0.5f;
        Assert.NotEqual(0.5f, s.GetOverride(QualityPlatform.Android)!.RenderScale);
        Assert.Equal(new[] { QualityPlatform.Android }, c.OverriddenPlatforms.ToArray());
    }
}
