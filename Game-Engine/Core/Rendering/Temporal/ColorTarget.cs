#nullable enable
using System;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>Color-only render target (FBO + one texture, optional mips) for fullscreen passes; no depth.</summary>
public sealed class ColorTarget : IDisposable
{
    readonly GL _gl;
    uint _fbo;
    InternalFormat _fmt;
    int _mips;

    public GPUTexture? Texture { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool Complete { get; private set; }

    public ColorTarget(GL gl) { _gl = gl; }

    /// <summary>(Re)allocates when size or format changed. Returns false when the format is not renderable.</summary>
    public bool Ensure(int w, int h, InternalFormat fmt, PixelFormat pf, PixelType type, int bytesPerPixel,
        bool linear, int mipLevels = 1)
    {
        w = Math.Max(1, w); h = Math.Max(1, h);
        if (Texture != null && Width == w && Height == h && _fmt == fmt && _mips == mipLevels) return Complete;
        DisposeGl();
        Width = w; Height = h; _fmt = fmt; _mips = mipLevels;
        while (_gl.GetError() != GLEnum.NoError) { }
        Texture = new GPUTexture(_gl);
        Texture.CreateRenderTarget(w, h, fmt, pf, type, bytesPerPixel, linear, mipLevels);
        _fbo = _gl.GenFramebuffer();
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, Texture.Handle, 0);
        Complete = _gl.GetError() == GLEnum.NoError
                   && _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) == GLEnum.FramebufferComplete;
        while (_gl.GetError() != GLEnum.NoError) { }
        return Complete;
    }

    public bool EnsureRgba8(int w, int h, bool linear = true)
        => Ensure(w, h, InternalFormat.Rgba8, PixelFormat.Rgba, PixelType.UnsignedByte, 4, linear);

    public bool EnsureRgba16f(int w, int h, bool linear = true, int mips = 1)
        => Ensure(w, h, InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.HalfFloat, 8, linear, mips);

    /// <summary>Binds mip <paramref name="level"/> as the draw target and sets the viewport to its size.</summary>
    public unsafe void Bind(int level = 0)
    {
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        if (_mips > 1 && Texture != null)
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                TextureTarget.Texture2D, Texture.Handle, level);
        _gl.Viewport(0, 0, (uint)Math.Max(1, Width >> level), (uint)Math.Max(1, Height >> level));
        DrawBufferMode b = DrawBufferMode.ColorAttachment0;
        _gl.DrawBuffers(1, &b);
    }

    public uint Handle => _fbo;

    void DisposeGl()
    {
        Texture?.Dispose();
        Texture = null;
        if (_fbo != 0) { _gl.DeleteFramebuffer(_fbo); _fbo = 0; }
        Complete = false;
    }

    public void Dispose() => DisposeGl();
}
