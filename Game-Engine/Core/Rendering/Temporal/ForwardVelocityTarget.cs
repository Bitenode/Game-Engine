#nullable enable
using System;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>
/// Velocity target of the forward TAA path: RG16F (RGBA16F fallback) colour plus the single-sample scene depth
/// texture attached read-only, so the velocity pass depth-tests against the (MSAA-resolved) scene without a copy.
/// When neither float format is renderable (GLES 3.0 without <c>EXT_color_buffer_half_float</c>) the target
/// stays unavailable and TAA reprojects from depth only.
/// </summary>
public sealed class ForwardVelocityTarget : IDisposable
{
    readonly GL _gl;
    uint _fbo;
    GPUTexture? _tex;
    GPUTexture? _depth;
    bool _unsupported;

    public ForwardVelocityTarget(GL gl) { _gl = gl; }

    public GPUTexture? Texture => _tex;
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>Binds the target sized <paramref name="w"/>×<paramref name="h"/> over <paramref name="sceneDepth"/>; false when unavailable.</summary>
    public unsafe bool Bind(GPUTexture sceneDepth, int w, int h)
    {
        if (_unsupported || w <= 0 || h <= 0) return false;
        while (_gl.GetError() != GLEnum.NoError) { }
        if (_fbo == 0) _fbo = _gl.GenFramebuffer();
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);

        if (_tex == null || Width != w || Height != h)
        {
            if (!CreateColor(w, h))
            {
                _unsupported = true;
                Log.Warning("[TAA] Forward velocity target unavailable (no renderable RG16F/RGBA16F); forward TAA uses depth reprojection only.");
                return false;
            }
            _depth = null;
        }

        // Compare objects, not GL names: a recreated depth texture may reuse the deleted one's name.
        if (!ReferenceEquals(_depth, sceneDepth) && !AttachDepth(sceneDepth))
            return false;

        _gl.Viewport(0, 0, (uint)w, (uint)h);
        DrawBufferMode b = DrawBufferMode.ColorAttachment0;
        _gl.DrawBuffers(1, &b);
        return true;
    }

    bool CreateColor(int w, int h)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            _tex?.Dispose();
            _tex = new GPUTexture(_gl);
            if (attempt == 0)
                _tex.CreateRenderTarget(w, h, InternalFormat.RG16f, PixelFormat.RG, PixelType.HalfFloat, 4, linearFilter: false);
            else
                _tex.CreateColorFloat16(w, h);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                TextureTarget.Texture2D, _tex.Handle, 0);
            // Color-only completeness check (depth is attached per frame).
            DetachDepth();
            if (_gl.GetError() == GLEnum.NoError
                && _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) == GLEnum.FramebufferComplete)
            {
                Width = w; Height = h;
                return true;
            }
            while (_gl.GetError() != GLEnum.NoError) { }
        }
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, 0, 0);
        _tex?.Dispose();
        _tex = null;
        Width = Height = 0;
        return false;
    }

    bool AttachDepth(GPUTexture depth)
    {
        // Scene depth is DEPTH24_STENCIL8 unless the FBO fell back to a depth-only texture.
        DetachDepth();
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment,
            TextureTarget.Texture2D, depth.Handle, 0);
        if (_gl.GetError() == GLEnum.NoError
            && _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) == GLEnum.FramebufferComplete)
        {
            _depth = depth;
            return true;
        }
        while (_gl.GetError() != GLEnum.NoError) { }
        DetachDepth();
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
            TextureTarget.Texture2D, depth.Handle, 0);
        if (_gl.GetError() == GLEnum.NoError
            && _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) == GLEnum.FramebufferComplete)
        {
            _depth = depth;
            return true;
        }
        while (_gl.GetError() != GLEnum.NoError) { }
        DetachDepth();
        _depth = null;
        return false;
    }

    void DetachDepth()
    {
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment,
            TextureTarget.Texture2D, 0, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
            TextureTarget.Texture2D, 0, 0);
    }

    public void Dispose()
    {
        _tex?.Dispose();
        _tex = null;
        if (_fbo != 0) { _gl.DeleteFramebuffer(_fbo); _fbo = 0; }
        _depth = null;
        Width = Height = 0;
    }
}
