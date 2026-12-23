using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Media;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

/// <summary>URP Lit parity: IBL, HDR sky, shadows, physical lights.</summary>
[Collection("EngineStaticState")]
public sealed class UrpLitParityTests : IDisposable
{
    public UrpLitParityTests()
        => ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));

    public void Dispose()
        => ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));

    static void SetColorSpace(RenderColorSpace cs)
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        s.ColorSpace = cs;
        ProjectQualitySettings.SetCurrent(s);
    }

    static void Near(float expected, float actual, float tol)
        => Assert.True(MathF.Abs(expected - actual) <= tol, $"expected {expected} ± {tol}, got {actual}");

    static void Near(SN.Vector3 expected, SN.Vector3 actual, float tol)
    {
        Near(expected.X, actual.X, tol);
        Near(expected.Y, actual.Y, tol);
        Near(expected.Z, actual.Z, tol);
    }

    // ── Spherical harmonics ──

    [Fact]
    public void SH_ConstantRadiance_GivesSameLambertRadiance()
    {
        var L = new SN.Vector3(0.5f, 1f, 2f);
        var sh = SH9.ProjectFunction(_ => L).ToIrradianceOverPi();
        foreach (var n in new[] { SN.Vector3.UnitY, -SN.Vector3.UnitY, SN.Vector3.UnitX, SN.Vector3.Normalize(new SN.Vector3(1, -2, 3)) })
            Near(L, sh.Evaluate(n), 0.01f);
    }

    [Fact]
    public void SH_ClampedCosineSky_MatchesAnalyticIrradiance()
    {
        // Radiance max(0, y): E(up)/π = 2/3, E(down)/π = 0, E(horizon)/π = 1/4.
        var sh = SH9.ProjectFunction(d => new SN.Vector3(MathF.Max(0f, d.Y))).ToIrradianceOverPi();
        Near(2f / 3f, sh.Evaluate(SN.Vector3.UnitY).X, 0.04f);
        Near(0f, sh.Evaluate(-SN.Vector3.UnitY).X, 0.04f);
        Near(0.25f, sh.Evaluate(SN.Vector3.UnitX).X, 0.04f);
    }

    [Fact]
    public void SH_EquirectProjection_MatchesFunctionProjection()
    {
        const int w = 64, h = 32;
        var rgb = new float[w * h * 3];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            var d = SH9.EquirectDirection((x + 0.5f) / w, (y + 0.5f) / h);
            float v = MathF.Max(0f, d.Y) + 0.25f * MathF.Max(0f, d.X);
            int i = (y * w + x) * 3;
            rgb[i] = rgb[i + 1] = rgb[i + 2] = v;
        }
        var fromImage = SH9.ProjectEquirect(rgb, w, h).ToIrradianceOverPi();
        var fromFunc = SH9.ProjectFunction(d => new SN.Vector3(MathF.Max(0f, d.Y) + 0.25f * MathF.Max(0f, d.X))).ToIrradianceOverPi();
        foreach (var n in new[] { SN.Vector3.UnitY, SN.Vector3.UnitX, -SN.Vector3.UnitZ, -SN.Vector3.UnitY })
            Near(fromFunc.Evaluate(n), fromImage.Evaluate(n), 0.02f);
    }

    [Fact]
    public void SH_EquirectDirection_MatchesShaderConvention()
    {
        Near(SN.Vector3.UnitY, SH9.EquirectDirection(0.5f, 0f), 1e-5f);
        Near(-SN.Vector3.UnitY, SH9.EquirectDirection(0.5f, 1f), 1e-5f);
        Near(-SN.Vector3.UnitZ, SH9.EquirectDirection(0.5f, 0.5f), 1e-5f);
        Near(SN.Vector3.UnitX, SH9.EquirectDirection(0.75f, 0.5f), 1e-5f);
    }

    [Fact]
    public void SH_LerpScaleAndPack()
    {
        var a = SH9.ProjectFunction(_ => SN.Vector3.One);
        var b = a.Scaled(3f);
        var mid = SH9.Lerp(a, b, 0.5f);
        Near(a.Evaluate(SN.Vector3.UnitY) * 2f, mid.Evaluate(SN.Vector3.UnitY), 1e-3f);
        Span<SN.Vector4> packed = stackalloc SN.Vector4[SH9.Count];
        mid.CopyTo(packed);
        Assert.Equal(0f, packed[0].W);
        Assert.True(mid.IsFinite());
    }

    // ── RGBM readback ──

    [Fact]
    public void Rgbm_DecodeAndConstantProjection()
    {
        Near(new SN.Vector3(64f), EnvironmentLighting.DecodeRgbm(255, 255, 255, 255, 64f), 1e-3f);
        Near(SN.Vector3.Zero, EnvironmentLighting.DecodeRgbm(0, 0, 0, 255, 64f), 1e-6f);

        // Radiance 1.0 as IblFilter.frag's EncodeRgbm writes it: m = ceil(255/64)/255, rgb = (1/64)/m.
        float m = MathF.Ceiling(255f / 64f) / 255f;
        byte c = (byte)MathF.Round(1f / 64f / m * 255f);
        int w = EnvironmentLighting.ShWidth, h = EnvironmentLighting.ShHeight;
        var px = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = c;
            px[i * 4 + 3] = (byte)MathF.Round(m * 255f);
        }
        var sh = EnvironmentLighting.ProjectRgbmEquirect(px, w, h, 64f);
        Near(1f, sh.Evaluate(SN.Vector3.UnitY).X, 0.05f);
        Near(1f, sh.Evaluate(-SN.Vector3.UnitX).X, 0.05f);
    }

    // ── GGX prefilter ──

    [Theory]
    [InlineData(128, 5)]
    [InlineData(256, 6)]
    [InlineData(64, 4)]
    [InlineData(4, 0)]
    [InlineData(1, 0)]
    public void Ggx_MaxMip_StopsAt4x4(int size, int expected)
        => Assert.Equal(expected, EnvironmentLighting.GgxMaxMip(size));

    [Fact]
    public void Ggx_RoughnessMipMapping_RoundTrips()
    {
        const int maxMip = 6;
        Assert.Equal(0f, EnvironmentLighting.MipToRoughness(0, maxMip));
        Near(1f, EnvironmentLighting.MipToRoughness(maxMip, maxMip), 1e-5f);
        float prev = -1f;
        for (int level = 0; level <= maxMip; level++)
        {
            float r = EnvironmentLighting.MipToRoughness(level, maxMip);
            Assert.True(r > prev);
            prev = r;
            Near(level, EnvironmentLighting.RoughnessToMip(r, maxMip), 1e-3f);
        }
        Assert.Equal(0f, EnvironmentLighting.MipToRoughness(3, 0));
        Near(maxMip, EnvironmentLighting.RoughnessToMip(2f, maxMip), 1e-5f);
    }

    [Fact]
    public void Ggx_Hammersley_IsVanDerCorput()
    {
        Assert.Equal(0f, EnvironmentLighting.RadicalInverse(0));
        Near(0.5f, EnvironmentLighting.RadicalInverse(1), 1e-7f);
        Near(0.25f, EnvironmentLighting.RadicalInverse(2), 1e-7f);
        Near(0.75f, EnvironmentLighting.RadicalInverse(3), 1e-7f);
        Near(0.125f, EnvironmentLighting.RadicalInverse(4), 1e-7f);
        var p = EnvironmentLighting.Hammersley(3, 8);
        Near(3f / 8f, p.X, 1e-7f);
        Near(0.75f, p.Y, 1e-7f);
    }

    [Fact]
    public void Ggx_ImportanceSamples_AreUnitUpperHemisphere_AndFollowDistribution()
    {
        const int n = 1024;
        double meanZ = 0;
        for (int i = 0; i < n; i++)
        {
            var h = EnvironmentLighting.ImportanceSampleGgx(EnvironmentLighting.Hammersley(i, n), 1f);
            Near(1f, h.Length(), 1e-4f);
            Assert.True(h.Z >= 0f);
            meanZ += h.Z;
        }
        // alpha = 1: GGX D is constant, so H is cosine-distributed and E[cosθ] = 2/3.
        Near(2f / 3f, (float)(meanZ / n), 0.01f);

        for (int i = 0; i < 64; i++)
        {
            var h = EnvironmentLighting.ImportanceSampleGgx(EnvironmentLighting.Hammersley(i, 64), 0.001f);
            Assert.True(h.Z > 0.999f);
        }
    }

    // ── Radiance HDR ──

    [Fact]
    public void Rgbe_DecodeEncode()
    {
        var (r, g, b) = RadianceHdr.DecodeRgbe(128, 64, 32, 129);
        Near(1f, r, 1e-6f);
        Near(0.5f, g, 1e-6f);
        Near(0.25f, b, 1e-6f);
        Assert.Equal((0f, 0f, 0f), RadianceHdr.DecodeRgbe(200, 200, 200, 0));

        foreach (var v in new[] { 0.01f, 0.5f, 1f, 3.7f, 1000f })
        {
            var e = RadianceHdr.EncodeRgbe(v, v * 0.5f, v * 0.25f);
            var d = RadianceHdr.DecodeRgbe(e.R, e.G, e.B, e.E);
            Near(v, d.R, v * 0.01f);
            Near(v * 0.5f, d.G, v * 0.01f);
        }
        Assert.Equal(((byte)0, (byte)0, (byte)0, (byte)0), RadianceHdr.EncodeRgbe(0f, 0f, 0f));
    }

    static byte[] HdrFile(string resolution, IEnumerable<byte> pixels)
    {
        var header = Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\nEXPOSURE=1.0\n\n" + resolution + "\n");
        return header.Concat(pixels).ToArray();
    }

    [Fact]
    public void Rgbe_FlatFile_TopDownAndBottomUp()
    {
        // 2x2: row 0 = (1,0,0) (0,1,0); row 1 = (0,0,1) (1,1,1)
        byte[] px =
        {
            128, 0, 0, 129,  0, 128, 0, 129,
            0, 0, 128, 129,  128, 128, 128, 129,
        };
        var img = RadianceHdr.Decode(HdrFile("-Y 2 +X 2", px));
        Assert.Equal(2, img.Width);
        Assert.Equal(2, img.Height);
        Assert.Equal(new[] { 1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 1f, 1f, 1f }, img.Rgb);

        var flipped = RadianceHdr.Decode(HdrFile("+Y 2 +X 2", px));
        Assert.Equal(new[] { 0f, 0f, 1f, 1f, 1f, 1f, 1f, 0f, 0f, 0f, 1f, 0f }, flipped.Rgb);
    }

    [Fact]
    public void Rgbe_NewRleScanline()
    {
        const int w = 10;
        var data = new List<byte> { 2, 2, 0, w };
        // R: run of 10 × 128; G: dump 10 values; B: run 4 × 0 + run 6 × 64; E: run 10 × 129
        data.AddRange(new byte[] { 128 + 10, 128 });
        data.Add(10);
        data.AddRange(Enumerable.Range(0, 10).Select(i => (byte)(i * 10)));
        data.AddRange(new byte[] { 128 + 4, 0, 128 + 6, 64 });
        data.AddRange(new byte[] { 128 + 10, 129 });
        var img = RadianceHdr.Decode(HdrFile($"-Y 1 +X {w}", data));
        for (int x = 0; x < w; x++)
        {
            Near(1f, img.Rgb[x * 3], 1e-6f);
            Near(x * 10 / 128f, img.Rgb[x * 3 + 1], 1e-6f);
            Near(x < 4 ? 0f : 0.5f, img.Rgb[x * 3 + 2], 1e-6f);
        }
    }

    [Fact]
    public void Rgbe_RejectsBadFiles()
    {
        Assert.ThrowsAny<Exception>(() => RadianceHdr.Decode(Encoding.ASCII.GetBytes("P6\n1 1\n255\n")));
        Assert.ThrowsAny<Exception>(() => RadianceHdr.Decode(HdrFile("-Y 4 +X 4", new byte[] { 1, 2, 3 })));
        var xyze = Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_xyze\n\n-Y 1 +X 1\n").Concat(new byte[] { 1, 1, 1, 129 }).ToArray();
        Assert.ThrowsAny<Exception>(() => RadianceHdr.Decode(xyze));
        Assert.True(RadianceHdr.IsHdrPath("Sky/Studio.HDR"));
        Assert.False(RadianceHdr.IsHdrPath("Sky/Studio.png"));
    }

    [Fact]
    public void Rgb9E5_PackingDecodes()
    {
        static SN.Vector3 Unpack(uint p)
        {
            int e = (int)(p >> 27);
            float s = MathF.ScaleB(1f, e - 15 - 9);
            return new SN.Vector3((p & 511) * s, ((p >> 9) & 511) * s, ((p >> 18) & 511) * s);
        }
        Assert.Equal(0u, GPUTexture.PackRgb9E5(0f, 0f, 0f));
        Near(new SN.Vector3(1f, 0.5f, 0.25f), Unpack(GPUTexture.PackRgb9E5(1f, 0.5f, 0.25f)), 0.005f);
        Near(new SN.Vector3(100f, 10f, 1f), Unpack(GPUTexture.PackRgb9E5(100f, 10f, 1f)), 0.5f);
        Near(65000f, Unpack(GPUTexture.PackRgb9E5(1e9f, 0f, 0f)).X, 128f);
        Assert.Equal(0u, GPUTexture.PackRgb9E5(-5f, float.NaN, 0f) & 0x3FFFF);
    }

    // ── Physical lights ──

    [Fact]
    public void Kelvin_D65IsNearWhite_LowIsWarm_HighIsCool()
    {
        var d65 = LightModel.KelvinToLinearRgb(6500f);
        Assert.True(d65.X > 0.9f && d65.Y > 0.9f && d65.Z > 0.85f, d65.ToString());
        var warm = LightModel.KelvinToLinearRgb(2000f);
        Near(1f, warm.X, 1e-5f);
        Assert.True(warm.Z < 0.2f && warm.Y < 0.6f, warm.ToString());
        var cool = LightModel.KelvinToLinearRgb(15000f);
        Near(1f, cool.Z, 1e-5f);
        Assert.True(cool.X < 0.8f, cool.ToString());

        // Blue/red rises monotonically (blue is clipped to 0 at the very warm end).
        float prevRatio = 0f;
        for (float k = 1000f; k <= 20000f; k += 500f)
        {
            var c = LightModel.KelvinToLinearRgb(k);
            float ratio = c.Z / c.X;
            Assert.True(ratio >= prevRatio && (ratio > prevRatio || ratio == 0f), $"{k}K");
            prevRatio = ratio;
        }
        Assert.True(prevRatio > 1f);
        Assert.Equal(LightModel.KelvinToLinearRgb(1000f), LightModel.KelvinToLinearRgb(10f));
        Assert.Equal(LightModel.KelvinToLinearRgb(6500f), LightModel.KelvinToLinearRgb(float.NaN));
    }

    [Fact]
    public void FilteredColor_IsIdentityWhenTemperatureOff()
    {
        var c = new SN.Vector3(0.2f, 0.6f, 0.9f);
        Assert.Equal(c, LightModel.FilteredColor(c, false, 2000f));
        var warm = LightModel.FilteredColor(SN.Vector3.One, true, 2000f);
        Near(1f, warm.X, 1e-4f);
        Assert.True(warm.Z < warm.Y && warm.Y < warm.X);
    }

    [Fact]
    public void Attenuation_LegacyAndInverseSquare()
    {
        Assert.Equal(1f, LightModel.Attenuation(0f, 10f, LightModel.FalloffLegacy));
        Assert.Equal(0f, LightModel.Attenuation(10f, 10f, LightModel.FalloffLegacy));
        Near(0.5625f, LightModel.Attenuation(5f, 10f, LightModel.FalloffLegacy), 1e-5f);

        Near(0.25f, LightModel.Attenuation(2f, 1000f, LightModel.FalloffInverseSquare), 1e-4f);
        Assert.Equal(0f, LightModel.Attenuation(10f, 10f, LightModel.FalloffInverseSquare));
        Assert.Equal(0f, LightModel.Attenuation(12f, 10f, LightModel.FalloffInverseSquare));
        Assert.True(float.IsFinite(LightModel.Attenuation(0f, 10f, LightModel.FalloffInverseSquare)));
    }

    [Fact]
    public void Falloff_AutoIsLegacyOnlyInGammaWithoutPhysicalUnits()
    {
        Assert.Equal(LightModel.FalloffLegacy, LightModel.ResolveFalloff(LightFalloff.Auto, false, false));
        Assert.Equal(LightModel.FalloffInverseSquare, LightModel.ResolveFalloff(LightFalloff.Auto, false, true));
        Assert.Equal(LightModel.FalloffInverseSquare, LightModel.ResolveFalloff(LightFalloff.Auto, true, false));
        Assert.Equal(LightModel.FalloffLegacy, LightModel.ResolveFalloff(LightFalloff.Legacy, true, true));
        Assert.Equal(LightModel.FalloffInverseSquare, LightModel.ResolveFalloff(LightFalloff.InverseSquare, false, false));
    }

    [Fact]
    public void ShaderIntensity_PhysicalUnits()
    {
        Assert.Equal(3f, LightModel.ShaderIntensity(LightType.Point, 3f, false));
        Assert.Equal(3f, LightModel.ShaderIntensity(LightType.Directional, 3f, false));
        Near(1f, LightModel.ShaderIntensity(LightType.Directional, MathF.PI, true), 1e-5f);
        Near(1f, LightModel.ShaderIntensity(LightType.Point, 4f * MathF.PI * MathF.PI, true), 1e-4f);
        Near(1f, LightModel.ShaderIntensity(LightType.Spot, 4f * MathF.PI * MathF.PI, true), 1e-4f);
    }

    // ── Shadows ──

    [Fact]
    public void ShadowFilter_AutoKeepsHardInGamma()
    {
        Assert.Equal(ShadowSampling.ModeHard, ShadowSampling.ResolveMode(ShadowFilterMode.Auto, false));
        Assert.Equal(ShadowSampling.ModePcf, ShadowSampling.ResolveMode(ShadowFilterMode.Auto, true));
        Assert.Equal(ShadowSampling.ModeSoft, ShadowSampling.ResolveMode(ShadowFilterMode.Soft, false));
        Assert.Equal(ShadowSampling.ModeHard, ShadowSampling.ResolveMode(ShadowFilterMode.Hard, true));
        Assert.Equal(0.5f, ShadowSampling.ClampSoftness(0f));
        Assert.Equal(8f, ShadowSampling.ClampSoftness(100f));
        Assert.Equal(2f, ShadowSampling.ClampSoftness(float.NaN));
    }

    [Fact]
    public void ShadowParams_PackLightSettings()
    {
        Assert.Equal(new SN.Vector4(0f, 2f, 0f, 0.35f), ShadowSampling.BuildParams(null, false, false));

        var light = new Light { ShadowFilter = ShadowFilterMode.Soft, ShadowSoftness = 4f, ContactShadows = true, ContactShadowLength = 0.5f };
        Assert.Equal(new SN.Vector4(ShadowSampling.ModeSoft, 4f, 1f, 0.5f), ShadowSampling.BuildParams(light, false, false));
        Assert.Equal(0f, ShadowSampling.BuildParams(light, false, isES: true).Z);
        light.CastShadows = false;
        Assert.Equal(0f, ShadowSampling.BuildParams(light, true, false).Z);
    }

    [Fact]
    public void LightingUbo_LayoutAppendsShadowAndLightParams()
    {
        Assert.Equal(GlobalUniforms.ExpectedLightingUboSize, Unsafe.SizeOf<LightingUboData>());
        Assert.Equal(576, GlobalUniforms.ExpectedLightingUboSize);
        Assert.Equal(544, (int)Marshal.OffsetOf<LightingUboData>(nameof(LightingUboData.ShadowParams)));
        Assert.Equal(560, (int)Marshal.OffsetOf<LightingUboData>(nameof(LightingUboData.LightParams)));
    }

    // ── Settings defaults / serialization ──

    [Fact]
    public void Defaults_KeepLegacyBehaviour()
    {
        var light = new Light();
        Assert.Equal(ShadowFilterMode.Auto, light.ShadowFilter);
        Assert.Equal(2f, light.ShadowSoftness);
        Assert.False(light.ContactShadows);
        Assert.Equal(LightFalloff.Auto, light.Falloff);
        Assert.False(light.PhysicalUnits);
        Assert.False(light.UseColorTemperature);
        Assert.Equal(6500f, light.ColorTemperature);
        Assert.Equal(light.Intensity, light.GetShaderIntensity());
        Assert.Equal(LightModel.FalloffLegacy, light.GetFalloffMode(false));
        Assert.Equal(new SN.Vector3(1f, 1f, 1f), light.GetFilteredColor01());

        var sky = new Skybox();
        Assert.Equal(SkyMode.Gradient, sky.Mode);
        Assert.Equal(EnvironmentLightingMode.Auto, sky.EnvironmentLighting);
        Assert.Equal(1f, sky.AmbientIntensity);
        Assert.Equal(1f, sky.ReflectionIntensity);
        Assert.Equal(0f, sky.HdriExposure);
        Assert.Null(sky.HdriPath);

        var probe = new ReflectionProbe();
        Assert.Equal(ProbeFiltering.Auto, probe.Filtering);
        Assert.False(probe.UsesGgx(false));
        Assert.True(probe.UsesGgx(true));
        probe.Filtering = ProbeFiltering.Box;
        Assert.False(probe.UsesGgx(true));
        probe.Filtering = ProbeFiltering.GGX;
        Assert.True(probe.UsesGgx(false));
    }

    [Fact]
    public void SkyProbe_AutoOnlyInLinear()
    {
        Assert.False(Skybox.SkyProbeEnabled(null, false));
        Assert.True(Skybox.SkyProbeEnabled(null, true));
        Assert.False(Skybox.SkyProbeEnabled(new Skybox { EnvironmentLighting = EnvironmentLightingMode.Legacy }, true));
        Assert.True(Skybox.SkyProbeEnabled(new Skybox { EnvironmentLighting = EnvironmentLightingMode.SkyProbe }, false));

        // Skyboxes enabled by other tests would decide the mode; unregister them.
        while (Skybox.Active is { } stale) stale.OnDisable();
        SetColorSpace(RenderColorSpace.Gamma);
        Assert.False(EnvironmentLighting.AmbientEnabled);
        SetColorSpace(RenderColorSpace.Linear);
        Assert.True(EnvironmentLighting.AmbientEnabled);
    }

    [Fact]
    public void VertexTangents_OnlyInLinear()
    {
        SetColorSpace(RenderColorSpace.Gamma);
        Assert.False(MeshTangents.VertexTangentsEnabled);
        SetColorSpace(RenderColorSpace.Linear);
        Assert.True(MeshTangents.VertexTangentsEnabled);
    }

    [Fact]
    public void NewSettings_RoundTripThroughSceneJson()
    {
        var go = new GameObject("PersistObject");
        var light = go.AddBehavior<Light>();
        light.ShadowFilter = ShadowFilterMode.Soft;
        light.ShadowSoftness = 3.5f;
        light.ContactShadows = true;
        light.ContactShadowLength = 0.8f;
        light.Falloff = LightFalloff.InverseSquare;
        light.PhysicalUnits = true;
        light.UseColorTemperature = true;
        light.ColorTemperature = 3200f;
        var sky = go.AddBehavior<Skybox>();
        sky.Mode = SkyMode.Hdri;
        sky.HdriPath = "Assets/Sky/studio.hdr";
        sky.HdriExposure = -1.5f;
        sky.EnvironmentLighting = EnvironmentLightingMode.SkyProbe;
        sky.AmbientIntensity = 0.7f;
        sky.SunIntensity = 30f;
        sky.GroundColor = Color.Parse("#204060");
        var probe = go.AddBehavior<ReflectionProbe>();
        probe.Filtering = ProbeFiltering.GGX;

        var back = SceneSerialization.DeserializeGameObjectFromJson(SceneSerialization.SerializeGameObjectToJson(go))!;
        var l2 = back.Behaviors.OfType<Light>().Single();
        Assert.Equal(ShadowFilterMode.Soft, l2.ShadowFilter);
        Assert.Equal(3.5f, l2.ShadowSoftness);
        Assert.True(l2.ContactShadows);
        Assert.Equal(0.8f, l2.ContactShadowLength);
        Assert.Equal(LightFalloff.InverseSquare, l2.Falloff);
        Assert.True(l2.PhysicalUnits);
        Assert.True(l2.UseColorTemperature);
        Assert.Equal(3200f, l2.ColorTemperature);
        var s2 = back.Behaviors.OfType<Skybox>().Single();
        Assert.Equal(SkyMode.Hdri, s2.Mode);
        Assert.Equal("Assets/Sky/studio.hdr", s2.HdriPath);
        Assert.Equal(-1.5f, s2.HdriExposure);
        Assert.Equal(EnvironmentLightingMode.SkyProbe, s2.EnvironmentLighting);
        Assert.Equal(0.7f, s2.AmbientIntensity);
        Assert.Equal(30f, s2.SunIntensity);
        Assert.Equal(Color.Parse("#204060"), s2.GroundColor);
        Assert.Equal(ProbeFiltering.GGX, back.Behaviors.OfType<ReflectionProbe>().Single().Filtering);

        foreach (var b in go.Behaviors.Concat(back.Behaviors)) b.OnDisable();
    }

    [Fact]
    public void OldScenes_WithoutNewKeys_LoadLegacyDefaults()
    {
        var json = $$"""
            { "name": "Old", "behaviors": [
              { "type": "{{typeof(Light).AssemblyQualifiedName}}", "properties": { "Intensity": 2.5 } },
              { "type": "{{typeof(Skybox).AssemblyQualifiedName}}", "properties": { "Ambient": 0.5 } },
              { "type": "{{typeof(ReflectionProbe).AssemblyQualifiedName}}", "properties": { "Intensity": 0.8 } } ] }
            """;
        var go = SceneSerialization.DeserializeGameObjectFromJson(json)!;
        var light = go.Behaviors.OfType<Light>().Single();
        Assert.Equal(2.5f, light.Intensity);
        Assert.Equal(ShadowFilterMode.Auto, light.ShadowFilter);
        Assert.Equal(LightFalloff.Auto, light.Falloff);
        Assert.False(light.PhysicalUnits);
        Assert.False(light.UseColorTemperature);
        var sky = go.Behaviors.OfType<Skybox>().Single();
        Assert.Equal(0.5f, sky.Ambient);
        Assert.Equal(SkyMode.Gradient, sky.Mode);
        Assert.Equal(EnvironmentLightingMode.Auto, sky.EnvironmentLighting);
        Assert.Equal(ProbeFiltering.Auto, go.Behaviors.OfType<ReflectionProbe>().Single().Filtering);

        foreach (var b in go.Behaviors) b.OnDisable();
    }

    // ── Shader sources ──

    static string Builtin(string path, bool es = false)
        => ShaderPreprocessor.PreprocessBuiltin(path, es ? ShaderCompileOptions.OpenGLES : ShaderCompileOptions.Desktop).Source;

    [Fact]
    public void Shaders_UseCompareSamplersAndAmbientSH()
    {
        var shadows = Builtin("Common/Shadows.glsl");
        Assert.Contains("sampler2DShadow uShadowMap", shadows);
        Assert.Contains("SampleShadowSoft", shadows);
        Assert.Contains("sampler2DShadow uLocalShadowAtlas", Builtin("Common/LocalShadows.glsl"));
        Assert.Contains("precision highp sampler2DShadow", Builtin("Common/Shadows.glsl", es: true));

        Assert.Contains("AmbientIrradiance(N", Builtin("Core/Standard.frag.glsl"));
        Assert.Contains("AmbientIrradiance(N", Builtin("Core/DeferredLighting.frag.glsl"));
        Assert.Contains("uAmbientSH", Builtin("Common/PBR.glsl"));
        Assert.Contains("uEnvGgx", Builtin("Common/ReflectionProbes.glsl"));
        Assert.Contains("LocalLightAttenuation", Builtin("Core/Standard.frag.glsl"));

        var ibl = Builtin(EnvironmentLighting.FilterFragPath, es: true);
        Assert.Contains("GGX_SAMPLES 32", ibl);
        Assert.Contains("uRgbmRange", ibl);

        var sky = Builtin("Effects/Sky.frag.glsl");
        Assert.Contains("uSkyMode", sky);
        Assert.Contains("PhysicalSky", sky);
        Assert.Contains("uHdriTex", sky);
    }
}
