#nullable enable
using System;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering.GPU;
using Game_Engine.Core;
using Silk.NET.OpenGL;
using SN = System.Numerics;
using AColor = Avalonia.Media.Color;

namespace Game_Engine.Core.Rendering;

/// <summary>Shared play/player world draw: CSM shadows, planet stack, deferred lighting, and post-processing.</summary>
public static class GameRenderPipeline
{
    /// <summary>Xbox sets this so the console stays on the forward path until deferred is measured.</summary>
    public static bool PreferForward { get; set; }

    /// <summary>
    /// Deferred rendering is enabled whenever <see cref="ProjectRenderingSettings.UseDeferredRendering"/> is true,
    /// <see cref="PreferForward"/> is false (desktop), and the deferred shaders are compiled — regardless of
    /// whether a <see cref="PostProcessVolume"/> is active.
    /// </summary>
    public static bool UseDeferred(ViewRenderResources? res = null)
        => !PreferForward
           && ProjectRenderingSettings.UseDeferredRendering
           && (res == null || (res.DeferredLight != null && res.GBuffer != null));

    /// <summary>Backward-compatible overload (PostProcessVolume no longer disables deferred rendering).</summary>
    public static bool UseDeferred(bool needsPostCapture)
        => !PreferForward && ProjectRenderingSettings.UseDeferredRendering;

    /// <summary>
    /// Extract near and far clip planes from a perspective projection matrix
    /// (supports <see cref="SN.Matrix4x4.CreatePerspectiveFieldOfView"/> and standard GL perspective).
    /// </summary>
    public static void ExtractNearFar(in SN.Matrix4x4 proj, out float near, out float far)
    {
        near = 0.1f;
        far = 1000f;
        if (MathF.Abs(proj.M34) < 1e-5f) return; // orthographic

        // System.Numerics.Matrix4x4.CreatePerspectiveFieldOfView:
        //   M33 = far / (near - far), M43 = (near * far) / (near - far)
        //   => near = M43 / M33, far = M43 / (M33 + 1)
        float m33 = proj.M33;
        float m43 = proj.M43;
        if (MathF.Abs(m33) > 1e-6f && MathF.Abs(m33 + 1f) > 1e-6f)
        {
            float n = m43 / m33;
            float f = m43 / (m33 + 1f);
            if (n > 0.0001f && f > n)
            {
                near = n;
                far = f;
                return;
            }
        }
    }

    public static float TaaHalton(int index, int b)
    {
        float f = 1f, r = 0f;
        int i = index;
        while (i > 0)
        {
            f /= b;
            r += f * (i % b);
            i /= b;
        }
        return r;
    }

    /// <summary>
    /// True when the project quality allows shadows and the main light casts them. When false the
    /// caller should pass no shadow map so receivers are fully lit.
    /// </summary>
    public static bool ShadowsActive(Light? mainLight)
        => ProjectQualitySettings.Current.ShouldRenderShadows(mainLight ?? Light.FindMainLight());

    /// <summary>Resize/rebuild the view's shadow maps to the main light's settings under the project cap.</summary>
    public static void ApplyShadowSettings(ViewRenderResources res, Light? mainLight)
    {
        var q = ProjectQualitySettings.Current;
        res.EnsureShadowConfig(
            q.EffectiveShadowResolution(mainLight?.ShadowResolution ?? 2048),
            q.EffectiveCascadeCount(mainLight?.CascadeCount ?? 4));
    }

    /// <summary>
    /// Render directional CSM (when available on desktop) or fall back to single <see cref="ShadowMapGPU"/>
    /// (for point lights or Xbox UWP). Resolution, cascade count and split lambda come from
    /// <paramref name="light"/> (default: <see cref="Light.FindMainLight"/>) clamped by
    /// <see cref="ProjectQualitySettings"/>; nothing is rendered when that light does not cast shadows.
    /// </summary>
    public static void RenderShadowMaps(
        GL g,
        ViewRenderResources res,
        uint restoreFb,
        int viewportW,
        int viewportH,
        in SN.Matrix4x4 view,
        in SN.Matrix4x4 proj,
        SN.Vector3 camPos,
        SN.Vector3 sunShineDir,
        bool lightIsPoint,
        out GPUFramebuffer? shadowFbo,
        out SN.Matrix4x4 shadowVP,
        out CascadedShadowMap? activeCsm,
        Light? light = null)
    {
        shadowFbo = null;
        shadowVP = SN.Matrix4x4.Identity;
        activeCsm = null;

        if (res.Depth == null || res.Cache == null) return;

        light ??= Light.FindMainLight();
        bool mainShadows = ProjectQualitySettings.Current.ShouldRenderShadows(light);
        if (mainShadows) ApplyShadowSettings(res, light);
        float splitLambda = ProjectQualitySettings.ClampSplitLambda(light?.CascadeSplitLambda ?? 0.75f);

        res.GpuTimers?.Begin(GpuPass.Shadow);
        try
        {
            if (mainShadows)
                RenderShadowMapsCore(g, res, restoreFb, viewportW, viewportH, in view, in proj, camPos,
                    sunShineDir, lightIsPoint, splitLambda, out shadowFbo, out shadowVP, out activeCsm);
            res.LocalShadows?.Render(res.Depth, res.Cache, in view, in proj, camPos, restoreFb, viewportW, viewportH);
        }
        finally
        {
            res.GpuTimers?.End();
        }
    }

    static void RenderShadowMapsCore(
        GL g,
        ViewRenderResources res,
        uint restoreFb,
        int viewportW,
        int viewportH,
        in SN.Matrix4x4 view,
        in SN.Matrix4x4 proj,
        SN.Vector3 camPos,
        SN.Vector3 sunShineDir,
        bool lightIsPoint,
        float splitLambda,
        out GPUFramebuffer? shadowFbo,
        out SN.Matrix4x4 shadowVP,
        out CascadedShadowMap? activeCsm)
    {
        shadowFbo = null;
        shadowVP = SN.Matrix4x4.Identity;
        activeCsm = null;
        if (res.Depth == null || res.Cache == null) return;

        if (!lightIsPoint && res.CascadedShadow != null)
        {
            ExtractNearFar(in proj, out float nearP, out float farP);
            int cascadeMask = res.CascadedShadow.NextStaggeredCascadeMask();
            res.CascadedShadow.Update(sunShineDir, in view, in proj, nearP, farP, splitLambda, cascadeMask);
            g.Enable(EnableCap.DepthTest);
            g.DepthFunc(DepthFunction.Less);
            SceneRenderer.RenderCascadedShadowPass(g, res.Depth, res.Cache, res.CascadedShadow, restoreFb, cascadeMask);
            g.Viewport(0, 0, (uint)viewportW, (uint)viewportH);
            activeCsm = res.CascadedShadow;
            shadowFbo = res.CascadedShadow.Cascades[0].FBO;
            shadowVP = res.CascadedShadow.LightVPs[0];
        }
        else if (res.Shadow != null)
        {
            SN.Matrix4x4.Invert(view, out var invV);
            var camFwd = new SN.Vector3(-invV.M31, -invV.M32, -invV.M33);
            // Cover near mid-field like a single CSM slice so point-light / no-CSM
            // fallbacks do not leave most of the frame unshadowed vs Editor.
            float focusDist = Math.Clamp(res.Shadow.Width >= 512 ? 40f : 18f, 12f, 48f);
            float radius = Math.Clamp(res.Shadow.Width >= 512 ? 95f : 55f, 40f, 110f);
            var sceneCenter = camPos + camFwd * focusDist;
            shadowVP = ShadowMapGPU.BuildDirectionalLightVP(sunShineDir, sceneCenter, radius, res.Shadow.Width);
            res.Shadow.LightVP = shadowVP;
            res.Shadow.Begin(g);
            g.Enable(EnableCap.DepthTest);
            g.DepthFunc(DepthFunction.Less);
            SceneRenderer.RenderShadowPass(g, res.Depth, res.Cache, shadowVP);
            res.Shadow.End(g, restoreFb);
            g.Viewport(0, 0, (uint)viewportW, (uint)viewportH);
            shadowFbo = res.Shadow.FBO;
        }
    }

    public static void UpdateLod(SN.Vector3 camPos)
    {
        FrameProfile.Enter(FrameProfile.Part.SceneLod);
        TerrainStreamer.SyncAll(camPos);
        foreach (var root in SceneService.Root) WalkTerrain(root, camPos);
        foreach (var root in SceneService.Root) WalkTree(root, camPos);
        foreach (var root in SceneService.Root) WalkMeshLod(root, camPos);
        FrameProfile.Enter(FrameProfile.Part.PlanetLod);
        foreach (var planet in PlanetTerrain.ActivePlanets)
            planet?.RefreshLodAroundCamera(camPos);
        FrameProfile.Enter(FrameProfile.Part.PlantStreaming);
        PlanetVegetationSystem.TickAllStreaming(camPos, Time.deltaTime);
        FrameProfile.Enter(FrameProfile.Part.Other);
    }

    static void WalkTerrain(GameObject go, SN.Vector3 cam)
    {
        if (!go.Enabled) return;
        foreach (var b in go.Behaviors)
            if (b is Terrain t && t.Enabled) { t.UpdateLOD(cam); break; }
        foreach (var c in go.Children) WalkTerrain(c, cam);
    }

    static void WalkTree(GameObject go, SN.Vector3 cam)
    {
        if (!go.Enabled) return;
        foreach (var b in go.Behaviors)
            if (b is TreeLOD tl && tl.Enabled) { tl.UpdateLOD(cam); break; }
        foreach (var c in go.Children) WalkTree(c, cam);
    }

    static void WalkMeshLod(GameObject go, SN.Vector3 cam)
    {
        if (!go.Enabled) return;
        foreach (var b in go.Behaviors)
            if (b is MeshLodGroup m && m.Enabled) m.UpdateLOD(cam);
        foreach (var c in go.Children) WalkMeshLod(c, cam);
    }

    public static void RenderPlanetSurface(
        GL g, ViewRenderResources res,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        SN.Vector3 camPos, SN.Vector3 lightDir, float diffuseK, float ambient,
        bool lightIsPoint, SN.Vector3 lightPosW, float lightRange,
        GPUFramebuffer? shadowFbo, SN.Matrix4x4 shadowVP, SN.Vector3 sunSD,
        SN.Vector3 lightColor, Light? light, SN.Vector3 fallbackSun,
        CascadedShadowMap? cascadedShadow = null,
        bool allowWholePlanetForestCanopies = false)
    {
        if (res.Cache == null || res.PlanetTerrain == null || res.Standard == null) return;

        FrameProfile.Enter(FrameProfile.Part.PlanetGround);
        foreach (var planet in PlanetTerrain.ActivePlanets)
        {
            if (planet?.Config == null) continue;
            var tp = planet.gameObject?.Transform?.Position;
            var pc = tp != null ? new SN.Vector3((float)tp.X, (float)tp.Y, (float)tp.Z) : SN.Vector3.Zero;
            var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
            SceneRenderer.RenderPlanetTerrain(g, res.PlanetTerrain, res.Cache, view, proj, planet, atmo,
                lightDir, diffuseK, camPos, pc, shadowFbo, shadowVP, cascadedShadow: cascadedShadow);
        }
        FrameProfile.Enter(FrameProfile.Part.PlanetPlants);
        SceneRenderer.RenderPlanetVegetationAfterTerrain(g, res.Standard, res.Cache, view, proj, camPos,
            lightDir, diffuseK, ambient, lightIsPoint, lightPosW, lightRange,
            shadowFbo, shadowVP, sunSD, isES: res.IsES, lightColor: lightColor, cascadedShadow: cascadedShadow,
            allowWholePlanetForestCanopies: allowWholePlanetForestCanopies);
    }

    static void RenderWorldEffects(
        GL g, ViewRenderResources res,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        SN.Vector3 camPos, SN.Vector3 lightDir, float diffuseK, float ambient,
        Light? light, Skybox? sky, SN.Vector3 fallbackSun)
    {
        if (res.Cache == null) return;

        FrameProfile.Enter(FrameProfile.Part.Water);
        if (res.Water != null)
        {
            var skyC = sky != null
                ? new SN.Vector3(sky.Top.R / 255f, sky.Top.G / 255f, sky.Top.B / 255f)
                : new SN.Vector3(0.5f, 0.6f, 0.8f);
            SceneRenderer.RenderWater(g, res.Water, res.Cache, view, proj, lightDir, ambient, diffuseK, camPos, skyC);
        }

        FrameProfile.Enter(FrameProfile.Part.Atmosphere);
        if (res.PlanetAtmosphere != null)
        {
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null) continue;
                var tp = planet.gameObject?.Transform?.Position;
                var pc = tp != null ? new SN.Vector3((float)tp.X, (float)tp.Y, (float)tp.Z) : SN.Vector3.Zero;
                var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
                SceneRenderer.RenderPlanetAtmosphere(g, res.PlanetAtmosphere, res.Cache, view, proj, planet, atmo, camPos, pc);
                if (res.PlanetRings != null)
                    SceneRenderer.RenderPlanetRings(g, res.PlanetRings, res.Cache, view, proj, planet, atmo, camPos, pc);
            }
        }

        FrameProfile.Enter(FrameProfile.Part.Clouds);
        if (res.PlanetCloud != null)
        {
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null) continue;
                var tp = planet.gameObject?.Transform?.Position;
                var pc = tp != null ? new SN.Vector3((float)tp.X, (float)tp.Y, (float)tp.Z) : SN.Vector3.Zero;
                var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
                SceneRenderer.RenderPlanetClouds(g, res.PlanetCloud, res.Cache, view, proj, planet, atmo, camPos, pc, Time.time);
            }
        }

        FrameProfile.Enter(FrameProfile.Part.PlanetWater);
        if (res.PlanetWater != null)
        {
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null) continue;
                var tp = planet.gameObject?.Transform?.Position;
                var pc = tp != null ? new SN.Vector3((float)tp.X, (float)tp.Y, (float)tp.Z) : SN.Vector3.Zero;
                var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
                SceneRenderer.RenderPlanetWater(g, res.PlanetWater, res.Cache, view, proj, planet, atmo,
                    lightDir, diffuseK, camPos, pc, planet.Config.SeaLevel);
            }
        }

        if (res.PlanetWaterfall != null)
        {
            var skyTint = new SN.Vector3(0.62f, 0.74f, 0.88f);
            SceneRenderer.RenderPlanetWaterfalls(g, res.PlanetWaterfall, res.Cache!, view, proj,
                camPos, lightDir, diffuseK, ambient, skyTint);
        }
    }

    public static GPUTexture? RenderDeferred(
        GL g, ViewRenderResources res, int W, int H,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        SN.Vector3 camPos, SN.Vector3 L, float diffuseK, float ambient,
        bool lightIsPoint, SN.Vector3 lightPosW, float lightRange,
        GPUFramebuffer? shadowFbo, SN.Matrix4x4 shadowVP, SN.Vector3 sunSD,
        SN.Vector3 lightColor, Light? light, Skybox? sky,
        AColor skyTop, AColor skyBot, SN.Vector3? sunDir, Texture2D? skyTex, float skyMix, float skyYaw,
        PostProcessVolume? postVolume, SN.Vector3 fallbackSun, SN.Vector3? planetSkyUp = null,
        CascadedShadowMap? cascadedShadow = null)
        => RenderDeferred(g, res, W, H, view, proj, camPos, L, diffuseK, ambient,
            lightIsPoint, lightPosW, lightRange, shadowFbo, shadowVP, sunSD,
            lightColor, light, sky, skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw,
            postVolume != null ? PostProcessSettings.FromVolume(postVolume) : null,
            fallbackSun, planetSkyUp, cascadedShadow);

    public static GPUTexture? RenderDeferred(
        GL g, ViewRenderResources res, int W, int H,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        SN.Vector3 camPos, SN.Vector3 L, float diffuseK, float ambient,
        bool lightIsPoint, SN.Vector3 lightPosW, float lightRange,
        GPUFramebuffer? shadowFbo, SN.Matrix4x4 shadowVP, SN.Vector3 sunSD,
        SN.Vector3 lightColor, Light? light, Skybox? sky,
        AColor skyTop, AColor skyBot, SN.Vector3? sunDir, Texture2D? skyTex, float skyMix, float skyYaw,
        PostProcessSettings? postSettings, SN.Vector3 fallbackSun, SN.Vector3? planetSkyUp = null,
        CascadedShadowMap? cascadedShadow = null)
    {
        if (res.GBuffer == null || res.Cache == null || res.FsQuad == null || res.DeferredLight == null || res.Sky == null)
            return null;

        FrameProfile.Enter(FrameProfile.Part.Scene);
        if (res.GBufferFbo == null) res.GBufferFbo = new GPUFramebuffer(g);
        if (res.GBufferW != W || res.GBufferH != H)
        {
            res.GBufferFbo.SetupGBuffer(W, H);
            res.GBufferW = W; res.GBufferH = H;
        }

        if (!res.GBufferFbo.GBufferComplete)
        {
#if XBOX_UWP
            if (!XboxRenderingRuntime.ForceDeferredRuntime)
                PreferForward = true;
#endif
            Log.Warning("[GameRenderPipeline] G-Buffer FBO incomplete; deferred pass skipped");
            return null;
        }

        res.GBufferFbo.Bind();
        g.ClearColor(0f, 0f, 0f, 0f);
        g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        SceneRenderer.RenderGBufferPass(g, res.GBuffer, res.Cache, view, proj, camPos, shadowFbo, shadowVP, sunSD, res.IsES);

        GPUTexture? ssaoResult = null;
        bool useSSAO = postSettings?.SSAOEnabled == true;
        if (useSSAO && res.Ssao != null && res.SsaoBlur != null)
        {
            int ssaoW = Math.Max(1, W / 2);
            int ssaoH = Math.Max(1, H / 2);
            if (res.SsaoFbo == null) res.SsaoFbo = new GPUFramebuffer(g);
            if (res.SsaoFbo.Width != ssaoW || res.SsaoFbo.Height != ssaoH)
                res.SsaoFbo.SetupColorDepth(ssaoW, ssaoH);
            if (res.SsaoBlurFbo == null) res.SsaoBlurFbo = new GPUFramebuffer(g);
            if (res.SsaoBlurFbo.Width != ssaoW || res.SsaoBlurFbo.Height != ssaoH)
                res.SsaoBlurFbo.SetupColorDepth(ssaoW, ssaoH);

            res.SsaoFbo.Bind();
            g.ClearColor(1f, 1f, 1f, 1f);
            g.Clear(ClearBufferMask.ColorBufferBit);
            float ssaoRadius = postSettings != null ? Math.Clamp(postSettings.SSAORadius, 0.05f, 3f) : 0.5f;
            float ssaoBias = postSettings != null ? Math.Clamp(postSettings.SSAOBias, 0.0001f, 0.2f) : 0.025f;
            int ssaoSamples = postSettings != null ? Math.Clamp(postSettings.SSAOSamples, 4, 32) : 24;
#if XBOX_UWP
            // Cap kernel size on console — high sample counts dominate deferred post cost.
            ssaoSamples = Math.Min(ssaoSamples, 16);
#endif
            float depthSig = postSettings != null ? Math.Clamp(postSettings.SSAODepthSigma, 1f, 500f) : 80f;
            SceneRenderer.RenderSSAO(g, res.Ssao, res.FsQuad, res.GBufferFbo, view, proj, W, H, ssaoRadius, ssaoBias, ssaoSamples);
            res.SsaoBlurFbo.Bind();
            g.ClearColor(1f, 1f, 1f, 1f);
            g.Clear(ClearBufferMask.ColorBufferBit);
            SceneRenderer.RenderSSAOBlur(g, res.SsaoBlur, res.FsQuad, res.SsaoFbo.ColorTexture!, res.GBufferFbo, ssaoW, ssaoH, depthSig);
            ssaoResult = res.SsaoBlurFbo.ColorTexture;
        }

        if (res.SceneFbo == null) res.SceneFbo = new GPUFramebuffer(g);
        if (res.SceneW != W || res.SceneH != H)
        {
            res.SceneFbo.SetupHdrColorDepth(W, H);
            res.SceneW = W; res.SceneH = H;
        }

        bool prevHdr = SceneRenderer.HdrOutputActive;
        SceneRenderer.HdrOutputActive = res.SceneFbo.IsHdr;
        try
        {
        res.SceneFbo.Bind();
        g.ClearColor(0.12f, 0.12f, 0.15f, 1f);
        g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        Sky.RenderGPU(g, res.Sky, res.FsQuad, res.Cache, view, proj, skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);

        g.BindVertexArray(res.FsQuad.VAO);
        float ssaoIntensity = postSettings != null ? postSettings.SSAOIntensity : 1f;
        // Probes are picked inside RenderDeferredLighting (best two, box-blended per pixel).
        SceneRenderer.RenderDeferredLighting(g, res.DeferredLight, res.FsQuad, res.GBufferFbo, ssaoResult, shadowFbo,
            view, proj, camPos, shadowVP, sunSD, ambient, 0.008f, ssaoIntensity, res.TiledLights, W, H,
            null, 0f, cascadedShadow);
        g.BindVertexArray(0);

        res.SceneFbo.Bind();
        if (res.DepthCopy != null && res.GBufferFbo.DepthTexture != null)
            SceneRenderer.RenderDepthTextureToFramebufferDepth(g, res.DepthCopy, res.FsQuad, res.GBufferFbo.DepthTexture);
        else
        {
            g.BindFramebuffer(FramebufferTarget.ReadFramebuffer, res.GBufferFbo.Handle);
            g.BindFramebuffer(FramebufferTarget.DrawFramebuffer, res.SceneFbo.Handle);
            const ClearBufferMask StencilBufferBit = (ClearBufferMask)0x400;
            g.BlitFramebuffer(0, 0, W, H, 0, 0, W, H,
                ClearBufferMask.DepthBufferBit | StencilBufferBit, BlitFramebufferFilter.Nearest);
            if (g.GetError() != GLEnum.NoError)
            {
                while (g.GetError() != GLEnum.NoError) { }
                g.BlitFramebuffer(0, 0, W, H, 0, 0, W, H,
                    ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);
            }
            res.SceneFbo.Bind();
        }

        var lightDir = SN.Vector3.Normalize(-L);
        if (res.Standard != null)
        {
            // Dedicated planet geometry must be in the scene color and depth before
            // glass blends against it. G-buffer wall depth already protects opaque meshes.
            SceneRenderer.RenderForwardOverlays(g, res.Standard, res.Cache, view, proj, camPos,
                lightDir, diffuseK, ambient, lightIsPoint, lightPosW, lightRange,
                shadowFbo, shadowVP, sunSD, terrainShader: res.Terrain, isES: res.IsES, lightColor: lightColor,
                cascadedShadow: cascadedShadow,
                drawWorldBeforeTransparency: PlanetTerrain.ActivePlanets.Count == 0 ? null : () =>
                    RenderPlanetSurface(g, res, view, proj, camPos, lightDir, diffuseK, ambient,
                        lightIsPoint, lightPosW, lightRange, shadowFbo, shadowVP, sunSD, lightColor,
                        light, fallbackSun, cascadedShadow));
        }

        RenderWorldEffects(g, res, view, proj, camPos, lightDir, diffuseK, ambient, light, sky, fallbackSun);
        }
        finally
        {
            SceneRenderer.HdrOutputActive = prevHdr;
        }

        return res.SceneFbo.ColorTexture;
    }

    public static void RenderForwardWorld(
        GL g, ViewRenderResources res,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        SN.Vector3 camPos, SN.Vector3 L, float diffuseK, float ambient,
        bool lightIsPoint, SN.Vector3 lightPosW, float lightRange,
        GPUFramebuffer? shadowFbo, SN.Matrix4x4 shadowVP, SN.Vector3 sunSD,
        SN.Vector3 lightColor, Light? light, Skybox? sky, SN.Vector3 fallbackSun,
        CascadedShadowMap? cascadedShadow = null)
    {
        if (res.Standard == null || res.Depth == null || res.Cache == null) return;
        var lightDir = SN.Vector3.Normalize(-L);
        FrameProfile.Enter(FrameProfile.Part.Scene);
        SceneRenderer.RenderGPU(g, res.Standard, res.Depth, res.Cache,
            view, proj, lightDir, diffuseK, ambient,
            lightIsPoint, lightPosW, lightRange,
            shadowFbo, shadowVP, camPos, sunSD,
            terrainShader: res.Terrain, isES: res.IsES, lightColor: lightColor,
            cascadedShadow: cascadedShadow,
            drawWorldBeforeTransparency: PlanetTerrain.ActivePlanets.Count == 0 ? null : () =>
                RenderPlanetSurface(g, res, view, proj, camPos, lightDir, diffuseK, ambient,
                    lightIsPoint, lightPosW, lightRange, shadowFbo, shadowVP, sunSD, lightColor,
                    light, fallbackSun, cascadedShadow));
        RenderWorldEffects(g, res, view, proj, camPos, lightDir, diffuseK, ambient, light, sky, fallbackSun);
    }

    /// <summary>
    /// Shared post-deferred screen-space effects (SSR -> Volumetric Fog -> TAA) used by both
    /// Editor <c>GameView</c> and standalone <c>PlayerFrameRenderer</c>.
    /// </summary>
    public static void RunPostDeferredEffects(
        GL g, ViewRenderResources res, int W, int H,
        in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos,
        SN.Vector3 sunSD, SN.Vector3 lightColor,
        GPUFramebuffer? shadowFbo, in SN.Matrix4x4 shadowVP,
        PostProcessSettings? postSettings,
        bool useTaa, in SN.Matrix4x4 invVpCurr, in SN.Matrix4x4 prevVp,
        ref bool taaResetHistory,
        ref GPUTexture? finalSceneTex)
    {
        if (res.FsQuad == null) return;
        finalSceneTex ??= res.SceneFbo?.ColorTexture;
        var depthTex = res.SceneFbo?.DepthTexture ?? res.GBufferFbo?.DepthTexture;

        // 1. SSR — screen-space reflections
        bool sceneIsHdr = res.SceneFbo?.IsHdr == true;
        if (postSettings?.SSREnabled == true && res.Ssr != null && res.SceneFbo?.ColorTexture != null && res.GBufferFbo != null)
        {
            if (res.SsrFbo == null) res.SsrFbo = new GPUFramebuffer(g);
            if (res.SsrFbo.Width != W || res.SsrFbo.Height != H)
            {
                if (sceneIsHdr) res.SsrFbo.SetupHdrColorDepth(W, H);
                else res.SsrFbo.SetupColorDepth(W, H);
            }

            res.SsrFbo.Bind();
            g.ClearColor(0f, 0f, 0f, 1f);
            g.Clear(ClearBufferMask.ColorBufferBit);

            g.BindVertexArray(res.FsQuad.VAO);
            SceneRenderer.RenderSSR(g, res.Ssr, res.FsQuad, res.SceneFbo.ColorTexture, res.GBufferFbo,
                view, proj, camPos, W, H,
                postSettings.SSRMaxRaySteps,
                postSettings.SSRRoughnessCutoff,
                postSettings.SSRMaxRayDistance);
            g.BindVertexArray(0);

            finalSceneTex = res.SsrFbo.ColorTexture;
        }

        // 2. Volumetric Fog — ray-marched fullscreen pass
        if (res.VolFog != null && postSettings?.VolumetricFogEnabled == true
            && finalSceneTex != null && depthTex != null)
        {
            if (res.VolFogFbo == null) res.VolFogFbo = new GPUFramebuffer(g);
            if (res.VolFogFbo.Width != W || res.VolFogFbo.Height != H)
            {
                if (sceneIsHdr) res.VolFogFbo.SetupHdrColorDepth(W, H);
                else res.VolFogFbo.SetupColorDepth(W, H);
            }

            res.VolFogFbo.Bind();
            g.ClearColor(0f, 0f, 0f, 1f);
            g.Clear(ClearBufferMask.ColorBufferBit);

            g.BindVertexArray(res.FsQuad.VAO);
            SceneRenderer.RenderVolumetricFog(g, res.VolFog, res.FsQuad,
                finalSceneTex, depthTex,
                view, proj, camPos,
                sunSD, lightColor,
                shadowFbo, shadowVP, postSettings,
                (float)Time.time);
            g.BindVertexArray(0);

            finalSceneTex = res.VolFogFbo.ColorTexture;
        }

        // 3. TAA — temporal resolve
        if (useTaa && res.TaaResolve != null && finalSceneTex != null && depthTex != null)
        {
            if (res.TaaHistoryFbo == null) res.TaaHistoryFbo = new GPUFramebuffer(g);
            if (res.TaaHistoryFbo.Width != W || res.TaaHistoryFbo.Height != H)
                res.TaaHistoryFbo.SetupColorDepth(W, H);
            if (res.TaaTempFbo == null) res.TaaTempFbo = new GPUFramebuffer(g);
            if (res.TaaTempFbo.Width != W || res.TaaTempFbo.Height != H)
                res.TaaTempFbo.SetupColorDepth(W, H);

            res.TaaTempFbo.Bind();
            g.Viewport(0, 0, (uint)W, (uint)H);
            g.Clear(ClearBufferMask.ColorBufferBit);
            g.BindVertexArray(res.FsQuad.VAO);
            SceneRenderer.RenderTemporalAA(g, res.TaaResolve, res.FsQuad, finalSceneTex,
                res.TaaHistoryFbo.ColorTexture, depthTex, invVpCurr, prevVp, W, H,
                postSettings?.TAAFrameBlend ?? 0.12f,
                postSettings?.TAASharpen ?? 0.35f,
                taaResetHistory);
            g.BindVertexArray(0);

            g.BindFramebuffer(FramebufferTarget.ReadFramebuffer, res.TaaTempFbo.Handle);
            g.BindFramebuffer(FramebufferTarget.DrawFramebuffer, res.TaaHistoryFbo.Handle);
            g.BlitFramebuffer(0, 0, W, H, 0, 0, W, H,
                ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Linear);

            finalSceneTex = res.TaaTempFbo.ColorTexture;
            taaResetHistory = false;
        }
        else if (!useTaa)
        {
            taaResetHistory = true;
        }
    }

    /// <summary>
    /// Shared Depth-of-Field + PostProcess (Depth/Height Fog, Bloom, Color Grading, Vignette, FXAA, Underwater)
    /// presentation pass into <paramref name="targetFb"/>. <paramref name="W"/>×<paramref name="H"/> is the scene
    /// render size; <paramref name="presentW"/>×<paramref name="presentH"/> (when set) is the output size, so a
    /// render-scaled scene is resampled to the viewport here.
    /// </summary>
    public static void RunPostProcessAndPresent(
        GL g, ViewRenderResources res, uint targetFb, int W, int H,
        in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos,
        GPUTexture? finalSceneTex, GPUTexture? sceneDepthTex,
        PostProcessSettings? postSettings, UnderwaterState? underwater, float time,
        bool hdrInput = false, int presentW = 0, int presentH = 0)
    {
        int outW = presentW > 0 ? presentW : W;
        int outH = presentH > 0 ? presentH : H;
        if (finalSceneTex == null || res.PostProcess == null || res.FsQuad == null)
            return;

        // Ensure FrameGlobals UBO carries accurate near/far and invView/invProj for Depth Fog & DoF
        ExtractNearFar(in proj, out float nearP, out float farP);
        GlobalUniforms.ForContext(g).UpdateFrame(in view, in proj, camPos, time, W, H, nearP, farP);

        // Optional 2-pass separable Depth of Field before final PostProcess
        if (postSettings?.DepthOfFieldEnabled == true && res.DepthOfField != null && sceneDepthTex != null)
        {
            if (res.DofTempFbo == null) res.DofTempFbo = new GPUFramebuffer(g);
            if (res.DofTempFbo.Width != W || res.DofTempFbo.Height != H)
            {
                if (hdrInput) res.DofTempFbo.SetupHdrColorDepth(W, H);
                else res.DofTempFbo.SetupColorDepth(W, H);
            }
            if (res.DofOutFbo == null) res.DofOutFbo = new GPUFramebuffer(g);
            if (res.DofOutFbo.Width != W || res.DofOutFbo.Height != H)
            {
                if (hdrInput) res.DofOutFbo.SetupHdrColorDepth(W, H);
                else res.DofOutFbo.SetupColorDepth(W, H);
            }

            g.BindVertexArray(res.FsQuad.VAO);
            finalSceneTex = SceneRenderer.RenderDepthOfField(g, res.DepthOfField, res.FsQuad,
                finalSceneTex, sceneDepthTex, res.DofTempFbo, res.DofOutFbo, W, H,
                postSettings, nearP, farP);
            g.BindVertexArray(0);
            hdrInput = res.DofOutFbo.IsHdr;
        }

        GPUTexture? bloomTex = null, exposureTex = null;
        int bloomLevels = 0;
        if (postSettings != null && res.Bloom != null && !SceneRenderer.IsDiagnosticDebugView)
        {
            if (postSettings.BloomEnabled && postSettings.BloomIntensity > 0f && res.BloomShader != null)
            {
                // LDR fallback scenes were already Reinhard-mapped in the forward shaders.
                float thr = hdrInput
                    ? postSettings.BloomThreshold
                    : postSettings.BloomThreshold / (MathF.Max(postSettings.BloomThreshold, 0f) + 1f);
                bloomTex = res.Bloom.RenderBloom(res.BloomShader, res.FsQuad, finalSceneTex, W, H,
                    thr, postSettings.BloomKnee, postSettings.BloomIterations, out bloomLevels);
            }
            if (postSettings.AutoExposureEnabled && hdrInput && res.ExposureShader != null)
            {
                exposureTex = res.Bloom.UpdateExposure(res.ExposureShader, res.FsQuad, finalSceneTex, W, H,
                    postSettings.AutoExposureMin, postSettings.AutoExposureMax, postSettings.AutoExposureKey,
                    postSettings.AutoExposureSpeedUp, postSettings.AutoExposureSpeedDown);
            }
            else
            {
                res.Bloom.ResetExposure();
            }
        }

        // Final PostProcess / Blit -> target framebuffer
        g.BindFramebuffer(FramebufferTarget.Framebuffer, targetFb);
        g.Viewport(0, 0, (uint)outW, (uint)outH);
        g.Disable(EnableCap.DepthTest);
        g.ClearColor(0.12f, 0.12f, 0.15f, 1f);
        g.Clear(ClearBufferMask.ColorBufferBit);
        g.BindVertexArray(res.FsQuad.VAO);
        SceneRenderer.ApplyPostProcessing(g, res.PostProcess, finalSceneTex, W, H,
            postSettings, underwater, time, sceneDepthTex, hdrInput: hdrInput,
            bloomTexture: bloomTex, bloomLevels: bloomLevels, exposureTexture: exposureTex);
        g.BindVertexArray(0);
        g.Enable(EnableCap.DepthTest);
    }
}
