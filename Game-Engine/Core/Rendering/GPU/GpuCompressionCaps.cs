#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>Compressed texture families a GL context can sample. GL-free so detection rules are unit-testable.</summary>
public readonly record struct CompressionCaps(
    bool S3tc,
    bool S3tcSrgb,
    bool Rgtc,
    bool Bptc,
    bool Etc2,
    bool AstcLdr,
    bool AstcHdr)
{
    public override string ToString()
    {
        var parts = new List<string>();
        if (S3tc) parts.Add(S3tcSrgb ? "S3TC(+sRGB)" : "S3TC");
        if (Rgtc) parts.Add("RGTC");
        if (Bptc) parts.Add("BPTC");
        if (Etc2) parts.Add("ETC2/EAC");
        if (AstcLdr) parts.Add(AstcHdr ? "ASTC(LDR+HDR)" : "ASTC LDR");
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }
}

/// <summary>
/// Runtime probe for compressed texture upload support: S3TC/RGTC/BPTC (desktop, ANGLE), ETC2/EAC (GLES 3.0 core,
/// GL 4.3 / ARB_ES3_compatibility) and ASTC (KHR_texture_compression_astc_ldr). Extensions and the GL version decide
/// first; the BC families also fall back to a tiny upload probe because some drivers omit the extension strings.
/// sRGB variants: ETC2 and ASTC LDR always include them; S3TC needs EXT_texture_sRGB or EXT_texture_compression_s3tc_srgb;
/// BPTC always includes SRGB_ALPHA_BPTC_UNORM.
/// </summary>
public static class GpuCompressionCaps
{
    public static bool Initialized { get; private set; }
    public static bool S3tc => s_caps.S3tc;
    public static bool S3tcSrgb => s_caps.S3tcSrgb;
    public static bool Rgtc => s_caps.Rgtc;
    public static bool Bptc => s_caps.Bptc;
    public static bool Etc2 => s_caps.Etc2;
    public static bool AstcLdr => s_caps.AstcLdr;
    public static CompressionCaps Current => s_caps;

    static CompressionCaps s_caps;

    public static void Initialize(GL gl)
    {
        if (Initialized) return;
        Initialized = true;
        string? version = null;
        var extensions = new List<string>();
#if XBOX_UWP
        // The console context is ANGLE GLES 3.0; the renderer avoids glGetString there, so only the probes run.
        version = "OpenGL ES 3.0";
#else
        try
        {
            while (gl.GetError() != GLEnum.NoError) { }
            version = gl.GetStringS(StringName.Version);
            int count = gl.GetInteger(GetPName.NumExtensions);
            for (int i = 0; i < count; i++)
            {
                var e = gl.GetStringS(StringName.Extensions, (uint)i);
                if (!string.IsNullOrEmpty(e)) extensions.Add(e);
            }
        }
        catch
        {
            /* fall back to probes */
        }
#endif
        for (int i = 0; i < 16 && gl.GetError() != GLEnum.NoError; i++) { }

        var caps = FromExtensions(extensions, version);
        caps = caps with
        {
            S3tc = caps.S3tc || ProbeCompressedFormat(gl, GlCompressedRgbS3tcDxt1Ext, 4, 4, 8),
            Rgtc = caps.Rgtc || ProbeCompressedFormat(gl, GlCompressedRedRgtc1, 4, 4, 8),
            Bptc = caps.Bptc || ProbeCompressedFormat(gl, GlCompressedRgbaBptcUnorm, 4, 4, 16),
        };
        s_caps = caps;
        Log.Info($"[Textures] GPU compressed formats: {caps}");
    }

    /// <summary>Detect support from the extension list and <c>GL_VERSION</c> string (no GL calls).</summary>
    public static CompressionCaps FromExtensions(IEnumerable<string> extensions, string? glVersion)
    {
        var ext = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in extensions)
        {
            if (string.IsNullOrWhiteSpace(e)) continue;
            foreach (var part in e.Split(' ', StringSplitOptions.RemoveEmptyEntries)) ext.Add(part);
        }
        ParseVersion(glVersion, out bool es, out int major, out int minor);
        int ver = major * 10 + minor;
        bool desktop = !es && major > 0;

        bool s3tc = ext.Contains("GL_EXT_texture_compression_s3tc")
                    || ext.Contains("GL_NV_texture_compression_s3tc")
                    || (ext.Contains("GL_EXT_texture_compression_dxt1")
                        && (ext.Contains("GL_ANGLE_texture_compression_dxt5") || ext.Contains("GL_CHROMIUM_texture_compression_dxt5")));
        bool s3tcSrgb = s3tc && (ext.Contains("GL_EXT_texture_sRGB")
                                 || ext.Contains("GL_EXT_texture_compression_s3tc_srgb")
                                 || ext.Contains("GL_NV_sRGB_formats"));
        bool rgtc = (desktop && ver >= 30)
                    || ext.Contains("GL_ARB_texture_compression_rgtc")
                    || ext.Contains("GL_EXT_texture_compression_rgtc");
        bool bptc = (desktop && ver >= 42)
                    || ext.Contains("GL_ARB_texture_compression_bptc")
                    || ext.Contains("GL_EXT_texture_compression_bptc");
        bool etc2 = (es && major >= 3)
                    || (desktop && ver >= 43)
                    || ext.Contains("GL_ARB_ES3_compatibility")
                    || ext.Contains("GL_ANGLE_compressed_texture_etc")
                    || ext.Contains("GL_OES_compressed_ETC2_RGB8_texture");
        bool astcHdr = ext.Contains("GL_KHR_texture_compression_astc_hdr");
        bool astcLdr = astcHdr
                       || ext.Contains("GL_KHR_texture_compression_astc_ldr")
                       || ext.Contains("GL_OES_texture_compression_astc")
                       || ext.Contains("GL_KHR_texture_compression_astc_sliced_3d");
        return new CompressionCaps(s3tc, s3tcSrgb, rgtc, bptc, etc2, astcLdr, astcHdr);
    }

    /// <summary>Parse "OpenGL ES 3.2 ..." / "4.6.0 NVIDIA ..." into ES flag and major/minor (0 when unknown).</summary>
    public static void ParseVersion(string? glVersion, out bool es, out int major, out int minor)
    {
        es = false; major = 0; minor = 0;
        if (string.IsNullOrWhiteSpace(glVersion)) return;
        var v = glVersion.Trim();
        int esAt = v.IndexOf("OpenGL ES", StringComparison.OrdinalIgnoreCase);
        if (esAt >= 0)
        {
            es = true;
            v = v[(esAt + "OpenGL ES".Length)..];
            // "OpenGL ES-CM 1.1" / "OpenGL ES 3.0 (ANGLE ...)"
            int dash = v.IndexOf(' ');
            if (v.StartsWith("-", StringComparison.Ordinal) && dash > 0) v = v[dash..];
        }
        v = v.TrimStart();
        int i = 0;
        while (i < v.Length && (char.IsDigit(v[i]) || v[i] == '.')) i++;
        var parts = v[..i].Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0) int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out major);
        if (parts.Length > 1) int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out minor);
    }

    /// <summary>Test hook: replace the detected caps.</summary>
    internal static void SetForTests(CompressionCaps caps)
    {
        s_caps = caps;
        Initialized = true;
    }

    /// <summary>Test hook: forget detection so the next <see cref="Initialize"/> probes again.</summary>
    internal static void ResetForTests()
    {
        s_caps = default;
        Initialized = false;
    }

    // GL_COMPRESSED_RGB_S3TC_DXT1_EXT (opaque BC1)
    internal const InternalFormat GlCompressedRgbS3tcDxt1Ext = (InternalFormat)0x83F0;
    // GL_COMPRESSED_RGBA_S3TC_DXT1_EXT (BC1 with 1-bit alpha / punch-through)
    internal const InternalFormat GlCompressedRgbaS3tcDxt1Ext = (InternalFormat)0x83F1;
    // GL_COMPRESSED_RGBA_S3TC_DXT3_EXT (BC2 / DXT3)
    internal const InternalFormat GlCompressedRgbaS3tcDxt3Ext = (InternalFormat)0x83F2;
    // GL_COMPRESSED_RGBA_S3TC_DXT5_EXT (BC3)
    internal const InternalFormat GlCompressedRgbaS3tcDxt5Ext = (InternalFormat)0x83F3;
    // GL_COMPRESSED_RED_RGTC1 / BC4
    internal const InternalFormat GlCompressedRedRgtc1 = (InternalFormat)0x8DBB;
    // GL_COMPRESSED_RG_RGTC2 (BC5)
    internal const InternalFormat GlCompressedRgRgtc2 = (InternalFormat)0x8DBD;
    // GL_COMPRESSED_RGBA_BPTC_UNORM (BC7)
    internal const InternalFormat GlCompressedRgbaBptcUnorm = (InternalFormat)0x8E8C;
    // GL_COMPRESSED_R11_EAC / RG11_EAC / RGB8_ETC2 / RGBA8_ETC2_EAC (+ sRGB variants at +1)
    internal const int GlCompressedR11Eac = 0x9270;
    internal const int GlCompressedRg11Eac = 0x9272;
    internal const int GlCompressedRgb8Etc2 = 0x9274;
    internal const int GlCompressedSrgb8Etc2 = 0x9275;
    internal const int GlCompressedRgba8Etc2Eac = 0x9278;
    internal const int GlCompressedSrgb8Alpha8Etc2Eac = 0x9279;
    // GL_COMPRESSED_RGBA_ASTC_4x4_KHR .. 12x12 and GL_COMPRESSED_SRGB8_ALPHA8_ASTC_4x4_KHR ..
    internal const int GlCompressedRgbaAstc4x4 = 0x93B0;
    internal const int GlCompressedSrgb8Alpha8Astc4x4 = 0x93D0;

    static unsafe bool ProbeCompressedFormat(GL gl, InternalFormat fmt, uint w, uint h, int sizeBytes)
    {
        uint tex = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, tex);
        var data = stackalloc byte[64];
        gl.GetError(); // clear
        gl.CompressedTexImage2D(TextureTarget.Texture2D, 0, fmt, w, h, 0, (uint)sizeBytes, data);
        bool ok = gl.GetError() == GLEnum.NoError;
        gl.DeleteTexture(tex);
        return ok;
    }
}
