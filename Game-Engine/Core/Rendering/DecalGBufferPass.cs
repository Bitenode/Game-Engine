#nullable enable
using System;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering.GPU;
using Game_Engine.Core.Rendering.Temporal;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Deferred projected decals written into the G-buffer before lighting (<see cref="ProjectQualitySettings.GBufferDecals"/>):
/// albedo is blended into RT0; decals with a roughness blend or bump rewrite RT1 from a pre-decal copy. Colour-only
/// FBOs keep the sampled G-buffer depth out of the bound framebuffer (no feedback loop on ANGLE).
/// </summary>
public sealed class DecalGBufferPass : IDisposable
{
    [ThreadStatic] static bool s_renderedThisFrame;

    readonly GL _gl;
    readonly ColorTarget _normalCopy;
    uint _fbo, _vao, _vbo;

    DecalGBufferPass(GL gl)
    {
        _gl = gl;
        _normalCopy = new ColorTarget(gl);
    }

    /// <summary>
    /// True once after the G-buffer decal pass ran in this view's frame; the forward overlay pass then skips the
    /// legacy blended decals.
    /// </summary>
    public static bool ConsumeRendered()
    {
        bool r = s_renderedThisFrame;
        s_renderedThisFrame = false;
        return r;
    }

    public static bool Render(GL g, ViewRenderResources res, in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos)
    {
        s_renderedThisFrame = false;
        if (!ProjectQualitySettings.Current.GBufferDecals || Decal.AllDecals.Count == 0) return false;
        var gbuf = res.GBufferFbo;
        if (gbuf?.DepthTexture == null || gbuf.ColorTextures == null || gbuf.ColorTextures.Length < 2 || res.Cache == null)
            return false;
        var albedoSh = res.Optional(ShaderSources.Paths.DecalGBufferFrag, null, ShaderSources.Paths.DecalVert);
        if (albedoSh == null) return false;
        res.DecalGBuffer ??= new DecalGBufferPass(g);
        if (!res.DecalGBuffer.Draw(res, albedoSh, gbuf, in view, in proj, camPos)) return false;
        s_renderedThisFrame = true;
        return true;
    }

    static readonly ShaderVariantKey s_normalPass = ShaderVariantKey.Of(("DECAL_NORMAL_PASS", null));

    bool Draw(ViewRenderResources res, ShaderProgram albedoSh, GPUFramebuffer gbuf, in SN.Matrix4x4 view,
        in SN.Matrix4x4 proj, SN.Vector3 camPos)
    {
        var g = _gl;
        int W = gbuf.Width, H = gbuf.Height;
        using var dbg = GlDebug.Group(g, "G-buffer decals");
        var globals = GlobalUniforms.ForContext(g);
        GameRenderPipeline.ExtractNearFar(in proj, out float nearP, out float farP);
        globals.UpdateFrame(in view, in proj, camPos, WindSystem.Time, W, H, nearP, farP);
        EnsureCube();
        if (_fbo == 0) _fbo = g.GenFramebuffer();

        bool anyNormal = false;
        foreach (var d in Decal.AllDecals)
            if (d is { IsActiveAndEnabled: true, Projected: true } && d.ModifiesNormalOrRoughness) { anyNormal = true; break; }

        g.Disable(EnableCap.DepthTest);
        g.DepthMask(false);
        g.Enable(EnableCap.CullFace);
        g.FrontFace(FrontFaceDirection.Ccw);
        g.BindVertexArray(_vao);
        bool drew = false;
        try
        {
            // RT0: albedo, metallic kept by the separate alpha factors.
            if (Attach(gbuf.ColorTextures[0].Handle, W, H))
            {
                g.Enable(EnableCap.Blend);
                g.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.Zero, BlendingFactor.One);
                DrawDecals(res, albedoSh, gbuf, W, H, normalPass: false);
                drew = true;
            }

            // RT1: normal + roughness from a copy (blending cannot touch roughness without the normal channels).
            var normalSh = anyNormal ? res.Optional(ShaderSources.Paths.DecalGBufferFrag, s_normalPass, ShaderSources.Paths.DecalVert) : null;
            if (normalSh != null && CopyNormals(gbuf, W, H) && Attach(gbuf.ColorTextures[1].Handle, W, H))
            {
                g.Disable(EnableCap.Blend);
                g.BindVertexArray(_vao);
                DrawDecals(res, normalSh, gbuf, W, H, normalPass: true);
            }
        }
        finally
        {
            GPU.GlVertexArray.Unbind(g);
            g.CullFace(TriangleFace.Back);
            g.Disable(EnableCap.Blend);
            g.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            g.DepthMask(true);
            g.Enable(EnableCap.DepthTest);
            gbuf.Bind();
        }
        return drew;
    }

    void DrawDecals(ViewRenderResources res, ShaderProgram sh, GPUFramebuffer gbuf, int W, int H, bool normalPass)
    {
        var g = _gl;
        sh.Use();
        sh.SetTexture("uSceneDepth", 0);
        sh.SetTexture("uDecalTex", 1);
        sh.SetVector2("uViewportSize", W, H);
        gbuf.DepthTexture!.Bind(TextureUnit.Texture0);
        if (normalPass)
        {
            _normalCopy.Texture!.Bind(TextureUnit.Texture2);
            sh.SetTexture("uNormalCopy", 2);
        }
        var decals = Decal.AllDecals;
        for (int i = 0; i < decals.Count; i++)
        {
            var d = decals[i];
            if (d is not { IsActiveAndEnabled: true, Projected: true }) continue;
            if (normalPass && !d.ModifiesNormalOrRoughness) continue;
            var c = d.Color;
            float alpha = Math.Clamp(d.EffectiveOpacity, 0f, 1f) * Math.Clamp(c.W, 0f, 1f);
            if (alpha <= 0.002f) continue;
            if (!d.TryGetProjector(out var model, out int axis, out var worldAxis)) continue;
            if (!SN.Matrix4x4.Invert(model, out var inv)) continue;

            sh.SetMatrix4("uModel", in model);
            sh.SetMatrix4("uInvModel", in inv);
            sh.SetInt("uProjAxis", axis);
            sh.SetVector3("uDecalNormal", worldAxis);
            sh.SetVector4("uDecalColor", c.X, c.Y, c.Z, alpha);
            float fade = d.AngleFade;
            sh.SetFloat("uAngleFadeCos", fade > 0.01f ? MathF.Cos(Math.Clamp(fade, 0f, 90f) * MathF.PI / 180f) : 0f);
            if (normalPass)
            {
                sh.SetFloat("uRoughness", Math.Clamp(d.Roughness, 0f, 1f));
                sh.SetFloat("uRoughnessBlend", Math.Clamp(d.RoughnessBlend, 0f, 1f));
                sh.SetFloat("uBumpStrength", Math.Clamp(d.BumpStrength, 0f, 4f));
            }
            var tex = d.LoadedTexture;
            if (tex != null)
            {
                res.Cache!.GetTexture(tex).Bind(TextureUnit.Texture1);
                sh.SetInt("uHasDecalTex", 1);
            }
            else
            {
                sh.SetInt("uHasDecalTex", 0);
            }
            g.CullFace(model.GetDeterminant() < 0f ? TriangleFace.Back : TriangleFace.Front);
            g.DrawArrays(PrimitiveType.Triangles, 0, 36);
        }
    }

    unsafe bool Attach(uint colorTex, int w, int h)
    {
        var g = _gl;
        g.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        g.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, colorTex, 0);
        if (g.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete) return false;
        DrawBufferMode b = DrawBufferMode.ColorAttachment0;
        g.DrawBuffers(1, &b);
        g.Viewport(0, 0, (uint)w, (uint)h);
        return true;
    }

    bool CopyNormals(GPUFramebuffer gbuf, int w, int h)
    {
        var g = _gl;
        if (!_normalCopy.EnsureRgba16f(w, h, linear: false) && !_normalCopy.EnsureRgba8(w, h, linear: false))
            return false;
        while (g.GetError() != GLEnum.NoError) { }
        g.BindFramebuffer(FramebufferTarget.ReadFramebuffer, gbuf.Handle);
        g.ReadBuffer(ReadBufferMode.ColorAttachment1);
        g.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _normalCopy.Handle);
        GPUFramebuffer.DrawColorTo(g, _normalCopy.Handle);
        g.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        g.ReadBuffer(ReadBufferMode.ColorAttachment0);
        bool ok = g.GetError() == GLEnum.NoError;
        while (g.GetError() != GLEnum.NoError) { }
        return ok;
    }

    unsafe void EnsureCube()
    {
        if (_vao != 0) return;
        float[] verts = DecalRenderer.BuildCube();
        _vao = _gl.GenVertexArray();
        _vbo = _gl.GenBuffer();
        _gl.BindVertexArray(_vao);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        fixed (float* p = verts)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(verts.Length * sizeof(float)), p, BufferUsageARB.StaticDraw);
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), (void*)0);
        GPU.GlVertexArray.Unbind(_gl);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    public void Dispose()
    {
        _normalCopy.Dispose();
        if (_fbo != 0) { _gl.DeleteFramebuffer(_fbo); _fbo = 0; }
        if (_vbo != 0) { _gl.DeleteBuffer(_vbo); _vbo = 0; }
        if (_vao != 0) { _gl.DeleteVertexArray(_vao); _vao = 0; }
    }
}
