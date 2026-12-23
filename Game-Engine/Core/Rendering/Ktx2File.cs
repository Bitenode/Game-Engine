#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Game_Engine.Core.Rendering;

/// <summary>Vulkan format numbers used by the KTX2 container for the block formats the engine cooks.</summary>
public static class VkFormat
{
    public const uint Undefined = 0;
    public const uint R8G8B8A8Unorm = 37;
    public const uint R8G8B8A8Srgb = 43;
    public const uint Bc1RgbUnorm = 131;
    public const uint Bc1RgbSrgb = 132;
    public const uint Bc1RgbaUnorm = 133;
    public const uint Bc1RgbaSrgb = 134;
    public const uint Bc3Unorm = 137;
    public const uint Bc3Srgb = 138;
    public const uint Bc4Unorm = 139;
    public const uint Bc5Unorm = 141;
    public const uint Bc7Unorm = 145;
    public const uint Bc7Srgb = 146;
    public const uint Etc2R8G8B8Unorm = 147;
    public const uint Etc2R8G8B8Srgb = 148;
    public const uint Etc2R8G8B8A8Unorm = 151;
    public const uint Etc2R8G8B8A8Srgb = 152;
    public const uint EacR11Unorm = 153;
    public const uint EacR11G11Unorm = 155;
    /// <summary>ASTC LDR formats run from 157 (4x4 UNORM) to 184 (12x12 sRGB), UNORM/sRGB pairs.</summary>
    public const uint Astc4x4Unorm = 157;
    public const uint Astc4x4Srgb = 158;
    public const uint Astc6x6Unorm = 165;
    public const uint Astc6x6Srgb = 166;
    public const uint Astc8x8Unorm = 171;
    public const uint Astc12x12Srgb = 184;

    static readonly (int W, int H)[] AstcBlocks =
    {
        (4, 4), (5, 4), (5, 5), (6, 5), (6, 6), (8, 5), (8, 6), (8, 8),
        (10, 5), (10, 6), (10, 8), (10, 10), (12, 10), (12, 12)
    };

    public static bool IsAstc(uint f) => f >= Astc4x4Unorm && f <= Astc12x12Srgb;

    public static bool IsEtc2OrEac(uint f) => f >= Etc2R8G8B8Unorm && f <= 156;

    public static bool IsBc(uint f) => f >= Bc1RgbUnorm && f <= Bc7Srgb;

    /// <summary>ASTC UNORM format for a block footprint, or <see cref="Undefined"/> when the footprint is not a valid 2D LDR size.</summary>
    public static uint AstcFormat(int blockW, int blockH, bool srgb)
    {
        for (int i = 0; i < AstcBlocks.Length; i++)
            if (AstcBlocks[i].W == blockW && AstcBlocks[i].H == blockH)
                return Astc4x4Unorm + (uint)(i * 2) + (srgb ? 1u : 0u);
        return Undefined;
    }

    public static bool IsSrgb(uint f) => f switch
    {
        R8G8B8A8Srgb or Bc1RgbSrgb or Bc1RgbaSrgb or 136 or Bc3Srgb or Bc7Srgb
            or Etc2R8G8B8Srgb or 150 or Etc2R8G8B8A8Srgb => true,
        _ => IsAstc(f) && ((f - Astc4x4Unorm) & 1) == 1
    };

    /// <summary>Texel block footprint (1x1 for uncompressed formats).</summary>
    public static (int W, int H) BlockSize(uint f)
    {
        if (IsAstc(f)) return AstcBlocks[(f - Astc4x4Unorm) / 2];
        if (IsBc(f) || IsEtc2OrEac(f)) return (4, 4);
        return (1, 1);
    }

    /// <summary>Bytes per texel block, or 0 for formats the engine does not handle.</summary>
    public static int BytesPerBlock(uint f)
    {
        if (IsAstc(f)) return 16;
        return f switch
        {
            R8G8B8A8Unorm or R8G8B8A8Srgb => 4,
            Bc1RgbUnorm or Bc1RgbSrgb or Bc1RgbaUnorm or Bc1RgbaSrgb or Bc4Unorm or 140 => 8,
            135 or 136 or Bc3Unorm or Bc3Srgb or Bc5Unorm or 142 or Bc7Unorm or Bc7Srgb => 16,
            Etc2R8G8B8Unorm or Etc2R8G8B8Srgb or 149 or 150 or EacR11Unorm or 154 => 8,
            Etc2R8G8B8A8Unorm or Etc2R8G8B8A8Srgb or EacR11G11Unorm or 156 => 16,
            _ => 0
        };
    }

    /// <summary>Byte size of one mip level of <paramref name="f"/> at the given dimensions.</summary>
    public static int LevelSize(uint f, int width, int height)
    {
        var (bw, bh) = BlockSize(f);
        int bpb = BytesPerBlock(f);
        if (bpb == 0) return 0;
        long blocks = (long)((Math.Max(1, width) + bw - 1) / bw) * ((Math.Max(1, height) + bh - 1) / bh);
        return (int)Math.Min(int.MaxValue, blocks * bpb);
    }

    public static string Name(uint f)
    {
        if (IsAstc(f))
        {
            var (w, h) = BlockSize(f);
            return $"ASTC {w}x{h}" + (IsSrgb(f) ? " sRGB" : "");
        }
        return f switch
        {
            R8G8B8A8Unorm => "RGBA8",
            R8G8B8A8Srgb => "RGBA8 sRGB",
            Etc2R8G8B8Unorm => "ETC2 RGB8",
            Etc2R8G8B8Srgb => "ETC2 RGB8 sRGB",
            Etc2R8G8B8A8Unorm => "ETC2 RGBA8 (EAC)",
            Etc2R8G8B8A8Srgb => "ETC2 RGBA8 (EAC) sRGB",
            EacR11Unorm => "EAC R11",
            EacR11G11Unorm => "EAC RG11",
            Bc1RgbUnorm or Bc1RgbSrgb => "BC1",
            Bc1RgbaUnorm or Bc1RgbaSrgb => "BC1A",
            Bc3Unorm or Bc3Srgb => "BC3",
            Bc4Unorm => "BC4",
            Bc5Unorm => "BC5",
            Bc7Unorm or Bc7Srgb => "BC7",
            _ => $"vkFormat {f}"
        };
    }
}

/// <summary>
/// Minimal KTX 2.0 container (single 2D image, no supercompression) used for cooked mobile textures.
/// Writes a basic data format descriptor so standard tools (<c>ktx info</c>) can read the files, and
/// key/value metadata the cooker uses to version its cache.
/// </summary>
public sealed class Ktx2File
{
    static readonly byte[] Identifier = { 0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A };
    const int HeaderSize = 80;

    public uint VkFormat { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>Level 0 (full size) first.</summary>
    public List<byte[]> Levels { get; } = new();
    public Dictionary<string, string> KeyValues { get; } = new(StringComparer.Ordinal);

    public static bool HasKtx2Signature(ReadOnlySpan<byte> data)
        => data.Length >= Identifier.Length && data[..Identifier.Length].SequenceEqual(Identifier);

    /// <summary>Dimensions of mip <paramref name="level"/>.</summary>
    public (int W, int H) LevelDimensions(int level)
        => (Math.Max(1, Width >> level), Math.Max(1, Height >> level));

    // ---------------------------------------------------------------- writing

    public byte[] ToArray()
    {
        using var ms = new MemoryStream();
        Write(ms);
        return ms.ToArray();
    }

    public void Write(Stream output)
    {
        if (Levels.Count == 0) throw new InvalidOperationException("KTX2 file has no levels.");
        int levelCount = Levels.Count;
        var dfd = BuildDfd(VkFormat);
        var kvd = BuildKvd(KeyValues);

        int levelIndexSize = 24 * levelCount;
        int dfdOffset = HeaderSize + levelIndexSize;
        int kvdOffset = dfdOffset + dfd.Length;
        int dataStart = kvdOffset + kvd.Length;
        int align = Math.Max(4, Lcm(4, Math.Max(1, VkFormatHelper(VkFormat))));

        // Smallest mip first in the file, each level aligned to the texel block size.
        var offsets = new long[levelCount];
        long cursor = dataStart;
        for (int l = levelCount - 1; l >= 0; l--)
        {
            cursor = AlignUp(cursor, align);
            offsets[l] = cursor;
            cursor += Levels[l].Length;
        }

        var header = new byte[HeaderSize + levelIndexSize];
        Identifier.CopyTo(header, 0);
        var h = header.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], VkFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], 1); // typeSize: 1 for block-compressed
        BinaryPrimitives.WriteUInt32LittleEndian(h[20..], (uint)Width);
        BinaryPrimitives.WriteUInt32LittleEndian(h[24..], (uint)Height);
        BinaryPrimitives.WriteUInt32LittleEndian(h[28..], 0); // pixelDepth
        BinaryPrimitives.WriteUInt32LittleEndian(h[32..], 0); // layerCount
        BinaryPrimitives.WriteUInt32LittleEndian(h[36..], 1); // faceCount
        BinaryPrimitives.WriteUInt32LittleEndian(h[40..], (uint)levelCount);
        BinaryPrimitives.WriteUInt32LittleEndian(h[44..], 0); // supercompressionScheme
        BinaryPrimitives.WriteUInt32LittleEndian(h[48..], (uint)dfdOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(h[52..], (uint)dfd.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(h[56..], kvd.Length > 0 ? (uint)kvdOffset : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(h[60..], (uint)kvd.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(h[64..], 0); // sgdByteOffset
        BinaryPrimitives.WriteUInt64LittleEndian(h[72..], 0); // sgdByteLength
        for (int l = 0; l < levelCount; l++)
        {
            int o = HeaderSize + l * 24;
            BinaryPrimitives.WriteUInt64LittleEndian(h[o..], (ulong)offsets[l]);
            BinaryPrimitives.WriteUInt64LittleEndian(h[(o + 8)..], (ulong)Levels[l].Length);
            BinaryPrimitives.WriteUInt64LittleEndian(h[(o + 16)..], (ulong)Levels[l].Length);
        }

        output.Write(header);
        output.Write(dfd);
        output.Write(kvd);
        long pos = dataStart;
        for (int l = levelCount - 1; l >= 0; l--)
        {
            long pad = offsets[l] - pos;
            if (pad > 0) output.Write(new byte[pad]);
            output.Write(Levels[l]);
            pos = offsets[l] + Levels[l].Length;
        }
    }

    static int VkFormatHelper(uint f) => Rendering.VkFormat.BytesPerBlock(f);

    static long AlignUp(long v, int a) => (v + a - 1) / a * a;

    static int Lcm(int a, int b)
    {
        int x = a, y = b;
        while (y != 0) (x, y) = (y, x % y);
        return a / x * b;
    }

    static byte[] BuildKvd(Dictionary<string, string> kv)
    {
        if (kv.Count == 0) return Array.Empty<byte>();
        using var ms = new MemoryStream();
        var keys = new List<string>(kv.Keys);
        keys.Sort(StringComparer.Ordinal); // spec: sorted by key
        Span<byte> len = stackalloc byte[4];
        foreach (var k in keys)
        {
            var key = Encoding.UTF8.GetBytes(k);
            var value = Encoding.UTF8.GetBytes(kv[k]);
            int size = key.Length + 1 + value.Length + 1;
            BinaryPrimitives.WriteUInt32LittleEndian(len, (uint)size);
            ms.Write(len);
            ms.Write(key);
            ms.WriteByte(0);
            ms.Write(value);
            ms.WriteByte(0);
            while (ms.Length % 4 != 0) ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    /// <summary>Basic data format descriptor (Khronos DFD 1.3) for the formats in <see cref="VkFormat"/>.</summary>
    static byte[] BuildDfd(uint f)
    {
        // (channelId, bitOffset, bitLength) per sample.
        var samples = new List<(byte Channel, ushort Offset, byte Bits)>();
        byte model;
        const byte ChannelAlpha = 15;
        if (Rendering.VkFormat.IsAstc(f))
        {
            model = 162; // KHR_DF_MODEL_ASTC
            samples.Add((0, 0, 128));
        }
        else if (Rendering.VkFormat.IsEtc2OrEac(f))
        {
            model = 161; // KHR_DF_MODEL_ETC2
            switch (f)
            {
                case Rendering.VkFormat.EacR11Unorm: samples.Add((0, 0, 64)); break;
                case Rendering.VkFormat.EacR11G11Unorm: samples.Add((0, 0, 64)); samples.Add((1, 64, 64)); break;
                case Rendering.VkFormat.Etc2R8G8B8A8Unorm:
                case Rendering.VkFormat.Etc2R8G8B8A8Srgb: samples.Add((ChannelAlpha, 0, 64)); samples.Add((2, 64, 64)); break;
                default: samples.Add((2, 0, 64)); break;
            }
        }
        else if (Rendering.VkFormat.IsBc(f))
        {
            int bpb = Rendering.VkFormat.BytesPerBlock(f);
            model = f switch
            {
                Rendering.VkFormat.Bc1RgbUnorm or Rendering.VkFormat.Bc1RgbSrgb or Rendering.VkFormat.Bc1RgbaUnorm or Rendering.VkFormat.Bc1RgbaSrgb => 128,
                135 or 136 => 129,
                Rendering.VkFormat.Bc3Unorm or Rendering.VkFormat.Bc3Srgb => 130,
                Rendering.VkFormat.Bc4Unorm or 140 => 131,
                Rendering.VkFormat.Bc5Unorm or 142 => 132,
                _ => 134
            };
            if (model is 129 or 130) { samples.Add((ChannelAlpha, 0, 64)); samples.Add((0, 64, 64)); }
            else if (model == 132) { samples.Add((0, 0, 64)); samples.Add((1, 64, 64)); }
            else samples.Add((0, 0, (byte)(bpb * 8)));
        }
        else
        {
            model = 1; // KHR_DF_MODEL_RGBSDA
            samples.Add((0, 0, 8)); samples.Add((1, 8, 8)); samples.Add((2, 16, 8)); samples.Add((ChannelAlpha, 24, 8));
        }

        bool uncompressed = model == 1;
        int blockSize = 24 + 16 * samples.Count;
        var dfd = new byte[4 + blockSize];
        var s = dfd.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, (uint)dfd.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], 0); // vendorId 0 (Khronos), descriptorType 0 (basic)
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..], 2); // version 1.3
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..], (ushort)blockSize);
        s[12] = model;
        s[13] = 1; // BT.709 primaries
        s[14] = (byte)(Rendering.VkFormat.IsSrgb(f) ? 2 : 1); // sRGB or linear transfer
        s[15] = 0; // straight alpha
        var (bw, bh) = Rendering.VkFormat.BlockSize(f);
        s[16] = (byte)(bw - 1);
        s[17] = (byte)(bh - 1);
        s[18] = 0;
        s[19] = 0;
        s[20] = (byte)Rendering.VkFormat.BytesPerBlock(f); // bytesPlane0
        for (int i = 0; i < samples.Count; i++)
        {
            int o = 28 + i * 16;
            var (ch, off, bits) = samples[i];
            BinaryPrimitives.WriteUInt16LittleEndian(s[o..], off);
            s[o + 2] = (byte)(bits - 1);
            bool linearAlpha = ch == ChannelAlpha && Rendering.VkFormat.IsSrgb(f);
            s[o + 3] = (byte)(ch | (linearAlpha ? 0x10 : 0));
            BinaryPrimitives.WriteUInt32LittleEndian(s[(o + 8)..], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(o + 12)..], uncompressed ? 255u : uint.MaxValue);
        }
        return dfd;
    }

    // ---------------------------------------------------------------- reading

    public static Ktx2File Load(string path) => Parse(File.ReadAllBytes(path));

    /// <summary>Header and key/value data only (no level data), for cache checks.</summary>
    public static Ktx2File? TryReadHeader(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var head = new byte[HeaderSize];
            if (fs.Read(head, 0, HeaderSize) != HeaderSize || !HasKtx2Signature(head)) return null;
            uint kvdOffset = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(56));
            uint kvdLength = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(60));
            var file = new Ktx2File
            {
                VkFormat = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12)),
                Width = (int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(20)),
                Height = (int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(24)),
            };
            if (kvdLength > 0 && kvdLength < 1 << 20 && kvdOffset + kvdLength <= fs.Length)
            {
                var kvd = new byte[kvdLength];
                fs.Position = kvdOffset;
                if (fs.Read(kvd, 0, kvd.Length) == kvd.Length)
                    ParseKvd(kvd, file.KeyValues);
            }
            return file;
        }
        catch
        {
            return null;
        }
    }

    public static Ktx2File Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize || !HasKtx2Signature(data))
            throw new InvalidDataException("Not a KTX2 file.");
        var file = new Ktx2File
        {
            VkFormat = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]),
            Width = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[20..]),
            Height = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[24..]),
        };
        uint depth = BinaryPrimitives.ReadUInt32LittleEndian(data[28..]);
        uint layers = BinaryPrimitives.ReadUInt32LittleEndian(data[32..]);
        uint faces = BinaryPrimitives.ReadUInt32LittleEndian(data[36..]);
        int levelCount = (int)Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(data[40..]));
        uint scheme = BinaryPrimitives.ReadUInt32LittleEndian(data[44..]);
        if (scheme != 0) throw new NotSupportedException($"KTX2 supercompression scheme {scheme} is not supported.");
        if (depth > 1 || layers > 1 || faces != 1) throw new NotSupportedException("Only single 2D KTX2 images are supported.");
        if (file.Width <= 0 || file.Height <= 0 || file.Width > 32768 || file.Height > 32768)
            throw new InvalidDataException($"KTX2 invalid dimensions {file.Width}x{file.Height}.");
        if (levelCount > 16) throw new InvalidDataException($"KTX2 level count {levelCount} is out of range.");

        uint kvdOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[56..]);
        uint kvdLength = BinaryPrimitives.ReadUInt32LittleEndian(data[60..]);
        if (kvdLength > 0 && (long)kvdOffset + kvdLength <= data.Length)
            ParseKvd(data.Slice((int)kvdOffset, (int)kvdLength), file.KeyValues);

        if (HeaderSize + 24L * levelCount > data.Length) throw new InvalidDataException("KTX2 level index is truncated.");
        for (int l = 0; l < levelCount; l++)
        {
            int o = HeaderSize + l * 24;
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(data[o..]);
            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(data[(o + 8)..]);
            if (offset + length > (ulong)data.Length) throw new InvalidDataException($"KTX2 level {l} is truncated.");
            file.Levels.Add(data.Slice((int)offset, (int)length).ToArray());
        }
        return file;
    }

    static void ParseKvd(ReadOnlySpan<byte> kvd, Dictionary<string, string> into)
    {
        int p = 0;
        while (p + 4 <= kvd.Length)
        {
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(kvd[p..]);
            p += 4;
            if (size <= 0 || p + size > kvd.Length) break;
            var entry = kvd.Slice(p, size);
            int nul = entry.IndexOf((byte)0);
            if (nul > 0)
            {
                string key = Encoding.UTF8.GetString(entry[..nul]);
                var valueBytes = entry[(nul + 1)..];
                if (valueBytes.Length > 0 && valueBytes[^1] == 0) valueBytes = valueBytes[..^1];
                into[key] = Encoding.UTF8.GetString(valueBytes);
            }
            p += size;
            p = (p + 3) & ~3;
        }
    }

    /// <summary>True when every level has the byte size its format and dimensions require.</summary>
    public bool LevelsMatchFormat()
    {
        if (Rendering.VkFormat.BytesPerBlock(VkFormat) == 0 || Levels.Count == 0) return false;
        for (int l = 0; l < Levels.Count; l++)
        {
            var (w, h) = LevelDimensions(l);
            if (Levels[l].Length != Rendering.VkFormat.LevelSize(VkFormat, w, h)) return false;
        }
        return true;
    }
}
