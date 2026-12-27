#nullable enable
using System;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>
/// Multisampled forward scene target (<see cref="ProjectQualitySettings.MsaaSamples"/>). The forward world renders
/// here and <see cref="Resolve"/> blits colour and depth into the single-sample scene FBO before post.
/// </summary>
public sealed class ForwardMsaaTarget : IDisposable
{
    const InternalFormat Depth24Stencil8 = InternalFormat.Depth24Stencil8;
    const InternalFormat Depth24 = InternalFormat.DepthComponent24;
    const int GlMaxSamples = 0x8D57;

    readonly GL _gl;
    uint _fbo, _color, _depth;
    bool _useDepthOnly;
    bool _depthResolveFailed;
    int _maxSamples = -1;
    (int, int, int, bool) _failedKey;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Samples { get; private set; }
    public bool Hdr { get; private set; }
    public uint Handle => _fbo;

    public ForwardMsaaTarget(GL gl) { _gl = gl; }

    /// <summary>Clamp a requested count to 1/2/4/8 and the driver's <c>GL_MAX_SAMPLES</c>.</summary>
    public static int ClampSamples(int requested, int maxSamples)
    {
        int s = requested >= 8 ? 8 : requested >= 4 ? 4 : requested >= 2 ? 2 : 1;
        while (s > 1 && s > maxSamples) s >>= 1;
        return s;
    }

    /// <summary>(Re)creates the target. Returns false when MSAA is unavailable (caller renders single-sampled).</summary>
    public bool Ensure(int w, int h, int requestedSamples, bool hdr)
    {
        if (_maxSamples < 0) _maxSamples = Math.Max(1, _gl.GetInteger((GetPName)GlMaxSamples));
        int samples = ClampSamples(requestedSamples, _maxSamples);
        if (samples <= 1) return false;
        if (_fbo != 0 && w == Width && h == Height && samples == Samples && hdr == Hdr) return true;
        if (_failedKey == (w, h, samples, hdr)) return false;

        DisposeGl();
        Width = w; Height = h; Hdr = hdr;
        while (_gl.GetError() != GLEnum.NoError) { }
        for (; samples > 1; samples >>= 1)
        {
            if (TryCreate(w, h, samples, hdr))
            {
                Samples = samples;
                return true;
            }
            DisposeGl();
        }
        Samples = 0;
        _failedKey = (w, h, requestedSamples >= 2 ? ClampSamples(requestedSamples, _maxSamples) : 1, hdr);
        Log.Warning($"[MSAA] {requestedSamples}x multisampled scene target unavailable; rendering without MSAA.");
        return false;
    }

    bool TryCreate(int w, int h, int samples, bool hdr)
    {
        _fbo = _gl.GenFramebuffer();
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        _color = _gl.GenRenderbuffer();
        _gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _color);
        _gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)samples,
            hdr ? InternalFormat.Rgba16f : InternalFormat.Rgba8, (uint)w, (uint)h);
        _gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            RenderbufferTarget.Renderbuffer, _color);
        _depth = _gl.GenRenderbuffer();
        _gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _depth);
        _gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)samples,
            _useDepthOnly ? Depth24 : Depth24Stencil8, (uint)w, (uint)h);
        _gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer,
            _useDepthOnly ? FramebufferAttachment.DepthAttachment : FramebufferAttachment.DepthStencilAttachment,
            RenderbufferTarget.Renderbuffer, _depth);
        _gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
        bool ok = _gl.GetError() == GLEnum.NoError
                  && _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) == GLEnum.FramebufferComplete;
        while (_gl.GetError() != GLEnum.NoError) { }
        return ok;
    }

    public unsafe void Bind()
    {
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        _gl.Viewport(0, 0, (uint)Width, (uint)Height);
        DrawBufferMode b = DrawBufferMode.ColorAttachment0;
        _gl.DrawBuffers(1, &b);
    }

    /// <summary>Resolves colour and depth into <paramref name="dst"/> (same size). Depth formats must match on ES.</summary>
    public void Resolve(GPUFramebuffer dst)
    {
        if (_fbo == 0) return;
        while (_gl.GetError() != GLEnum.NoError) { }
        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _fbo);
        _gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, dst.Handle);
        GPUFramebuffer.DrawColorTo(_gl, dst.Handle);
        _gl.BlitFramebuffer(0, 0, Width, Height, 0, 0, Width, Height,
            ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        if (!_depthResolveFailed)
        {
            const ClearBufferMask StencilBit = (ClearBufferMask)0x400;
            var mask = ClearBufferMask.DepthBufferBit | (_useDepthOnly ? 0 : StencilBit);
            _gl.BlitFramebuffer(0, 0, Width, Height, 0, 0, Width, Height, mask, BlitFramebufferFilter.Nearest);
            if (_gl.GetError() != GLEnum.NoError)
            {
                while (_gl.GetError() != GLEnum.NoError) { }
                if (!_useDepthOnly)
                {
                    // Destination depth has no stencil: rebuild with a matching depth-only buffer next frame.
                    _useDepthOnly = true;
                    Width = 0;
                }
                else
                {
                    _depthResolveFailed = true;
                    Log.Warning("[MSAA] Depth resolve unsupported; depth-based post effects and particles lose scene depth.");
                }
            }
        }
        dst.Bind();
    }

    void DisposeGl()
    {
        if (_color != 0) { _gl.DeleteRenderbuffer(_color); _color = 0; }
        if (_depth != 0) { _gl.DeleteRenderbuffer(_depth); _depth = 0; }
        if (_fbo != 0) { _gl.DeleteFramebuffer(_fbo); _fbo = 0; }
    }

    public void Dispose() => DisposeGl();
}
