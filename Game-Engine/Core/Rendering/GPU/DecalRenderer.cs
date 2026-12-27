#nullable enable
using System;
using Game_Engine.Core.Component;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// Projected decal pass (<c>Effects/Decal.*.glsl</c>). Each <see cref="Decal"/> box is drawn against the bound
/// target's depth texture and alpha-blended into its color texture through a color-only FBO: sampling a depth
/// texture that is attached to the bound framebuffer would be a feedback loop.
/// </summary>
public sealed class DecalRenderer : IDisposable
{
    /// <summary>Decal pass of the view currently rendering on this thread (set by <see cref="ViewRenderResources.RefreshIfDirty"/>).</summary>
    [ThreadStatic] static DecalRenderer? s_active;
    public static DecalRenderer? Active { get => s_active; set => s_active = value; }

    readonly GL _gl;
    readonly ViewRenderResources _owner;
    uint _fbo, _vao, _vbo;
    uint _fboColor;
    bool _fboComplete;

    public DecalRenderer(GL gl, ViewRenderResources owner)
    {
        _gl = gl;
        _owner = owner;
    }

    /// <summary>
    /// Whether the framebuffer bound on <paramref name="gl"/> can take projected decals (texture color + depth,
    /// shader compiled). When false the scene pass draws decal quads through their MeshRenderer instead.
    /// </summary>
    public static bool CanRenderInto(GL gl)
    {
        var a = s_active;
        if (a == null || !ReferenceEquals(a._gl, gl) || a._owner.DecalShader == null || Decal.AllDecals.Count == 0)
            return false;
        if (!a.TryGetTargetTextures(out _, out uint color, out _)) return false;
        return a._fboColor != color || a._fboComplete;
    }

    /// <summary>For the G-buffer gather: the deferred scene target is always texture-backed, so only the shader matters.</summary>
    public bool CanRenderDeferred(GL gl)
        => ReferenceEquals(_gl, gl) && _owner.DecalShader != null && Decal.AllDecals.Count > 0 && (_fboColor == 0 || _fboComplete);

    bool TryGetTargetTextures(out uint fb, out uint color, out uint depth)
    {
        color = depth = 0;
        _gl.GetInteger(GetPName.DrawFramebufferBinding, out int fbI);
        fb = (uint)fbI;
        if (fb == 0) return false;
        _gl.GetFramebufferAttachmentParameter(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.ColorAttachment0,
            FramebufferAttachmentParameterName.ObjectType, out int colorType);
        _gl.GetFramebufferAttachmentParameter(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.DepthAttachment,
            FramebufferAttachmentParameterName.ObjectType, out int depthType);
        if (colorType != (int)GLEnum.Texture || depthType != (int)GLEnum.Texture) return false;
        _gl.GetFramebufferAttachmentParameter(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.ColorAttachment0,
            FramebufferAttachmentParameterName.ObjectName, out int colorName);
        _gl.GetFramebufferAttachmentParameter(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.DepthAttachment,
            FramebufferAttachmentParameterName.ObjectName, out int depthName);
        color = (uint)colorName;
        depth = (uint)depthName;
        return color != 0 && depth != 0;
    }

    /// <summary>Draw all projected decals into the bound target. Restores framebuffer, viewport and raster state.</summary>
    public void Render(ResourceCache cache)
    {
        var shader = _owner.DecalShader;
        var decals = Decal.AllDecals;
        if (shader == null || decals.Count == 0) return;
        if (!TryGetTargetTextures(out uint prevFb, out uint color, out uint depth)) return;

        Span<int> vp = stackalloc int[4];
        _gl.GetInteger(GetPName.Viewport, vp);
        if (!AttachTarget(color, prevFb)) return;
        EnsureCube();

        GPUFramebuffer.DrawColorTo(_gl, _fbo);
        _gl.Viewport(vp[0], vp[1], (uint)Math.Max(1, vp[2]), (uint)Math.Max(1, vp[3]));
        _gl.Disable(EnableCap.DepthTest);
        _gl.DepthMask(false);
        _gl.Enable(EnableCap.Blend);
        _gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.Zero, BlendingFactor.One);
        _gl.Enable(EnableCap.CullFace);
        _gl.FrontFace(FrontFaceDirection.Ccw);

        shader.Use();
        shader.SetTexture("uSceneDepth", 0);
        shader.SetTexture("uDecalTex", 1);
        shader.SetVector2("uViewportSize", Math.Max(1, vp[2]), Math.Max(1, vp[3]));
        _gl.ActiveTexture(TextureUnit.Texture0);
        _gl.BindTexture(TextureTarget.Texture2D, depth);
        _gl.BindVertexArray(_vao);

        try
        {
            for (int i = 0; i < decals.Count; i++)
            {
                var d = decals[i];
                if (d is not { IsActiveAndEnabled: true, Projected: true }) continue;
                var c = d.Color;
                float alpha = Math.Clamp(d.EffectiveOpacity, 0f, 1f) * Math.Clamp(c.W, 0f, 1f);
                if (alpha <= 0.002f) continue;
                if (!d.TryGetProjector(out var model, out int axis, out var worldAxis)) continue;
                if (!SN.Matrix4x4.Invert(model, out var inv)) continue;

                shader.SetMatrix4("uModel", in model);
                shader.SetMatrix4("uInvModel", in inv);
                shader.SetInt("uProjAxis", axis);
                shader.SetVector3("uDecalNormal", worldAxis);
                shader.SetVector4("uDecalColor", c.X, c.Y, c.Z, alpha);
                float fade = d.AngleFade;
                shader.SetFloat("uAngleFadeCos", fade > 0.01f ? MathF.Cos(Math.Clamp(fade, 0f, 90f) * MathF.PI / 180f) : 0f);

                var tex = d.LoadedTexture;
                if (tex != null)
                {
                    cache.GetTexture(tex).Bind(TextureUnit.Texture1);
                    shader.SetInt("uHasDecalTex", 1);
                }
                else
                {
                    shader.SetInt("uHasDecalTex", 0);
                }

                // Draw back faces so the decal still shows with the camera inside the box (mirrored boxes flip winding).
                _gl.CullFace(model.GetDeterminant() < 0f ? TriangleFace.Back : TriangleFace.Front);
                _gl.DrawArrays(PrimitiveType.Triangles, 0, 36);
            }
        }
        finally
        {
            GlVertexArray.Unbind(_gl);
            _gl.CullFace(TriangleFace.Back);
            _gl.Disable(EnableCap.Blend);
            _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            _gl.DepthMask(true);
            _gl.Enable(EnableCap.DepthTest);
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, prevFb);
            GPUFramebuffer.DrawColorTo(_gl, prevFb);
            _gl.Viewport(vp[0], vp[1], (uint)Math.Max(1, vp[2]), (uint)Math.Max(1, vp[3]));
        }
    }

    /// <summary>Bind the color-only FBO with <paramref name="colorTex"/> attached; on failure rebinds <paramref name="prevFb"/>.</summary>
    bool AttachTarget(uint colorTex, uint prevFb)
    {
        if (_fbo == 0) _fbo = _gl.GenFramebuffer();
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        // Re-attach every frame: a resized target can reuse the same texture name for a new object.
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, colorTex, 0);
        if (_fboColor != colorTex)
        {
            _fboComplete = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) == GLEnum.FramebufferComplete;
            _fboColor = colorTex;
            if (!_fboComplete) Log.Warning("[Decal] Color-only decal framebuffer incomplete; projected decals skipped for this target");
        }
        if (!_fboComplete)
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, prevFb);
        return _fboComplete;
    }

    unsafe void EnsureCube()
    {
        if (_vao != 0) return;
        float[] verts = BuildCube();
        _vao = _gl.GenVertexArray();
        _vbo = _gl.GenBuffer();
        _gl.BindVertexArray(_vao);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        fixed (float* p = verts)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(verts.Length * sizeof(float)), p, BufferUsageARB.StaticDraw);
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), (void*)0);
        GlVertexArray.Unbind(_gl);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    /// <summary>Unit cube (-0.5..0.5), 36 vertices, counter-clockwise when seen from outside.</summary>
    internal static float[] BuildCube()
    {
        // (normal, u, v) with u × v = normal, so (−,−) (+,−) (+,+) winds CCW seen from the normal side.
        ReadOnlySpan<SN.Vector3> faces = stackalloc SN.Vector3[]
        {
            new(1, 0, 0),  new(0, 1, 0), new(0, 0, 1),
            new(-1, 0, 0), new(0, 0, 1), new(0, 1, 0),
            new(0, 1, 0),  new(0, 0, 1), new(1, 0, 0),
            new(0, -1, 0), new(1, 0, 0), new(0, 0, 1),
            new(0, 0, 1),  new(1, 0, 0), new(0, 1, 0),
            new(0, 0, -1), new(0, 1, 0), new(1, 0, 0),
        };
        ReadOnlySpan<float> su = stackalloc float[] { -1, 1, 1, -1, 1, -1 };
        ReadOnlySpan<float> sv = stackalloc float[] { -1, -1, 1, -1, 1, 1 };
        var verts = new float[36 * 3];
        int k = 0;
        for (int f = 0; f < 6; f++)
        {
            var n = faces[f * 3];
            var u = faces[f * 3 + 1];
            var v = faces[f * 3 + 2];
            for (int t = 0; t < 6; t++)
            {
                var p = (n + u * su[t] + v * sv[t]) * 0.5f;
                verts[k++] = p.X;
                verts[k++] = p.Y;
                verts[k++] = p.Z;
            }
        }
        return verts;
    }

    public void Dispose()
    {
        if (_fbo != 0) { _gl.DeleteFramebuffer(_fbo); _fbo = 0; }
        if (_vbo != 0) { _gl.DeleteBuffer(_vbo); _vbo = 0; }
        if (_vao != 0) { _gl.DeleteVertexArray(_vao); _vao = 0; }
        _fboColor = 0;
        _fboComplete = false;
        if (ReferenceEquals(s_active, this)) s_active = null;
    }
}
