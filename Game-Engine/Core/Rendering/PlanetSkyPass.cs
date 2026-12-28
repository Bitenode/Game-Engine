#nullable enable
using System;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Draws planet atmosphere and clouds into a half-resolution buffer, then composites them.
/// Ultra stays full resolution. Falls back to the caller when the scene depth cannot be blitted.
/// </summary>
public static class PlanetSkyPass
{
    public const string CompositeFrag = "PostProcess/SkyHalfComposite.frag.glsl";

    public static bool WantsHalfResolution()
        => ProjectQualitySettings.Current.Level != QualityLevel.Ultra;

    public static bool TryRenderAtmosphere(
        GL g, ViewRenderResources res, GPUFramebuffer? scene,
        in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos,
        Light? light, SN.Vector3 fallbackSun, float ambient)
    {
        if (!WantsHalfResolution() || scene?.DepthTexture == null || res.PlanetAtmosphere == null || res.Cache == null || res.FsQuad == null)
            return false;
        return RenderHalf(g, res, scene, in view, in proj, camPos, light, fallbackSun, ambient, clouds: false);
    }

    public static bool TryRenderClouds(
        GL g, ViewRenderResources res, GPUFramebuffer? scene,
        in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos,
        Light? light, SN.Vector3 fallbackSun, float ambient)
    {
        if (!WantsHalfResolution() || scene?.DepthTexture == null || res.PlanetCloud == null || res.Cache == null || res.FsQuad == null)
            return false;
        return RenderHalf(g, res, scene, in view, in proj, camPos, light, fallbackSun, ambient, clouds: true);
    }

    static bool RenderHalf(
        GL g, ViewRenderResources res, GPUFramebuffer scene,
        in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos,
        Light? light, SN.Vector3 fallbackSun, float ambient, bool clouds)
    {
        var composite = res.Shaders?.GetBuiltin(ShaderSources.Paths.FullscreenVert, CompositeFrag, throwOnInitialError: false);
        if (composite == null) return false;

        res.EffectTargets ??= new SceneEffectTargets(g);
        var half = res.EffectTargets.HalfResolutionTarget(scene.Width, scene.Height, scene.IsHdr);
        if (half.ColorTexture == null || half.DepthTexture == null) return false;

        while (g.GetError() != GLEnum.NoError) { }
        g.BindFramebuffer(FramebufferTarget.ReadFramebuffer, scene.Handle);
        g.BindFramebuffer(FramebufferTarget.DrawFramebuffer, half.Handle);
        g.BlitFramebuffer(0, 0, scene.Width, scene.Height, 0, 0, half.Width, half.Height,
            ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);
        if (g.GetError() != GLEnum.NoError)
        {
            while (g.GetError() != GLEnum.NoError) { }
            scene.Bind();
            return false;
        }

        half.Bind();
        g.Viewport(0, 0, (uint)half.Width, (uint)half.Height);
        g.ClearColor(0f, 0f, 0f, 0f);
        g.Clear(ClearBufferMask.ColorBufferBit);

        foreach (var planet in PlanetTerrain.ActivePlanets)
        {
            if (planet?.Config == null) continue;
            var tp = planet.gameObject?.Transform?.Position;
            var pc = tp != null ? new SN.Vector3((float)tp.X, (float)tp.Y, (float)tp.Z) : SN.Vector3.Zero;
            var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
            if (clouds)
                SceneRenderer.RenderPlanetClouds(g, res.PlanetCloud!, res.Cache!, view, proj, planet, atmo, camPos, pc, Time.time);
            else
                SceneRenderer.RenderPlanetAtmosphere(g, res.PlanetAtmosphere!, res.Cache!, view, proj, planet, atmo, camPos, pc);
        }

        scene.Bind();
        g.Viewport(0, 0, (uint)scene.Width, (uint)scene.Height);
        g.Disable(EnableCap.DepthTest);
        g.Disable(EnableCap.CullFace);
        g.Enable(EnableCap.Blend);
        g.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        composite.Use();
        half.ColorTexture.Bind(TextureUnit.Texture0);
        composite.SetTexture("uSkyHalf", 0);
        res.FsQuad!.Draw();
        g.Disable(EnableCap.Blend);
        g.Enable(EnableCap.CullFace);
        g.Enable(EnableCap.DepthTest);
        return true;
    }
}
