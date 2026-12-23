#nullable enable
using System;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>
/// Hi-Z screen-space reflections (<see cref="SsrMode.HiZ"/>): min-depth pyramid built with fragment passes,
/// half-resolution Hi-Z trace with binary refinement, roughness-cone fetch from the reprojected previous frame,
/// temporal accumulation, then a full-resolution composite that replaces probe specular where SSR is confident.
/// </summary>
public sealed class SsrHiZPass : IDisposable
{
    /// <summary>Upper bound on pyramid levels; the trace only climbs this far.</summary>
    public const int MaxHiZLevels = 8;
    /// <summary>Previous-colour mip count used for the roughness cone.</summary>
    public const int MaxColorMips = 6;

    readonly GL _gl;
    readonly ColorTarget _hiz;
    readonly ColorTarget _trace;
    readonly ColorTarget[] _refl;
    readonly ColorTarget _prevColor;
    int _cur;
    int _frame;
    bool _historyValid;
    bool _prevValid;
    bool _unsupported;
    int _hizLevels;
    int _colorMips;
    SN.Matrix4x4 _prevVp = SN.Matrix4x4.Identity;

    public SsrHiZPass(GL gl)
    {
        _gl = gl;
        _hiz = new ColorTarget(gl);
        _trace = new ColorTarget(gl);
        _refl = new[] { new ColorTarget(gl), new ColorTarget(gl) };
        _prevColor = new ColorTarget(gl);
    }

    /// <summary>Number of pyramid levels for a <paramref name="w"/>×<paramref name="h"/> scene (GL floor-halving chain).</summary>
    public static int MipCount(int w, int h, int cap = MaxHiZLevels)
    {
        int m = Math.Max(1, Math.Max(w, h));
        int levels = 1;
        while (m > 1) { m >>= 1; levels++; }
        return Math.Clamp(levels, 1, Math.Max(1, cap));
    }

    /// <summary>Size of mip <paramref name="level"/> (each level floors the previous one, minimum 1).</summary>
    public static (int W, int H) MipSize(int w, int h, int level)
        => (Math.Max(1, w >> level), Math.Max(1, h >> level));

    public void InvalidateHistory()
    {
        _historyValid = false;
        _prevValid = false;
    }

    /// <summary>Renders SSR into <paramref name="output"/>. Returns false when unsupported (caller uses legacy SSR).</summary>
    public bool Run(ViewRenderResources res, int W, int H, GPUTexture litScene, bool hdr,
        in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos, PostProcessSettings post, GPUFramebuffer output)
    {
        if (_unsupported) return false;
        var g = _gl;
        var gbuf = res.GBufferFbo;
        var depth = gbuf?.DepthTexture;
        if (res.FsQuad == null || depth == null || gbuf!.ColorTextures == null || gbuf.ColorTextures.Length < 2)
            return false;
        var hizSh = res.Optional(ShaderSources.Paths.HiZFrag);
        var traceSh = res.Optional(ShaderSources.Paths.SSRHiZFrag);
        var reflSh = res.Optional(ShaderSources.Paths.SSRResolveFrag);
        var compSh = res.Optional(ShaderSources.Paths.SSRResolveFrag, ShaderVariantKey.Of(("SSR_COMPOSITE", null)));
        if (hizSh == null || traceSh == null || reflSh == null || compSh == null) return false;

        int levels = MipCount(W, H);
        if (!EnsureHiZ(W, H, levels)) return false;
        int hw = Math.Max(1, W / 2), hh = Math.Max(1, H / 2);
        if (!_trace.Ensure(hw, hh, InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.HalfFloat, 8, linear: false)
            || !_refl[0].EnsureRgba16f(hw, hh) || !_refl[1].EnsureRgba16f(hw, hh))
        {
            MarkUnsupported("RGBA16F render targets");
            return false;
        }

        _frame++;
        bool lowEnd = res.IsES;
#if XBOX_UWP
        lowEnd = true;
#endif
        int steps = Math.Clamp(post.SSRMaxRaySteps, 8, lowEnd ? 48 : 128);
        SN.Matrix4x4.Invert(proj, out var invProj);

        g.Disable(EnableCap.DepthTest);
        g.Disable(EnableCap.CullFace);
        g.Disable(EnableCap.Blend);
        using var dbg = GlDebug.Group(g, "SSR (Hi-Z)");

        BuildHiZ(res, hizSh, depth, invProj, W, H);

        if (!_prevValid)
        {
            CaptureInto(res, hizSh, litScene, W, H, hdr);
            _historyValid = false;
        }

        // Trace
        _trace.Bind();
        traceSh.Use();
        depth.Bind(TextureUnit.Texture0);
        traceSh.SetTexture("uDepth", 0);
        _hiz.Texture!.Bind(TextureUnit.Texture1);
        traceSh.SetTexture("uHiZ", 1);
        gbuf.ColorTextures[1].Bind(TextureUnit.Texture2);
        traceSh.SetTexture("uNormalRough", 2);
        traceSh.SetMatrix4("uSsrProj", proj);
        traceSh.SetMatrix4("uSsrInvProj", invProj);
        traceSh.SetMatrix4("uSsrView", view);
        traceSh.SetVector2("uHiZSize", W, H);
        traceSh.SetInt("uHiZLevels", _hizLevels);
        traceSh.SetInt("uMaxSteps", steps);
        traceSh.SetFloat("uMaxDistance", Math.Max(1f, post.SSRMaxRayDistance));
        traceSh.SetFloat("uRoughnessCutoff", Math.Clamp(post.SSRRoughnessCutoff, 0.05f, 1f));
        traceSh.SetFloat("uThickness", 0.3f);
        traceSh.SetInt("uNoiseFrame", _frame);
        res.FsQuad.Draw();

        // Reflection colour + temporal accumulation
        var ts = res.TaaState;
        bool useTs = ts != null && ts.Active;
        SN.Matrix4x4 vpNoJitter = useTs ? ts!.ViewProjNoJitter : view * proj;
        SN.Matrix4x4 prevVp = useTs ? ts!.PrevViewProj : _prevVp;
        SN.Vector2 jitterUv = useTs ? ts!.JitterNdc * 0.5f : SN.Vector2.Zero;
        SN.Matrix4x4.Invert(vpNoJitter, out var invVpNoJitter);
        bool prevColorReprojected = _prevValid;

        int next = 1 - _cur;
        _refl[next].Bind();
        reflSh.Use();
        _trace.Texture!.Bind(TextureUnit.Texture0);
        reflSh.SetTexture("uTrace", 0);
        _prevColor.Texture!.Bind(TextureUnit.Texture1);
        reflSh.SetTexture("uPrevColor", 1);
        _refl[_cur].Texture!.Bind(TextureUnit.Texture2);
        reflSh.SetTexture("uHistory", 2);
        depth.Bind(TextureUnit.Texture3);
        reflSh.SetTexture("uDepth", 3);
        gbuf.ColorTextures[1].Bind(TextureUnit.Texture4);
        reflSh.SetTexture("uNormalRough", 4);
        bool hasVel = res.GBufferHasVelocity && gbuf.VelocityTexture != null;
        if (hasVel)
        {
            gbuf.VelocityTexture!.Bind(TextureUnit.Texture5);
            reflSh.SetTexture("uVelocity", 5);
        }
        reflSh.SetInt("uHasVelocity", hasVel ? 1 : 0);
        reflSh.SetInt("uPrevColorValid", prevColorReprojected ? 1 : 0);
        bool reset = !_historyValid || (useTs && ts!.HistoryReset);
        reflSh.SetInt("uHistoryValid", reset ? 0 : 1);
        reflSh.SetFloat("uPrevMips", _colorMips);
        reflSh.SetMatrix4("uInvViewProjNoJitter", invVpNoJitter);
        reflSh.SetMatrix4("uPrevViewProjNoJitter", prevVp);
        reflSh.SetVector2("uJitterUV", jitterUv.X, jitterUv.Y);
        reflSh.SetVector2("uTexel", 1f / hw, 1f / hh);
        reflSh.SetFloat("uBlend", 0.2f);
        res.FsQuad.Draw();
        _cur = next;
        _historyValid = true;
        _prevVp = vpNoJitter;

        // Composite
        output.Bind();
        g.Viewport(0, 0, (uint)W, (uint)H);
        compSh.Use();
        litScene.Bind(TextureUnit.Texture0);
        compSh.SetTexture("uLitScene", 0);
        _refl[_cur].Texture!.Bind(TextureUnit.Texture1);
        compSh.SetTexture("uReflection", 1);
        gbuf.ColorTextures[1].Bind(TextureUnit.Texture2);
        compSh.SetTexture("uNormalRough", 2);
        gbuf.ColorTextures[0].Bind(TextureUnit.Texture3);
        compSh.SetTexture("uAlbedoMetal", 3);
        depth.Bind(TextureUnit.Texture4);
        compSh.SetTexture("uDepth", 4);
        var vp = view * proj;
        SN.Matrix4x4.Invert(vp, out var invVp);
        compSh.SetMatrix4("uInvViewProj", invVp);
        compSh.SetVector3("uSsrCamPos", camPos);
        compSh.SetInt("uAlbedoSrgb", ProjectQualitySettings.LinearActive ? 1 : 0);
        compSh.SetFloat("uIntensity", 1f);
        compSh.SetFloat("uRoughnessCutoff", Math.Clamp(post.SSRRoughnessCutoff, 0.05f, 1f));
        SceneRenderer.BindEnvMapToShader(g, compSh, camPos, 6, secondUnit: 7);
        res.FsQuad.Draw();

        g.Enable(EnableCap.CullFace);
        g.Enable(EnableCap.DepthTest);
        return true;
    }

    /// <summary>Stores this frame's final scene colour (after TAA) with mips for next frame's reflections.</summary>
    public void CaptureHistory(ViewRenderResources res, GPUTexture finalColor, int W, int H, bool hdr)
    {
        if (_unsupported || res.FsQuad == null) return;
        var hizSh = res.Optional(ShaderSources.Paths.HiZFrag);
        if (hizSh == null) return;
        _gl.Disable(EnableCap.DepthTest);
        _gl.Disable(EnableCap.Blend);
        _gl.Disable(EnableCap.CullFace);
        CaptureInto(res, hizSh, finalColor, W, H, hdr);
        _gl.Viewport(0, 0, (uint)W, (uint)H);
        _gl.Enable(EnableCap.CullFace);
        _gl.Enable(EnableCap.DepthTest);
    }

    void CaptureInto(ViewRenderResources res, ShaderProgram hizSh, GPUTexture src, int W, int H, bool hdr)
    {
        _colorMips = MipCount(W, H, MaxColorMips);
        bool ok = hdr
            ? _prevColor.EnsureRgba16f(W, H, linear: true, mips: _colorMips)
            : _prevColor.Ensure(W, H, InternalFormat.Rgba8, PixelFormat.Rgba, PixelType.UnsignedByte, 4, true, _colorMips);
        if (!ok) { _prevValid = false; return; }

        var tex = _prevColor.Texture!;
        SetLevels(tex, 0, _colorMips - 1);
        _prevColor.Bind(0);
        hizSh.Use();
        src.Bind(TextureUnit.Texture0);
        hizSh.SetTexture("uSrc", 0);
        hizSh.SetInt("uMode", 2);
        hizSh.SetVector2("uSrcSizeF", W, H);
        res.FsQuad!.Draw();
        for (int l = 1; l < _colorMips; l++)
        {
            SetLevels(tex, l - 1, l - 1);
            _prevColor.Bind(l);
            tex.Bind(TextureUnit.Texture0);
            var (sw, sh) = MipSize(W, H, l - 1);
            hizSh.SetVector2("uSrcSizeF", sw, sh);
            res.FsQuad.Draw();
        }
        SetLevels(tex, 0, _colorMips - 1);
        _prevValid = true;
    }

    bool EnsureHiZ(int w, int h, int levels)
    {
        if (_hiz.Texture != null && _hiz.Width == w && _hiz.Height == h && _hizLevels == levels && _hiz.Complete)
            return true;
        _hizLevels = levels;
        _historyValid = false;
        if (_hiz.Ensure(w, h, InternalFormat.R32f, PixelFormat.Red, PixelType.Float, 4, linear: false, levels))
            return true;
        if (_hiz.Ensure(w, h, InternalFormat.R16f, PixelFormat.Red, PixelType.HalfFloat, 2, linear: false, levels))
            return true;
        MarkUnsupported("R32F/R16F render targets");
        return false;
    }

    void BuildHiZ(ViewRenderResources res, ShaderProgram hizSh, GPUTexture depth, in SN.Matrix4x4 invProj, int W, int H)
    {
        var tex = _hiz.Texture!;
        SetLevels(tex, 0, _hizLevels - 1);
        _hiz.Bind(0);
        hizSh.Use();
        depth.Bind(TextureUnit.Texture0);
        hizSh.SetTexture("uSrc", 0);
        hizSh.SetInt("uMode", 0);
        hizSh.SetVector2("uSrcSizeF", W, H);
        hizSh.SetMatrix4("uHiZInvProj", invProj);
        res.FsQuad!.Draw();
        hizSh.SetInt("uMode", 1);
        for (int l = 1; l < _hizLevels; l++)
        {
            SetLevels(tex, l - 1, l - 1);
            _hiz.Bind(l);
            tex.Bind(TextureUnit.Texture0);
            var (sw, sh) = MipSize(W, H, l - 1);
            hizSh.SetVector2("uSrcSizeF", sw, sh);
            res.FsQuad.Draw();
        }
        SetLevels(tex, 0, _hizLevels - 1);
    }

    void SetLevels(GPUTexture tex, int baseLevel, int maxLevel)
    {
        _gl.BindTexture(TextureTarget.Texture2D, tex.Handle);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, baseLevel);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, maxLevel);
    }

    void MarkUnsupported(string what)
    {
        if (_unsupported) return;
        _unsupported = true;
        Log.Warning($"[SSR] Hi-Z SSR disabled: {what} not supported on this device; using legacy SSR.");
    }

    public void Dispose()
    {
        _hiz.Dispose();
        _trace.Dispose();
        _refl[0].Dispose();
        _refl[1].Dispose();
        _prevColor.Dispose();
    }
}
