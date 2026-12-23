using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

public sealed class ToneMappingCurveTests
{
    static readonly ToneMapping[] Operators = { ToneMapping.Reinhard, ToneMapping.ACES, ToneMapping.Neutral, ToneMapping.AgX };

    static SN.Vector3 Grey(float v) => new(v);

    [Fact]
    public void Enum_IsAppendOnly()
    {
        Assert.Equal(0, (int)ToneMapping.None);
        Assert.Equal(1, (int)ToneMapping.Reinhard);
        Assert.Equal(2, (int)ToneMapping.ACES);
        Assert.Equal(3, (int)ToneMapping.Neutral);
        Assert.Equal(4, (int)ToneMapping.AgX);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllOperators_MapBlackToBlack(bool linear)
    {
        foreach (var op in Operators)
        {
            var c = ToneMappingMath.Apply(op, SN.Vector3.Zero, linear);
            Assert.True(c.X >= 0f && c.X < 1e-3f, $"{op} linear={linear}: {c.X}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllOperators_AreMonotonicAndBounded(bool linear)
    {
        foreach (var op in Operators)
        {
            float prev = -1f;
            for (float ev = -14f; ev <= 14f; ev += 0.05f)
            {
                float y = ToneMappingMath.Apply(op, Grey(MathF.Pow(2f, ev)), linear).X;
                Assert.True(y >= prev - 1e-6f, $"{op} linear={linear} not monotonic at EV {ev}: {y} < {prev}");
                Assert.InRange(y, 0f, 1f);
                prev = y;
            }
        }
    }

    [Fact]
    public void AcesLegacy_MatchesOldNarkowiczFormula()
    {
        static float Old(float x)
        {
            x *= 0.6f;
            float a = 2.51f, b = 0.03f, c = 2.43f, d = 0.59f, e = 0.14f;
            return Math.Clamp((x * (a * x + b)) / (x * (c * x + d) + e), 0f, 1f);
        }

        foreach (float x in new[] { 0f, 0.01f, 0.18f, 0.5f, 1f, 2f, 8f, 100f })
            Assert.Equal(Old(x), ToneMappingMath.Apply(ToneMapping.ACES, Grey(x), linearOutput: false).X);
    }

    [Fact]
    public void Aces_LinearUsesFittedCurve()
    {
        var fitted = ToneMappingMath.Apply(ToneMapping.ACES, Grey(0.18f), linearOutput: true);
        Assert.Equal(ToneMappingMath.AcesFitted(Grey(0.18f)), fitted);
        // RRT+ODT maps middle grey to ~0.106 display-linear (no ad-hoc 0.6 pre-scale).
        Assert.InRange(fitted.X, 0.10f, 0.112f);
        Assert.Equal(fitted.X, fitted.Y, 4);
        Assert.Equal(fitted.X, fitted.Z, 4);
        Assert.InRange(ToneMappingMath.AcesFitted(Grey(16f)).X, 0.9f, 1f);
        Assert.Equal(1f, ToneMappingMath.AcesFitted(Grey(1000f)).X);
    }

    [Fact]
    public void Neutral_IsLinearMinusToeOffset_Below076()
    {
        var c = new SN.Vector3(0.5f, 0.3f, 0.1f);
        var r = ToneMappingMath.PbrNeutral(c);
        Assert.Equal(0.46f, r.X, 5);
        Assert.Equal(0.26f, r.Y, 5);
        Assert.Equal(0.06f, r.Z, 5);

        Assert.Equal(0.14f, ToneMappingMath.PbrNeutral(Grey(0.18f)).X, 5);
        Assert.Equal(0.75f, ToneMappingMath.PbrNeutral(Grey(0.79f)).X, 5);

        // Toe: x - 6.25x² below 0.08.
        float t = 0.04f;
        Assert.Equal(t - (t - 6.25f * t * t), ToneMappingMath.PbrNeutral(Grey(t)).X, 6);
    }

    [Fact]
    public void Neutral_CompressesHighlights()
    {
        float y = ToneMappingMath.PbrNeutral(Grey(10f)).X;
        Assert.InRange(y, 0.95f, 1f);
        var sat = ToneMappingMath.PbrNeutral(new SN.Vector3(20f, 2f, 0.5f));
        Assert.True(sat.X <= 1f && sat.X > sat.Y && sat.Y > sat.Z);
    }

    [Fact]
    public void AgX_MiddleGreyAndRange()
    {
        var display = ToneMappingMath.AgX(Grey(0.18f), linearize: false);
        Assert.InRange(display.X, 0.47f, 0.52f);
        var linear = ToneMappingMath.AgX(Grey(0.18f), linearize: true);
        Assert.Equal(MathF.Pow(display.X, 2.2f), linear.X, 5);
        Assert.InRange(ToneMappingMath.AgX(Grey(1000f), linearize: true).X, 0.95f, 1f);
        Assert.Equal(ToneMappingMath.AgX(Grey(0.18f), true), ToneMappingMath.Apply(ToneMapping.AgX, Grey(0.18f), true));
        Assert.Equal(ToneMappingMath.AgX(Grey(0.18f), false), ToneMappingMath.Apply(ToneMapping.AgX, Grey(0.18f), false));
    }

    [Fact]
    public void AgX_DesaturatesExtremeColors()
    {
        var c = ToneMappingMath.AgX(new SN.Vector3(50f, 0f, 0f), linearize: true);
        Assert.True(c.Y > 0f && c.Z > 0f, "AgX should bleed very bright primaries toward white");
        Assert.True(c.X > c.Y);
    }

    [Fact]
    public void Reinhard_Unchanged()
    {
        Assert.Equal(0.5f, ToneMappingMath.Reinhard(Grey(1f)).X);
        Assert.Equal(ToneMappingMath.Reinhard(Grey(3f)), ToneMappingMath.Apply(ToneMapping.Reinhard, Grey(3f), true));
    }

    [Fact]
    public void None_IsIdentity()
    {
        var c = new SN.Vector3(0.3f, 2f, 7f);
        Assert.Equal(c, ToneMappingMath.Apply(ToneMapping.None, c, true));
    }
}

public sealed class ShaperAndExposureTests
{
    [Fact]
    public void Shaper_ZeroAndRange()
    {
        Assert.Equal(0f, ToneMappingMath.ShaperEncode(0f));
        Assert.Equal(0f, ToneMappingMath.ShaperDecode(0f));
        Assert.Equal(0f, ToneMappingMath.ShaperEncode(-3f));
        Assert.Equal(1f, ToneMappingMath.ShaperEncode(1e6f));
        Assert.InRange(ToneMappingMath.ShaperDecode(1f), 180f, 182f);
    }

    [Fact]
    public void Shaper_RoundTrips()
    {
        for (float ev = -13f; ev <= 7.4f; ev += 0.1f)
        {
            float x = MathF.Pow(2f, ev);
            float back = ToneMappingMath.ShaperDecode(ToneMappingMath.ShaperEncode(x));
            Assert.True(MathF.Abs(back - x) <= x * 1e-4f + 1e-7f, $"x={x} back={back}");
        }
    }

    [Fact]
    public void Shaper_SceneWhiteLandsOnTexel()
    {
        float texel = ToneMappingMath.ShaperEncode(1f) * (ColorGradingLut.Size - 1);
        Assert.Equal(MathF.Round(texel), texel, 2);
    }

    [Fact]
    public void Ev100_Formula()
    {
        Assert.Equal(1f / 1.2f, ToneMappingMath.ExposureFromEv100(0f, 0f), 6);
        Assert.Equal(1f / 2.4f, ToneMappingMath.ExposureFromEv100(1f, 0f), 6);
        Assert.Equal(2f / 1.2f, ToneMappingMath.ExposureFromEv100(0f, 1f), 6);
        Assert.Equal(1f / (1.2f * 4096f), ToneMappingMath.ExposureFromEv100(12f, 0f), 9);
    }

    [Fact]
    public void EffectiveExposure_MultiplierIsBitIdenticalWithoutCompensation()
    {
        var s = new PostProcessSettings { Exposure = 1.37f };
        Assert.Equal(1.37f, s.EffectiveExposure);
        s.ExposureCompensation = 1f;
        Assert.Equal(2.74f, s.EffectiveExposure, 5);
        s.ExposureMode = ExposureMode.EV100;
        s.ExposureEV100 = 2f;
        Assert.Equal(ToneMappingMath.ExposureFromEv100(2f, 1f), s.EffectiveExposure);
    }
}

public sealed class ColorGradingLutTests
{
    static readonly float[] Samples = { 0f, 0.001f, 0.01f, 0.05f, 0.18f, 0.35f, 0.5f, 0.75f, 0.9f, 1f, 2f, 10f };

    static System.Collections.Generic.IEnumerable<SN.Vector3> Colors()
    {
        foreach (var r in Samples)
            foreach (var g in new[] { 0f, 0.18f, 0.6f, 1f })
                foreach (var b in new[] { 0.02f, 0.4f, 3f })
                    yield return new SN.Vector3(r, g, b);
    }

    [Fact]
    public void NeutralNone_Linear_IsSrgbEncodeThroughShaper()
    {
        var key = ColorGradingLutKey.Neutral(ToneMapping.None, linear: true);
        var lut = ColorGradingLut.BakeFloat(key);
        foreach (var c in Colors())
        {
            var expected = ToneMappingMath.LinearToSrgb(SN.Vector3.Clamp(c, SN.Vector3.Zero, SN.Vector3.One));
            var got = ColorGradingLut.Sample(lut, ColorGradingLut.Size, c);
            Assert.True(MaxDiff(expected, got) < 0.01f, $"{c}: expected {expected}, got {got}");
        }
    }

    [Fact]
    public void NeutralNone_Gamma_IsIdentityThroughShaper()
    {
        var key = ColorGradingLutKey.Neutral(ToneMapping.None, linear: false);
        var lut = ColorGradingLut.BakeFloat(key);
        foreach (var c in Colors())
        {
            var expected = SN.Vector3.Clamp(c, SN.Vector3.Zero, SN.Vector3.One);
            var got = ColorGradingLut.Sample(lut, ColorGradingLut.Size, c);
            // Linear values interpolated in log2 space: ~2.5% relative error between texels.
            Assert.True(MaxDiff(expected, got) <= 0.03f * MathF.Max(expected.X, MathF.Max(expected.Y, expected.Z)) + 1e-4f,
                $"{c}: expected {expected}, got {got}");
        }
    }

    [Theory]
    [InlineData(ToneMapping.ACES)]
    [InlineData(ToneMapping.Neutral)]
    [InlineData(ToneMapping.AgX)]
    [InlineData(ToneMapping.Reinhard)]
    public void NeutralTonemapped_MatchesDirectCurve(ToneMapping op)
    {
        var key = ColorGradingLutKey.Neutral(op, linear: true);
        var lut = ColorGradingLut.BakeFloat(key);
        foreach (var c in Colors())
        {
            var expected = ToneMappingMath.LinearToSrgb(ToneMappingMath.Apply(op, c, true));
            var got = ColorGradingLut.Sample(lut, ColorGradingLut.Size, c);
            // Near-primary colors (a channel ~0 next to a bright one) cross the operators' clamp-at-0 inside
            // one texel, and the sRGB toe magnifies that; ordinary colors stay within ~1/100.
            float maxC = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
            float minC = MathF.Min(c.X, MathF.Min(c.Y, c.Z));
            float tolerance = maxC <= 0f || minC >= 0.05f * maxC ? 0.015f : 0.1f;
            Assert.True(MaxDiff(expected, got) < tolerance, $"{op} {c}: expected {expected}, got {got}");
        }
    }

    [Fact]
    public void WhiteBalance_NeutralAtZero()
    {
        Assert.Equal(SN.Vector3.One, ColorGradingLut.WhiteBalanceCoefficients(0f, 0f));
        var c = new SN.Vector3(0.2f, 0.5f, 0.9f);
        Assert.True(MaxDiff(c, ColorGradingLut.WhiteBalance(c, SN.Vector3.One)) < 1e-3f);
    }

    [Fact]
    public void WhiteBalance_TemperatureWarmsAndTintShiftsGreenMagenta()
    {
        var warm = ColorGradingLut.WhiteBalance(new SN.Vector3(0.5f), ColorGradingLut.WhiteBalanceCoefficients(50f, 0f));
        Assert.True(warm.X > warm.Z, $"warm {warm}");
        var cool = ColorGradingLut.WhiteBalance(new SN.Vector3(0.5f), ColorGradingLut.WhiteBalanceCoefficients(-50f, 0f));
        Assert.True(cool.Z > cool.X, $"cool {cool}");
        var magenta = ColorGradingLut.WhiteBalance(new SN.Vector3(0.5f), ColorGradingLut.WhiteBalanceCoefficients(0f, 50f));
        Assert.True(magenta.Y < magenta.X && magenta.Y < magenta.Z, $"magenta {magenta}");
    }

    [Fact]
    public void LiftGammaGain_NeutralLeavesBakeUnchanged()
    {
        var neutral = ColorGradingLutKey.Neutral(ToneMapping.ACES, linear: true);
        var explicitNeutral = neutral with { Lift = SN.Vector3.Zero, Gamma = SN.Vector3.One, Gain = SN.Vector3.One };
        Assert.Equal(ColorGradingLut.BakeFloat(neutral), ColorGradingLut.BakeFloat(explicitNeutral));

        var lifted = neutral with { Lift = new SN.Vector3(0.1f, 0f, 0f) };
        var black = ColorGradingLut.GradeColor(lifted, SN.Vector3.Zero);
        Assert.True(black.X > 0.05f && black.Y == 0f, $"lifted black {black}");

        var gained = ColorGradingLut.GradeColor(neutral with { ToneMap = ToneMapping.None, EncodeSrgb = false, Gain = new SN.Vector3(2f) }, new SN.Vector3(0.25f));
        Assert.Equal(0.5f, gained.X, 5);
    }

    [Fact]
    public void Contrast_PivotsAroundMiddleGrey()
    {
        var key = ColorGradingLutKey.Neutral(ToneMapping.None, linear: false) with { Contrast = 1.6f };
        Assert.Equal(0.18f, ColorGradingLut.GradeColor(key, new SN.Vector3(0.18f)).X, 4);
        Assert.True(ColorGradingLut.GradeColor(key, new SN.Vector3(0.05f)).X < 0.05f);
        Assert.True(ColorGradingLut.GradeColor(key, new SN.Vector3(0.5f)).X > 0.5f);
    }

    [Fact]
    public void SaturationZero_GivesGrey_AndFilterTints()
    {
        var key = ColorGradingLutKey.Neutral(ToneMapping.None, linear: true) with { Saturation = 0f };
        var g = ColorGradingLut.GradeColor(key, new SN.Vector3(0.6f, 0.2f, 0.1f));
        Assert.Equal(g.X, g.Y, 5);
        Assert.Equal(g.Y, g.Z, 5);

        var tinted = ColorGradingLut.GradeColor(ColorGradingLutKey.Neutral(ToneMapping.None, false) with { ColorFilter = new SN.Vector3(1f, 0.5f, 0.5f) }, new SN.Vector3(0.4f));
        Assert.Equal(0.4f, tinted.X, 5);
        Assert.Equal(0.2f, tinted.Y, 5);
    }

    [Fact]
    public void ShadowsMidtonesHighlights_WeightByLuminance()
    {
        var key = ColorGradingLutKey.Neutral(ToneMapping.None, linear: false) with { Shadows = new SN.Vector3(1f, 1f, 2f) };
        var dark = ColorGradingLut.GradeColor(key, new SN.Vector3(0.02f));
        Assert.True(dark.Z > dark.X * 1.8f, $"dark {dark}");
        var bright = ColorGradingLut.GradeColor(key, new SN.Vector3(0.8f));
        Assert.Equal(bright.X, bright.Z, 5);

        var hi = ColorGradingLutKey.Neutral(ToneMapping.None, linear: false) with { Highlights = new SN.Vector3(0.5f, 1f, 1f) };
        Assert.Equal(0.6f, ColorGradingLut.GradeColor(hi, new SN.Vector3(1.2f)).X, 4);
    }

    [Fact]
    public void BrightnessAndUserLut_ApplyInDisplaySpace()
    {
        var baseKey = ColorGradingLutKey.Neutral(ToneMapping.None, linear: true);
        var bright = ColorGradingLut.GradeColor(baseKey with { Brightness = 0.1f }, new SN.Vector3(0.18f));
        Assert.Equal(ToneMappingMath.LinearToSrgb(0.18f) + 0.1f, bright.X, 4);

        var identity = CubeLut.Parse(CubeLutParsingTests.IdentityCube(2));
        var withIdentity = baseKey with { UserLut = identity, UserLutContribution = 1f };
        var c = new SN.Vector3(0.3f, 0.6f, 0.05f);
        Assert.True(MaxDiff(ColorGradingLut.GradeColor(baseKey, c), ColorGradingLut.GradeColor(withIdentity, c)) < 1e-5f);

        var invert = CubeLut.Parse(CubeLutParsingTests.InvertCube());
        var half = baseKey with { UserLut = invert, UserLutContribution = 0.5f };
        var r = ColorGradingLut.GradeColor(half, c);
        Assert.Equal(0.5f, r.X, 4);
        Assert.Equal(0.5f, r.Y, 4);
    }

    [Fact]
    public void BakeRgba8_SizeAndAlpha()
    {
        var bytes = ColorGradingLut.BakeRgba8(ColorGradingLutKey.Neutral(ToneMapping.ACES, true));
        Assert.Equal(32 * 32 * 32 * 4, bytes.Length);
        for (int i = 3; i < bytes.Length; i += 4) Assert.Equal(255, bytes[i]);
        Assert.Equal(0, bytes[0]);
        Assert.Equal(255, bytes[^2]);
    }

    [Fact]
    public void Key_EqualityTracksSettings()
    {
        var s = new PostProcessSettings { ColorGradingEnabled = true };
        var a = ColorGradingLutKey.FromSettings(s, linear: true, hdrInput: true, userLut: null);
        var b = ColorGradingLutKey.FromSettings(s, linear: true, hdrInput: true, userLut: null);
        Assert.Equal(a, b);
        s.Temperature = 5f;
        Assert.NotEqual(a, ColorGradingLutKey.FromSettings(s, true, true, null));
        Assert.Equal(ToneMapping.None, ColorGradingLutKey.FromSettings(s, true, hdrInput: false, null).ToneMap);
    }

    static float MaxDiff(SN.Vector3 a, SN.Vector3 b)
    {
        var d = SN.Vector3.Abs(a - b);
        return MathF.Max(d.X, MathF.Max(d.Y, d.Z));
    }
}

public sealed class CubeLutParsingTests
{
    internal static string IdentityCube(int n, string header = "")
    {
        var sb = new StringBuilder();
        sb.Append(header);
        sb.AppendLine($"LUT_3D_SIZE {n}");
        for (int b = 0; b < n; b++)
            for (int g = 0; g < n; g++)
                for (int r = 0; r < n; r++)
                    sb.AppendLine(FormattableString.Invariant($"{r / (float)(n - 1)} {g / (float)(n - 1)} {b / (float)(n - 1)}"));
        return sb.ToString();
    }

    internal static string InvertCube()
    {
        var sb = new StringBuilder("LUT_3D_SIZE 2\n");
        for (int b = 0; b < 2; b++)
            for (int g = 0; g < 2; g++)
                for (int r = 0; r < 2; r++)
                    sb.AppendLine($"{1 - r} {1 - g} {1 - b}");
        return sb.ToString();
    }

    [Fact]
    public void Parses_HeaderCommentsAndData()
    {
        string text = "# Created by test\n"
            + "TITLE \"Warm #2 look\"\n"
            + "\n"
            + "DOMAIN_MIN 0 0 0\n"
            + "DOMAIN_MAX 1 1 1   # trailing comment\n"
            + IdentityCube(3);
        var lut = CubeLut.Parse(text);
        Assert.Equal("Warm #2 look", lut.Title);
        Assert.Equal(3, lut.Size);
        Assert.Equal(27 * 3, lut.Data.Length);
        Assert.Equal(SN.Vector3.Zero, lut.DomainMin);
        Assert.Equal(SN.Vector3.One, lut.DomainMax);
        // Red varies fastest.
        Assert.Equal(0.5f, lut.Data[3]);
        Assert.Equal(0f, lut.Data[4]);
        var c = new SN.Vector3(0.2f, 0.7f, 0.4f);
        Assert.True(SN.Vector3.Distance(c, lut.Sample(c)) < 1e-5f);
    }

    [Fact]
    public void Domain_RemapsInput()
    {
        string text = "DOMAIN_MIN 0 0 0\nDOMAIN_MAX 2 2 2\n" + IdentityCube(2);
        var lut = CubeLut.Parse(text);
        var r = lut.Sample(new SN.Vector3(1f, 0.5f, 2f));
        Assert.Equal(0.5f, r.X, 5);
        Assert.Equal(0.25f, r.Y, 5);
        Assert.Equal(1f, r.Z, 5);

        var resolve = CubeLut.Parse("LUT_3D_INPUT_RANGE 0 4\n" + IdentityCube(2));
        Assert.Equal(new SN.Vector3(4f), resolve.DomainMax);
    }

    [Theory]
    [InlineData("LUT_1D_SIZE 4\n0 0 0\n0.3 0.3 0.3\n0.6 0.6 0.6\n1 1 1\n")]
    [InlineData("0 0 0\n")]
    [InlineData("LUT_3D_SIZE 2\n0 0 0\n1 1 1\n")]
    [InlineData("LUT_3D_SIZE 1\n0 0 0\n")]
    [InlineData("LUT_3D_SIZE 2\n0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 x 1\n")]
    [InlineData("LUT_3D_SIZE 2\n0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 1 1\n")]
    [InlineData("DOMAIN_MIN 1 1 1\nDOMAIN_MAX 0 0 0\nLUT_3D_SIZE 2\n0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 1 1\n")]
    [InlineData("")]
    public void RejectsMalformed(string text)
    {
        Assert.Throws<FormatException>(() => CubeLut.Parse(text));
        Assert.False(CubeLut.TryParse(text, out var lut, out var error));
        Assert.Null(lut);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void RejectsTooManyEntries()
    {
        Assert.Throws<FormatException>(() => CubeLut.Parse(IdentityCube(2) + "0.5 0.5 0.5\n"));
    }

    [Fact]
    public void IgnoresUnknownKeywords()
    {
        var lut = CubeLut.Parse("LUT_IN_VIDEO_RANGE\n" + IdentityCube(2));
        Assert.Equal(2, lut.Size);
    }
}

[Collection("EngineStaticState")]
public sealed class CubeLutCacheTests : IDisposable
{
    readonly string _tempDir;

    public CubeLutCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CubeLut_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_tempDir, "Assets", "Luts"));
        ProjectService.SetRuntime(new Project { Id = Guid.NewGuid(), Name = "CubeLutTest", RootPath = _tempDir });
        CubeLutCache.Clear();
    }

    public void Dispose()
    {
        CubeLutCache.Clear();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ResolvesProjectRelative_CachesAndReloadsOnChange()
    {
        string file = Path.Combine(_tempDir, "Assets", "Luts", "look.cube");
        File.WriteAllText(file, CubeLutParsingTests.IdentityCube(2));

        var a = CubeLutCache.Get("Assets/Luts/look.cube");
        Assert.NotNull(a);
        Assert.Same(a, CubeLutCache.Get("Assets/Luts/look.cube"));
        Assert.NotNull(CubeLutCache.Get("Luts/look.cube"));

        File.WriteAllText(file, CubeLutParsingTests.IdentityCube(3));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        Thread.Sleep(1100);
        var b = CubeLutCache.Get("Assets/Luts/look.cube");
        Assert.NotNull(b);
        Assert.NotSame(a, b);
        Assert.Equal(3, b!.Size);
    }

    [Fact]
    public void MissingOrMalformed_ReturnsNull()
    {
        Assert.Null(CubeLutCache.Get(""));
        Assert.Null(CubeLutCache.Get("Assets/Luts/none.cube"));
        File.WriteAllText(Path.Combine(_tempDir, "Assets", "Luts", "bad.cube"), "LUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
        Assert.Null(CubeLutCache.Get("Assets/Luts/bad.cube"));
    }
}

public sealed class PostProcessGradingSettingsTests
{
    [Fact]
    public void Defaults_AreLegacy()
    {
        var v = new PostProcessVolume();
        Assert.Equal(GradingMode.Auto, v.GradingMode);
        Assert.Equal(ExposureMode.Multiplier, v.ExposureMode);
        Assert.Equal(0f, v.ExposureEV100);
        Assert.Equal(0f, v.ExposureCompensation);
        Assert.Equal(0f, v.Temperature);
        Assert.Equal(0f, v.Tint);
        Assert.Equal(SN.Vector3.One, v.Shadows);
        Assert.Equal(SN.Vector3.One, v.Midtones);
        Assert.Equal(SN.Vector3.One, v.Highlights);
        Assert.Equal("", v.LutPath);
        Assert.Equal(1f, v.LutContribution);
        Assert.Equal(ToneMapping.ACES, v.ToneMap);

        var s = PostProcessSettings.FromVolume(v);
        Assert.False(s.UsesLutGrading(linearColorSpace: false));
        Assert.True(s.UsesLutGrading(linearColorSpace: true));
        Assert.Equal(v.Exposure, s.EffectiveExposure);

        var fresh = new PostProcessSettings();
        Assert.Equal(GradingMode.Auto, fresh.GradingMode);
        Assert.Equal(0.3f, fresh.ShadowsEnd);
        Assert.Equal(0.55f, fresh.HighlightsStart);
        Assert.Equal(1f, fresh.HighlightsEnd);
    }

    [Fact]
    public void GradingMode_ExplicitOverridesColorSpace()
    {
        var s = new PostProcessSettings { GradingMode = GradingMode.Legacy };
        Assert.False(s.UsesLutGrading(true));
        s.GradingMode = GradingMode.Lut;
        Assert.True(s.UsesLutGrading(false));
    }

    [Fact]
    public void CopyFrom_CopiesNewFields()
    {
        var v = new PostProcessVolume
        {
            GradingMode = GradingMode.Lut, ExposureMode = ExposureMode.EV100, ExposureEV100 = 3f, ExposureCompensation = -1f,
            Temperature = 20f, Tint = -10f, Shadows = new SN.Vector3(1, 1, 1.2f), Midtones = new SN.Vector3(0.9f),
            Highlights = new SN.Vector3(1.1f), ShadowsStart = 0.1f, ShadowsEnd = 0.2f, HighlightsStart = 0.6f, HighlightsEnd = 0.9f,
            LutPath = "Assets/a.cube", LutContribution = 0.4f, ToneMap = ToneMapping.AgX
        };
        var s = PostProcessSettings.FromVolume(v);
        Assert.Equal(GradingMode.Lut, s.GradingMode);
        Assert.Equal(ExposureMode.EV100, s.ExposureMode);
        Assert.Equal(3f, s.ExposureEV100);
        Assert.Equal(-1f, s.ExposureCompensation);
        Assert.Equal(20f, s.Temperature);
        Assert.Equal(-10f, s.Tint);
        Assert.Equal(v.Shadows, s.Shadows);
        Assert.Equal(v.Midtones, s.Midtones);
        Assert.Equal(v.Highlights, s.Highlights);
        Assert.Equal(0.1f, s.ShadowsStart);
        Assert.Equal(0.2f, s.ShadowsEnd);
        Assert.Equal(0.6f, s.HighlightsStart);
        Assert.Equal(0.9f, s.HighlightsEnd);
        Assert.Equal("Assets/a.cube", s.LutPath);
        Assert.Equal(0.4f, s.LutContribution);
        Assert.Equal(ToneMapping.AgX, s.ToneMap);
    }

    [Fact]
    public void Blend_LegacyMultiplierPathUnchanged()
    {
        var a = new PostProcessVolume { ColorGradingEnabled = true, Exposure = 1f };
        var b = new PostProcessVolume { ColorGradingEnabled = true, Exposure = 3f };
        var s = PostProcessSettings.FromVolume(a);
        s.BlendWith(b, 0.25f);
        Assert.Equal(ExposureMode.Multiplier, s.ExposureMode);
        Assert.Equal(1.5f, s.Exposure);
        Assert.Equal(1.5f, s.EffectiveExposure);
    }

    [Fact]
    public void Blend_Ev100AndMixedModes()
    {
        var a = new PostProcessVolume { ColorGradingEnabled = true, ExposureMode = ExposureMode.EV100, ExposureEV100 = 2f };
        var b = new PostProcessVolume { ColorGradingEnabled = true, ExposureMode = ExposureMode.EV100, ExposureEV100 = 4f, ExposureCompensation = 1f };
        var s = PostProcessSettings.FromVolume(a);
        s.BlendWith(b, 0.5f);
        Assert.Equal(ExposureMode.EV100, s.ExposureMode);
        Assert.Equal(3f, s.ExposureEV100);
        Assert.Equal(0.5f, s.ExposureCompensation);

        var m = new PostProcessVolume { ColorGradingEnabled = true, Exposure = 2f };
        var mixed = PostProcessSettings.FromVolume(m);
        mixed.BlendWith(a, 1f);
        Assert.Equal(ExposureMode.Multiplier, mixed.ExposureMode);
        Assert.Equal(ToneMappingMath.ExposureFromEv100(2f, 0f), mixed.EffectiveExposure, 5);

        var half = PostProcessSettings.FromVolume(m);
        half.BlendWith(a, 0.5f);
        float geo = MathF.Sqrt(2f * ToneMappingMath.ExposureFromEv100(2f, 0f));
        Assert.Equal(geo, half.EffectiveExposure, 4);
    }

    [Fact]
    public void Blend_GradingExtrasLerpTowardNeutral()
    {
        var a = new PostProcessVolume { ColorGradingEnabled = true };
        var b = new PostProcessVolume
        {
            ColorGradingEnabled = true, Temperature = 40f, Tint = 20f, Shadows = new SN.Vector3(2f),
            GradingMode = GradingMode.Lut, ShadowsEnd = 0.5f
        };
        var s = PostProcessSettings.FromVolume(a);
        s.BlendWith(b, 0.5f);
        Assert.Equal(20f, s.Temperature);
        Assert.Equal(10f, s.Tint);
        Assert.Equal(new SN.Vector3(1.5f), s.Shadows);
        Assert.Equal(0.4f, s.ShadowsEnd, 5);
        Assert.Equal(GradingMode.Lut, s.GradingMode);

        var disabled = new PostProcessVolume { ColorGradingEnabled = false, Temperature = 80f };
        var s2 = PostProcessSettings.FromVolume(b);
        s2.BlendWith(disabled, 0.5f);
        Assert.Equal(20f, s2.Temperature);
    }

    [Fact]
    public void Blend_LutPathFadesOutThenIn()
    {
        var a = new PostProcessVolume { ColorGradingEnabled = true, LutPath = "a.cube", LutContribution = 1f };
        var b = new PostProcessVolume { ColorGradingEnabled = true, LutPath = "b.cube", LutContribution = 0.8f };

        var s = PostProcessSettings.FromVolume(a);
        s.BlendWith(b, 0.25f);
        Assert.Equal("a.cube", s.LutPath);
        Assert.Equal(0.5f, s.LutContribution, 5);

        s = PostProcessSettings.FromVolume(a);
        s.BlendWith(b, 0.75f);
        Assert.Equal("b.cube", s.LutPath);
        Assert.Equal(0.4f, s.LutContribution, 5);

        var same = new PostProcessVolume { ColorGradingEnabled = true, LutPath = "a.cube", LutContribution = 0f };
        s = PostProcessSettings.FromVolume(a);
        s.BlendWith(same, 0.5f);
        Assert.Equal("a.cube", s.LutPath);
        Assert.Equal(0.5f, s.LutContribution, 5);
    }

    [Fact]
    public void ScaleEffectStrengths_FadesNewFieldsToNeutral()
    {
        var v = new PostProcessVolume
        {
            ColorGradingEnabled = true, ExposureMode = ExposureMode.EV100, ExposureEV100 = 3f,
            Temperature = 50f, Highlights = new SN.Vector3(2f), LutPath = "x.cube", LutContribution = 1f
        };
        var s = PostProcessSettings.FromVolume(v);
        s.ScaleEffectStrengths(0f);
        Assert.Equal(1f, s.EffectiveExposure, 5);
        Assert.Equal(0f, s.Temperature);
        Assert.Equal(SN.Vector3.One, s.Highlights);
        Assert.Equal(0f, s.LutContribution);

        var m = PostProcessSettings.FromVolume(new PostProcessVolume { ExposureCompensation = 2f });
        m.ScaleEffectStrengths(0.5f);
        Assert.Equal(1f, m.ExposureCompensation);
    }
}
