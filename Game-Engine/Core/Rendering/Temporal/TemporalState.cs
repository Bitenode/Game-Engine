#nullable enable
using System;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>
/// Per-view temporal state for <see cref="TaaMode.MotionVectors"/>: this frame's jitter and matrices (recorded by
/// <see cref="GameRenderPipeline.PrepareTemporalAA"/>), the motion-vector store, and the ping-pong history
/// targets of the resolve.
/// </summary>
public sealed class TemporalState : IDisposable
{
    readonly GL _gl;
    readonly GPUTexture?[] _history = new GPUTexture?[2];
    readonly uint[] _fbo = new uint[2];
    readonly GPUTexture?[] _fboOutput = new GPUTexture?[2];
    int _write;
    int _w, _h;
    bool _hdr;
    bool _historyValid;

    public TemporalState(GL gl) { _gl = gl; }

    public MotionVectorStore MotionVectors { get; } = new();

    /// <summary>TAA runs this frame (set by <see cref="Record"/>).</summary>
    public bool Active { get; private set; }
    public int Frame { get; private set; }
    public SN.Vector2 JitterNdc { get; private set; }
    public SN.Matrix4x4 ViewProjNoJitter { get; private set; } = SN.Matrix4x4.Identity;
    public SN.Matrix4x4 PrevViewProj { get; private set; } = SN.Matrix4x4.Identity;
    public bool HistoryReset { get; private set; } = true;

    /// <summary>
    /// Camera-relative reprojection (motion vectors and the MV resolve): positions are taken relative to
    /// <see cref="RelativeOrigin"/> (this frame's camera) so planet-scale coordinates do not lose float precision.
    /// </summary>
    public SN.Vector3 RelativeOrigin { get; private set; }
    public SN.Matrix4x4 RelViewProjNoJitter { get; private set; } = SN.Matrix4x4.Identity;
    public SN.Matrix4x4 PrevRelViewProj { get; private set; } = SN.Matrix4x4.Identity;

    SN.Matrix4x4 _lastRelViewProj = SN.Matrix4x4.Identity;
    SN.Vector3 _lastOrigin;
    bool _hasLast;

    /// <summary>Called once per frame from <see cref="GameRenderPipeline.PrepareTemporalAA"/>.</summary>
    public void Record(bool active, int frame, SN.Vector2 jitterNdc, in SN.Matrix4x4 viewProjNoJitter,
        in SN.Matrix4x4 prevViewProj, bool reset, in SN.Matrix4x4 view, in SN.Matrix4x4 projNoJitter)
    {
        Active = active;
        Frame = frame;
        JitterNdc = active ? jitterNdc : SN.Vector2.Zero;
        ViewProjNoJitter = viewProjNoJitter;
        PrevViewProj = prevViewProj;
        HistoryReset = reset;

        var origin = TemporalMath.ViewOrigin(view);
        var rel = TemporalMath.CameraRelativeView(view, origin) * projNoJitter;
        PrevRelViewProj = reset || !_hasLast ? rel : TemporalMath.RebaseViewProj(_lastRelViewProj, _lastOrigin, origin);
        RelViewProjNoJitter = rel;
        RelativeOrigin = origin;
        _lastRelViewProj = rel;
        _lastOrigin = origin;
        _hasLast = true;
    }

    /// <summary>Motion vectors are written this frame (MotionVectors mode with TAA active).</summary>
    public bool WantsMotionVectors => Active && ProjectQualitySettings.Current.TemporalAA == TaaMode.MotionVectors;

    /// <summary>Pushes this frame's temporal matrices into FrameGlobals (sticky until the next call).</summary>
    public void ApplyToGlobals(GlobalUniforms globals)
        => globals.SetTemporal(PrevRelViewProj, RelViewProjNoJitter, JitterNdc, Frame, valid: WantsMotionVectors,
            origin: RelativeOrigin);

    /// <summary>Clears the temporal fields for views that do not record (Scene View).</summary>
    public static void ClearGlobals(GlobalUniforms globals)
        => globals.SetTemporal(SN.Matrix4x4.Identity, SN.Matrix4x4.Identity, SN.Vector2.Zero, 0, valid: false);

    public void InvalidateHistory() => _historyValid = false;

    /// <summary>
    /// Motion-vector TAA resolve. Writes the next history (ping-pong, unsharpened) and the display color into
    /// <paramref name="output"/>'s color texture in one MRT pass.
    /// </summary>
    public bool Resolve(ShaderProgram shader, FullscreenQuad quad, GPUTexture curr, GPUTexture depth,
        GPUTexture? velocity, GPUTexture? sceneAlpha, GPUFramebuffer output, int W, int H, bool hdr,
        float alpha, float sharpen, bool reset)
    {
        if (output.ColorTexture == null) return false;
        EnsureHistory(W, H, hdr);
        int read = _write ^ 1;
        var readTex = _history[read];
        var writeTex = _history[_write];
        if (readTex == null || writeTex == null) return false;

        uint fbo = BindMrt(_write, writeTex, output.ColorTexture);
        if (fbo == 0) return false;

        _gl.Viewport(0, 0, (uint)W, (uint)H);
        _gl.Disable(EnableCap.DepthTest);
        _gl.Disable(EnableCap.Blend);
        _gl.Disable(EnableCap.CullFace);

        shader.Use();
        curr.Bind(TextureUnit.Texture0);
        shader.SetTexture("uCurr", 0);
        readTex.Bind(TextureUnit.Texture1);
        shader.SetTexture("uHistory", 1);
        depth.Bind(TextureUnit.Texture2);
        shader.SetTexture("uDepth", 2);
        if (velocity != null)
        {
            velocity.Bind(TextureUnit.Texture3);
            shader.SetTexture("uVelocity", 3);
        }
        shader.SetInt("uHasVelocity", velocity != null && WantsMotionVectors ? 1 : 0);
        if (sceneAlpha != null && sceneAlpha != curr)
        {
            sceneAlpha.Bind(TextureUnit.Texture4);
            shader.SetTexture("uSceneAlpha", 4);
        }
        else if (sceneAlpha != null)
        {
            shader.SetTexture("uSceneAlpha", 0);
        }
        shader.SetInt("uHasSceneAlpha", sceneAlpha != null ? 1 : 0);

        var vp = RelViewProjNoJitter;
        if (!SN.Matrix4x4.Invert(vp, out var inv)) inv = SN.Matrix4x4.Identity;
        shader.SetMatrix4("uInvViewProj", inv);
        shader.SetMatrix4("uViewProj", vp);
        shader.SetMatrix4("uPrevViewProj", PrevRelViewProj);
        shader.SetVector2("uJitterUV", JitterNdc.X * 0.5f, JitterNdc.Y * 0.5f);
        shader.SetVector2("uTexel", 1f / W, 1f / H);
        shader.SetFloat("uAlpha", Math.Clamp(alpha, 0.02f, 1f));
        shader.SetFloat("uVarianceGamma", 1.0f);
        shader.SetFloat("uSharpen", Math.Clamp(sharpen, 0f, 1f));
        shader.SetFloat("uReactive", 0.6f);
        shader.SetInt("uReset", reset || !_historyValid ? 1 : 0);
        shader.SetInt("uDepthInAlpha", _hdr ? 1 : 0);
        shader.SetInt("uHdr", hdr ? 1 : 0);

        quad.Draw();

        _historyValid = true;
        _write = read;
        return true;
    }

    void EnsureHistory(int w, int h, bool hdr)
    {
        if (_w == w && _h == h && _hdr == hdr && _history[0] != null) return;
        DisposeTargets();
        _w = w; _h = h; _hdr = hdr;
        for (int i = 0; i < 2; i++)
        {
            var t = new GPUTexture(_gl);
            if (hdr) t.CreateColorRgba16f(w, h);
            else t.CreateColor(w, h);
            _history[i] = t;
            _fbo[i] = _gl.GenFramebuffer();
        }
        _historyValid = false;
    }

    unsafe uint BindMrt(int index, GPUTexture history, GPUTexture output)
    {
        uint fbo = _fbo[index];
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, history.Handle, 0);
        if (!ReferenceEquals(_fboOutput[index], output))
        {
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment1,
                TextureTarget.Texture2D, output.Handle, 0);
            _fboOutput[index] = output;
            if (_gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete)
            {
                _fboOutput[index] = null;
                return 0;
            }
        }
        DrawBufferMode* bufs = stackalloc DrawBufferMode[2] { DrawBufferMode.ColorAttachment0, DrawBufferMode.ColorAttachment1 };
        _gl.DrawBuffers(2, bufs);
        return fbo;
    }

    void DisposeTargets()
    {
        for (int i = 0; i < 2; i++)
        {
            _history[i]?.Dispose();
            _history[i] = null;
            if (_fbo[i] != 0) { _gl.DeleteFramebuffer(_fbo[i]); _fbo[i] = 0; }
            _fboOutput[i] = null;
        }
        _w = _h = 0;
    }

    public void Dispose() => DisposeTargets();
}
