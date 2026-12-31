#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using BCnEncoder.Shared;
using BCnEncoder.Shared.ImageFiles;
using Game_Engine.Core.Rendering;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// Wraps an OpenGL texture (2D, 2D array, or cubemap). Uploads RGBA/float/compressed data to GPU memory.
/// </summary>
public sealed class GPUTexture : IDisposable
{
    private readonly GL _gl;
    public uint Handle { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Depth { get; private set; } = 1;
    public int Layers { get; private set; } = 1;
    public TextureTarget Target { get; private set; } = TextureTarget.Texture2D;
    /// <summary>Short format name of the last allocate (RGBA8, RGBA16F, RG16F, …) for Xbox probes.</summary>
    public string FormatLabel { get; private set; } = "unknown";

    /// <summary>Import settings this texture was uploaded with; null means engine defaults.</summary>
    public TextureImportSettings? ImportSettings { get; private set; }

    /// <summary><see cref="TextureImportSettings.Revision"/> at which <see cref="ImportSettings"/> was last checked.</summary>
    public int ImportRevision { get; set; } = -1;

    /// <summary><see cref="Texture2D.Revision"/> of the pixels currently on the GPU.</summary>
    public int ContentRevision { get; set; }

    public GPUTexture(GL gl)
    {
        _gl = gl;
        Handle = _gl.GenTexture();
    }

    /// <summary>
    /// Upload engine Texture2D data (RGBA byte array) to GPU.
    /// Generates mipmaps automatically.
    /// </summary>
    public unsafe void Upload(Texture2D tex)
    {
        if (tex == null || tex.Rgba == null) return;

        Width = tex.Width;
        Height = tex.Height;

        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);

        fixed (byte* ptr = tex.Rgba)
        {
            _gl.TexImage2D(TextureTarget.Texture2D, 0,
                InternalFormat.Rgba8,
                (uint)Width, (uint)Height, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, ptr);
        }

        _gl.GenerateMipmap(TextureTarget.Texture2D);
        TrackMemory(4, mipmapped: true);

        // Default filtering: trilinear
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.LinearMipmapLinear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);

        // Anisotropic filtering (critical for oblique views on planet terrain)
        const TextureParameterName GL_TEXTURE_MAX_ANISOTROPY = (TextureParameterName)0x84FE;
        try { _gl.TexParameter(TextureTarget.Texture2D, GL_TEXTURE_MAX_ANISOTROPY, 16.0f); }
        catch { }

        // Default wrap: repeat
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.Repeat);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.Repeat);

        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>
    /// Upload with per-image import settings (filter, wrap, mipmaps, anisotropy, sRGB).
    /// Null settings take the engine-default <see cref="Upload(Texture2D)"/> path.
    /// </summary>
    public unsafe void Upload(Texture2D tex, TextureImportSettings? import)
    {
        if (import == null)
        {
            Upload(tex);
            ImportSettings = null;
            return;
        }
        if (tex == null || tex.Rgba == null) return;

        Width = tex.Width;
        Height = tex.Height;
        var p = TextureImportSettings.ToGl(import, hasMipChain: Width > 1 || Height > 1);

        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        for (int i = 0; i < 16 && _gl.GetError() != GLEnum.NoError; i++) { }

        fixed (byte* ptr = tex.Rgba)
        {
            _gl.TexImage2D(TextureTarget.Texture2D, 0,
                (InternalFormat)p.InternalFormat,
                (uint)Width, (uint)Height, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, ptr);
            if (p.InternalFormat != (int)InternalFormat.Rgba8 && _gl.GetError() != GLEnum.NoError)
            {
                Debug.WriteLine($"[GPUTexture] sRGB upload rejected; falling back to RGBA8 for {tex.SourcePath}");
                _gl.TexImage2D(TextureTarget.Texture2D, 0,
                    InternalFormat.Rgba8,
                    (uint)Width, (uint)Height, 0,
                    PixelFormat.Rgba, PixelType.UnsignedByte, ptr);
            }
        }

        if (p.GenerateMipmaps)
            _gl.GenerateMipmap(TextureTarget.Texture2D);
        TrackMemory(4, p.GenerateMipmaps);
        ApplySamplerParams(p, mipLevels: p.GenerateMipmaps ? -1 : 1);

        _gl.BindTexture(TextureTarget.Texture2D, 0);
        ImportSettings = import.Clone();
    }

    /// <summary>
    /// Set filter/wrap/anisotropy on the currently bound 2D texture. <paramref name="mipLevels"/> of 1 clamps
    /// <c>GL_TEXTURE_MAX_LEVEL</c> to 0 so a texture without a mip chain stays complete; -1 leaves it alone.
    /// </summary>
    void ApplySamplerParams(in TextureGlParams p, int mipLevels)
    {
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, p.MinFilter);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, p.MagFilter);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, p.WrapS);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, p.WrapT);
        if (mipLevels > 0)
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, mipLevels - 1);

        const TextureParameterName GL_TEXTURE_MAX_ANISOTROPY = (TextureParameterName)0x84FE;
        try { _gl.TexParameter(TextureTarget.Texture2D, GL_TEXTURE_MAX_ANISOTROPY, p.MaxAnisotropy); }
        catch { }
        // Drivers without anisotropic filtering report INVALID_ENUM; do not leave it for the next caller.
        for (int i = 0; i < 16 && _gl.GetError() != GLEnum.NoError; i++) { }
    }

    /// <summary>
    /// RGBA upload without mipmaps. Required for alpha-tested grass cards — mip
    /// chains average alpha toward zero and the whole blade discards.
    /// </summary>
    public unsafe void UploadLinearClampNoMip(Texture2D tex, bool srgb = false)
    {
        if (tex == null || tex.Rgba == null) return;

        Width = tex.Width;
        Height = tex.Height;
        TrackMemory(4, mipmapped: false);

        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        if (srgb)
            for (int i = 0; i < 16 && _gl.GetError() != GLEnum.NoError; i++) { }

        fixed (byte* ptr = tex.Rgba)
        {
            _gl.TexImage2D(TextureTarget.Texture2D, 0,
                srgb ? InternalFormat.Srgb8Alpha8 : InternalFormat.Rgba8,
                (uint)Width, (uint)Height, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, ptr);
            if (srgb && _gl.GetError() != GLEnum.NoError)
            {
                _gl.TexImage2D(TextureTarget.Texture2D, 0,
                    InternalFormat.Rgba8,
                    (uint)Width, (uint)Height, 0,
                    PixelFormat.Rgba, PixelType.UnsignedByte, ptr);
            }
        }

        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>
    /// Upload BCn-compressed mips from a DDS face. Returns false on size/GL mismatch (caller should use RGBA path).
    /// <paramref name="stripSidecar"/> is true when DDS mip sizes do not match BCn layout — safe to delete sidecar and re-encode.
    /// </summary>
    public unsafe bool TryUploadCompressedFromDds(DdsFile dds, CompressionFormat bcFormat, out bool stripSidecar,
        TextureImportSettings? import = null, int skipLevels = 0)
    {
        stripSidecar = false;
        if (dds.Faces.Count == 0 || dds.Faces[0].MipMaps.Length == 0) return false;
        var face = dds.Faces[0];
        var mips = face.MipMaps;
        if (skipLevels > 0 && import is not { Mipmaps: false })
        {
            for (int level = 0; level < mips.Length; level++)
            {
                if (mips[level].Data.Length != TextureBcCompression.ExpectedCompressedMipSize((int)mips[level].Width, (int)mips[level].Height, bcFormat))
                {
                    stripSidecar = true;
                    return false;
                }
            }
            var glSkip = TextureBcCompression.ToGlInternalFormat(bcFormat);
            if ((uint)glSkip == 0) return false;
            if (import is { Srgb: true } && import.Type != TextureImportType.NormalMap)
                glSkip = (InternalFormat)TextureImportSettings.ToSrgbCompressedFormat((int)glSkip);
            var levels = new List<byte[]>(mips.Length);
            foreach (var m in mips) levels.Add(m.Data);
            return TryUploadCompressedLevels((int)glSkip, levels, (int)mips[0].Width, (int)mips[0].Height, import, skipLevels);
        }
        var mip0 = mips[0];

        var glFmt = TextureBcCompression.ToGlInternalFormat(bcFormat);
        if ((uint)glFmt == 0) return false;
        if (import is { Srgb: true } && import.Type != TextureImportType.NormalMap)
            glFmt = (InternalFormat)TextureImportSettings.ToSrgbCompressedFormat((int)glFmt);

        for (int level = 0; level < mips.Length; level++)
        {
            var mip = mips[level];
            int expected = TextureBcCompression.ExpectedCompressedMipSize((int)mip.Width, (int)mip.Height, bcFormat);
            if (expected <= 0 || mip.Data.Length != expected)
            {
                stripSidecar = true;
                Debug.WriteLine($"[GPUTexture] BCn mip {level} size mismatch: got {mip.Data.Length}, expected {expected} for {mip.Width}x{mip.Height} fmt={bcFormat}");
                return false;
            }
        }

        Width = (int)mip0.Width;
        Height = (int)mip0.Height;

        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        while (_gl.GetError() != GLEnum.NoError) { }

        int uploadLevels = import is { Mipmaps: false } ? 1 : mips.Length;
        for (int level = 0; level < uploadLevels; level++)
        {
            var mip = mips[level];
            fixed (byte* p = mip.Data)
            {
                _gl.CompressedTexImage2D(TextureTarget.Texture2D, level, glFmt,
                    mip.Width, mip.Height, 0, (uint)mip.Data.Length, p);
            }
            if (_gl.GetError() != GLEnum.NoError)
            {
                Debug.WriteLine($"[GPUTexture] glCompressedTexImage2D failed level={level} internal={glFmt} {mip.Width}x{mip.Height}");
                _gl.BindTexture(TextureTarget.Texture2D, 0);
                return false;
            }
        }

        long compressedBytes = 0;
        for (int level = 0; level < uploadLevels; level++) compressedBytes += mips[level].Data.Length;
        GpuMemoryStats.SetTexture(this, compressedBytes);

        if (import != null)
        {
            // MAX_LEVEL beyond the uploaded levels leaves the texture incomplete (samples black).
            ApplySamplerParams(TextureImportSettings.ToGl(import, hasMipChain: uploadLevels > 1), uploadLevels);
            _gl.BindTexture(TextureTarget.Texture2D, 0);
            ImportSettings = import.Clone();
            return true;
        }

        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            mips.Length > 1 ? (int)TextureMinFilter.LinearMipmapLinear : (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);
        const TextureParameterName GL_TEXTURE_MAX_ANISOTROPY = (TextureParameterName)0x84FE;
        try { _gl.TexParameter(TextureTarget.Texture2D, GL_TEXTURE_MAX_ANISOTROPY, 16.0f); }
        catch { }
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.Repeat);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.Repeat);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
        return true;
    }

    /// <summary>
    /// Upload a pre-built compressed mip chain (KTX2 ETC2/EAC/ASTC levels, or BCn) with
    /// <paramref name="glInternalFormat"/> already resolved, sRGB variant included. <paramref name="levels"/>[0] is
    /// <paramref name="width"/>×<paramref name="height"/>; <paramref name="skipLevels"/> drops that many top mips
    /// (texture quality limit), always keeping at least one. Returns false on a GL error so the caller can fall back.
    /// </summary>
    public unsafe bool TryUploadCompressedLevels(int glInternalFormat, IReadOnlyList<byte[]> levels, int width, int height,
        TextureImportSettings? import = null, int skipLevels = 0)
    {
        if (glInternalFormat == 0 || levels == null || levels.Count == 0) return false;
        int first = Math.Clamp(skipLevels, 0, levels.Count - 1);
        int available = levels.Count - first;
        int uploadLevels = import is { Mipmaps: false } ? 1 : available;

        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        while (_gl.GetError() != GLEnum.NoError) { }

        long bytes = 0;
        for (int i = 0; i < uploadLevels; i++)
        {
            int src = first + i;
            uint w = (uint)Math.Max(1, width >> src), h = (uint)Math.Max(1, height >> src);
            var data = levels[src];
            fixed (byte* p = data)
            {
                _gl.CompressedTexImage2D(TextureTarget.Texture2D, i, (InternalFormat)glInternalFormat,
                    w, h, 0, (uint)data.Length, p);
            }
            if (_gl.GetError() != GLEnum.NoError)
            {
                Debug.WriteLine($"[GPUTexture] glCompressedTexImage2D failed level={src} internal=0x{glInternalFormat:X} {w}x{h}");
                _gl.BindTexture(TextureTarget.Texture2D, 0);
                return false;
            }
            bytes += data.Length;
        }

        Width = Math.Max(1, width >> first);
        Height = Math.Max(1, height >> first);
        GpuMemoryStats.SetTexture(this, bytes);
        var settings = import ?? TextureImportSettings.Default;
        ApplySamplerParams(TextureImportSettings.ToGl(settings, hasMipChain: uploadLevels > 1), uploadLevels);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
        ImportSettings = import?.Clone();
        return true;
    }

    private bool IsESContext()
    {
#if XBOX_UWP
        return true;
#else
        if (ShaderLibrary.TryGet(_gl, out var lib))
            return lib.IsES;
        var ver = _gl.GetStringS(StringName.Version);
        return ver != null && ver.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase);
#endif
    }

    /// <summary>
    /// Create a depth-only texture for shadow mapping.
    /// </summary>
    public unsafe void CreateDepth(int width, int height)
    {
        Width = width;
        Height = height;
        TrackMemory(4, mipmapped: false);

        _gl.BindTexture(TextureTarget.Texture2D, Handle);

        _gl.TexImage2D(TextureTarget.Texture2D, 0,
            InternalFormat.DepthComponent24,
            (uint)width, (uint)height, 0,
            PixelFormat.DepthComponent, PixelType.UnsignedInt, null);

        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Nearest);
        if (IsESContext())
        {
            // ES 3.0 has no CLAMP_TO_BORDER. An invalid wrap leaves the depth texture
            // incomplete and the post-process scene target fails to render.
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
                (int)TextureWrapMode.ClampToEdge);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
                (int)TextureWrapMode.ClampToEdge);
        }
        else
        {
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
                (int)TextureWrapMode.ClampToBorder);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
                (int)TextureWrapMode.ClampToBorder);

            // Border color = 1.0 (far) so pixels outside shadow map are never in shadow
            float* border = stackalloc float[4] { 1f, 1f, 1f, 1f };
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBorderColor, border);
        }

        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Depth + stencil for G-buffer (DEPTH24_STENCIL8).</summary>
    public unsafe void CreateDepthStencil24(int width, int height)
    {
        Width = width;
        Height = height;
        TrackMemory(4, mipmapped: false);

        _gl.BindTexture(TextureTarget.Texture2D, Handle);

        _gl.TexImage2D(TextureTarget.Texture2D, 0,
            InternalFormat.Depth24Stencil8,
            (uint)width, (uint)height, 0,
            PixelFormat.DepthStencil, PixelType.UnsignedInt248, null);

        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Nearest);
        if (IsESContext())
        {
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
                (int)TextureWrapMode.ClampToEdge);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
                (int)TextureWrapMode.ClampToEdge);
        }
        else
        {
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
                (int)TextureWrapMode.ClampToBorder);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
                (int)TextureWrapMode.ClampToBorder);
            float* border = stackalloc float[4] { 1f, 1f, 1f, 1f };
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBorderColor, border);
        }

        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>
    /// Create an RGBA8 color texture (for off-screen FBO rendering).
    /// </summary>
    public unsafe void CreateColor(int width, int height)
    {
        Width = width;
        Height = height;
        FormatLabel = "RGBA8";
        TrackMemory(4, mipmapped: false);

        _gl.BindTexture(TextureTarget.Texture2D, Handle);

        _gl.TexImage2D(TextureTarget.Texture2D, 0,
            InternalFormat.Rgba8,
            (uint)width, (uint)height, 0,
            PixelFormat.Rgba, PixelType.UnsignedByte, null);

        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);

        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>
    /// Create an RGBA16F color texture (for G-buffer normal+roughness with higher precision).
    /// </summary>
    public unsafe void CreateColorFloat16(int width, int height)
    {
        Width = width;
        Height = height;
        FormatLabel = "RGBA16F";
        TrackMemory(8, mipmapped: false);

        _gl.BindTexture(TextureTarget.Texture2D, Handle);

        _gl.TexImage2D(TextureTarget.Texture2D, 0,
            InternalFormat.Rgba16f,
            (uint)width, (uint)height, 0,
            PixelFormat.Rgba, PixelType.HalfFloat, null);

        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);

        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>
    /// Create a linear-filtered RGBA16F HDR color texture for off-screen scene rendering
    /// (compatible with Desktop OpenGL 3.3 Core and OpenGL ES 3.0 with float color buffer support).
    /// </summary>
    public unsafe void CreateColorRgba16f(int width, int height)
    {
        Width = width;
        Height = height;
        FormatLabel = "RGBA16F";
        TrackMemory(8, mipmapped: false);

        _gl.BindTexture(TextureTarget.Texture2D, Handle);

        _gl.TexImage2D(TextureTarget.Texture2D, 0,
            InternalFormat.Rgba16f,
            (uint)width, (uint)height, 0,
            PixelFormat.Rgba, PixelType.HalfFloat, null);

        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);

        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>
    /// Upload RGBA float data to GPU (for splatmap textures).
    /// Data length must be width * height * 4 floats.
    /// </summary>
    public unsafe void UploadFloat(float[] data, int width, int height)
    {
        if (data == null || data.Length < width * height * 4) return;
        Width = width;
        Height = height;
        TrackMemory(16, mipmapped: false);

        _gl.BindTexture(TextureTarget.Texture2D, Handle);

        fixed (float* ptr = data)
        {
            _gl.TexImage2D(TextureTarget.Texture2D, 0,
                InternalFormat.Rgba32f,
                (uint)width, (uint)height, 0,
                PixelFormat.Rgba, PixelType.Float, ptr);
        }

        // No mipmaps for splatmaps — linear filtering only
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);

        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);

        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>
    /// Upload six RGBA weight cubemap faces into a 3x2 atlas.
    /// Desktop keeps RGBA16F (editor Game View quality). Xbox packs to RGBA8 so the
    /// surface-bake upload does not freeze Dev Mode.
    /// </summary>
    public unsafe void UploadRgba16FloatFaces(float[][] faces, int faceResolution)
    {
        if (faces == null || faces.Length < 6 || faceResolution <= 0)
            return;
        int pixelsPerFace = faceResolution * faceResolution * 4;
        for (int i = 0; i < 6; i++)
            if (faces[i] == null || faces[i].Length < pixelsPerFace)
                return;

#if XBOX_UWP
        // Prefer EnsureRgba8AtlasStorage + UploadRgba8AtlasFace (one face per frame).
        // Full-atlas path kept for callers that still batch all six faces at once.
        EnsureRgba8AtlasStorage(faceResolution);
        for (int face = 0; face < 6; face++)
            UploadRgba8AtlasFace(faces[face], faceResolution, face);
#else
        Width = faceResolution * 3;
        Height = faceResolution * 2;
        TrackMemory(8, mipmapped: false);
        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        _gl.TexImage2D(TextureTarget.Texture2D, 0,
            InternalFormat.Rgba16f,
            (uint)Width, (uint)Height, 0,
            PixelFormat.Rgba, PixelType.Float, null);

        for (int face = 0; face < 6; face++)
        {
            int x = (face % 3) * faceResolution;
            int y = (face / 3) * faceResolution;
            fixed (float* ptr = faces[face])
            {
                _gl.TexSubImage2D(TextureTarget.Texture2D, 0, x, y,
                    (uint)faceResolution, (uint)faceResolution,
                    PixelFormat.Rgba, PixelType.Float, ptr);
            }
        }
        SetLinearClamp();
        _gl.BindTexture(TextureTarget.Texture2D, 0);
#endif
    }

#if XBOX_UWP
    static byte Float01ToByte(float v)
    {
        if (v <= 0f) return 0;
        if (v >= 1f) return 255;
        return (byte)(v * 255f + 0.5f);
    }

    /// <summary>Allocate an empty RGBA8 3x2 atlas for staggered face uploads.</summary>
    public unsafe void EnsureRgba8AtlasStorage(int faceResolution)
    {
        if (faceResolution <= 0) return;
        int w = faceResolution * 3;
        int h = faceResolution * 2;
        if (Width == w && Height == h)
            return;
        Width = w;
        Height = h;
        TrackMemory(4, mipmapped: false);
        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        _gl.TexImage2D(TextureTarget.Texture2D, 0,
            InternalFormat.Rgba8,
            (uint)Width, (uint)Height, 0,
            PixelFormat.Rgba, PixelType.UnsignedByte, null);
        while (_gl.GetError() != GLEnum.NoError) { }
        SetLinearClamp();
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Pack and upload one cubemap face into the RGBA8 atlas (call once per frame on Xbox).</summary>
    public unsafe void UploadRgba8AtlasFace(float[] face, int faceResolution, int faceIndex)
    {
        if (face == null || faceResolution <= 0 || faceIndex < 0 || faceIndex > 5)
            return;
        int need = faceResolution * faceResolution * 4;
        if (face.Length < need) return;
        EnsureRgba8AtlasStorage(faceResolution);

        var bytes = new byte[need];
        for (int i = 0; i < need; i++)
            bytes[i] = Float01ToByte(face[i]);

        int x = (faceIndex % 3) * faceResolution;
        int y = (faceIndex / 3) * faceResolution;
        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* ptr = bytes)
        {
            _gl.TexSubImage2D(TextureTarget.Texture2D, 0, x, y,
                (uint)faceResolution, (uint)faceResolution,
                PixelFormat.Rgba, PixelType.UnsignedByte, ptr);
        }
        while (_gl.GetError() != GLEnum.NoError) { }
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }
#endif

    /// <summary>
    /// Upload six single-channel float cubemap faces directly into a 3x2 R32F atlas.
    /// Used by planet dig deltas without a 4x oversized RGBA staging allocation.
    /// </summary>
    public unsafe void UploadRedFloatFaces(float[][] faces, int faceResolution)
    {
        if (faces == null || faces.Length < 6 || faceResolution <= 0)
            return;
        int pixelsPerFace = faceResolution * faceResolution;
        for (int i = 0; i < 6; i++)
            if (faces[i] == null || faces[i].Length < pixelsPerFace)
                return;

        Width = faceResolution * 3;
        Height = faceResolution * 2;
        TrackMemory(4, mipmapped: false);
        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        _gl.TexImage2D(TextureTarget.Texture2D, 0,
            InternalFormat.R32f,
            (uint)Width, (uint)Height, 0,
            PixelFormat.Red, PixelType.Float, null);

        for (int face = 0; face < 6; face++)
        {
            int x = (face % 3) * faceResolution;
            int y = (face / 3) * faceResolution;
            fixed (float* ptr = faces[face])
            {
                _gl.TexSubImage2D(TextureTarget.Texture2D, 0, x, y,
                    (uint)faceResolution, (uint)faceResolution,
                    PixelFormat.Red, PixelType.Float, ptr);
            }
        }

        SetLinearClamp();
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    void SetLinearClamp()
    {
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);
    }

    public void Bind(TextureUnit unit = TextureUnit.Texture0)
    {
        _gl.ActiveTexture(unit);
        _gl.BindTexture(Target, Handle);
    }

    /// <summary>
    /// Generic clamp-to-edge render target (velocity RG16F, Hi-Z R32F/R16F, GTAO RG8...). With
    /// <paramref name="mipLevels"/> &gt; 1 every level is allocated so FBOs can render into each mip.
    /// </summary>
    public unsafe void CreateRenderTarget(int width, int height, InternalFormat internalFormat, PixelFormat format,
        PixelType type, int bytesPerPixel, bool linearFilter, int mipLevels = 1)
    {
        Width = width;
        Height = height;
        FormatLabel = FormatLabelFor(internalFormat);
        mipLevels = Math.Max(1, mipLevels);
        TrackMemory(bytesPerPixel, mipmapped: mipLevels > 1);
        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        int w = width, h = height;
        for (int level = 0; level < mipLevels; level++)
        {
            _gl.TexImage2D(TextureTarget.Texture2D, level, internalFormat, (uint)w, (uint)h, 0, format, type, null);
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
        }
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, 0);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, mipLevels - 1);
        var min = mipLevels > 1
            ? (linearFilter ? TextureMinFilter.LinearMipmapLinear : TextureMinFilter.NearestMipmapNearest)
            : (linearFilter ? TextureMinFilter.Linear : TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)min);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)(linearFilter ? TextureMagFilter.Linear : TextureMagFilter.Nearest));
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Normalized R8 atlases (tile meta / light indices), GLES-friendly.</summary>
    public unsafe void CreateR8UNorm(int width, int height)
    {
        Width = width;
        Height = height;
        TrackMemory(1, mipmapped: false);
        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        _gl.TexImage2D(TextureTarget.Texture2D, 0,
            InternalFormat.R8,
            (uint)width, (uint)height, 0,
            PixelFormat.Red, PixelType.UnsignedByte, null);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    public unsafe void UploadR8UNormData(ReadOnlySpan<byte> data)
    {
        if (data.Length < Width * Height) return;
        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        fixed (byte* p = data)
        {
            _gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0,
                (uint)Width, (uint)Height,
                PixelFormat.Red, PixelType.UnsignedByte, p);
        }
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    public unsafe void CreateRgbaFloat32(int width, int height)
    {
        Width = width;
        Height = height;
        TrackMemory(16, mipmapped: false);
        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        _gl.TexImage2D(TextureTarget.Texture2D, 0,
            InternalFormat.Rgba32f,
            (uint)width, (uint)height, 0,
            PixelFormat.Rgba, PixelType.Float, null);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Upload RGBA32F texels in column-major order: width lights × height rows (4 rows).</summary>
    public unsafe void UploadRgbaFloatGridColumns(float[] src16PerLight, int lightCount)
    {
        if (lightCount <= 0 || src16PerLight.Length < lightCount * 16) return;
        var dst = new float[lightCount * 4 * 4];
        for (int i = 0; i < lightCount; i++)
        {
            int b = i * 16;
            for (int row = 0; row < 4; row++)
            {
                for (int c = 0; c < 4; c++)
                    dst[(row * lightCount + i) * 4 + c] = src16PerLight[b + row * 4 + c];
            }
        }
        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        fixed (float* p = dst)
        {
            _gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0,
                (uint)lightCount, 4,
                PixelFormat.Rgba, PixelType.Float, p);
        }
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>
    /// Allocate and upload a <c>GL_TEXTURE_2D_ARRAY</c> (RGBA8, core in OpenGL 3.3 and OpenGL ES 3.0).
    /// Layers whose byte buffers are null or smaller than <c>width * height * 4</c> are filled with
    /// the fallback RGBA color (<paramref name="defaultR"/>, <paramref name="defaultG"/>, <paramref name="defaultB"/>, <paramref name="defaultA"/>).
    /// </summary>
    public unsafe void CreateTexture2DArrayRgba8(
        int width,
        int height,
        int layers,
        IReadOnlyList<byte[]?> layerPixels,
        bool generateMipmaps = true,
        byte defaultR = 255,
        byte defaultG = 255,
        byte defaultB = 255,
        byte defaultA = 255)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        layers = Math.Max(1, layers);

        Width = width;
        Height = height;
        Layers = layers;
        Target = TextureTarget.Texture2DArray;
        TrackMemory(4, generateMipmaps, layers);

        _gl.BindTexture(TextureTarget.Texture2DArray, Handle);
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);

        _gl.TexImage3D(
            TextureTarget.Texture2DArray,
            0,
            InternalFormat.Rgba8,
            (uint)width,
            (uint)height,
            (uint)layers,
            0,
            PixelFormat.Rgba,
            PixelType.UnsignedByte,
            null);

        int expectedBytes = width * height * 4;
        byte[]? fallback = null;

        for (int i = 0; i < layers; i++)
        {
            byte[]? src = (layerPixels != null && i < layerPixels.Count) ? layerPixels[i] : null;
            if (src != null && src.Length >= expectedBytes)
            {
                fixed (byte* ptr = src)
                {
                    _gl.TexSubImage3D(
                        TextureTarget.Texture2DArray,
                        0,
                        0, 0, i,
                        (uint)width,
                        (uint)height,
                        1,
                        PixelFormat.Rgba,
                        PixelType.UnsignedByte,
                        ptr);
                }
            }
            else
            {
                if (fallback == null)
                {
                    fallback = new byte[expectedBytes];
                    for (int p = 0; p < expectedBytes; p += 4)
                    {
                        fallback[p] = defaultR;
                        fallback[p + 1] = defaultG;
                        fallback[p + 2] = defaultB;
                        fallback[p + 3] = defaultA;
                    }
                }
                fixed (byte* ptr = fallback)
                {
                    _gl.TexSubImage3D(
                        TextureTarget.Texture2DArray,
                        0,
                        0, 0, i,
                        (uint)width,
                        (uint)height,
                        1,
                        PixelFormat.Rgba,
                        PixelType.UnsignedByte,
                        ptr);
                }
            }
        }

        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.Repeat);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.Repeat);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter,
            generateMipmaps ? (int)TextureMinFilter.LinearMipmapLinear : (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);

        const TextureParameterName GL_TEXTURE_MAX_ANISOTROPY = (TextureParameterName)0x84FE;
        try { _gl.TexParameter(TextureTarget.Texture2DArray, GL_TEXTURE_MAX_ANISOTROPY, 16.0f); }
        catch { }

        if (generateMipmaps)
            _gl.GenerateMipmap(TextureTarget.Texture2DArray);

        _gl.BindTexture(TextureTarget.Texture2DArray, 0);
    }

    /// <summary>Allocate an RGBA8 cubemap (empty). Faces are size×size.</summary>
    public void CreateCubemapRgba8(int faceSize)
        => CreateEmptyCubemap(faceSize, InternalFormat.Rgba8, PixelType.UnsignedByte, 4);

    /// <summary>Allocate an RGBA16F (linear HDR) cubemap (empty). Faces are size×size.</summary>
    public void CreateCubemapRgba16f(int faceSize)
        => CreateEmptyCubemap(faceSize, InternalFormat.Rgba16f, PixelType.HalfFloat, 8);

    private unsafe void CreateEmptyCubemap(int faceSize, InternalFormat format, PixelType type, int bytesPerPixel)
    {
        Width = faceSize;
        Height = faceSize;
        Layers = 6;
        Target = TextureTarget.TextureCubeMap;
        TrackMemory(bytesPerPixel, mipmapped: true, layers: 6);
        _gl.BindTexture(TextureTarget.TextureCubeMap, Handle);
        for (int i = 0; i < 6; i++)
        {
            var target = TextureTarget.TextureCubeMapPositiveX + i;
            _gl.TexImage2D(target, 0, format,
                (uint)faceSize, (uint)faceSize, 0,
                PixelFormat.Rgba, type, null);
        }
        _gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.LinearMipmapLinear);
        _gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapR,
            (int)TextureWrapMode.ClampToEdge);
        _gl.GenerateMipmap(TextureTarget.TextureCubeMap);
        _gl.BindTexture(TextureTarget.TextureCubeMap, 0);
    }

    /// <summary>Create a 1x1 solid-color RGBA8 cubemap (used as a safe fallback for samplerCube uniforms).</summary>
    public unsafe void CreateCubemapSolidRgba8(byte r, byte g, byte b, byte a)
    {
        Width = 1;
        Height = 1;
        Layers = 6;
        Target = TextureTarget.TextureCubeMap;
        TrackMemory(4, mipmapped: false, layers: 6);
        byte* pixel = stackalloc byte[4] { r, g, b, a };
        _gl.BindTexture(TextureTarget.TextureCubeMap, Handle);
        for (int i = 0; i < 6; i++)
        {
            var target = TextureTarget.TextureCubeMapPositiveX + i;
            _gl.TexImage2D(target, 0, InternalFormat.Rgba8,
                1, 1, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, pixel);
        }
        _gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapR,
            (int)TextureWrapMode.ClampToEdge);
        _gl.BindTexture(TextureTarget.TextureCubeMap, 0);
    }

    public void BindCubemap(TextureUnit unit = TextureUnit.Texture0)
    {
        _gl.ActiveTexture(unit);
        _gl.BindTexture(TextureTarget.TextureCubeMap, Handle);
    }

    /// <summary>Internal format chosen by the last <see cref="UploadHdrRgb"/> (RGBA16F, or RGB9E5 fallback).</summary>
    public InternalFormat HdrFormat { get; private set; }

    /// <summary>
    /// Upload linear float RGB (3 floats per pixel, row 0 = top) as a filterable HDR 2D texture: RGBA16F from
    /// half-float data (core in GL 3.3 / GLES 3.0, no float-texture extension needed), falling back to shared-exponent
    /// RGB9E5 if the driver rejects it. Linear filtering, no mipmaps; wrap S repeats (panoramas), T clamps.
    /// </summary>
    public unsafe void UploadHdrRgb(ReadOnlySpan<float> rgb, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgb.Length < width * height * 3) return;
        Width = width;
        Height = height;
        Target = TextureTarget.Texture2D;
        int n = width * height;

        while (_gl.GetError() != GLEnum.NoError) { }
        _gl.BindTexture(TextureTarget.Texture2D, Handle);
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);

        var half = new System.Half[n * 4];
        for (int i = 0; i < n; i++)
        {
            half[i * 4] = (System.Half)SanitizeHdr(rgb[i * 3]);
            half[i * 4 + 1] = (System.Half)SanitizeHdr(rgb[i * 3 + 1]);
            half[i * 4 + 2] = (System.Half)SanitizeHdr(rgb[i * 3 + 2]);
            half[i * 4 + 3] = (System.Half)1f;
        }
        fixed (System.Half* p = half)
        {
            _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba16f, (uint)width, (uint)height, 0,
                PixelFormat.Rgba, PixelType.HalfFloat, p);
        }
        HdrFormat = InternalFormat.Rgba16f;
        int bpp = 8;

        if (_gl.GetError() != GLEnum.NoError)
        {
            var packed = new uint[n];
            for (int i = 0; i < n; i++)
                packed[i] = PackRgb9E5(rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]);
            fixed (uint* p = packed)
            {
                _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgb9E5, (uint)width, (uint)height, 0,
                    PixelFormat.Rgb, (PixelType)0x8C3E /* GL_UNSIGNED_INT_5_9_9_9_REV */, p);
            }
            HdrFormat = InternalFormat.Rgb9E5;
            bpp = 4;
        }

        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
        TrackMemory(bpp, mipmapped: false);
    }

    static float SanitizeHdr(float v) => float.IsFinite(v) ? Math.Clamp(v, 0f, 65000f) : 0f;

    /// <summary>Pack linear RGB into GL_RGB9_E5 (EXT_texture_shared_exponent reference encoding).</summary>
    public static uint PackRgb9E5(float r, float g, float b)
    {
        const int N = 9, B = 15, EMax = 31;
        const float SharedMax = 65408f; // (2^N - 1) / 2^N * 2^(EMax - B)
        r = Math.Clamp(SanitizeHdr(r), 0f, SharedMax);
        g = Math.Clamp(SanitizeHdr(g), 0f, SharedMax);
        b = Math.Clamp(SanitizeHdr(b), 0f, SharedMax);
        float maxc = MathF.Max(r, MathF.Max(g, b));
        int expShared = Math.Max(-B - 1, maxc > 0f ? (int)MathF.Floor(MathF.Log2(maxc)) : -B - 1) + 1 + B;
        float denom = MathF.Pow(2f, expShared - B - N);
        int maxm = (int)MathF.Floor(maxc / denom + 0.5f);
        if (maxm == (1 << N))
        {
            denom *= 2f;
            expShared++;
        }
        uint rm = (uint)Math.Clamp((int)MathF.Floor(r / denom + 0.5f), 0, 511);
        uint gm = (uint)Math.Clamp((int)MathF.Floor(g / denom + 0.5f), 0, 511);
        uint bm = (uint)Math.Clamp((int)MathF.Floor(b / denom + 0.5f), 0, 511);
        return rm | (gm << 9) | (bm << 18) | ((uint)Math.Clamp(expShared, 0, EMax) << 27);
    }

    /// <summary>
    /// Upload an RGBA8 3D volume texture (OpenGL 3.3 and OpenGL ES 3.0 / ANGLE) with hardware trilinear filtering.
    /// </summary>
    public unsafe void Upload3DRgba8(int width, int height, int depth, byte[] rgba)
    {
        if (width <= 0 || height <= 0 || depth <= 0 || rgba == null || rgba.Length < width * height * depth * 4)
            return;

        Target = TextureTarget.Texture3D;
        Width = width;
        Height = height;
        Depth = depth;
        Layers = depth;
        FormatLabel = "RGBA8_3D";

        _gl.BindTexture(TextureTarget.Texture3D, Handle);
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);

        fixed (byte* ptr = rgba)
        {
            _gl.TexImage3D(TextureTarget.Texture3D, 0,
                (int)InternalFormat.Rgba8,
                (uint)width, (uint)height, (uint)depth, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, ptr);
        }

        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
        TrackMemory(4, mipmapped: false, layers: depth);
    }

    public void Dispose()
    {
        _gl.DeleteTexture(Handle);
        Handle = 0;
        GpuMemoryStats.ReleaseTexture(this);
    }

    /// <summary>Report this texture's estimated size (current Width/Height) to <see cref="GpuMemoryStats"/>.</summary>
    void TrackMemory(int bytesPerPixel, bool mipmapped, int layers = 1) =>
        GpuMemoryStats.SetTexture(this, GpuMemoryStats.EstimateTextureBytes(Width, Height, bytesPerPixel, mipmapped, layers));

    static string FormatLabelFor(InternalFormat format) => format switch
    {
        InternalFormat.Rgba8 => "RGBA8",
        InternalFormat.Rgba16f => "RGBA16F",
        InternalFormat.RG16f => "RG16F",
        InternalFormat.R32f => "R32F",
        InternalFormat.R16f => "R16F",
        InternalFormat.Rgba32f => "RGBA32F",
        _ => format.ToString(),
    };
}
