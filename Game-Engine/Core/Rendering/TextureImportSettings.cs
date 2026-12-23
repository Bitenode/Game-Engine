#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering;

/// <summary>What an image is used for. Picking a type in the Inspector applies its defaults.</summary>
public enum TextureImportType
{
    Default,
    Sprite,
    NormalMap,
    UI
}

public enum TextureImportFilter
{
    Point,
    Bilinear,
    Trilinear
}

public enum TextureImportWrap
{
    Repeat,
    Clamp,
    Mirror
}

/// <summary>GL sampler/upload state derived from <see cref="TextureImportSettings"/>. Values are raw GL enums.</summary>
public readonly record struct TextureGlParams(
    int MinFilter,
    int MagFilter,
    int WrapS,
    int WrapT,
    float MaxAnisotropy,
    bool GenerateMipmaps,
    int InternalFormat);

/// <summary>
/// Per-image import settings stored in a JSON sidecar next to the image (<c>hero.png.import.json</c>).
/// An image without a sidecar keeps the engine defaults (trilinear, repeat, mipmaps, 16x anisotropy),
/// except images loaded by <c>SpriteRenderer</c>/<c>Tilemap</c>, which default to <see cref="SpriteDefault"/>.
/// </summary>
public sealed class TextureImportSettings : IEquatable<TextureImportSettings>
{
    public const string SidecarSuffix = ".import.json";
    public const int MaxAnisotropyLevel = 16;

    public int FormatVersion { get; set; } = 1;
    public TextureImportType Type { get; set; } = TextureImportType.Default;
    public TextureImportFilter Filter { get; set; } = TextureImportFilter.Trilinear;
    public TextureImportWrap Wrap { get; set; } = TextureImportWrap.Repeat;
    public bool Mipmaps { get; set; } = true;
    /// <summary>1 disables anisotropic filtering; clamped to 1..16.</summary>
    public int Anisotropy { get; set; } = MaxAnisotropyLevel;
    /// <summary>Upload as an sRGB internal format so sampling returns linear color. Off keeps the engine's current look.</summary>
    public bool Srgb { get; set; }
    /// <summary>
    /// Block-compress this image in material slots even when it is 512 px or smaller (those normally stay RGBA
    /// because compression saves little and costs quality). Applies to runtime BC sidecars and build cooks.
    /// </summary>
    public bool ForceCompression { get; set; }

    /// <summary>Engine defaults; identical to uploads without a sidecar.</summary>
    public static TextureImportSettings Default => new();

    /// <summary>Defaults for images drawn by SpriteRenderer and Tilemap when no sidecar exists.</summary>
    public static TextureImportSettings SpriteDefault => ForType(TextureImportType.Sprite);

    public static TextureImportSettings ForType(TextureImportType type)
    {
        var s = new TextureImportSettings();
        s.ApplyTypeDefaults(type);
        return s;
    }

    /// <summary>Set <see cref="Type"/> and the filter/wrap/mip defaults that go with it.</summary>
    public void ApplyTypeDefaults(TextureImportType type)
    {
        Type = type;
        switch (type)
        {
            case TextureImportType.Sprite:
                Filter = TextureImportFilter.Point;
                Wrap = TextureImportWrap.Clamp;
                Mipmaps = false;
                Anisotropy = 1;
                Srgb = false;
                break;
            case TextureImportType.UI:
                Filter = TextureImportFilter.Bilinear;
                Wrap = TextureImportWrap.Clamp;
                Mipmaps = false;
                Anisotropy = 1;
                Srgb = false;
                break;
            case TextureImportType.NormalMap:
                Filter = TextureImportFilter.Trilinear;
                Wrap = TextureImportWrap.Repeat;
                Mipmaps = true;
                Anisotropy = MaxAnisotropyLevel;
                Srgb = false; // normals are data, never color
                break;
            default:
                Filter = TextureImportFilter.Trilinear;
                Wrap = TextureImportWrap.Repeat;
                Mipmaps = true;
                Anisotropy = MaxAnisotropyLevel;
                Srgb = false;
                break;
        }
    }

    /// <summary>"Pixel Art" preset: point filtering, clamped edges, no mipmaps. Leaves <see cref="Type"/> alone.</summary>
    public void ApplyPixelArtPreset()
    {
        Filter = TextureImportFilter.Point;
        Wrap = TextureImportWrap.Clamp;
        Mipmaps = false;
        Anisotropy = 1;
    }

    public TextureImportSettings Clone() => (TextureImportSettings)MemberwiseClone();

    /// <summary>
    /// <paramref name="import"/> (or the image's implicit defaults) with <see cref="Srgb"/> on, for color textures
    /// in Linear color space. Normal maps are returned unchanged.
    /// </summary>
    public static TextureImportSettings? WithSrgb(TextureImportSettings? import, string? imagePath)
    {
        var baseline = import ?? ImplicitDefaultFor(imagePath);
        if (baseline.Srgb || baseline.Type == TextureImportType.NormalMap) return import;
        var copy = baseline.Clone();
        copy.Srgb = true;
        return copy;
    }

    /// <summary>Clamp out-of-range values read from a hand-edited sidecar.</summary>
    public void Sanitize()
    {
        if (!Enum.IsDefined(Type)) Type = TextureImportType.Default;
        if (!Enum.IsDefined(Filter)) Filter = TextureImportFilter.Trilinear;
        if (!Enum.IsDefined(Wrap)) Wrap = TextureImportWrap.Repeat;
        Anisotropy = Math.Clamp(Anisotropy, 1, MaxAnisotropyLevel);
        if (Type == TextureImportType.NormalMap) Srgb = false;
    }

    public bool Equals(TextureImportSettings? o) =>
        o != null && Type == o.Type && Filter == o.Filter && Wrap == o.Wrap
        && Mipmaps == o.Mipmaps && Anisotropy == o.Anisotropy && Srgb == o.Srgb
        && ForceCompression == o.ForceCompression;

    public override bool Equals(object? obj) => obj is TextureImportSettings s && Equals(s);
    public override int GetHashCode() => HashCode.Combine(Type, Filter, Wrap, Mipmaps, Anisotropy, Srgb, ForceCompression);

    /// <summary>
    /// The size rule shared by runtime compression and build cooks: images up to 512 px per side stay uncompressed
    /// unless the import settings force compression.
    /// </summary>
    public const int SmallTextureEdge = 512;

    public static bool PassesCompressionSizeRule(int width, int height, TextureImportSettings? import)
        => (import?.ForceCompression ?? false) || width > SmallTextureEdge || height > SmallTextureEdge;

    // ---------------- GL mapping (pure, no GL context needed) ----------------

    /// <summary>
    /// Sampler and upload state for these settings. <paramref name="hasMipChain"/> is false when the source
    /// has a single level (e.g. a one-mip DDS), which forces a non-mipmap minification filter.
    /// </summary>
    public static TextureGlParams ToGl(TextureImportSettings s, bool hasMipChain = true)
    {
        bool mips = s.Mipmaps && hasMipChain;
        TextureMinFilter min = s.Filter switch
        {
            TextureImportFilter.Point => mips ? TextureMinFilter.NearestMipmapNearest : TextureMinFilter.Nearest,
            TextureImportFilter.Bilinear => mips ? TextureMinFilter.LinearMipmapNearest : TextureMinFilter.Linear,
            _ => mips ? TextureMinFilter.LinearMipmapLinear : TextureMinFilter.Linear
        };
        TextureMagFilter mag = s.Filter == TextureImportFilter.Point ? TextureMagFilter.Nearest : TextureMagFilter.Linear;
        int wrap = ToGlWrap(s.Wrap);
        float aniso = s.Filter == TextureImportFilter.Point ? 1f : Math.Clamp(s.Anisotropy, 1, MaxAnisotropyLevel);
        int internalFormat = s.Srgb && s.Type != TextureImportType.NormalMap
            ? (int)InternalFormat.Srgb8Alpha8
            : (int)InternalFormat.Rgba8;
        return new TextureGlParams((int)min, (int)mag, wrap, wrap, aniso, mips, internalFormat);
    }

    public static int ToGlWrap(TextureImportWrap wrap) => wrap switch
    {
        TextureImportWrap.Clamp => (int)TextureWrapMode.ClampToEdge,
        TextureImportWrap.Mirror => (int)TextureWrapMode.MirroredRepeat,
        _ => (int)TextureWrapMode.Repeat
    };

    /// <summary>sRGB variant of a BCn internal format, or the input when it has none (BC4/BC5 are data formats).</summary>
    public static int ToSrgbCompressedFormat(int glInternalFormat) => glInternalFormat switch
    {
        0x83F0 => 0x8C4C, // COMPRESSED_RGB_S3TC_DXT1 → COMPRESSED_SRGB_S3TC_DXT1
        0x83F1 => 0x8C4D, // DXT1 alpha
        0x83F2 => 0x8C4E, // DXT3
        0x83F3 => 0x8C4F, // DXT5
        0x8E8C => 0x8E8D, // BPTC_UNORM → SRGB_ALPHA_BPTC_UNORM
        _ => glInternalFormat
    };

    // ---------------- Sidecar persistence ----------------

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string GetSidecarPath(string imagePath) => imagePath + SidecarSuffix;

    public static bool IsSidecarPath(string? path) =>
        path != null && path.EndsWith(SidecarSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Settings from the image's sidecar, or null when there is none or it cannot be read.</summary>
    public static TextureImportSettings? Load(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        var sidecar = GetSidecarPath(imagePath);
        try
        {
            if (!File.Exists(sidecar)) return null;
            var s = JsonSerializer.Deserialize<TextureImportSettings>(File.ReadAllText(sidecar), JsonOpts);
            s?.Sanitize();
            return s;
        }
        catch (Exception ex)
        {
            Log.Warning($"[Texture] Could not read import settings '{sidecar}': {ex.Message}");
            return null;
        }
    }

    public static string ToJson(TextureImportSettings s) => JsonSerializer.Serialize(s, JsonOpts);

    /// <summary>Write the sidecar and make every GL view pick the new settings up on its next bind.</summary>
    public static void Save(string imagePath, TextureImportSettings settings)
    {
        var copy = settings.Clone();
        copy.Sanitize();
        File.WriteAllText(GetSidecarPath(imagePath), ToJson(copy));
        Invalidate(imagePath);
    }

    /// <summary>Delete the sidecar so the image goes back to its defaults. Returns true when a file was removed.</summary>
    public static bool DeleteSidecar(string imagePath)
    {
        var sidecar = GetSidecarPath(imagePath);
        bool removed = false;
        try
        {
            if (File.Exists(sidecar)) { File.Delete(sidecar); removed = true; }
        }
        catch (Exception ex)
        {
            Log.Warning($"[Texture] Could not delete import settings '{sidecar}': {ex.Message}");
        }
        Invalidate(imagePath);
        return removed;
    }

    // ---------------- Runtime resolution ----------------

    static readonly object Gate = new();
    static readonly Dictionary<string, TextureImportSettings?> Resolved = new(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> SpritePaths = new(StringComparer.OrdinalIgnoreCase);
    static int s_revision;

    /// <summary>Bumped whenever any texture's effective settings may have changed. GPU caches compare against it.</summary>
    public static int Revision => Volatile.Read(ref s_revision);

    static string Normalize(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    /// <summary>
    /// Effective settings for an image path: its sidecar, else <see cref="SpriteDefault"/> for sprite/tilemap
    /// images, else null (engine defaults). Cached; the file system is touched once per path per invalidation.
    /// </summary>
    public static TextureImportSettings? Resolve(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        var key = Normalize(imagePath);
        lock (Gate)
        {
            if (Resolved.TryGetValue(key, out var cached))
                return cached;
        }

        var loaded = Load(key);
        lock (Gate)
        {
            if (loaded == null && SpritePaths.Contains(key))
                loaded = SpriteDefault;
            Resolved[key] = loaded;
            return loaded;
        }
    }

    /// <summary>
    /// Record that <paramref name="imagePath"/> is drawn as a sprite, so it defaults to point/clamp/no mips
    /// when it has no sidecar.
    /// </summary>
    public static void RegisterSpriteUsage(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return;
        var key = Normalize(imagePath);
        bool added;
        lock (Gate)
        {
            added = SpritePaths.Add(key);
            if (added) Resolved.Remove(key);
        }
        if (added) Interlocked.Increment(ref s_revision);
    }

    public static bool IsSpriteUsage(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return false;
        var key = Normalize(imagePath);
        lock (Gate) return SpritePaths.Contains(key);
    }

    /// <summary>Settings the image gets when it has no sidecar.</summary>
    public static TextureImportSettings ImplicitDefaultFor(string? imagePath)
        => IsSpriteUsage(imagePath) ? SpriteDefault : Default;

    /// <summary>Forget the cached settings for one image; GPU caches re-upload it on next use if they changed.</summary>
    public static void Invalidate(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return;
        var key = Normalize(imagePath);
        lock (Gate) Resolved.Remove(key);
        Interlocked.Increment(ref s_revision);
    }

    /// <summary>Drop every cached sidecar so the next bind re-reads them (e.g. after a scene load).</summary>
    public static void ClearCache()
    {
        lock (Gate) Resolved.Clear();
        Interlocked.Increment(ref s_revision);
    }

    /// <summary>Test hook: forget sprite usage and cached sidecars.</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Resolved.Clear();
            SpritePaths.Clear();
        }
        Interlocked.Increment(ref s_revision);
    }
}
