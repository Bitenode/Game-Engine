#nullable enable
using System;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>FSR 1.0 constants (float form of FsrEasuCon / FsrRcasCon).</summary>
public readonly struct FsrConstants
{
    public readonly SN.Vector4 Con0, Con1, Con2, Con3;

    public FsrConstants(SN.Vector4 c0, SN.Vector4 c1, SN.Vector4 c2, SN.Vector4 c3)
    {
        Con0 = c0; Con1 = c1; Con2 = c2; Con3 = c3;
    }

    /// <summary>
    /// EASU constants for an input viewport of <paramref name="inW"/>×<paramref name="inH"/> inside a texture of
    /// <paramref name="texW"/>×<paramref name="texH"/>, upscaled to <paramref name="outW"/>×<paramref name="outH"/>.
    /// </summary>
    public static FsrConstants Easu(int inW, int inH, int texW, int texH, int outW, int outH)
    {
        float sx = inW / (float)Math.Max(1, outW), sy = inH / (float)Math.Max(1, outH);
        float rw = 1f / Math.Max(1, texW), rh = 1f / Math.Max(1, texH);
        return new FsrConstants(
            new SN.Vector4(sx, sy, 0.5f * sx - 0.5f, 0.5f * sy - 0.5f),
            new SN.Vector4(rw, rh, rw, -rh),
            new SN.Vector4(-rw, 2f * rh, rw, 2f * rh),
            new SN.Vector4(0f, 4f * rh, 0f, 0f));
    }

    /// <summary>
    /// RCAS sharpness from the 0..1 amount (<see cref="ProjectQualitySettings.FsrSharpness"/>): 1 = 0 stops (strongest),
    /// 0 = off. FSR's attenuation is exp2(-stops) with stops in 0..2.
    /// </summary>
    public static float RcasSharpness(float amount)
    {
        if (!(amount > 0f)) return 0f;
        float stops = (1f - Math.Clamp(amount, 0f, 1f)) * 2f;
        return MathF.Pow(2f, -stops);
    }
}

/// <summary>
/// FSR 1.0 upscale for render-scaled (and dynamic-resolution) frames: the post chain renders at scene size into
/// an LDR target, EASU upsamples to the output size, RCAS sharpens into the destination framebuffer.
/// </summary>
public sealed class FsrPass : IDisposable
{
    readonly GL _gl;
    readonly ColorTarget _input;
    readonly ColorTarget _easu;

    public FsrPass(GL gl)
    {
        _gl = gl;
        _input = new ColorTarget(gl);
        _easu = new ColorTarget(gl);
    }

    /// <summary>LDR target the post pass renders into at scene resolution.</summary>
    public uint InputFbo => _input.Handle;

    public bool EnsureTargets(int inW, int inH, int outW, int outH)
        => _input.EnsureRgba8(inW, inH, linear: true) && _easu.EnsureRgba8(outW, outH, linear: true);

    /// <summary>Shaders compiled (FSR falls back to the bilinear present otherwise).</summary>
    public static bool Available(ViewRenderResources res)
        => res.Optional(ShaderSources.Paths.FsrEasuFrag) != null && res.Optional(ShaderSources.Paths.FsrRcasFrag) != null;

    public unsafe void Run(ViewRenderResources res, uint targetFb, int inW, int inH, int outW, int outH, float sharpnessAmount)
    {
        var easu = res.Optional(ShaderSources.Paths.FsrEasuFrag);
        var rcas = res.Optional(ShaderSources.Paths.FsrRcasFrag);
        if (easu == null || rcas == null || res.FsQuad == null || _input.Texture == null || _easu.Texture == null) return;
        var g = _gl;
        g.Disable(EnableCap.DepthTest);
        g.Disable(EnableCap.Blend);
        g.Disable(EnableCap.CullFace);
        using var dbg = GlDebug.Group(g, "FSR 1.0");

        var c = FsrConstants.Easu(inW, inH, _input.Width, _input.Height, outW, outH);
        _easu.Bind();
        easu.Use();
        _input.Texture.Bind(TextureUnit.Texture0);
        easu.SetTexture("uInput", 0);
        easu.SetVector4("uCon0", c.Con0.X, c.Con0.Y, c.Con0.Z, c.Con0.W);
        easu.SetVector4("uCon1", c.Con1.X, c.Con1.Y, c.Con1.Z, c.Con1.W);
        easu.SetVector4("uCon2", c.Con2.X, c.Con2.Y, c.Con2.Z, c.Con2.W);
        easu.SetVector4("uCon3", c.Con3.X, c.Con3.Y, c.Con3.Z, c.Con3.W);
        easu.SetVector2("uInputSize", _input.Width, _input.Height);
        res.FsQuad.Draw();

        g.BindFramebuffer(FramebufferTarget.Framebuffer, targetFb);
        g.Viewport(0, 0, (uint)outW, (uint)outH);
        GPUFramebuffer.DrawColorTo(g, targetFb);
        rcas.Use();
        _easu.Texture.Bind(TextureUnit.Texture0);
        rcas.SetTexture("uInput", 0);
        rcas.SetFloat("uSharpness", FsrConstants.RcasSharpness(sharpnessAmount));
        rcas.SetVector2("uInputSize", outW, outH);
        res.FsQuad.Draw();
        g.Enable(EnableCap.CullFace);
    }

    public void Dispose()
    {
        _input.Dispose();
        _easu.Dispose();
    }
}
