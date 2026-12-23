#nullable enable
using System;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering
{
    /// <summary>
    /// CPU mirrors of the tone mappers in <c>Shaders/Common/ToneMapping.glsl</c>, the log2 shaper used to
    /// index the grading LUT, and exposure helpers. <see cref="ColorGradingLut"/> bakes with these, so
    /// they must stay in sync with the GLSL.
    /// </summary>
    public static class ToneMappingMath
    {
        // ── Shaper (linear HDR scene color → LUT coordinate) ──

        // 0.625 stops per texel of a 32³ LUT, with scene white (log2 = 0) exactly on texel 19 so curves
        // that clip at 1 (None) are not smeared across the white point.

        /// <summary>log2 of the darkest non-zero value the LUT resolves; also the shaper's bias exponent.</summary>
        public const float ShaperMinLog2 = -11.875f;
        /// <summary>log2 of the brightest value the LUT resolves (~181 × scene white).</summary>
        public const float ShaperMaxLog2 = 7.5f;
        /// <summary>Added before log2 so that 0 encodes to exactly 0.</summary>
        public static readonly float ShaperBias = MathF.Pow(2f, ShaperMinLog2);

        public static float ShaperEncode(float x)
        {
            float l = MathF.Log2(MathF.Max(x, 0f) + ShaperBias);
            return Math.Clamp((l - ShaperMinLog2) / (ShaperMaxLog2 - ShaperMinLog2), 0f, 1f);
        }

        public static float ShaperDecode(float t)
            => MathF.Max(MathF.Pow(2f, t * (ShaperMaxLog2 - ShaperMinLog2) + ShaperMinLog2) - ShaperBias, 0f);

        public static SN.Vector3 ShaperEncode(SN.Vector3 c) => new(ShaperEncode(c.X), ShaperEncode(c.Y), ShaperEncode(c.Z));
        public static SN.Vector3 ShaperDecode(SN.Vector3 t) => new(ShaperDecode(t.X), ShaperDecode(t.Y), ShaperDecode(t.Z));

        // ── Exposure ──

        /// <summary>Physical camera exposure: 2^compensation / (1.2 · 2^EV100) (Lagarde &amp; de Rousiers).</summary>
        public static float ExposureFromEv100(float ev100, float compensation)
            => MathF.Pow(2f, compensation) / (1.2f * MathF.Pow(2f, ev100));

        // ── sRGB transfer (matches Common/ColorSpace.glsl) ──

        public static float LinearToSrgb(float c)
        {
            c = MathF.Max(c, 0f);
            return c >= 0.0031308f ? 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f : c * 12.92f;
        }

        public static float SrgbToLinear(float c)
        {
            c = MathF.Max(c, 0f);
            return c >= 0.04045f ? MathF.Pow((c + 0.055f) / 1.055f, 2.4f) : c / 12.92f;
        }

        public static SN.Vector3 LinearToSrgb(SN.Vector3 c) => new(LinearToSrgb(c.X), LinearToSrgb(c.Y), LinearToSrgb(c.Z));
        public static SN.Vector3 SrgbToLinear(SN.Vector3 c) => new(SrgbToLinear(c.X), SrgbToLinear(c.Y), SrgbToLinear(c.Z));

        // ── Tone mappers ──

        /// <summary>
        /// Apply <paramref name="op"/>. <paramref name="linearOutput"/> is true in Linear projects: ACES uses
        /// Hill's fit and AgX is linearized for the sRGB encode; false keeps the legacy Gamma curves.
        /// </summary>
        public static SN.Vector3 Apply(ToneMapping op, SN.Vector3 c, bool linearOutput) => op switch
        {
            ToneMapping.Reinhard => Reinhard(c),
            ToneMapping.ACES => linearOutput ? AcesFitted(c) : AcesLegacy(c),
            ToneMapping.Neutral => PbrNeutral(c),
            ToneMapping.AgX => AgX(c, linearOutput),
            _ => c,
        };

        public static SN.Vector3 Reinhard(SN.Vector3 c) => c / (c + SN.Vector3.One);

        /// <summary>Narkowicz ACES fit with the legacy 0.6 pre-scale (Gamma projects).</summary>
        public static SN.Vector3 AcesLegacy(SN.Vector3 c) => new(AcesLegacy(c.X), AcesLegacy(c.Y), AcesLegacy(c.Z));

        public static float AcesLegacy(float x)
        {
            x *= 0.6f;
            const float a = 2.51f, b = 0.03f, cc = 2.43f, d = 0.59f, e = 0.14f;
            return Math.Clamp((x * (a * x + b)) / (x * (cc * x + d) + e), 0f, 1f);
        }

        /// <summary>Stephen Hill's ACESFitted: sRGB → AP1 (with RRT saturation), RRT+ODT fit, back to linear sRGB.</summary>
        public static SN.Vector3 AcesFitted(SN.Vector3 c)
        {
            var v = new SN.Vector3(
                0.59719f * c.X + 0.35458f * c.Y + 0.04823f * c.Z,
                0.07600f * c.X + 0.90834f * c.Y + 0.01566f * c.Z,
                0.02840f * c.X + 0.13383f * c.Y + 0.83777f * c.Z);
            v = new SN.Vector3(RrtAndOdtFit(v.X), RrtAndOdtFit(v.Y), RrtAndOdtFit(v.Z));
            var o = new SN.Vector3(
                1.60475f * v.X - 0.53108f * v.Y - 0.07367f * v.Z,
                -0.10208f * v.X + 1.10813f * v.Y - 0.00605f * v.Z,
                -0.00327f * v.X - 0.07276f * v.Y + 1.07602f * v.Z);
            return SN.Vector3.Clamp(o, SN.Vector3.Zero, SN.Vector3.One);
        }

        public static float RrtAndOdtFit(float v)
        {
            float a = v * (v + 0.0245786f) - 0.000090537f;
            float b = v * (0.983729f * v + 0.4329510f) + 0.238081f;
            return a / b;
        }

        /// <summary>Khronos PBR Neutral: linear (minus a small toe offset) until 0.76, then a hue-preserving shoulder.</summary>
        public static SN.Vector3 PbrNeutral(SN.Vector3 c)
        {
            const float startCompression = 0.8f - 0.04f;
            const float desaturation = 0.15f;

            float x = MathF.Min(c.X, MathF.Min(c.Y, c.Z));
            float offset = x < 0.08f ? x - 6.25f * x * x : 0.04f;
            c -= new SN.Vector3(offset);

            float peak = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
            if (peak < startCompression) return c;

            const float d = 1f - startCompression;
            float newPeak = 1f - d * d / (peak + d - startCompression);
            c *= newPeak / peak;

            float g = 1f - 1f / (desaturation * (peak - newPeak) + 1f);
            return SN.Vector3.Lerp(c, new SN.Vector3(newPeak), g);
        }

        public const float AgxMinEv = -12.47393f;
        public const float AgxMaxEv = 4.026069f;

        /// <summary>
        /// Sobotka AgX (default look): inset matrix, log2 encode over [<see cref="AgxMinEv"/>, <see cref="AgxMaxEv"/>],
        /// 6th-order sigmoid fit, outset matrix. <paramref name="linearize"/> applies the 2.2 display EOTF so the
        /// result can go through the sRGB encode; without it the result is display-encoded.
        /// </summary>
        public static SN.Vector3 AgX(SN.Vector3 c, bool linearize)
        {
            c = SN.Vector3.Max(c, SN.Vector3.Zero);
            var v = new SN.Vector3(
                0.842479062253094f * c.X + 0.0784335999999992f * c.Y + 0.0792237451477643f * c.Z,
                0.0423282422610123f * c.X + 0.878468636469772f * c.Y + 0.0791661274605434f * c.Z,
                0.0423756549057051f * c.X + 0.0784336f * c.Y + 0.879142973793104f * c.Z);
            v = new SN.Vector3(AgxCurve(AgxLog(v.X)), AgxCurve(AgxLog(v.Y)), AgxCurve(AgxLog(v.Z)));
            var o = new SN.Vector3(
                1.19687900512017f * v.X - 0.0980208811401368f * v.Y - 0.0990297440797205f * v.Z,
                -0.0528968517574562f * v.X + 1.15190312990417f * v.Y - 0.0989611768448433f * v.Z,
                -0.0529716355144438f * v.X - 0.0980434501171241f * v.Y + 1.15107367264116f * v.Z);
            o = SN.Vector3.Clamp(o, SN.Vector3.Zero, SN.Vector3.One);
            if (linearize)
                o = new SN.Vector3(MathF.Pow(o.X, 2.2f), MathF.Pow(o.Y, 2.2f), MathF.Pow(o.Z, 2.2f));
            return o;
        }

        static float AgxLog(float x)
        {
            float l = Math.Clamp(MathF.Log2(MathF.Max(x, 1e-10f)), AgxMinEv, AgxMaxEv);
            return (l - AgxMinEv) / (AgxMaxEv - AgxMinEv);
        }

        /// <summary>Default AgX contrast sigmoid (polynomial fit, mean error² 3.67e-6).</summary>
        public static float AgxCurve(float x)
        {
            float x2 = x * x;
            float x4 = x2 * x2;
            return 15.5f * x4 * x2
                 - 40.14f * x4 * x
                 + 31.96f * x4
                 - 6.868f * x2 * x
                 + 0.4298f * x2
                 + 0.1191f * x
                 - 0.00232f;
        }
    }
}
