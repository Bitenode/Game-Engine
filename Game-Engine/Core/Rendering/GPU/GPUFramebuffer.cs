#nullable enable
using System;
using Game_Engine.Core;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// FBO wrapper for off-screen rendering (shadow maps, post-processing).
/// Supports depth-only and color+depth attachments.
/// </summary>
public sealed class GPUFramebuffer : IDisposable
{
    private readonly GL _gl;
    public uint Handle { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public GPUTexture? DepthTexture { get; private set; }
    public GPUTexture? ColorTexture { get; private set; }

    /// <summary>True when this FBO's color attachment is an HDR floating-point format (RGBA16F).</summary>
    public bool IsHdr { get; private set; }

    /// <summary>Multiple color attachments for MRT (G-buffer). Null when not using MRT.</summary>
    public GPUTexture[]? ColorTextures { get; private set; }

    /// <summary>Last <see cref="SetupGBuffer"/> finished with <c>GL_FRAMEBUFFER_COMPLETE</c>.</summary>
    public bool GBufferComplete { get; private set; } = true;

    /// <summary>Last depth-only setup finished complete (local shadow atlas / CSM).</summary>
    public bool DepthComplete { get; private set; }

    public GPUFramebuffer(GL gl)
    {
        _gl = gl;
        Handle = _gl.GenFramebuffer();
    }

    /// <summary>
    /// Configure as a depth-only FBO for shadow mapping. The depth texture uses hardware compare
    /// (<c>sampler2DShadow</c>); see <see cref="ShadowSampling"/>.
    /// </summary>
    public void SetupDepthOnly(int width, int height)
    {
        Width = width;
        Height = height;
        DepthComplete = false;

        // Create depth texture
        DepthTexture?.Dispose();
        DepthTexture = new GPUTexture(_gl);
        DepthTexture.CreateDepth(width, height);
        ShadowSampling.EnableCompare(_gl, DepthTexture);

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, Handle);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.DepthAttachment,
            TextureTarget.Texture2D, DepthTexture.Handle, 0);

        // No color buffer — use DrawBuffers (plural) which works on both
        // desktop GL and GLES 3.0.  glDrawBuffer (singular) doesn't exist in ES.
        unsafe
        {
            DrawBufferMode none = DrawBufferMode.None;
            _gl.DrawBuffers(1, &none);
        }
        try { _gl.ReadBuffer(ReadBufferMode.None); } catch { /* GLES may not support this */ }

        var status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        DepthComplete = status == GLEnum.FramebufferComplete;
        if (!DepthComplete)
            System.Diagnostics.Debug.WriteLine($"[GPUFramebuffer] Depth FBO incomplete: {status}");

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    /// <summary>
    /// Configure as a color+depth FBO for off-screen rendering (e.g., half-resolution).
    /// NOTE: Leaves the framebuffer bound to this FBO.  Callers typically call Bind()
    /// immediately after, so this avoids a pointless unbind→rebind round-trip.
    /// If you need to unbind, call Unbind(avaloniaFB) explicitly.
    /// </summary>
    public void SetupColorDepth(int width, int height)
    {
        Width = width;
        Height = height;
        IsHdr = false;

        // Color texture (RGBA8)
        ColorTexture?.Dispose();
        ColorTexture = new GPUTexture(_gl);
        ColorTexture.CreateColor(width, height);

        // Depth: prefer DEPTH24_STENCIL8 to match the G-buffer FBO so glBlitFramebuffer
        // depth copies are format-compatible with ANGLE / GLES. Fall back to depth-only.
        DepthTexture?.Dispose();
        DepthTexture = new GPUTexture(_gl);
        DepthTexture.CreateDepthStencil24(width, height);

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, Handle);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, ColorTexture.Handle, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.DepthStencilAttachment,
            TextureTarget.Texture2D, DepthTexture.Handle, 0);

        // Explicitly set draw buffer — prevents inheriting DrawBuffers(None)
        // from a previously bound depth-only FBO (shadow map).
        unsafe
        {
            DrawBufferMode color0 = DrawBufferMode.ColorAttachment0;
            _gl.DrawBuffers(1, &color0);
        }

        var status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete)
        {
            DepthTexture.Dispose();
            DepthTexture = new GPUTexture(_gl);
            DepthTexture.CreateDepth(width, height);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
                FramebufferAttachment.DepthAttachment,
                TextureTarget.Texture2D, DepthTexture.Handle, 0);
            status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
            if (status != GLEnum.FramebufferComplete)
                System.Diagnostics.Debug.WriteLine($"[GPUFramebuffer] Color+Depth FBO incomplete: {status}");
        }

        // Don't unbind to FB 0 — in Avalonia's shared GL context, FB 0 is NOT the
        // screen.  The caller should bind the correct target after setup.
    }

    /// <summary>
    /// Configure as an HDR RGBA16F color+depth FBO for linear HDR scene rendering.
    /// Automatically checks framebuffer completeness and falls back cleanly to RGBA8
    /// (<see cref="SetupColorDepth"/>) on ES drivers without float color buffer support.
    /// </summary>
    public void SetupHdrColorDepth(int width, int height)
    {
        Width = width;
        Height = height;
        IsHdr = false;

        while (_gl.GetError() != GLEnum.NoError) { }

        ColorTexture?.Dispose();
        ColorTexture = new GPUTexture(_gl);
        ColorTexture.CreateColorRgba16f(width, height);

        DepthTexture?.Dispose();
        DepthTexture = new GPUTexture(_gl);
        DepthTexture.CreateDepthStencil24(width, height);

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, Handle);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, ColorTexture.Handle, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.DepthStencilAttachment,
            TextureTarget.Texture2D, DepthTexture.Handle, 0);

        unsafe
        {
            DrawBufferMode color0 = DrawBufferMode.ColorAttachment0;
            _gl.DrawBuffers(1, &color0);
        }

        var status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete)
        {
            // Retry with depth-only attachment before giving up on RGBA16F
            DepthTexture.Dispose();
            DepthTexture = new GPUTexture(_gl);
            DepthTexture.CreateDepth(width, height);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
                FramebufferAttachment.DepthStencilAttachment,
                TextureTarget.Texture2D, 0, 0);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
                FramebufferAttachment.DepthAttachment,
                TextureTarget.Texture2D, DepthTexture.Handle, 0);
            status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        }

        if (status != GLEnum.FramebufferComplete)
        {
            Log.Warning($"[GPUFramebuffer] HDR RGBA16F FBO incomplete ({status}); falling back to RGBA8");
            while (_gl.GetError() != GLEnum.NoError) { }
            SetupColorDepth(width, height);
            return;
        }

        IsHdr = true;
        if (!s_loggedHdrReady)
        {
            s_loggedHdrReady = true;
            Log.Info($"[GPUFramebuffer] HDR RGBA16F FBO ready ({width}x{height})");
        }
    }

    private static bool s_loggedHdrReady;

    /// <summary>
    /// Configure as a G-buffer FBO with 3 color attachments (MRT) + shared depth.
    /// RT0 (RGBA8): Albedo.rgb + Metallic
    /// RT1 (RGBA16F, RGBA8 fallback): octahedral Normal.xy + SpecularMask + Roughness
    /// RT2 (RGBA16F, RGBA8 fallback): Emissive.rgb + AO
    /// Depth (Depth24): Shared depth buffer
    /// RT3 (RG16F, optional with <paramref name="withVelocity"/>): see <see cref="VelocityTexture"/>
    /// </summary>
    public void SetupGBuffer(int width, int height, bool withVelocity = false)
    {
        Width = width;
        Height = height;
        GBufferComplete = false;

        while (_gl.GetError() != GLEnum.NoError) { }

        // Bind before deleting attachments. GLES only auto-detaches a texture from the
        // *currently bound* FBO; deleting RT3 while another framebuffer is current leaves a
        // dangling COLOR_ATTACHMENT3. The next completeness check then fails even for RGBA8
        // MRT, deferred is skipped every frame, and DRS realloc never recovers.
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, Handle);
        DetachGBufferAttachments();

        // Dispose old textures
        if (ColorTextures != null)
            foreach (var t in ColorTextures) t?.Dispose();
        VelocityTexture?.Dispose();
        VelocityTexture = null;
        DepthTexture?.Dispose();
        ColorTexture?.Dispose();
        ColorTexture = null;

        ColorTextures = new GPUTexture[3];

        // RT0: Albedo.rgb + Metallic (RGBA8)
        ColorTextures[0] = new GPUTexture(_gl);
        ColorTextures[0].CreateColor(width, height);

        // RT1: Normal.xyz + Roughness (RGBA16F for precision)
        ColorTextures[1] = new GPUTexture(_gl);
        ColorTextures[1].CreateColorFloat16(width, height);

        // RT2: Emissive.rgb + AO (RGBA16F so HDR emissive survives; RGBA8 fallback clamps to 1)
        ColorTextures[2] = new GPUTexture(_gl);
        ColorTextures[2].CreateColorFloat16(width, height);

        // Depth + stencil (DEPTH24_STENCIL8), fallback to depth-only on GLES / limited drivers
        DepthTexture = new GPUTexture(_gl);
        DepthTexture.CreateDepthStencil24(width, height);

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, Handle);
        // Drop RT3 from the previous allocate so a 3-target completeness check cannot see a stale velocity image.
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment3,
            TextureTarget.Texture2D, 0, 0);

        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, ColorTextures[0].Handle, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment1,
            TextureTarget.Texture2D, ColorTextures[1].Handle, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment2,
            TextureTarget.Texture2D, ColorTextures[2].Handle, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.DepthStencilAttachment,
            TextureTarget.Texture2D, DepthTexture.Handle, 0);

        unsafe
        {
            DrawBufferMode* bufs = stackalloc DrawBufferMode[3]
            {
                DrawBufferMode.ColorAttachment0,
                DrawBufferMode.ColorAttachment1,
                DrawBufferMode.ColorAttachment2
            };
            _gl.DrawBuffers(3, bufs);
        }

        var status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete)
        {
            Log.Warning($"[GPUFramebuffer] G-Buffer RGBA16F emissive attachment incomplete ({status}); retrying RT2 as RGBA8");
            while (_gl.GetError() != GLEnum.NoError) { }
            ColorTextures[2].Dispose();
            ColorTextures[2] = new GPUTexture(_gl);
            ColorTextures[2].CreateColor(width, height);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
                FramebufferAttachment.ColorAttachment2,
                TextureTarget.Texture2D, ColorTextures[2].Handle, 0);
            status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        }

        if (status != GLEnum.FramebufferComplete)
        {
            Log.Warning($"[GPUFramebuffer] G-Buffer RGBA16F normal attachment incomplete ({status}); retrying RT1 as RGBA8");
            while (_gl.GetError() != GLEnum.NoError) { }
            ColorTextures[1].Dispose();
            ColorTextures[1] = new GPUTexture(_gl);
            ColorTextures[1].CreateColor(width, height);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
                FramebufferAttachment.ColorAttachment1,
                TextureTarget.Texture2D, ColorTextures[1].Handle, 0);
            status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        }

        if (status != GLEnum.FramebufferComplete)
        {
            DepthTexture.Dispose();
            DepthTexture = new GPUTexture(_gl);
            DepthTexture.CreateDepth(width, height);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
                FramebufferAttachment.DepthStencilAttachment,
                TextureTarget.Texture2D, 0, 0);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
                FramebufferAttachment.DepthAttachment,
                TextureTarget.Texture2D, DepthTexture.Handle, 0);
            status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        }

        if (status != GLEnum.FramebufferComplete)
        {
            Log.Warning($"[GPUFramebuffer] G-Buffer FBO incomplete ({status})");
            GBufferComplete = false;
        }
        else
        {
            GBufferComplete = true;
            if (withVelocity) AttachVelocity(width, height);
            string rt1 = ColorTextures[1].FormatLabel;
            string rt2 = ColorTextures[2].FormatLabel;
            string vel = VelocityTexture != null ? VelocityTexture.FormatLabel : "none";
            Log.Info($"[GPUFramebuffer] G-Buffer {width}x{height} RT0=RGBA8 RT1={rt1} RT2={rt2} velocity={vel}");
        }
    }

    /// <summary>
    /// G-buffer RT3: screen-space motion vectors. RG16F (core GLES 3.0 texture format, renderable with
    /// EXT_color_buffer_float/half_float and on ANGLE D3D11), then RGBA16F; left null when neither completes,
    /// in which case TAA reprojects from depth only.
    /// </summary>
    public GPUTexture? VelocityTexture { get; private set; }

    void AttachVelocity(int width, int height)
    {
        while (_gl.GetError() != GLEnum.NoError) { }
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var tex = new GPUTexture(_gl);
            if (attempt == 0)
                tex.CreateRenderTarget(width, height, InternalFormat.RG16f, PixelFormat.RG, PixelType.HalfFloat, 4, linearFilter: false);
            else
                tex.CreateColorFloat16(width, height);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment3,
                TextureTarget.Texture2D, tex.Handle, 0);
            ApplyDrawBuffersWith(tex);
            if (_gl.GetError() == GLEnum.NoError
                && _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) == GLEnum.FramebufferComplete)
            {
                VelocityTexture = tex;
                return;
            }
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment3,
                TextureTarget.Texture2D, 0, 0);
            tex.Dispose();
            while (_gl.GetError() != GLEnum.NoError) { }
        }
        Log.Warning("[GPUFramebuffer] G-Buffer velocity target unavailable; TAA uses depth reprojection only");
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment3,
            TextureTarget.Texture2D, 0, 0);
        ApplyDrawBuffers();
    }

    /// <summary>
    /// Unbind every G-buffer attachment. Call with this FBO bound, before deleting the textures.
    /// </summary>
    void DetachGBufferAttachments()
    {
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, 0, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment1, TextureTarget.Texture2D, 0, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment2, TextureTarget.Texture2D, 0, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment3, TextureTarget.Texture2D, 0, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.DepthStencilAttachment, TextureTarget.Texture2D, 0, 0);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, 0, 0);
    }

    unsafe void ApplyDrawBuffersWith(GPUTexture? velocity)
    {
        var saved = VelocityTexture;
        VelocityTexture = velocity;
        ApplyDrawBuffers();
        VelocityTexture = saved;
    }

    /// <summary>Bind this FBO as the render target.</summary>
    public void Bind()
    {
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, Handle);
        _gl.Viewport(0, 0, (uint)Width, (uint)Height);
        // ANGLE keeps glDrawBuffers as context state. The shadow FBO sets None,
        // and without this the scene color the post pass samples stays blank.
        ApplyDrawBuffers();
    }

    /// <summary>
    /// The default framebuffer presents with <c>GL_BACK</c>. A leftover
    /// <c>GL_COLOR_ATTACHMENT0</c> or <c>GL_NONE</c> from an FBO makes the
    /// post-process triangle draw nothing on ANGLE.
    /// </summary>
    public static unsafe void DrawColorTo(GL gl, uint framebuffer)
    {
        DrawBufferMode buf = framebuffer == 0
            ? DrawBufferMode.Back
            : DrawBufferMode.ColorAttachment0;
        gl.DrawBuffers(1, &buf);
    }

    unsafe void ApplyDrawBuffers()
    {
        if (ColorTextures != null && ColorTextures.Length > 1)
        {
            DrawBufferMode* bufs = stackalloc DrawBufferMode[4];
            int n = ColorTextures.Length > 3 ? 3 : ColorTextures.Length;
            bufs[0] = DrawBufferMode.ColorAttachment0;
            if (n > 1) bufs[1] = DrawBufferMode.ColorAttachment1;
            if (n > 2) bufs[2] = DrawBufferMode.ColorAttachment2;
            if (n == 3 && VelocityTexture != null) bufs[n++] = DrawBufferMode.ColorAttachment3;
            _gl.DrawBuffers((uint)n, bufs);
            return;
        }

        if (ColorTexture != null || (ColorTextures != null && ColorTextures.Length == 1))
        {
            DrawBufferMode color0 = DrawBufferMode.ColorAttachment0;
            _gl.DrawBuffers(1, &color0);
            return;
        }

        DrawBufferMode none = DrawBufferMode.None;
        _gl.DrawBuffers(1, &none);
    }

    /// <summary>Unbind (restore default framebuffer 0 or a specific one).</summary>
    public void Unbind(uint defaultFB = 0)
    {
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, defaultFB);
    }

    public void Dispose()
    {
        DepthTexture?.Dispose();
        ColorTexture?.Dispose();
        if (ColorTextures != null)
            foreach (var t in ColorTextures) t?.Dispose();
        ColorTextures = null;
        VelocityTexture?.Dispose();
        VelocityTexture = null;
        _gl.DeleteFramebuffer(Handle);
        Handle = 0;
    }
}
