#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Radiance RGBE (<c>.hdr</c> / <c>.pic</c>) decoder: flat and new-style run-length scanlines,
/// <c>-Y h +X w</c> and <c>+Y h +X w</c> orientations. Output is linear float RGB, row 0 = top of the image.
/// GL-free for unit tests.
/// </summary>
public static class RadianceHdr
{
    public sealed class Image
    {
        public int Width { get; init; }
        public int Height { get; init; }
        /// <summary>Linear RGB, 3 floats per pixel, row-major from the top row.</summary>
        public float[] Rgb { get; init; } = Array.Empty<float>();
    }

    public static bool IsHdrPath(string? path)
        => path != null && (path.EndsWith(".hdr", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".pic", StringComparison.OrdinalIgnoreCase));

    public static Image Load(string path) => Decode(File.ReadAllBytes(path));

    /// <summary>
    /// Load the panorama a component path names (project-relative, or absolute from the authoring machine),
    /// resolved like textures and <c>.cube</c> LUTs through <see cref="AssetPathRemap.FindExisting"/>.
    /// Players read the unpacked Assets folder, so this works for desktop, Android and Xbox builds alike.
    /// </summary>
    /// <exception cref="FileNotFoundException">No Radiance file matches <paramref name="storedPath"/>.</exception>
    public static Image LoadAsset(string storedPath)
    {
        var abs = AssetPathRemap.FindExisting(storedPath);
        if (abs == null || !IsHdrPath(abs))
            throw new FileNotFoundException($"HDR panorama '{storedPath}' not found (Radiance .hdr expected).", storedPath);
        return Load(abs);
    }

    /// <summary>Linear value of one RGBE texel (Greg Ward's ldexp(1, e - 136) convention, mantissa + 0.5 rounding omitted).</summary>
    public static (float R, float G, float B) DecodeRgbe(byte r, byte g, byte b, byte e)
    {
        if (e == 0) return (0f, 0f, 0f);
        float f = MathF.ScaleB(1f, e - (128 + 8));
        return (r * f, g * f, b * f);
    }

    public static Image Decode(ReadOnlySpan<byte> data)
    {
        int pos = 0;
        string first = ReadLine(data, ref pos);
        if (!first.StartsWith("#?", StringComparison.Ordinal))
            throw new InvalidDataException("Not a Radiance HDR file (missing #? signature).");

        bool rgbe = true;
        while (true)
        {
            if (pos >= data.Length) throw new InvalidDataException("Truncated HDR header.");
            string line = ReadLine(data, ref pos);
            if (line.Length == 0) break;
            if (line.StartsWith("FORMAT=", StringComparison.Ordinal))
                rgbe = line.Contains("32-bit_rle_rgbe", StringComparison.Ordinal);
        }
        if (!rgbe) throw new InvalidDataException("Only 32-bit_rle_rgbe HDR files are supported (XYZE is not).");

        string res = ReadLine(data, ref pos);
        var parts = res.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 || parts[2] != "+X" || (parts[0] != "-Y" && parts[0] != "+Y"))
            throw new InvalidDataException($"Unsupported HDR resolution line '{res}'.");
        int height = int.Parse(parts[1], CultureInfo.InvariantCulture);
        int width = int.Parse(parts[3], CultureInfo.InvariantCulture);
        if (width <= 0 || height <= 0 || (long)width * height > 1L << 28)
            throw new InvalidDataException($"Invalid HDR size {width}x{height}.");
        bool bottomUp = parts[0] == "+Y";

        var rgb = new float[width * height * 3];
        var scan = new byte[width * 4];
        for (int y = 0; y < height; y++)
        {
            ReadScanline(data, ref pos, scan, width);
            int row = bottomUp ? height - 1 - y : y;
            int o = row * width * 3;
            for (int x = 0; x < width; x++)
            {
                var (r, g, b) = DecodeRgbe(scan[x * 4], scan[x * 4 + 1], scan[x * 4 + 2], scan[x * 4 + 3]);
                rgb[o + x * 3] = r;
                rgb[o + x * 3 + 1] = g;
                rgb[o + x * 3 + 2] = b;
            }
        }
        return new Image { Width = width, Height = height, Rgb = rgb };
    }

    static void ReadScanline(ReadOnlySpan<byte> data, ref int pos, byte[] scan, int width)
    {
        if (pos + 4 > data.Length) throw new InvalidDataException("Truncated HDR pixel data.");
        bool newRle = width >= 8 && width < 32768 && data[pos] == 2 && data[pos + 1] == 2 && (data[pos + 2] & 0x80) == 0;
        if (!newRle)
        {
            ReadFlatOrOldRle(data, ref pos, scan, width);
            return;
        }
        int len = (data[pos + 2] << 8) | data[pos + 3];
        if (len != width) throw new InvalidDataException("HDR scanline width mismatch.");
        pos += 4;
        for (int c = 0; c < 4; c++)
        {
            int x = 0;
            while (x < width)
            {
                if (pos >= data.Length) throw new InvalidDataException("Truncated HDR RLE data.");
                int count = data[pos++];
                if (count > 128)
                {
                    count -= 128;
                    if (count > width - x || pos >= data.Length) throw new InvalidDataException("Bad HDR RLE run.");
                    byte v = data[pos++];
                    for (int i = 0; i < count; i++) scan[(x++) * 4 + c] = v;
                }
                else
                {
                    if (count == 0 || count > width - x || pos + count > data.Length) throw new InvalidDataException("Bad HDR RLE dump.");
                    for (int i = 0; i < count; i++) scan[(x++) * 4 + c] = data[pos++];
                }
            }
        }
    }

    // Uncompressed RGBE quads, including the old (1,1,1,n) repeat-previous-pixel encoding.
    static void ReadFlatOrOldRle(ReadOnlySpan<byte> data, ref int pos, byte[] scan, int width)
    {
        int x = 0, shift = 0;
        while (x < width)
        {
            if (pos + 4 > data.Length) throw new InvalidDataException("Truncated HDR pixel data.");
            byte r = data[pos], g = data[pos + 1], b = data[pos + 2], e = data[pos + 3];
            pos += 4;
            if (r == 1 && g == 1 && b == 1 && x > 0)
            {
                int count = e << shift;
                if (count > width - x) throw new InvalidDataException("Bad HDR old-style run.");
                for (int i = 0; i < count; i++, x++)
                    Buffer.BlockCopy(scan, (x - 1) * 4, scan, x * 4, 4);
                shift += 8;
                continue;
            }
            scan[x * 4] = r;
            scan[x * 4 + 1] = g;
            scan[x * 4 + 2] = b;
            scan[x * 4 + 3] = e;
            x++;
            shift = 0;
        }
    }

    static string ReadLine(ReadOnlySpan<byte> data, ref int pos)
    {
        int start = pos;
        while (pos < data.Length && data[pos] != (byte)'\n') pos++;
        int end = pos;
        if (pos < data.Length) pos++;
        if (end > start && data[end - 1] == (byte)'\r') end--;
        return Encoding.ASCII.GetString(data.Slice(start, end - start));
    }

    /// <summary>Encode one linear RGB value as RGBE (used by tests and tools).</summary>
    public static (byte R, byte G, byte B, byte E) EncodeRgbe(float r, float g, float b)
    {
        float m = MathF.Max(r, MathF.Max(g, b));
        if (!(m > 1e-32f)) return (0, 0, 0, 0);
        int e = MathF.ILogB(m) + 1;
        float scale = MathF.ScaleB(1f, 8 - e);
        return ((byte)Math.Clamp((int)(r * scale), 0, 255), (byte)Math.Clamp((int)(g * scale), 0, 255),
            (byte)Math.Clamp((int)(b * scale), 0, 255), (byte)Math.Clamp(e + 128, 0, 255));
    }
}
