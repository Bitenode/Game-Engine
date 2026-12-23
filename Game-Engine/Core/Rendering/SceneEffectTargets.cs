#nullable enable
using System;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering;

/// <summary>Which emitters a particle pass draws, by <see cref="Component.ParticleEmitter.HalfResolution"/>.</summary>
public enum ParticleResolutionFilter { All, FullResolution, HalfResolution }

/// <summary>
/// Per-view helper targets for effects that read the scene they draw into: the opaque scene copy
/// (water refraction / SSR, soft-particle depth) and the half-resolution particle buffer.
/// Sampling a texture attached to the bound framebuffer is a feedback loop (ANGLE rejects it), so
/// these passes read a blit copy instead.
/// </summary>
public sealed class SceneEffectTargets : IDisposable
{
    public const string ParticleCompositeFrag = "Effects/ParticleComposite.frag.glsl";

    readonly GL _gl;
    GPUFramebuffer? _copy;
    GPUFramebuffer? _half;
    bool _copyWantHdr, _halfWantHdr;
    bool _colorBlitFailed;
    bool _depthBlitFailed;

    public SceneEffectTargets(GL gl) => _gl = gl;

    /// <summary>
    /// Blit the color and/or depth of <paramref name="source"/> into the copy target and rebind
    /// <paramref name="source"/>. Outputs null for a part that is not requested or failed (format mismatch
    /// on ES / ANGLE disables that part until the size or format changes).
    /// </summary>
    public void CopyFrom(GPUFramebuffer source, bool color, bool depth, out GPUTexture? colorTex, out GPUTexture? depthTex)
    {
        colorTex = null;
        depthTex = null;
        int w = source.Width, h = source.Height;
        if (w <= 0 || h <= 0 || (!color && !depth)) return;

        if (_copy == null || _copy.Width != w || _copy.Height != h || _copyWantHdr != source.IsHdr)
        {
            _copy ??= new GPUFramebuffer(_gl);
            _copyWantHdr = source.IsHdr;
            if (source.IsHdr) _copy.SetupHdrColorDepth(w, h);
            else _copy.SetupColorDepth(w, h);
            _colorBlitFailed = _copy.IsHdr != source.IsHdr;
            _depthBlitFailed = false;
        }

        color &= !_colorBlitFailed && _copy.ColorTexture != null;
        depth &= !_depthBlitFailed && _copy.DepthTexture != null;
        if (!color && !depth) { source.Bind(); return; }

        using var dbg = GlDebug.Group(_gl, "Scene Copy");
        bool scissor = _gl.IsEnabled(EnableCap.ScissorTest);
        if (scissor) _gl.Disable(EnableCap.ScissorTest);
        while (_gl.GetError() != GLEnum.NoError) { }

        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, source.Handle);
        _gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _copy.Handle);
        if (color)
        {
            _gl.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
            if (_gl.GetError() != GLEnum.NoError) { _colorBlitFailed = true; color = false; }
        }
        if (depth)
        {
            _gl.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);
            if (_gl.GetError() != GLEnum.NoError) { _depthBlitFailed = true; depth = false; }
        }

        source.Bind();
        if (scissor) _gl.Enable(EnableCap.ScissorTest);
        colorTex = color ? _copy.ColorTexture : null;
        depthTex = depth ? _copy.DepthTexture : null;
    }

    /// <summary>Half-resolution particle accumulation target (HDR when the scene is HDR).</summary>
    public GPUFramebuffer HalfResolutionTarget(int sceneW, int sceneH, bool hdr)
    {
        int w = Math.Max(1, (sceneW + 1) / 2);
        int h = Math.Max(1, (sceneH + 1) / 2);
        if (_half == null || _half.Width != w || _half.Height != h || _halfWantHdr != hdr)
        {
            _half ??= new GPUFramebuffer(_gl);
            _halfWantHdr = hdr;
            if (hdr) _half.SetupHdrColorDepth(w, h);
            else _half.SetupColorDepth(w, h);
        }
        return _half;
    }

    public void Dispose()
    {
        _copy?.Dispose(); _copy = null;
        _half?.Dispose(); _half = null;
    }
}
