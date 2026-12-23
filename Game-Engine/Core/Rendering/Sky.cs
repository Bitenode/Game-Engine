#nullable enable
using System;
using Avalonia.Media;
using Silk.NET.OpenGL;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using SN = System.Numerics;

namespace Game_Engine.Core;

/// <summary>
/// GPU sky renderer using a fullscreen quad + sky shader.
/// Replaces the old CPU per-pixel ray-casting.
/// </summary>
public static class Sky
{
    /// <summary>
    /// Render the sky as a fullscreen pass using the GPU.
    /// Must be called within an active GL context.
    /// </summary>
    public static void RenderGPU(
        GL gl,
        ShaderProgram skyShader,
        FullscreenQuad quad,
        ResourceCache cache,
        in SN.Matrix4x4 view,
        in SN.Matrix4x4 proj,
        Color topCol,
        Color botCol,
        SN.Vector3? sunDirWorld = null,
        Texture2D? skyTex = null,
        float skyTexBlend = 0f,
        float skyYawDegrees = 0f,
        SN.Vector3? planetUp = null)
    {
        // Compute inverse VP for world-ray reconstruction
        var vp = view * proj;
        SN.Matrix4x4.Invert(vp, out var invVP);

        skyShader.Use();
        skyShader.SetMatrix4("uInvVP", invVP);
        skyShader.SetVector3("uTopColor", ProjectQualitySettings.ColorToShader(topCol.R, topCol.G, topCol.B));
        skyShader.SetVector3("uBotColor", ProjectQualitySettings.ColorToShader(botCol.R, botCol.G, botCol.B));

        bool useSun = sunDirWorld.HasValue && sunDirWorld.Value.LengthSquared() > 0.5f;
        skyShader.SetInt("uUseSun", useSun ? 1 : 0);
        if (useSun)
            skyShader.SetVector3("uSunDir", SN.Vector3.Normalize(sunDirWorld!.Value));

        float yawRad = skyYawDegrees * (MathF.PI / 180f);
        skyShader.SetFloat("uSkyYaw", yawRad);

        bool hasPlanetUp = planetUp.HasValue && planetUp.Value.LengthSquared() > 0.25f;
        skyShader.SetInt("uHasPlanetUp", hasPlanetUp ? 1 : 0);
        if (hasPlanetUp)
            skyShader.SetVector3("uPlanetUp", SN.Vector3.Normalize(planetUp!.Value));

        bool hasTex = skyTex != null && skyTexBlend > 0.0001f;
        skyShader.SetInt("uHasSkyTex", hasTex ? 1 : 0);
        skyShader.SetFloat("uSkyBlend", skyTexBlend);

        int mode = ResolveMode(gl, Skybox.Active, hasPlanetUp, out var hdri);
        skyShader.SetInt("uSkyMode", mode);
        skyShader.SetInt("uLinearOut", ProjectQualitySettings.LinearActive ? 1 : 0);
        skyShader.SetTexture("uHdriTex", 1);
        if (mode == 1)
        {
            hdri!.Bind(TextureUnit.Texture1);
            skyShader.SetFloat("uHdriScale", MathF.Pow(2f, Math.Clamp(Skybox.Active!.HdriExposure, -16f, 16f)));
        }
        else if (mode == 2)
        {
            var sb = Skybox.Active!;
            var sun = PhysicalSunDirection(sunDirWorld);
            skyShader.SetVector3("uPhysSunDir", sun);
            skyShader.SetFloat("uPhysSunIntensity", Math.Max(0f, sb.SunIntensity));
            float radius = 0.00465f * Math.Clamp(sb.SunSize, 0f, 20f);
            skyShader.SetFloat("uPhysSunCosRadius", radius > 0f ? MathF.Cos(radius) : 2f);
            skyShader.SetFloat("uPhysRayleigh", Math.Max(0f, sb.RayleighScale));
            skyShader.SetFloat("uPhysMie", Math.Max(0f, sb.MieScale));
            skyShader.SetFloat("uPhysMieG", Math.Clamp(sb.MieAnisotropy, 0f, 0.99f));
            skyShader.SetVector3("uPhysGround", ProjectQualitySettings.ColorToShader(sb.GroundColor.R, sb.GroundColor.G, sb.GroundColor.B));
        }

        if (hasTex)
        {
            var gpuTex = cache.GetColorTexture(skyTex!);
            gpuTex.Bind(TextureUnit.Texture0);
            // Equirectangular maps should repeat horizontally but clamp vertically.
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            skyShader.SetTexture("uSkyTex", 0);
        }

        // Draw fullscreen - no depth test, write at far depth
        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.CullFace);
        gl.DepthMask(false);

        quad.Draw();

        gl.DepthMask(true);
        gl.Enable(EnableCap.DepthTest);
    }

    /// <summary>
    /// Shader sky mode for <paramref name="sky"/>: 0 gradient, 1 HDRI (when the panorama loaded), 2 physical.
    /// Planets always use the gradient (their atmosphere is rendered separately).
    /// </summary>
    public static int ResolveMode(GL gl, Skybox? sky, bool onPlanet, out GPUTexture? hdri)
    {
        hdri = null;
        if (sky == null || onPlanet) return 0;
        if (sky.Mode == SkyMode.Physical) return 2;
        if (sky.Mode == SkyMode.Hdri)
        {
            hdri = GetHdri(gl, sky.HdriPath);
            return hdri != null ? 1 : 0;
        }
        return 0;
    }

    /// <summary>Direction toward the sun for the physical sky: the main directional light, else the skybox sun.</summary>
    public static SN.Vector3 PhysicalSunDirection(SN.Vector3? skySunDir)
    {
        var light = Light.FindMainLight();
        if (light is { Type: LightType.Directional })
        {
            var d = -light.GetWorldDirection();
            if (d.LengthSquared() > 1e-6f) return SN.Vector3.Normalize(d);
        }
        if (skySunDir is { } s && s.LengthSquared() > 1e-6f) return SN.Vector3.Normalize(s);
        return SN.Vector3.Normalize(new SN.Vector3(0.3f, 0.7f, 0.2f));
    }

    sealed class HdriEntry
    {
        public string? Key;
        public GPUTexture? Texture;
        public long FailedTick = long.MinValue;
        public int Version;
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GL, HdriEntry> s_hdri = new();

    /// <summary>Bumped whenever an HDRI finishes loading (sky probes re-capture).</summary>
    public static int HdriVersion(GL gl) => s_hdri.TryGetValue(gl, out var e) ? e.Version : 0;

    /// <summary>HDR panorama texture for <paramref name="path"/> on <paramref name="gl"/>, loaded on first use (retried every 5 s on failure).</summary>
    public static GPUTexture? GetHdri(GL gl, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var entry = s_hdri.GetOrCreateValue(gl);
        string key = (ProjectService.Current?.RootPath ?? "") + "|" + path;
        if (entry.Key == key && entry.Texture != null) return entry.Texture;
        if (entry.Key == key && Environment.TickCount64 - entry.FailedTick < 5000) return null;

        entry.Texture?.Dispose();
        entry.Texture = null;
        entry.Key = key;
        try
        {
            var img = RadianceHdr.LoadAsset(path);
            var tex = new GPUTexture(gl);
            tex.UploadHdrRgb(img.Rgb, img.Width, img.Height);
            entry.Texture = tex;
            entry.Version++;
            Log.Info($"[Sky] Loaded HDRI '{path}' ({img.Width}x{img.Height}, {tex.HdrFormat})");
        }
        catch (Exception ex)
        {
            entry.FailedTick = Environment.TickCount64;
            Log.Warning($"[Sky] HDRI load failed: {ex.Message}");
        }
        return entry.Texture;
    }
}
