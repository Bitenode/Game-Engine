#nullable enable
using System;
using System.Collections.Generic;

namespace Game_Engine.Core.Rendering;

/// <summary>How <see cref="TextureMipChain"/> averages texels.</summary>
public enum MipFilter
{
    /// <summary>Plain box average of the stored values (data maps, Gamma color space).</summary>
    Box,
    /// <summary>Average color in linear light (sRGB decode, average, encode). Alpha stays linear.</summary>
    SrgbLinearLight,
    /// <summary>Average tangent-space normals and renormalize.</summary>
    NormalMap
}

/// <summary>CPU mip chain for offline texture cooking (block encoders need every level up front).</summary>
public static class TextureMipChain
{
    static readonly float[] SrgbToLinearLut = BuildLut();

    static float[] BuildLut()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++) lut[i] = ProjectQualitySettings.SrgbToLinear(i / 255f);
        return lut;
    }

    /// <summary>Full chain down to 1x1, level 0 first (level 0 is <paramref name="rgba"/> itself).</summary>
    public static List<(int Width, int Height, byte[] Rgba)> Build(byte[] rgba, int width, int height, MipFilter filter, bool mipmaps = true)
    {
        var levels = new List<(int, int, byte[])> { (width, height, rgba) };
        if (!mipmaps) return levels;
        int w = width, h = height;
        var src = rgba;
        while (w > 1 || h > 1)
        {
            int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
            var dst = Downsample(src, w, h, nw, nh, filter);
            levels.Add((nw, nh, dst));
            src = dst; w = nw; h = nh;
        }
        return levels;
    }

    /// <summary>Number of levels in a full chain for the given size.</summary>
    public static int LevelCount(int width, int height)
    {
        int n = 1;
        while (width > 1 || height > 1) { width = Math.Max(1, width / 2); height = Math.Max(1, height / 2); n++; }
        return n;
    }

    static byte[] Downsample(byte[] src, int w, int h, int nw, int nh, MipFilter filter)
    {
        var dst = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
        {
            int sy0 = y * h / nh, sy1 = Math.Max(sy0 + 1, (y + 1) * h / nh);
            for (int x = 0; x < nw; x++)
            {
                int sx0 = x * w / nw, sx1 = Math.Max(sx0 + 1, (x + 1) * w / nw);
                float r = 0, g = 0, b = 0, a = 0;
                int n = 0;
                for (int sy = sy0; sy < sy1; sy++)
                for (int sx = sx0; sx < sx1; sx++)
                {
                    int i = (sy * w + sx) * 4;
                    switch (filter)
                    {
                        case MipFilter.SrgbLinearLight:
                            r += SrgbToLinearLut[src[i]]; g += SrgbToLinearLut[src[i + 1]]; b += SrgbToLinearLut[src[i + 2]];
                            break;
                        case MipFilter.NormalMap:
                            r += src[i] / 127.5f - 1f; g += src[i + 1] / 127.5f - 1f; b += src[i + 2] / 127.5f - 1f;
                            break;
                        default:
                            r += src[i]; g += src[i + 1]; b += src[i + 2];
                            break;
                    }
                    a += src[i + 3];
                    n++;
                }
                int o = (y * nw + x) * 4;
                float inv = 1f / n;
                switch (filter)
                {
                    case MipFilter.SrgbLinearLight:
                        dst[o] = ToByte(ProjectQualitySettings.LinearToSrgb(r * inv) * 255f);
                        dst[o + 1] = ToByte(ProjectQualitySettings.LinearToSrgb(g * inv) * 255f);
                        dst[o + 2] = ToByte(ProjectQualitySettings.LinearToSrgb(b * inv) * 255f);
                        break;
                    case MipFilter.NormalMap:
                    {
                        float len = MathF.Sqrt(r * r + g * g + b * b);
                        if (len < 1e-6f) { r = 0; g = 0; b = 1; len = 1; }
                        dst[o] = ToByte((r / len + 1f) * 127.5f);
                        dst[o + 1] = ToByte((g / len + 1f) * 127.5f);
                        dst[o + 2] = ToByte((b / len + 1f) * 127.5f);
                        break;
                    }
                    default:
                        dst[o] = ToByte(r * inv);
                        dst[o + 1] = ToByte(g * inv);
                        dst[o + 2] = ToByte(b * inv);
                        break;
                }
                dst[o + 3] = ToByte(a * inv);
            }
        }
        return dst;
    }

    static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
}
