#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Game_Engine.Core.Rendering.GPU;

namespace Game_Engine.Core.Rendering;

/// <summary>What a texture's channels hold, which decides the block format family member.</summary>
public enum TextureChannelClass
{
    /// <summary>RGB(A) color: albedo, emissive, detail.</summary>
    Color,
    /// <summary>Tangent-space normal; shaders read XY and rebuild Z.</summary>
    Normal,
    /// <summary>One channel the shaders read from .r (metallic, roughness, specular, AO).</summary>
    SingleChannel
}

/// <summary>
/// Cooked mobile textures: KTX2 sidecars holding ASTC (<c>name.astc.ktx2</c>) or ETC2/EAC (<c>name.etc2.ktx2</c>)
/// next to where the source image would be. Format choice, GL mapping and CPU decode live here (player-safe);
/// encoding is done by the editor's texture cooker.
/// </summary>
public static class MobileTextureCompression
{
    public const string Etc2Suffix = ".etc2.ktx2";
    public const string AstcSuffix = ".astc.ktx2";
    /// <summary>KTX2 key/value entry the cooker uses to version cached outputs.</summary>
    public const string CookKey = "GameEngine.cook";

    static readonly string[] CookedSuffixes = { Etc2Suffix, AstcSuffix };

    /// <summary>Image path with its extension (or a cooked <c>.etc2.ktx2</c>/<c>.astc.ktx2</c> suffix) removed.</summary>
    public static string BaseImagePath(string path)
    {
        foreach (var s in CookedSuffixes)
            if (path.EndsWith(s, StringComparison.OrdinalIgnoreCase))
                return path[..^s.Length];
        return Path.ChangeExtension(path, null) ?? path;
    }

    public static string GetEtc2SidecarPath(string imageOrCookedPath) => BaseImagePath(imageOrCookedPath) + Etc2Suffix;

    public static string GetAstcSidecarPath(string imageOrCookedPath) => BaseImagePath(imageOrCookedPath) + AstcSuffix;

    public static bool IsCookedSidecarPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var s in CookedSuffixes)
            if (path.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static TextureChannelClass Classify(MaterialTexture.TexUsage usage) => usage switch
    {
        MaterialTexture.TexUsage.Normal => TextureChannelClass.Normal,
        MaterialTexture.TexUsage.Metallic or MaterialTexture.TexUsage.Roughness
            or MaterialTexture.TexUsage.Specular or MaterialTexture.TexUsage.AmbientOcclusion => TextureChannelClass.SingleChannel,
        _ => TextureChannelClass.Color
    };

    /// <summary>
    /// One class for an image used by several material slots: normal or single-channel only when every use
    /// agrees, otherwise color (an RGB format serves .r and .xy readers too).
    /// </summary>
    public static TextureChannelClass Classify(IEnumerable<MaterialTexture.TexUsage> usages)
    {
        TextureChannelClass? result = null;
        foreach (var u in usages)
        {
            var c = Classify(u);
            if (result == null) result = c;
            else if (result != c) return TextureChannelClass.Color;
        }
        return result ?? TextureChannelClass.Color;
    }

    /// <summary>ETC2/EAC format: RGB8 or RGBA8 (EAC alpha) for color, RG11 for normals, R11 for single-channel maps.</summary>
    public static uint ChooseEtc2Format(TextureChannelClass cls, bool hasAlpha, bool srgb) => cls switch
    {
        TextureChannelClass.Normal => VkFormat.EacR11G11Unorm,
        TextureChannelClass.SingleChannel => VkFormat.EacR11Unorm,
        _ => hasAlpha
            ? (srgb ? VkFormat.Etc2R8G8B8A8Srgb : VkFormat.Etc2R8G8B8A8Unorm)
            : (srgb ? VkFormat.Etc2R8G8B8Srgb : VkFormat.Etc2R8G8B8Unorm)
    };

    /// <summary>
    /// ASTC format for the class, or <see cref="VkFormat.Undefined"/> when EAC is the better choice (single-channel
    /// maps: EAC R11 keeps 11-bit precision at 4 bpp). Normals use 4x4 for quality; color uses <paramref name="colorBlock"/>.
    /// </summary>
    public static uint ChooseAstcFormat(TextureChannelClass cls, int colorBlock, bool srgb) => cls switch
    {
        TextureChannelClass.SingleChannel => VkFormat.Undefined,
        TextureChannelClass.Normal => VkFormat.Astc4x4Unorm,
        _ => VkFormat.AstcFormat(colorBlock, colorBlock, srgb) is var f && f != VkFormat.Undefined
            ? f
            : VkFormat.AstcFormat(6, 6, srgb)
    };

    /// <summary>GL internal format for <paramref name="vk"/>; <paramref name="srgb"/> selects the sRGB variant where one exists. 0 = unsupported.</summary>
    public static int ToGlInternalFormat(uint vk, bool srgb)
    {
        if (VkFormat.IsAstc(vk))
        {
            int index = (int)(vk - VkFormat.Astc4x4Unorm) / 2;
            return (srgb ? GpuCompressionCaps.GlCompressedSrgb8Alpha8Astc4x4 : GpuCompressionCaps.GlCompressedRgbaAstc4x4) + index;
        }
        return vk switch
        {
            VkFormat.Etc2R8G8B8Unorm or VkFormat.Etc2R8G8B8Srgb
                => srgb ? GpuCompressionCaps.GlCompressedSrgb8Etc2 : GpuCompressionCaps.GlCompressedRgb8Etc2,
            VkFormat.Etc2R8G8B8A8Unorm or VkFormat.Etc2R8G8B8A8Srgb
                => srgb ? GpuCompressionCaps.GlCompressedSrgb8Alpha8Etc2Eac : GpuCompressionCaps.GlCompressedRgba8Etc2Eac,
            VkFormat.EacR11Unorm => GpuCompressionCaps.GlCompressedR11Eac,
            VkFormat.EacR11G11Unorm => GpuCompressionCaps.GlCompressedRg11Eac,
            _ => 0
        };
    }

    public static bool IsUploadSupported(uint vk, CompressionCaps caps)
    {
        if (VkFormat.IsAstc(vk)) return caps.AstcLdr;
        if (VkFormat.IsEtc2OrEac(vk)) return caps.Etc2;
        return false;
    }

    /// <summary>
    /// False when the cooked data cannot serve <paramref name="usage"/>: an R11 sidecar only carries red and an RG11
    /// one only XY, so a color slot that shares the image must not sample them.
    /// </summary>
    public static bool AcceptsUsage(uint vk, MaterialTexture.TexUsage usage)
    {
        var cls = Classify(usage);
        return vk switch
        {
            VkFormat.EacR11Unorm => cls == TextureChannelClass.SingleChannel,
            VkFormat.EacR11G11Unorm => cls == TextureChannelClass.Normal,
            _ => true
        };
    }

    /// <summary>True when <paramref name="vk"/> stores the alpha a cutout or transparent texture needs.</summary>
    public static bool KeepsAlpha(uint vk)
        => VkFormat.IsAstc(vk) || vk is VkFormat.Etc2R8G8B8A8Unorm or VkFormat.Etc2R8G8B8A8Srgb;

    /// <summary>
    /// Existing cooked sidecars for an image in the order the runtime should try them under <paramref name="caps"/>:
    /// ASTC first (smaller, better quality), then ETC2/EAC.
    /// </summary>
    public static List<string> RuntimeCandidates(string imageOrCookedPath, CompressionCaps caps)
    {
        var list = new List<string>(2);
        if (caps.AstcLdr)
        {
            var astc = GetAstcSidecarPath(imageOrCookedPath);
            if (File.Exists(astc)) list.Add(astc);
        }
        if (caps.Etc2)
        {
            var etc = GetEtc2SidecarPath(imageOrCookedPath);
            if (File.Exists(etc)) list.Add(etc);
        }
        return list;
    }

    /// <summary>
    /// CPU pixels of a cooked KTX2 (top mip) for alpha checks and CPU readers when the source image was not shipped.
    /// ETC2/EAC decode in C#; RG11 normals get Z rebuilt like BC5. ASTC has no CPU decoder, so builds ship ETC2 alongside it.
    /// </summary>
    public static Texture2D DecodeToTexture2D(string ktxPath)
    {
        var file = Ktx2File.Load(ktxPath);
        var rgba = DecodeLevel0(file);
        return new Texture2D(file.Width, file.Height, rgba, Path.GetFullPath(ktxPath));
    }

    public static byte[] DecodeLevel0(Ktx2File file)
    {
        if (file.Levels.Count == 0) throw new InvalidDataException("KTX2 file has no levels.");
        uint f = file.VkFormat;
        if (f is VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb)
            return file.Levels[0];
        if (!VkFormat.IsEtc2OrEac(f))
            throw new NotSupportedException($"{VkFormat.Name(f)} has no CPU decoder; ship the ETC2 sidecar or the source image.");
        var rgba = Etc2Codec.Decode(file.Levels[0], file.Width, file.Height, f);
        if (f == VkFormat.EacR11G11Unorm)
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                float x = rgba[i] / 127.5f - 1f, y = rgba[i + 1] / 127.5f - 1f;
                float z = MathF.Sqrt(MathF.Max(0f, 1f - x * x - y * y));
                rgba[i + 2] = (byte)Math.Clamp((int)MathF.Round((z + 1f) * 127.5f), 0, 255);
            }
        }
        return rgba;
    }
}
