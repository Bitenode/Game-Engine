#nullable enable
using System;
using System.Threading.Tasks;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Pure C# ETC2 / EAC block encoder and decoder (OpenGL ES 3.0 core formats, so every Android GLES3 device
/// samples them natively). The RGB encoder searches ETC1 individual/differential modes in both flip
/// orientations plus the ETC2 planar mode; T/H modes are decoded but never emitted. EAC blocks
/// (alpha, R11, RG11) use a bounded search over tables, multipliers and base values.
/// Blocks are 4x4 texels; partial edge blocks replicate the last row/column.
/// </summary>
public static class Etc2Codec
{
    static readonly int[,] EtcModifiers =
    {
        { 2, 8 }, { 5, 17 }, { 9, 29 }, { 13, 42 }, { 18, 60 }, { 24, 80 }, { 33, 106 }, { 47, 183 }
    };

    static readonly int[,] EacModifiers =
    {
        { -3, -6, -9, -15, 2, 5, 8, 14 },
        { -3, -7, -10, -13, 2, 6, 9, 12 },
        { -2, -5, -8, -13, 1, 4, 7, 12 },
        { -2, -4, -6, -13, 1, 3, 5, 12 },
        { -3, -6, -8, -12, 2, 5, 7, 11 },
        { -3, -7, -9, -11, 2, 6, 8, 10 },
        { -4, -7, -8, -11, 3, 6, 7, 10 },
        { -3, -5, -8, -11, 2, 4, 7, 10 },
        { -2, -6, -8, -10, 1, 5, 7, 9 },
        { -2, -5, -8, -10, 1, 4, 7, 9 },
        { -2, -4, -8, -10, 1, 3, 7, 9 },
        { -2, -5, -7, -10, 1, 4, 6, 9 },
        { -3, -4, -7, -10, 2, 3, 6, 9 },
        { -1, -2, -3, -10, 0, 1, 2, 9 },
        { -4, -6, -8, -9, 3, 5, 7, 8 },
        { -3, -5, -7, -9, 2, 4, 6, 8 }
    };

    static readonly int[] ThDistances = { 3, 6, 11, 16, 23, 32, 41, 64 };

    // ---------------------------------------------------------------- image API

    /// <summary>Encode an RGBA8 image into the block layout of <paramref name="vkFormat"/> (ETC2 RGB/RGBA or EAC R11/RG11).</summary>
    public static byte[] Encode(byte[] rgba, int width, int height, uint vkFormat, bool perceptual = true)
    {
        if (rgba.Length < width * height * 4) throw new ArgumentException("Pixel buffer is too small.", nameof(rgba));
        int bpb = VkFormat.BytesPerBlock(vkFormat);
        if (!VkFormat.IsEtc2OrEac(vkFormat) || bpb == 0) throw new NotSupportedException($"Not an ETC2/EAC format: {vkFormat}");
        int bw = (width + 3) / 4, bh = (height + 3) / 4;
        var output = new byte[bw * bh * bpb];
        var mode = vkFormat switch
        {
            VkFormat.Etc2R8G8B8A8Unorm or VkFormat.Etc2R8G8B8A8Srgb => 1,
            VkFormat.EacR11Unorm => 2,
            VkFormat.EacR11G11Unorm => 3,
            _ => 0
        };
        if (mode == 0 && vkFormat is not (VkFormat.Etc2R8G8B8Unorm or VkFormat.Etc2R8G8B8Srgb))
            throw new NotSupportedException($"ETC2 format {vkFormat} is not cooked by the engine.");

        Parallel.For(0, bh, by =>
        {
            Span<byte> block = stackalloc byte[64];
            Span<byte> channel = stackalloc byte[16];
            for (int bx = 0; bx < bw; bx++)
            {
                FetchBlock(rgba, width, height, bx * 4, by * 4, block);
                var dst = output.AsSpan((by * bw + bx) * bpb, bpb);
                switch (mode)
                {
                    case 0:
                        WriteBigEndian(dst, EncodeRgbBlock(block, perceptual));
                        break;
                    case 1:
                        ExtractChannel(block, 3, channel);
                        WriteBigEndian(dst, EncodeEacBlock(channel, r11: false));
                        WriteBigEndian(dst[8..], EncodeRgbBlock(block, perceptual));
                        break;
                    case 2:
                        ExtractChannel(block, 0, channel);
                        WriteBigEndian(dst, EncodeEacBlock(channel, r11: true));
                        break;
                    default:
                        ExtractChannel(block, 0, channel);
                        WriteBigEndian(dst, EncodeEacBlock(channel, r11: true));
                        ExtractChannel(block, 1, channel);
                        WriteBigEndian(dst[8..], EncodeEacBlock(channel, r11: true));
                        break;
                }
            }
        });
        return output;
    }

    /// <summary>
    /// Decode ETC2/EAC blocks to RGBA8. R11 decodes to grey (r,r,r,255); RG11 to (r,g,0,255).
    /// </summary>
    public static byte[] Decode(ReadOnlySpan<byte> data, int width, int height, uint vkFormat)
    {
        int bpb = VkFormat.BytesPerBlock(vkFormat);
        if (!VkFormat.IsEtc2OrEac(vkFormat) || bpb == 0) throw new NotSupportedException($"Not an ETC2/EAC format: {vkFormat}");
        int bw = (width + 3) / 4, bh = (height + 3) / 4;
        if (data.Length < bw * bh * bpb) throw new ArgumentException("Block data is too small.", nameof(data));
        var rgba = new byte[width * height * 4];
        Span<byte> block = stackalloc byte[64];
        Span<byte> channel = stackalloc byte[16];
        for (int by = 0; by < bh; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            var src = data.Slice((by * bw + bx) * bpb, bpb);
            switch (vkFormat)
            {
                case VkFormat.Etc2R8G8B8A8Unorm:
                case VkFormat.Etc2R8G8B8A8Srgb:
                    DecodeRgbBlock(ReadBigEndian(src[8..]), block);
                    DecodeEacBlock(ReadBigEndian(src), r11: false, channel);
                    for (int i = 0; i < 16; i++) block[i * 4 + 3] = channel[i];
                    break;
                case VkFormat.EacR11Unorm:
                    DecodeEacBlock(ReadBigEndian(src), r11: true, channel);
                    for (int i = 0; i < 16; i++)
                    {
                        block[i * 4] = block[i * 4 + 1] = block[i * 4 + 2] = channel[i];
                        block[i * 4 + 3] = 255;
                    }
                    break;
                case VkFormat.EacR11G11Unorm:
                    DecodeEacBlock(ReadBigEndian(src), r11: true, channel);
                    for (int i = 0; i < 16; i++) { block[i * 4] = channel[i]; block[i * 4 + 2] = 0; block[i * 4 + 3] = 255; }
                    DecodeEacBlock(ReadBigEndian(src[8..]), r11: true, channel);
                    for (int i = 0; i < 16; i++) block[i * 4 + 1] = channel[i];
                    break;
                case VkFormat.Etc2R8G8B8Unorm:
                case VkFormat.Etc2R8G8B8Srgb:
                    DecodeRgbBlock(ReadBigEndian(src), block);
                    break;
                default:
                    throw new NotSupportedException($"ETC2 format {vkFormat} is not decoded by the engine.");
            }
            StoreBlock(block, rgba, width, height, bx * 4, by * 4);
        }
        return rgba;
    }

    // ---------------------------------------------------------------- block helpers

    /// <summary>Block texels in row-major order (index y*4+x), RGBA.</summary>
    static void FetchBlock(byte[] rgba, int width, int height, int x0, int y0, Span<byte> block)
    {
        for (int y = 0; y < 4; y++)
        {
            int sy = Math.Min(y0 + y, height - 1);
            for (int x = 0; x < 4; x++)
            {
                int sx = Math.Min(x0 + x, width - 1);
                int s = (sy * width + sx) * 4;
                int d = (y * 4 + x) * 4;
                block[d] = rgba[s];
                block[d + 1] = rgba[s + 1];
                block[d + 2] = rgba[s + 2];
                block[d + 3] = rgba[s + 3];
            }
        }
    }

    static void StoreBlock(ReadOnlySpan<byte> block, byte[] rgba, int width, int height, int x0, int y0)
    {
        for (int y = 0; y < 4 && y0 + y < height; y++)
        for (int x = 0; x < 4 && x0 + x < width; x++)
        {
            int d = ((y0 + y) * width + x0 + x) * 4;
            int s = (y * 4 + x) * 4;
            rgba[d] = block[s];
            rgba[d + 1] = block[s + 1];
            rgba[d + 2] = block[s + 2];
            rgba[d + 3] = block[s + 3];
        }
    }

    static void ExtractChannel(ReadOnlySpan<byte> block, int c, Span<byte> dst)
    {
        for (int i = 0; i < 16; i++) dst[i] = block[i * 4 + c];
    }

    static void WriteBigEndian(Span<byte> dst, ulong v)
    {
        for (int i = 0; i < 8; i++) dst[i] = (byte)(v >> (56 - 8 * i));
    }

    static ulong ReadBigEndian(ReadOnlySpan<byte> src)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++) v = (v << 8) | src[i];
        return v;
    }

    static int Clamp255(int v) => v < 0 ? 0 : (v > 255 ? 255 : v);

    static int Expand4(int v) => (v << 4) | v;
    static int Expand5(int v) => (v << 3) | (v >> 2);
    static int Expand6(int v) => (v << 2) | (v >> 4);
    static int Expand7(int v) => (v << 1) | (v >> 6);

    /// <summary>ETC pixel index order: column-major (x*4+y).</summary>
    static int PixelBit(int x, int y) => x * 4 + y;

    // ---------------------------------------------------------------- ETC2 RGB encode

    static ulong EncodeRgbBlock(ReadOnlySpan<byte> block, bool perceptual)
    {
        int wr = perceptual ? 3 : 1, wg = perceptual ? 6 : 1, wb = 1;
        long bestErr = long.MaxValue;
        ulong best = 0;
        Span<int> avg0 = stackalloc int[3];
        Span<int> avg1 = stackalloc int[3];
        Span<int> sub0 = stackalloc int[8];
        Span<int> sub1 = stackalloc int[8];
        Span<int> idx0 = stackalloc int[8];
        Span<int> idx1 = stackalloc int[8];
        Span<int> q0 = stackalloc int[3];
        Span<int> q1 = stackalloc int[3];
        Span<int> c0 = stackalloc int[3];
        Span<int> c1 = stackalloc int[3];

        for (int flip = 0; flip < 2; flip++)
        {
            int n0 = 0, n1 = 0;
            for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
            {
                bool second = flip == 0 ? x >= 2 : y >= 2;
                if (second) sub1[n1++] = y * 4 + x;
                else sub0[n0++] = y * 4 + x;
            }
            Average(block, sub0, avg0);
            Average(block, sub1, avg1);

            for (int diff = 0; diff < 2; diff++)
            {
                if (diff == 0)
                {
                    for (int c = 0; c < 3; c++)
                    {
                        q0[c] = Math.Clamp((avg0[c] * 15 + 127) / 255, 0, 15);
                        q1[c] = Math.Clamp((avg1[c] * 15 + 127) / 255, 0, 15);
                        c0[c] = Expand4(q0[c]);
                        c1[c] = Expand4(q1[c]);
                    }
                }
                else
                {
                    for (int c = 0; c < 3; c++)
                    {
                        q0[c] = Math.Clamp((avg0[c] * 31 + 127) / 255, 0, 31);
                        q1[c] = Math.Clamp((avg1[c] * 31 + 127) / 255, 0, 31);
                        q1[c] = Math.Clamp(q1[c], Math.Max(0, q0[c] - 4), Math.Min(31, q0[c] + 3));
                        c0[c] = Expand5(q0[c]);
                        c1[c] = Expand5(q1[c]);
                    }
                }

                long e0 = BestTable(block, sub0, c0, wr, wg, wb, out int t0, idx0);
                if (e0 >= bestErr) continue;
                long e1 = BestTable(block, sub1, c1, wr, wg, wb, out int t1, idx1);
                long err = e0 + e1;
                if (err >= bestErr) continue;
                bestErr = err;
                ulong hi;
                if (diff == 0)
                {
                    hi = ((ulong)q0[0] << 28) | ((ulong)q1[0] << 24) | ((ulong)q0[1] << 20) | ((ulong)q1[1] << 16)
                         | ((ulong)q0[2] << 12) | ((ulong)q1[2] << 8);
                }
                else
                {
                    ulong dr = (ulong)((q1[0] - q0[0]) & 7), dg = (ulong)((q1[1] - q0[1]) & 7), db = (ulong)((q1[2] - q0[2]) & 7);
                    hi = ((ulong)q0[0] << 27) | (dr << 24) | ((ulong)q0[1] << 19) | (dg << 16) | ((ulong)q0[2] << 11) | (db << 8);
                }
                hi |= ((ulong)(uint)t0 << 5) | ((ulong)(uint)t1 << 2) | ((ulong)(uint)diff << 1) | (uint)flip;
                ulong lo = 0;
                for (int i = 0; i < 8; i++)
                {
                    lo |= IndexBits(sub0[i], idx0[i]);
                    lo |= IndexBits(sub1[i], idx1[i]);
                }
                best = (hi << 32) | lo;
                if (bestErr == 0) return best;
            }
        }

        ulong planar = EncodePlanar(block, wr, wg, wb, out long planarErr);
        if (planarErr < bestErr) best = planar;
        return best;
    }

    static ulong IndexBits(int rowMajor, int index)
    {
        int x = rowMajor & 3, y = rowMajor >> 2;
        int bit = PixelBit(x, y);
        return ((ulong)(index & 1) << bit) | ((ulong)(index >> 1) << (bit + 16));
    }

    static void Average(ReadOnlySpan<byte> block, ReadOnlySpan<int> px, Span<int> avg)
    {
        int r = 0, g = 0, b = 0;
        for (int i = 0; i < px.Length; i++)
        {
            int o = px[i] * 4;
            r += block[o]; g += block[o + 1]; b += block[o + 2];
        }
        int n = px.Length;
        avg[0] = (r + n / 2) / n;
        avg[1] = (g + n / 2) / n;
        avg[2] = (b + n / 2) / n;
    }

    static long BestTable(ReadOnlySpan<byte> block, ReadOnlySpan<int> px, ReadOnlySpan<int> baseColor,
        int wr, int wg, int wb, out int bestTable, Span<int> indices)
    {
        long bestErr = long.MaxValue;
        bestTable = 0;
        Span<int> tmp = stackalloc int[8];
        for (int t = 0; t < 8; t++)
        {
            int a = EtcModifiers[t, 0], b = EtcModifiers[t, 1];
            long err = 0;
            for (int i = 0; i < px.Length; i++)
            {
                int o = px[i] * 4;
                int pr = block[o], pg = block[o + 1], pb = block[o + 2];
                long be = long.MaxValue;
                int bi = 0;
                for (int k = 0; k < 4; k++)
                {
                    int m = k switch { 0 => a, 1 => b, 2 => -a, _ => -b };
                    int dr = Clamp255(baseColor[0] + m) - pr;
                    int dg = Clamp255(baseColor[1] + m) - pg;
                    int db = Clamp255(baseColor[2] + m) - pb;
                    long e = (long)wr * dr * dr + (long)wg * dg * dg + (long)wb * db * db;
                    if (e < be) { be = e; bi = k; }
                }
                err += be;
                tmp[i] = bi;
                if (err >= bestErr) break;
            }
            if (err < bestErr)
            {
                bestErr = err;
                bestTable = t;
                tmp[..px.Length].CopyTo(indices);
            }
        }
        return bestErr;
    }

    // Least-squares fit of c(x,y) = O*(1 - x/4 - y/4) + H*x/4 + V*y/4 over the 4x4 grid.
    static readonly double[,] PlanarInverse = BuildPlanarInverse();

    static double[,] BuildPlanarInverse()
    {
        var m = new double[3, 3];
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
        {
            double f0 = 1 - x / 4.0 - y / 4.0, f1 = x / 4.0, f2 = y / 4.0;
            double[] f = { f0, f1, f2 };
            for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                m[i, j] += f[i] * f[j];
        }
        double det = m[0, 0] * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1])
                     - m[0, 1] * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0])
                     + m[0, 2] * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0]);
        var inv = new double[3, 3];
        for (int i = 0; i < 3; i++)
        for (int j = 0; j < 3; j++)
        {
            int r0 = (j + 1) % 3, r1 = (j + 2) % 3, c0 = (i + 1) % 3, c1 = (i + 2) % 3;
            inv[i, j] = (m[r0, c0] * m[r1, c1] - m[r0, c1] * m[r1, c0]) / det;
        }
        return inv;
    }

    static ulong EncodePlanar(ReadOnlySpan<byte> block, int wr, int wg, int wb, out long err)
    {
        Span<int> o = stackalloc int[3];
        Span<int> h = stackalloc int[3];
        Span<int> v = stackalloc int[3];
        for (int c = 0; c < 3; c++)
        {
            double b0 = 0, b1 = 0, b2 = 0;
            for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
            {
                double p = block[(y * 4 + x) * 4 + c];
                b0 += p * (1 - x / 4.0 - y / 4.0);
                b1 += p * (x / 4.0);
                b2 += p * (y / 4.0);
            }
            double fo = PlanarInverse[0, 0] * b0 + PlanarInverse[0, 1] * b1 + PlanarInverse[0, 2] * b2;
            double fh = PlanarInverse[1, 0] * b0 + PlanarInverse[1, 1] * b1 + PlanarInverse[1, 2] * b2;
            double fv = PlanarInverse[2, 0] * b0 + PlanarInverse[2, 1] * b1 + PlanarInverse[2, 2] * b2;
            int max = c == 1 ? 127 : 63;
            o[c] = Math.Clamp((int)Math.Round(fo * max / 255.0), 0, max);
            h[c] = Math.Clamp((int)Math.Round(fh * max / 255.0), 0, max);
            v[c] = Math.Clamp((int)Math.Round(fv * max / 255.0), 0, max);
        }

        ulong bits = PackPlanar(o[0], o[1], o[2], h[0], h[1], h[2], v[0], v[1], v[2]);
        Span<byte> decoded = stackalloc byte[64];
        DecodeRgbBlock(bits, decoded);
        err = 0;
        for (int i = 0; i < 16; i++)
        {
            int dr = decoded[i * 4] - block[i * 4];
            int dg = decoded[i * 4 + 1] - block[i * 4 + 1];
            int db = decoded[i * 4 + 2] - block[i * 4 + 2];
            err += (long)wr * dr * dr + (long)wg * dg * dg + (long)wb * db * db;
        }
        return bits;
    }

    /// <summary>Planar-mode block with the filler bits chosen so R and G stay in range and B overflows.</summary>
    internal static ulong PackPlanar(int ro, int go, int bo, int rh, int gh, int bh, int rv, int gv, int bv)
    {
        ulong hi = 0;
        hi |= (ulong)(ro & 63) << 25;               // bits 62..57
        hi |= (ulong)((go >> 6) & 1) << 24;         // bit 56
        hi |= (ulong)(go & 63) << 17;               // bits 54..49
        hi |= (ulong)((bo >> 5) & 1) << 16;         // bit 48
        hi |= (ulong)((bo >> 3) & 3) << 11;         // bits 44..43
        hi |= (ulong)(bo & 7) << 7;                 // bits 41..39
        hi |= (ulong)((rh >> 1) & 31) << 2;         // bits 38..34
        hi |= 1UL << 1;                             // diff bit 33
        hi |= (uint)(rh & 1);                       // bit 32

        // R field (bits 63..59) + dR (58..56) must not overflow: choose bit 63.
        if (Overflows(hi, 27, 24)) hi |= 1UL << 31;
        // G field (55..51) + dG (50..48): choose bit 55.
        if (Overflows(hi, 19, 16)) hi |= 1UL << 23;
        // B field (47..43) + dB (42..40) must overflow: either 47..45 = 111 with 42 = 0, or 000 with 42 = 1.
        ulong withHigh = hi | (7UL << 13);
        hi = Overflows(withHigh, 11, 8) ? withHigh : hi | (1UL << 10);

        ulong lo = ((ulong)(gh & 127) << 25) | ((ulong)(bh & 63) << 19) | ((ulong)(rv & 63) << 13)
                   | ((ulong)(gv & 127) << 6) | (uint)(bv & 63);
        return (hi << 32) | lo;
    }

    /// <summary>True when the 5-bit field at <paramref name="baseShift"/> plus the signed 3-bit delta at <paramref name="deltaShift"/> leaves 0..31 (shifts relative to the high word).</summary>
    static bool Overflows(ulong hi, int baseShift, int deltaShift)
    {
        int b = (int)((hi >> baseShift) & 31);
        int d = (int)((hi >> deltaShift) & 7);
        if (d >= 4) d -= 8;
        int s = b + d;
        return s < 0 || s > 31;
    }

    // ---------------------------------------------------------------- ETC2 RGB decode

    /// <summary>Decode one 64-bit ETC2 RGB block into row-major RGBA (alpha 255).</summary>
    internal static void DecodeRgbBlock(ulong bits, Span<byte> outBlock)
    {
        uint hi = (uint)(bits >> 32);
        uint lo = (uint)bits;
        bool diff = ((hi >> 1) & 1) != 0;
        bool flip = (hi & 1) != 0;

        if (!diff)
        {
            int[] c0 = { Expand4((int)(hi >> 28) & 15), Expand4((int)(hi >> 20) & 15), Expand4((int)(hi >> 12) & 15) };
            int[] c1 = { Expand4((int)(hi >> 24) & 15), Expand4((int)(hi >> 16) & 15), Expand4((int)(hi >> 8) & 15) };
            DecodeSubblocks(c0, c1, (int)(hi >> 5) & 7, (int)(hi >> 2) & 7, flip, lo, outBlock);
            return;
        }

        int r = (int)(hi >> 27) & 31, dr = SignExtend3((int)(hi >> 24) & 7);
        int g = (int)(hi >> 19) & 31, dg = SignExtend3((int)(hi >> 16) & 7);
        int b = (int)(hi >> 11) & 31, db = SignExtend3((int)(hi >> 8) & 7);

        if (r + dr < 0 || r + dr > 31) { DecodeT(hi, lo, outBlock); return; }
        if (g + dg < 0 || g + dg > 31) { DecodeH(hi, lo, outBlock); return; }
        if (b + db < 0 || b + db > 31) { DecodePlanarBlock(hi, lo, outBlock); return; }

        int[] d0 = { Expand5(r), Expand5(g), Expand5(b) };
        int[] d1 = { Expand5(r + dr), Expand5(g + dg), Expand5(b + db) };
        DecodeSubblocks(d0, d1, (int)(hi >> 5) & 7, (int)(hi >> 2) & 7, flip, lo, outBlock);
    }

    static int SignExtend3(int v) => v >= 4 ? v - 8 : v;

    static void DecodeSubblocks(int[] c0, int[] c1, int t0, int t1, bool flip, uint lo, Span<byte> outBlock)
    {
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
        {
            bool second = flip ? y >= 2 : x >= 2;
            var c = second ? c1 : c0;
            int t = second ? t1 : t0;
            int bit = PixelBit(x, y);
            int index = (int)(((lo >> (bit + 16)) & 1) << 1 | ((lo >> bit) & 1));
            int a = EtcModifiers[t, 0], bb = EtcModifiers[t, 1];
            int m = index switch { 0 => a, 1 => bb, 2 => -a, _ => -bb };
            int o = (y * 4 + x) * 4;
            outBlock[o] = (byte)Clamp255(c[0] + m);
            outBlock[o + 1] = (byte)Clamp255(c[1] + m);
            outBlock[o + 2] = (byte)Clamp255(c[2] + m);
            outBlock[o + 3] = 255;
        }
    }

    static void DecodeT(uint hi, uint lo, Span<byte> outBlock)
    {
        int r1 = (int)(((hi >> 27) & 3) << 2 | ((hi >> 24) & 3));
        int g1 = (int)(hi >> 20) & 15, b1 = (int)(hi >> 16) & 15;
        int r2 = (int)(hi >> 12) & 15, g2 = (int)(hi >> 8) & 15, b2 = (int)(hi >> 4) & 15;
        int d = ThDistances[(int)(((hi >> 2) & 3) << 1 | (hi & 1))];
        int[] c1 = { Expand4(r1), Expand4(g1), Expand4(b1) };
        int[] c2 = { Expand4(r2), Expand4(g2), Expand4(b2) };
        Span<int> paint = stackalloc int[12];
        for (int c = 0; c < 3; c++)
        {
            paint[c] = c1[c];
            paint[3 + c] = Clamp255(c2[c] + d);
            paint[6 + c] = c2[c];
            paint[9 + c] = Clamp255(c2[c] - d);
        }
        WritePaint(paint, lo, outBlock);
    }

    static void DecodeH(uint hi, uint lo, Span<byte> outBlock)
    {
        int r1 = (int)(hi >> 27) & 15;
        int g1 = (int)(((hi >> 24) & 7) << 1 | ((hi >> 20) & 1));
        int b1 = (int)(((hi >> 19) & 1) << 3 | ((hi >> 15) & 7));
        int r2 = (int)(hi >> 11) & 15, g2 = (int)(hi >> 7) & 15, b2 = (int)(hi >> 3) & 15;
        int v1 = (r1 << 8) | (g1 << 4) | b1, v2 = (r2 << 8) | (g2 << 4) | b2;
        int di = (int)(((hi >> 2) & 1) << 2 | (hi & 1) << 1) | (v1 >= v2 ? 1 : 0);
        int d = ThDistances[di];
        int[] c1 = { Expand4(r1), Expand4(g1), Expand4(b1) };
        int[] c2 = { Expand4(r2), Expand4(g2), Expand4(b2) };
        Span<int> paint = stackalloc int[12];
        for (int c = 0; c < 3; c++)
        {
            paint[c] = Clamp255(c1[c] + d);
            paint[3 + c] = Clamp255(c1[c] - d);
            paint[6 + c] = Clamp255(c2[c] + d);
            paint[9 + c] = Clamp255(c2[c] - d);
        }
        WritePaint(paint, lo, outBlock);
    }

    static void WritePaint(ReadOnlySpan<int> paint, uint lo, Span<byte> outBlock)
    {
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
        {
            int bit = PixelBit(x, y);
            int index = (int)(((lo >> (bit + 16)) & 1) << 1 | ((lo >> bit) & 1));
            int o = (y * 4 + x) * 4;
            outBlock[o] = (byte)paint[index * 3];
            outBlock[o + 1] = (byte)paint[index * 3 + 1];
            outBlock[o + 2] = (byte)paint[index * 3 + 2];
            outBlock[o + 3] = 255;
        }
    }

    static void DecodePlanarBlock(uint hi, uint lo, Span<byte> outBlock)
    {
        int ro = (int)(hi >> 25) & 63;
        int go = (int)(((hi >> 24) & 1) << 6 | ((hi >> 17) & 63));
        int bo = (int)(((hi >> 16) & 1) << 5 | ((hi >> 11) & 3) << 3 | ((hi >> 7) & 7));
        int rh = (int)(((hi >> 2) & 31) << 1 | (hi & 1));
        int gh = (int)(lo >> 25) & 127, bh = (int)(lo >> 19) & 63;
        int rv = (int)(lo >> 13) & 63, gv = (int)(lo >> 6) & 127, bv = (int)lo & 63;
        int[] o = { Expand6(ro), Expand7(go), Expand6(bo) };
        int[] h = { Expand6(rh), Expand7(gh), Expand6(bh) };
        int[] v = { Expand6(rv), Expand7(gv), Expand6(bv) };
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
        {
            int p = (y * 4 + x) * 4;
            for (int c = 0; c < 3; c++)
                outBlock[p + c] = (byte)Clamp255((x * (h[c] - o[c]) + y * (v[c] - o[c]) + 4 * o[c] + 2) >> 2);
            outBlock[p + 3] = 255;
        }
    }

    // ---------------------------------------------------------------- EAC

    static int EacValue(int baseValue, int mult, int table, int index, bool r11)
    {
        int mod = EacModifiers[table, index];
        if (!r11) return Clamp255(baseValue + mod * mult);
        int v = mult != 0 ? baseValue * 8 + 4 + mod * mult * 8 : baseValue * 8 + 4 + mod;
        return v < 0 ? 0 : (v > 2047 ? 2047 : v);
    }

    /// <summary>Encode 16 values (row-major) as an EAC block: 8-bit alpha, or R11 when <paramref name="r11"/>.</summary>
    internal static ulong EncodeEacBlock(ReadOnlySpan<byte> values, bool r11)
    {
        Span<int> target = stackalloc int[16];
        int min = 255, max = 0;
        for (int i = 0; i < 16; i++)
        {
            int v = values[i];
            if (v < min) min = v;
            if (v > max) max = v;
            target[i] = r11 ? (v * 2047 + 127) / 255 : v;
        }

        long bestErr = long.MaxValue;
        int bestBase = 0, bestMult = 1, bestTable = 0;
        Span<int> bases = stackalloc int[5];
        for (int t = 0; t < 16 && bestErr > 0; t++)
        {
            int lowMod = EacModifiers[t, 3], highMod = EacModifiers[t, 7];
            int span = highMod - lowMod;
            float ideal = (max - min) / (float)span;
            int m0 = Math.Clamp((int)MathF.Floor(ideal), 1, 15);
            for (int m = m0; m <= Math.Min(15, m0 + 1) && bestErr > 0; m++)
            {
                float center = (min + max) * 0.5f - (lowMod + highMod) * m * 0.5f;
                int bc = (int)MathF.Round(center);
                int nb = 0;
                bases[nb++] = bc;
                bases[nb++] = bc - 1;
                bases[nb++] = bc + 1;
                bases[nb++] = min - lowMod * m;
                bases[nb++] = max - highMod * m;
                for (int k = 0; k < nb; k++)
                {
                    int b = Math.Clamp(bases[k], 0, 255);
                    long err = 0;
                    for (int i = 0; i < 16 && err < bestErr; i++)
                    {
                        long be = long.MaxValue;
                        for (int j = 0; j < 8; j++)
                        {
                            int d = EacValue(b, m, t, j, r11) - target[i];
                            long e = (long)d * d;
                            if (e < be) be = e;
                        }
                        err += be;
                    }
                    if (err < bestErr)
                    {
                        bestErr = err;
                        bestBase = b; bestMult = m; bestTable = t;
                    }
                }
            }
        }

        ulong bits = ((ulong)bestBase << 56) | ((ulong)bestMult << 52) | ((ulong)bestTable << 48);
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
        {
            int ti = target[y * 4 + x];
            long be = long.MaxValue;
            int bj = 0;
            for (int j = 0; j < 8; j++)
            {
                int d = EacValue(bestBase, bestMult, bestTable, j, r11) - ti;
                long e = (long)d * d;
                if (e < be) { be = e; bj = j; }
            }
            int p = PixelBit(x, y);
            bits |= (ulong)bj << (45 - 3 * p);
        }
        return bits;
    }

    /// <summary>Decode an EAC block to 16 row-major 8-bit values.</summary>
    internal static void DecodeEacBlock(ulong bits, bool r11, Span<byte> outValues)
    {
        int b = (int)(bits >> 56) & 255;
        int m = (int)(bits >> 52) & 15;
        int t = (int)(bits >> 48) & 15;
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
        {
            int p = PixelBit(x, y);
            int j = (int)(bits >> (45 - 3 * p)) & 7;
            int v = EacValue(b, m, t, j, r11);
            outValues[y * 4 + x] = (byte)(r11 ? (v * 255 + 1023) / 2047 : v);
        }
    }
}
