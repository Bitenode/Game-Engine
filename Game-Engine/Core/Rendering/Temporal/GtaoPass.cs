#nullable enable
using System;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>CPU mirror of the GTAO slice integral in <c>GTAO.frag.glsl</c> (used by tests and quality mapping).</summary>
public static class GtaoMath
{
    /// <summary>
    /// Cosine-weighted visible arc of one slice. <paramref name="n"/> is the projected normal angle,
    /// <paramref name="h0"/> (negative side) and <paramref name="h1"/> the horizon angles from the view vector.
    /// </summary>
    public static float SliceVisibility(float n, float h0, float h1, float projNLen = 1f)
    {
        const float HalfPi = MathF.PI * 0.5f;
        h0 = n + Math.Clamp(h0 - n, -HalfPi, HalfPi);
        h1 = n + Math.Clamp(h1 - n, -HalfPi, HalfPi);
        float cosN = MathF.Cos(n), sinN = MathF.Sin(n);
        float a0 = (cosN + 2f * h0 * sinN - MathF.Cos(2f * h0 - n)) * 0.25f;
        float a1 = (cosN + 2f * h1 * sinN - MathF.Cos(2f * h1 - n)) * 0.25f;
        return projNLen * (a0 + a1);
    }

    /// <summary>Slice/step counts for a legacy SSAO sample budget (ES and Xbox get the cheaper end).</summary>
    public static (int Slices, int Steps) QualityFor(int ssaoSamples, bool lowEnd)
    {
        ssaoSamples = Math.Clamp(ssaoSamples, 4, 32);
        int slices = Math.Clamp(ssaoSamples / 8, 1, 4);
        int steps = Math.Clamp(ssaoSamples / 4, 3, 8);
        if (lowEnd)
        {
            slices = Math.Min(slices, 2);
            steps = Math.Min(steps, 4);
        }
        return (slices, steps);
    }

    /// <summary>Pixels per world unit at view depth 1 for a target of <paramref name="targetHeight"/> pixels.</summary>
    public static float ProjScale(in SN.Matrix4x4 proj, int targetHeight) => 0.5f * targetHeight * proj.M22;
}

/// <summary>
/// Half-resolution GTAO: horizon search (<c>GTAO.frag</c>), the existing depth-aware SSAO blur, then temporal
/// accumulation against a reprojected history. Output feeds the deferred SSAO slot with specular occlusion.
/// </summary>
public sealed class GtaoPass : IDisposable
{
    readonly GL _gl;
    readonly ColorTarget _raw;
    readonly ColorTarget _blur;
    readonly ColorTarget[] _history;
    int _current;
    int _frame;
    bool _historyValid;
    SN.Matrix4x4 _prevVp = SN.Matrix4x4.Identity;

    public GtaoPass(GL gl)
    {
        _gl = gl;
        _raw = new ColorTarget(gl);
        _blur = new ColorTarget(gl);
        _history = new[] { new ColorTarget(gl), new ColorTarget(gl) };
    }

    public void InvalidateHistory() => _historyValid = false;

    /// <summary>Returns the AO texture (r = visibility), or null when GTAO is unavailable (caller falls back to SSAO).</summary>
    public GPUTexture? Run(ViewRenderResources res, int W, int H, PostProcessSettings? post,
        in SN.Matrix4x4 view, in SN.Matrix4x4 proj)
    {
        var g = _gl;
        var gtao = res.Optional(ShaderSources.Paths.GtaoFrag);
        var gbuf = res.GBufferFbo;
        if (gtao == null || res.FsQuad == null || gbuf?.DepthTexture == null
            || gbuf.ColorTextures == null || gbuf.ColorTextures.Length < 2)
            return null;

        int w = Math.Max(1, W / 2), h = Math.Max(1, H / 2);
        if (_raw.Width != w || _raw.Height != h)
            InvalidateHistory();
        if (!_raw.EnsureRgba8(w, h) || !_blur.EnsureRgba8(w, h)) return null;

        float radius = post != null ? Math.Clamp(post.SSAORadius, 0.05f, 3f) : 0.5f;
        int samples = post != null ? post.SSAOSamples : 24;
        bool lowEnd = res.IsES;
#if XBOX_UWP
        lowEnd = true;
#endif
        var (slices, steps) = GtaoMath.QualityFor(samples, lowEnd);
        SN.Matrix4x4.Invert(proj, out var invProj);
        _frame++;

        g.Disable(EnableCap.DepthTest);
        g.Disable(EnableCap.CullFace);
        g.Disable(EnableCap.Blend);

        using (GlDebug.Group(g, "GTAO"))
        {
            _raw.Bind();
            gtao.Use();
            gbuf.DepthTexture.Bind(TextureUnit.Texture0);
            gtao.SetTexture("uDepth", 0);
            gbuf.ColorTextures[1].Bind(TextureUnit.Texture1);
            gtao.SetTexture("uNormalRough", 1);
            gtao.SetMatrix4("uGtaoInvProj", invProj);
            gtao.SetMatrix4("uGtaoView", view);
            gtao.SetFloat("uRadius", radius);
            gtao.SetFloat("uPower", 1.0f);
            gtao.SetFloat("uProjScale", GtaoMath.ProjScale(in proj, h));
            gtao.SetVector2("uTexel", 1f / w, 1f / h);
            gtao.SetInt("uSlices", slices);
            gtao.SetInt("uSteps", steps);
            gtao.SetInt("uNoiseFrame", _frame);
            res.FsQuad.Draw();
        }

        GPUTexture result = _raw.Texture!;
        if (res.SsaoBlur != null)
        {
            _blur.Bind();
            float depthSig = post != null ? Math.Clamp(post.SSAODepthSigma, 1f, 500f) : 80f;
            SceneRenderer.RenderSSAOBlur(g, res.SsaoBlur, res.FsQuad, _raw.Texture!, gbuf, w, h, depthSig);
            g.Disable(EnableCap.DepthTest);
            g.Disable(EnableCap.CullFace);
            result = _blur.Texture!;
        }

        var temporalSh = res.Optional(ShaderSources.Paths.GtaoTemporalFrag);
        if (temporalSh != null && _history[0].EnsureRgba8(w, h) && _history[1].EnsureRgba8(w, h))
        {
            var ts = res.TaaState;
            bool useTs = ts != null && ts.Active;
            SN.Matrix4x4 vpNoJitter = useTs ? ts!.ViewProjNoJitter : view * proj;
            SN.Matrix4x4 prevVp = useTs ? ts!.PrevViewProj : _prevVp;
            SN.Vector2 jitterUv = useTs ? ts!.JitterNdc * 0.5f : SN.Vector2.Zero;
            SN.Matrix4x4.Invert(vpNoJitter, out var invVp);

            int next = 1 - _current;
            _history[next].Bind();
            temporalSh.Use();
            result.Bind(TextureUnit.Texture0);
            temporalSh.SetTexture("uCurrAO", 0);
            _history[_current].Texture!.Bind(TextureUnit.Texture1);
            temporalSh.SetTexture("uHistoryAO", 1);
            gbuf.DepthTexture.Bind(TextureUnit.Texture2);
            temporalSh.SetTexture("uDepth", 2);
            bool hasVel = res.GBufferHasVelocity && gbuf.VelocityTexture != null;
            if (hasVel)
            {
                gbuf.VelocityTexture!.Bind(TextureUnit.Texture3);
                temporalSh.SetTexture("uVelocity", 3);
            }
            temporalSh.SetInt("uHasVelocity", hasVel ? 1 : 0);
            temporalSh.SetMatrix4("uInvViewProjNoJitter", invVp);
            temporalSh.SetMatrix4("uPrevViewProjNoJitter", prevVp);
            temporalSh.SetVector2("uJitterUV", jitterUv.X, jitterUv.Y);
            temporalSh.SetVector2("uTexel", 1f / w, 1f / h);
            temporalSh.SetFloat("uBlend", 0.12f);
            bool reset = !_historyValid || (useTs && ts!.HistoryReset);
            temporalSh.SetInt("uReset", reset ? 1 : 0);
            res.FsQuad.Draw();
            _current = next;
            _historyValid = true;
            _prevVp = vpNoJitter;
            result = _history[_current].Texture!;
        }

        g.Enable(EnableCap.CullFace);
        g.Enable(EnableCap.DepthTest);
        return result;
    }

    public void Dispose()
    {
        _raw.Dispose();
        _blur.Dispose();
        _history[0].Dispose();
        _history[1].Dispose();
    }
}
