#nullable enable
using System;
using System.Threading.Tasks;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering
{
    /// <summary>
    /// Everything baked into a grading LUT. Record equality is the cache key: a LUT is rebaked only when
    /// one of these changes (<see cref="UserLut"/> compares by reference; <see cref="CubeLutCache"/> hands out a
    /// new instance when the file changes).
    /// </summary>
    public readonly record struct ColorGradingLutKey(
        ToneMapping ToneMap,
        bool LinearOutput,
        bool EncodeSrgb,
        float Temperature,
        float Tint,
        float Contrast,
        SN.Vector3 ColorFilter,
        float Saturation,
        SN.Vector3 Shadows,
        SN.Vector3 Midtones,
        SN.Vector3 Highlights,
        float ShadowsStart,
        float ShadowsEnd,
        float HighlightsStart,
        float HighlightsEnd,
        SN.Vector3 Lift,
        SN.Vector3 Gamma,
        SN.Vector3 Gain,
        float Brightness,
        CubeLut? UserLut,
        float UserLutContribution)
    {
        /// <summary>
        /// Key for blended <paramref name="s"/>. <paramref name="linear"/> selects the Linear tone curves and the
        /// sRGB encode; <paramref name="hdrInput"/> false bakes no tone mapper (LDR scenes are already mapped).
        /// </summary>
        public static ColorGradingLutKey FromSettings(PostProcessSettings s, bool linear, bool hdrInput, CubeLut? userLut)
            => new(
                hdrInput ? s.ToneMap : ToneMapping.None, linear, linear,
                s.Temperature, s.Tint, s.Contrast, s.ColorFilter, s.Saturation,
                s.Shadows, s.Midtones, s.Highlights,
                s.ShadowsStart, s.ShadowsEnd, s.HighlightsStart, s.HighlightsEnd,
                s.Lift, s.Gamma, s.Gain, s.Brightness,
                userLut, userLut != null ? Math.Clamp(s.LutContribution, 0f, 1f) : 0f);

        /// <summary>No grading: only the tone mapper and the display encode.</summary>
        public static ColorGradingLutKey Neutral(ToneMapping toneMap, bool linear)
            => new(toneMap, linear, linear, 0f, 0f, 1f, SN.Vector3.One, 1f,
                SN.Vector3.One, SN.Vector3.One, SN.Vector3.One, 0f, 0.3f, 0.55f, 1f,
                SN.Vector3.Zero, SN.Vector3.One, SN.Vector3.One, 0f, null, 0f);
    }

    /// <summary>
    /// CPU baker for the 32³ grading LUT sampled by <c>PostProcess.frag</c>. The LUT is indexed by the
    /// <see cref="ToneMappingMath.ShaperEncode(float)"/> of exposed linear HDR scene color and holds the final
    /// display value. Per texel, in order: white balance, contrast (log space around middle grey), color filter,
    /// saturation, shadows/midtones/highlights, lift/gamma/gain, tone mapper, sRGB encode (Linear), brightness
    /// offset, user LUT (display space).
    /// </summary>
    public static class ColorGradingLut
    {
        public const int Size = 32;
        public const float MiddleGrey = 0.18f;
        static readonly SN.Vector3 Rec709Luma = new(0.2126f, 0.7152f, 0.0722f);

        /// <summary>Bake to RGB floats (size³ × 3, red fastest), clamped to 0..1.</summary>
        public static float[] BakeFloat(in ColorGradingLutKey key, int size = Size)
        {
            var data = new float[size * size * size * 3];
            var k = key;
            var wb = WhiteBalanceCoefficients(k.Temperature, k.Tint);
            int n = size - 1;
            Parallel.For(0, size, z =>
            {
                float b = ToneMappingMath.ShaperDecode(z / (float)n);
                for (int y = 0; y < size; y++)
                {
                    float g = ToneMappingMath.ShaperDecode(y / (float)n);
                    for (int x = 0; x < size; x++)
                    {
                        float r = ToneMappingMath.ShaperDecode(x / (float)n);
                        var c = GradeColor(k, wb, new SN.Vector3(r, g, b));
                        int i = ((z * size + y) * size + x) * 3;
                        data[i] = c.X;
                        data[i + 1] = c.Y;
                        data[i + 2] = c.Z;
                    }
                }
            });
            return data;
        }

        /// <summary>Bake and quantize to RGBA8 (alpha 255) for <c>GL_TEXTURE_3D</c> upload.</summary>
        public static byte[] BakeRgba8(in ColorGradingLutKey key, int size = Size)
        {
            var f = BakeFloat(key, size);
            int texels = size * size * size;
            var bytes = new byte[texels * 4];
            for (int i = 0; i < texels; i++)
            {
                bytes[i * 4] = ToByte(f[i * 3]);
                bytes[i * 4 + 1] = ToByte(f[i * 3 + 1]);
                bytes[i * 4 + 2] = ToByte(f[i * 3 + 2]);
                bytes[i * 4 + 3] = 255;
            }
            return bytes;
        }

        static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

        /// <summary>What the shader returns for exposed scene color <paramref name="sceneLinear"/> with a baked LUT.</summary>
        public static SN.Vector3 Sample(float[] lut, int size, SN.Vector3 sceneLinear)
            => CubeLut.SampleTrilinear(lut, size, ToneMappingMath.ShaperEncode(sceneLinear));

        /// <summary>The exact (un-baked) grading chain for one exposed linear HDR color.</summary>
        public static SN.Vector3 GradeColor(in ColorGradingLutKey key, SN.Vector3 c)
            => GradeColor(key, WhiteBalanceCoefficients(key.Temperature, key.Tint), c);

        static SN.Vector3 GradeColor(in ColorGradingLutKey k, SN.Vector3 wb, SN.Vector3 c)
        {
            c = SN.Vector3.Max(c, SN.Vector3.Zero);

            if (k.Temperature != 0f || k.Tint != 0f)
                c = WhiteBalance(c, wb);

            if (k.Contrast != 1f)
            {
                float con = MathF.Max(k.Contrast, 0f);
                c = new SN.Vector3(
                    MiddleGrey * MathF.Pow(MathF.Max(c.X, 0f) / MiddleGrey, con),
                    MiddleGrey * MathF.Pow(MathF.Max(c.Y, 0f) / MiddleGrey, con),
                    MiddleGrey * MathF.Pow(MathF.Max(c.Z, 0f) / MiddleGrey, con));
            }

            c *= SN.Vector3.Max(k.ColorFilter, SN.Vector3.Zero);

            if (k.Saturation != 1f)
            {
                float luma = SN.Vector3.Dot(c, Rec709Luma);
                c = SN.Vector3.Max(new SN.Vector3(luma) + (c - new SN.Vector3(luma)) * k.Saturation, SN.Vector3.Zero);
            }

            if (k.Shadows != SN.Vector3.One || k.Midtones != SN.Vector3.One || k.Highlights != SN.Vector3.One)
            {
                float luma = SN.Vector3.Dot(c, Rec709Luma);
                float sh = 1f - SmoothStep(k.ShadowsStart, k.ShadowsEnd, luma);
                float hi = SmoothStep(k.HighlightsStart, k.HighlightsEnd, luma);
                float mid = 1f - sh - hi;
                c = c * k.Shadows * sh + c * k.Midtones * mid + c * k.Highlights * hi;
                c = SN.Vector3.Max(c, SN.Vector3.Zero);
            }

            if (k.Lift != SN.Vector3.Zero || k.Gamma != SN.Vector3.One || k.Gain != SN.Vector3.One)
            {
                // Lift fades out toward scene white so highlights keep their level.
                var oneMinus = SN.Vector3.One - SN.Vector3.Min(c, SN.Vector3.One);
                c = k.Gain * (c + k.Lift * oneMinus);
                var invGamma = SN.Vector3.One / SN.Vector3.Max(k.Gamma, new SN.Vector3(0.01f));
                c = new SN.Vector3(
                    MathF.Pow(MathF.Max(c.X, 0f), invGamma.X),
                    MathF.Pow(MathF.Max(c.Y, 0f), invGamma.Y),
                    MathF.Pow(MathF.Max(c.Z, 0f), invGamma.Z));
            }

            c = ToneMappingMath.Apply(k.ToneMap, c, k.LinearOutput);
            c = SN.Vector3.Clamp(c, SN.Vector3.Zero, SN.Vector3.One);

            if (k.EncodeSrgb)
                c = ToneMappingMath.LinearToSrgb(c);

            if (k.Brightness != 0f)
                c = SN.Vector3.Clamp(c + new SN.Vector3(k.Brightness), SN.Vector3.Zero, SN.Vector3.One);

            if (k.UserLut != null && k.UserLutContribution > 0f)
                c = SN.Vector3.Lerp(c, k.UserLut.Sample(c), k.UserLutContribution);

            return SN.Vector3.Clamp(c, SN.Vector3.Zero, SN.Vector3.One);
        }

        static float SmoothStep(float e0, float e1, float x)
        {
            if (e1 == e0) return x < e0 ? 0f : 1f;
            float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        // ── White balance (von Kries adaptation in CIECAT02 LMS, as in Unity) ──

        /// <summary>
        /// Per-channel LMS gains that move the D65 white point by <paramref name="temperature"/> / <paramref name="tint"/>
        /// (-100..100; positive is warmer / more magenta). (1,1,1) at 0/0.
        /// </summary>
        public static SN.Vector3 WhiteBalanceCoefficients(float temperature, float tint)
        {
            if (temperature == 0f && tint == 0f) return SN.Vector3.One;
            float t1 = temperature / 65f;
            float t2 = tint / 65f;
            float x = 0.31271f - t1 * (t1 < 0f ? 0.1f : 0.05f);
            float y = StandardIlluminantY(x) + t2 * 0.05f;
            var w1 = new SN.Vector3(0.949237f, 1.03542f, 1.08728f); // D65 in LMS
            var w2 = CieXyToLms(x, y);
            return w1 / w2;
        }

        static float StandardIlluminantY(float x) => 2.87f * x - 3f * x * x - 0.27509507f;

        static SN.Vector3 CieXyToLms(float x, float y)
        {
            float bigY = 1f;
            float bigX = bigY * x / y;
            float bigZ = bigY * (1f - x - y) / y;
            return new SN.Vector3(
                0.7328f * bigX + 0.4296f * bigY - 0.1624f * bigZ,
                -0.7036f * bigX + 1.6975f * bigY + 0.0061f * bigZ,
                0.0030f * bigX + 0.0136f * bigY + 0.9834f * bigZ);
        }

        public static SN.Vector3 WhiteBalance(SN.Vector3 c, SN.Vector3 lmsGains)
        {
            var lms = new SN.Vector3(
                3.90405e-1f * c.X + 5.49941e-1f * c.Y + 8.92632e-3f * c.Z,
                7.08416e-2f * c.X + 9.63172e-1f * c.Y + 1.35775e-3f * c.Z,
                2.31082e-2f * c.X + 1.28021e-1f * c.Y + 9.36245e-1f * c.Z) * lmsGains;
            return SN.Vector3.Max(new SN.Vector3(
                2.85847e+0f * lms.X - 1.62879e+0f * lms.Y - 2.48910e-2f * lms.Z,
                -2.10182e-1f * lms.X + 1.15820e+0f * lms.Y + 3.24281e-4f * lms.Z,
                -4.18120e-2f * lms.X - 1.18169e-1f * lms.Y + 1.06867e+0f * lms.Z), SN.Vector3.Zero);
        }
    }
}
