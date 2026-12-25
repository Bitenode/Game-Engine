#nullable enable
using System;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering;

/// <summary>
///  Xbox capability dump. Every query is isolated so a failed probe never stops boot.
/// </summary>
public static class XboxGpuProbe
{
    const int GlMaxDrawBuffers = 0x8824;
    const int GlMaxColorAttachments = 0x8CDF;

    /// <summary>Log GL limits, float color-buffer extensions, dummy G-buffer/HDR completeness, panel size, and memory.</summary>
    public static void LogBoot(GL gl, int panelW, int panelH, string? memoryLine = null)
    {
        try
        {
            Safe("GL_VERSION", () => Log.Info("[XboxProbe] GL_VERSION " + (gl.GetStringS(StringName.Version) ?? "?")));
            Safe("GL_RENDERER", () => Log.Info("[XboxProbe] GL_RENDERER " + (gl.GetStringS(StringName.Renderer) ?? "?")));
            Safe("MAX_DRAW_BUFFERS", () => Log.Info("[XboxProbe] MAX_DRAW_BUFFERS " + GetInt(gl, GlMaxDrawBuffers)));
            Safe("MAX_COLOR_ATTACHMENTS", () => Log.Info("[XboxProbe] MAX_COLOR_ATTACHMENTS " + GetInt(gl, GlMaxColorAttachments)));
            Safe("MAX_TEXTURE_IMAGE_UNITS", () => Log.Info("[XboxProbe] MAX_TEXTURE_IMAGE_UNITS " + gl.GetInteger(GLEnum.MaxTextureImageUnits)));
            Safe("float-color", () => Log.Info("[XboxProbe] float color-buffer: " + FloatColorExtensions(gl)));
            Safe("gbuffer-fbo", () => ProbeGBuffer(gl));
            Safe("hdr-fbo", () => ProbeHdr(gl));
            Safe("panel", () => Log.Info("[XboxProbe] panel " + panelW + "x" + panelH));
            if (!string.IsNullOrEmpty(memoryLine))
                Log.Info("[XboxProbe] " + memoryLine);
        }
        catch (Exception ex)
        {
            try { Log.Warning("[XboxProbe] boot probe failed: " + ex.GetType().Name + ": " + ex.Message); }
            catch { /* logging must not take down boot */ }
        }
        finally
        {
            try { while (gl.GetError() != GLEnum.NoError) { } } catch { }
        }
    }

    /// <summary>Chosen G-buffer / scene RT formats after the first deferred allocate.</summary>
    public static void LogChosenTargets(ViewRenderResources res)
    {
        try
        {
            var gb = res.GBufferFbo;
            string rt0 = FormatOf(gb?.ColorTextures is { Length: > 0 } t0 ? t0[0] : null);
            string rt1 = FormatOf(gb?.ColorTextures is { Length: > 1 } t1 ? t1[1] : null);
            string rt2 = FormatOf(gb?.ColorTextures is { Length: > 2 } t2 ? t2[2] : null);
            string vel = gb?.VelocityTexture != null ? FormatOf(gb.VelocityTexture) : "none (TAA depth fallback)";
            string scene = res.SceneFbo == null ? "unallocated"
                : (res.SceneFbo.IsHdr ? "RGBA16F" : "RGBA8") + " " + res.SceneFbo.Width + "x" + res.SceneFbo.Height;
            Log.Info("[XboxProbe] G-buffer complete=" + (gb?.GBufferComplete == true)
                + " RT0=" + rt0 + " RT1=" + rt1 + " RT2=" + rt2 + " velocity=" + vel
                + " scene=" + scene);
        }
        catch (Exception ex)
        {
            try { Log.Warning("[XboxProbe] RT format log failed: " + ex.GetType().Name); }
            catch { }
        }
    }

    static void ProbeGBuffer(GL gl)
    {
        GPUFramebuffer? fbo = null;
        try
        {
            fbo = new GPUFramebuffer(gl);
            fbo.SetupGBuffer(64, 64, withVelocity: true);
            Log.Info("[XboxProbe] G-buffer 64x64 complete=" + fbo.GBufferComplete
                + " RT1=" + FormatOf(fbo.ColorTextures is { Length: > 1 } t ? t[1] : null)
                + " RT2=" + FormatOf(fbo.ColorTextures is { Length: > 2 } u ? u[2] : null)
                + " velocity=" + (fbo.VelocityTexture != null ? FormatOf(fbo.VelocityTexture) : "none"));
        }
        finally
        {
            fbo?.Dispose();
        }
    }

    static void ProbeHdr(GL gl)
    {
        GPUFramebuffer? fbo = null;
        try
        {
            fbo = new GPUFramebuffer(gl);
            fbo.SetupHdrColorDepth(64, 64);
            Log.Info("[XboxProbe] HDR scene 64x64 complete color=" + (fbo.IsHdr ? "RGBA16F" : "RGBA8"));
        }
        finally
        {
            fbo?.Dispose();
        }
    }

    static string FloatColorExtensions(GL gl)
    {
        bool colorFloat = HasExtension(gl, "GL_EXT_color_buffer_float");
        bool halfFloat = HasExtension(gl, "GL_EXT_color_buffer_half_float");
        bool floatBlend = HasExtension(gl, "GL_EXT_float_blend");
        return "EXT_color_buffer_float=" + colorFloat
            + " EXT_color_buffer_half_float=" + halfFloat
            + " EXT_float_blend=" + floatBlend;
    }

    static bool HasExtension(GL gl, string name)
    {
        try
        {
            int count = gl.GetInteger(GetPName.NumExtensions);
            for (int i = 0; i < count; i++)
            {
                if (string.Equals(gl.GetStringS(StringName.Extensions, (uint)i), name, StringComparison.Ordinal))
                    return true;
            }
        }
        catch { }
        try
        {
            string? all = gl.GetStringS(StringName.Extensions);
            if (!string.IsNullOrEmpty(all) && all.IndexOf(name, StringComparison.Ordinal) >= 0)
                return true;
        }
        catch { }
        return false;
    }

    static int GetInt(GL gl, int pname)
    {
        try { return gl.GetInteger((GetPName)pname); }
        catch { return -1; }
    }

    static string FormatOf(GPUTexture? tex)
        => tex == null ? "none" : tex.FormatLabel;

    static void Safe(string label, Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            try { Log.Warning("[XboxProbe] " + label + " failed: " + ex.GetType().Name + ": " + ex.Message); }
            catch { }
        }
    }
}
