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
    /// <summary>When true, play views skip the deferred G-buffer path. Xbox clears this after GBuffer + DeferredLight link.</summary>
    public static bool PreferForward { get; set; }

    /// <summary>
    /// Deferred rendering is enabled whenever <see cref="ProjectRenderingSettings.UseDeferredRendering"/> is true,
    /// <see cref="PreferForward"/> is false (desktop), and the deferred shaders are compiled — regardless of
    /// whether a <see cref="PostProcessVolume"/> is active.
    /// </summary>
    static ShaderProgram? LitTerrain(GL g, ViewRenderResources res)
        => res.Terrain == null ? null : ShadowSampling.SelectLit(g, res.Terrain, ShaderSources.Paths.TerrainVert, ShaderSources.Paths.TerrainFrag, res.TerrainVariant);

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

    /// <summary>
    /// Rebuild only the near/far depth mapping of a perspective projection matrix,
    /// preserving FOV, aspect ratio, and any TAA clip jitter in columns 0..1.
    /// </summary>
    public static SN.Matrix4x4 BuildSubRangeProjection(in SN.Matrix4x4 proj, float newNear, float newFar)
    {
        if (MathF.Abs(proj.M34) < 1e-5f) return proj; // orthographic
        float n = MathF.Max(0.01f, newNear);
        float f = MathF.Max(n + 1f, newFar);
        var p = proj;
        // Match System.Numerics.Matrix4x4.CreatePerspectiveFieldOfView.
        p.M33 = f / (n - f);
        p.M43 = (n * f) / (n - f);
        return p;
    }

    /// <summary>Outer visual envelope of a planet including terrain relief, atmosphere, and rings.</summary>
    public static float PlanetCelestialEnvelopeRadius(PlanetTerrain? planet)
    {
        if (planet?.Config == null) return 0f;
        float r = MathF.Max(1f, planet.Config.EffectiveWorldRadius);
        float outer = r + planet.Config.MaxSurfaceRelief() + 120f;
        var atmo = planet.Atmosphere;
        if (atmo != null && atmo.Enabled)
        {
            outer = MathF.Max(outer, r + planet.Config.SkyShellHeight(atmo.AtmosphereHeight));
            if (atmo.EnableRings && atmo.RingOpacity > 0.005f)
            {
                float innerMul = MathF.Max(1.02f, atmo.RingInnerRadiusMul);
                float outerMul = MathF.Max(innerMul + 0.08f, atmo.RingOuterRadiusMul);
                outer = MathF.Max(outer, r * outerMul);
            }
        }
        return outer;
    }

    /// <summary>
    /// True when a planet is far enough from the camera (outside its atmosphere/rings and on
    /// orbital LOD) that rendering it in the main 0.2 m near-plane depth buffer would quantize
    /// its ocean and seabed into the same 24-bit depth buckets and z-fight.
    /// </summary>
    public static bool IsDistantCelestialPlanet(PlanetTerrain? planet, SN.Vector3 camPos)
    {
        if (planet?.Config == null || planet.gameObject == null || !planet.IsActiveAndEnabled)
            return false;
        if (!planet.Config.CameraIsFarFromPlanet)
            return false;
        float r = MathF.Max(1f, planet.Config.EffectiveWorldRadius);
        float dist = (camPos - planet.GetWorldCenter()).Length();
        // Keep the planet framed by Scene View (2.75x radius) in the main depth pass so local
        // objects/buildings on it depth-test cleanly; planets farther out (other worlds in space)
        // use the high-precision celestial pass.
        return dist > r * 3.1f && dist - PlanetCelestialEnvelopeRadius(planet) >= 1000f;
    }

    [ThreadStatic] static List<(PlanetTerrain Planet, float DistSq, float Clearance, float FarExtent)>? s_celestialPlanets;

    /// <summary>
    /// Render distant solar-system planets right after the sky with a near plane matched to
    /// their clearance, then clear depth so all local geometry cleanly occludes them.
    /// </summary>
    public static bool RenderDistantCelestialPlanets(
        GL g, ViewRenderResources res,
        in SN.Matrix4x4 view, in SN.Matrix4x4 proj,
        SN.Vector3 camPos, SN.Vector3 lightDir, float diffuseK, float ambient,
        Light? light, SN.Vector3 fallbackSun, float cloudTime)
    {
        if (res.Cache == null || PlanetTerrain.ActivePlanets.Count == 0)
            return false;

        var list = s_celestialPlanets ??= new List<(PlanetTerrain, float, float, float)>(8);
        list.Clear();
        float minClearance = float.PositiveInfinity;
        float maxFarNeeded = 0f;
        foreach (var planet in PlanetTerrain.ActivePlanets)
        {
            if (!IsDistantCelestialPlanet(planet, camPos))
                continue;
            var pc = planet.GetWorldCenter();
            var d = pc - camPos;
            float distSq = d.LengthSquared();
            float dist = MathF.Sqrt(distSq);
            float env = PlanetCelestialEnvelopeRadius(planet);
            float clearance = dist - env;
            minClearance = MathF.Min(minClearance, clearance);
            maxFarNeeded = MathF.Max(maxFarNeeded, dist + env * 1.15f);
            list.Add((planet, distSq, clearance, dist + env));
        }

        if (list.Count == 0)
            return false;

        ExtractNearFar(in proj, out float nearP, out float farP);
        float farFar = MathF.Max(farP, maxFarNeeded);
        float farNearMin = MathF.Max(nearP, 100f);
        float farNear = Math.Clamp(minClearance * 0.4f, farNearMin, MathF.Max(farNearMin + 1f, farFar * 0.25f));
        var farProj = BuildSubRangeProjection(in proj, farNear, farFar);

        // Furthest planet first so closer celestial planets blend over farther ones.
        list.Sort((a, b) => b.DistSq.CompareTo(a.DistSq));

        using var dbg = GlDebug.Group(g, "Distant Celestial Planets");
        g.DepthMask(true);
        g.Clear(ClearBufferMask.DepthBufferBit);

        if (res.PlanetTerrain != null)
        {
            var planetLit = ShadowSampling.SelectLit(g, res.PlanetTerrain,
                ShaderSources.Paths.PlanetTerrainVert, ShaderSources.Paths.PlanetTerrainFrag);
            for (int i = 0; i < list.Count; i++)
            {
                var planet = list[i].Planet;
                var pc = planet.GetWorldCenter();
                var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
                SceneRenderer.RenderPlanetTerrain(g, planetLit, res.Cache, view, farProj, planet, atmo,
                    lightDir, diffuseK, camPos, pc, null, SN.Matrix4x4.Identity, cascadedShadow: null);
            }
        }

        for (int i = 0; i < list.Count; i++)
        {
            var planet = list[i].Planet;
            var pc = planet.GetWorldCenter();
            var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
            if (res.PlanetAtmosphere != null)
                SceneRenderer.RenderPlanetAtmosphere(g, res.PlanetAtmosphere, res.Cache, view, farProj, planet, atmo, camPos, pc);
            if (res.PlanetRings != null)
                SceneRenderer.RenderPlanetRings(g, res.PlanetRings, res.Cache, view, farProj, planet, atmo, camPos, pc);
            if (res.PlanetCloud != null)
                SceneRenderer.RenderPlanetClouds(g, res.PlanetCloud, res.Cache, view, farProj, planet, atmo, camPos, pc, cloudTime);
            if (res.PlanetWater != null && planet.Config != null)
                SceneRenderer.RenderPlanetWater(g, res.PlanetWater, res.Cache, view, farProj, planet, atmo,
                    lightDir, diffuseK, camPos, pc, planet.Config.SeaLevel);
        }

        g.DepthMask(true);
        g.Clear(ClearBufferMask.DepthBufferBit);
        GlobalUniforms.ForContext(g).UpdateFrame(in view, in proj, camPos, WindSystem.Time, nearPlane: nearP, farPlane: farP);
        return true;
    }

    static long s_lastGBufferIncompleteWarnMs;

    static void WarnGBufferIncomplete()
    {
        long now = Environment.TickCount64;
        if (s_lastGBufferIncompleteWarnMs != 0 && now - s_lastGBufferIncompleteWarnMs < 1000)
            return;
        s_lastGBufferIncompleteWarnMs = now;
        Log.Warning("[GameRenderPipeline] G-Buffer FBO incomplete; deferred pass skipped");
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
    /// Shared play-view TAA setup. Outputs the unjittered view-projection (store it as next frame's
    /// <paramref name="prevViewProjNoJitter"/>), its inverse and the previous one for the resolve, so a
    /// static camera reprojects onto the same history pixel. When <paramref name="useTaa"/> is set,
    /// <paramref name="proj"/> then receives this frame's Halton sub-pixel jitter.
    /// </summary>
    public static void PrepareTemporalAA(bool useTaa, ref int frameCounter, bool resetHistory,
        in SN.Matrix4x4 prevViewProjNoJitter, in SN.Matrix4x4 view, ref SN.Matrix4x4 proj, int W, int H,
        out SN.Matrix4x4 viewProjNoJitter, out SN.Matrix4x4 invVpCurr, out SN.Matrix4x4 prevVp,
        Temporal.TemporalState? temporal = null)
    {
        viewProjNoJitter = view * proj;
        SN.Matrix4x4.Invert(viewProjNoJitter, out invVpCurr);
        prevVp = resetHistory ? viewProjNoJitter : prevViewProjNoJitter;
        if (!useTaa)
        {
            temporal?.Record(false, frameCounter, SN.Vector2.Zero, in viewProjNoJitter, in prevVp, resetHistory, in view, in proj);
            return;
        }

        frameCounter++;
        var jitter = Temporal.TemporalMath.JitterNdc(frameCounter, W, H);
        var projNoJitter = proj;
        ApplyClipJitter(ref proj, jitter.X, jitter.Y);
        temporal?.Record(true, frameCounter, jitter, in viewProjNoJitter, in prevVp, resetHistory, in view, in projNoJitter);
    }

    /// <summary>Clears G-buffer RT3 to the "unknown motion" sentinel (sky and undrawn pixels reproject from depth).</summary>
    static unsafe void ClearVelocityToUnknown(GL g)
    {
        float* v = stackalloc float[4] { Temporal.TemporalMath.InvalidVelocity + 1f, 0f, 0f, 1f };
        g.ClearBuffer(BufferKind.Color, 3, v);
    }

    /// <summary>
    /// Whether TAA runs this frame. Legacy keeps the old rule (deferred, off planets); MotionVectors also allows
    /// the forward path and planets when the quality tier enables them.
    /// </summary>
    public static bool TemporalAAActive(PostProcessSettings? post, bool deferred, bool onPlanet)
    {
        if (post?.TAAEnabled != true) return false;
        var q = ProjectQualitySettings.Current;
        if (q.TemporalAA != TaaMode.MotionVectors) return deferred && !onPlanet;
        if (!deferred && !q.TaaForwardPath) return false;
        return !onPlanet || q.TaaOnPlanets;
    }

    /// <summary>
    /// Dynamic resolution scale for this frame (1 when off). Feeds the summed GPU pass timers of the last measured
    /// frame, or <paramref name="cpuFrameMs"/> when the context has no timer queries.
    /// </summary>
    public static float UpdateDynamicResolution(ViewRenderResources res, double cpuFrameMs, int panelW = 0, int panelH = 0)
    {
        var q = ProjectQualitySettings.Current;
        float ms = 0f;
        if (q.DynamicResolution)
        {
            var t = res.GpuTimers;
            if (t != null && t.IsWorking)
            {
                for (var p = (GpuPass)0; p < GpuPass.Count; p++) ms += (float)t.GetMs(p);
            }
            else
            {
                ms = (float)cpuFrameMs;
            }
        }
        float minScale = q.DynamicResolutionMinScale;
        float maxScale = q.DynamicResolutionMaxScale;
        float budgetMs = q.DynamicResolutionBudgetMs();
#if XBOX_UWP
        if (panelW > 0 && panelH > 0)
            XboxRenderingRuntime.ApplyDynamicResolutionPolicy(panelW, panelH, ref minScale, ref maxScale, ref budgetMs);
#endif
        return res.DynamicRes.Update(ms, budgetMs, minScale, maxScale, q.DynamicResolution);
    }

    /// <summary>
    /// Offsets NDC x/y by (<paramref name="jx"/>, <paramref name="jy"/>) for row-vector
    /// (<c>v * M</c>) projections: clip.xy += jitter * clip.w.
    /// </summary>
    public static void ApplyClipJitter(ref SN.Matrix4x4 proj, float jx, float jy)
    {
        proj.M11 += jx * proj.M14; proj.M21 += jx * proj.M24; proj.M31 += jx * proj.M34; proj.M41 += jx * proj.M44;
        proj.M12 += jy * proj.M14; proj.M22 += jy * proj.M24; proj.M32 += jy * proj.M34; proj.M42 += jy * proj.M44;
    }

    /// <summary>
    /// Play views: draws world particles (depth-tested against the scene) and weather precipitation into
    /// the framebuffer that owns <paramref name="finalSceneTex"/>, so they go through post (tone map, fog,
    /// bloom, sRGB encode) with the rest of the frame. Returns false when that framebuffer is unknown and
    /// the caller should draw particles after presenting instead.
    /// </summary>
    public static bool RenderParticlesIntoScene(GL g, ViewRenderResources res, GPUFramebuffer? sceneFbo,
        GPUTexture finalSceneTex, GPUTexture? sceneDepthTex, in SN.Matrix4x4 view, in SN.Matrix4x4 proj, int W, int H)
    {
        if (res.Particle == null || res.Cache == null) return true;

        static bool Owns(GPUFramebuffer? fbo, GPUTexture tex, int w, int h)
            => fbo?.ColorTexture != null && fbo.ColorTexture == tex && fbo.Width == w && fbo.Height == h;

        GPUFramebuffer? target =
            Owns(sceneFbo, finalSceneTex, W, H) ? sceneFbo
            : Owns(res.SsrFbo, finalSceneTex, W, H) ? res.SsrFbo
            : Owns(res.VolFogFbo, finalSceneTex, W, H) ? res.VolFogFbo
            : Owns(res.TaaTempFbo, finalSceneTex, W, H) ? res.TaaTempFbo
            : null;
        if (target == null) return false;

        using var dbg = GlDebug.Group(g, "Particles");
        target.Bind();
        // The scene FBO's own depth attachment already holds scene depth; sampling it while it is
        // attached would be a feedback loop (ANGLE rejects it), so use the hardware depth test there.
        bool ownDepth = target == sceneFbo || sceneDepthTex == null || target.DepthTexture == sceneDepthTex;
        SceneRenderer.ScanParticleFeatures(out bool anySoft, out bool anyHalfRes);

        // Soft particles and the half-resolution pass read scene depth as a texture: the separate depth
        // texture, or a blit copy of the target's own depth attachment.
        GPUTexture? depthTex = ownDepth ? null : sceneDepthTex;
        bool targetHoldsSceneDepth = target == sceneFbo || (sceneDepthTex != null && target.DepthTexture == sceneDepthTex);
        if (depthTex == null && targetHoldsSceneDepth && (anySoft || anyHalfRes))
        {
            res.EffectTargets ??= new SceneEffectTargets(g);
            res.EffectTargets.CopyFrom(target, color: false, depth: true, out _, out depthTex);
        }

        ShaderProgram? composite = anyHalfRes && depthTex != null && res.FsQuad != null
            ? res.Shaders?.GetBuiltin(ShaderSources.Paths.FullscreenVert, SceneEffectTargets.ParticleCompositeFrag, throwOnInitialError: false)
            : null;

        if (ownDepth) g.Enable(EnableCap.DepthTest);
        SceneRenderer.RenderParticles(g, res.Particle, res.Cache, in view, in proj, W, H,
            overlayPass: false, skipWeather: true, sceneDepth: ownDepth ? null : sceneDepthTex,
            softDepth: ownDepth ? depthTex : null,
            resolution: composite != null ? ParticleResolutionFilter.FullResolution : ParticleResolutionFilter.All);
        if (composite != null)
            RenderHalfResolutionParticles(g, res, target, composite, depthTex!, in view, in proj, W, H);
        SceneRenderer.RenderParticles(g, res.Particle, res.Cache, in view, in proj, W, H,
            overlayPass: true, weatherOnly: true);
        return true;
    }

    /// <summary>
    /// Draws <see cref="ParticleEmitter.HalfResolution"/> emitters into a half-size buffer (depth-tested in the
    /// shader against full-resolution <paramref name="sceneDepth"/>) and composites it onto
    /// <paramref name="target"/> with a bilinear upsample.
    /// </summary>
    static void RenderHalfResolutionParticles(GL g, ViewRenderResources res, GPUFramebuffer target, ShaderProgram composite,
        GPUTexture sceneDepth, in SN.Matrix4x4 view, in SN.Matrix4x4 proj, int W, int H)
    {
        using var dbg = GlDebug.Group(g, "Half-Res Particles");
        res.EffectTargets ??= new SceneEffectTargets(g);
        var half = res.EffectTargets.HalfResolutionTarget(W, H, target.IsHdr);
        if (half.ColorTexture == null) return;
        half.Bind();
        g.ClearColor(0f, 0f, 0f, 1f);
        g.Clear(ClearBufferMask.ColorBufferBit);
        SceneRenderer.RenderParticles(g, res.Particle!, res.Cache!, in view, in proj, half.Width, half.Height,
            overlayPass: false, skipWeather: true, sceneDepth: sceneDepth,
            resolution: ParticleResolutionFilter.HalfResolution, accumulate: true);

        target.Bind();
        g.Disable(EnableCap.DepthTest);
        g.Disable(EnableCap.CullFace);
        g.Enable(EnableCap.Blend);
        // scene = particles.rgb + scene * transmittance; the scene alpha is left untouched.
        g.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.SrcAlpha, BlendingFactor.Zero, BlendingFactor.One);
        composite.Use();
        half.ColorTexture.Bind(TextureUnit.Texture0);
        composite.SetTexture("uParticles", 0);
        res.FsQuad!.Draw();
        g.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        g.Disable(EnableCap.Blend);
        g.Enable(EnableCap.CullFace);
        g.Enable(EnableCap.DepthTest);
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
        if (res.CascadedShadow != null)
            res.CascadedShadow.MaxShadowDistance = q.EffectiveShadowDistance(ProjectQualitySettings.ActivePlatform);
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
        using var dbg = GlDebug.Group(g, "Shadows");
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
            var csm = res.CascadedShadow;
            bool moved = ShadowCasterMotion.AnyMoved() || (res.LocalShadows?.PrepareCasterScan() ?? false);
            if (csm.CanReuse(sunShineDir, camPos, in view, ShadowCasterMotion.Version, moved, maxAgeFrames: 30))
            {
                csm.NoteReused();
            }
            else
            {
                ExtractNearFar(in proj, out float nearP, out float farP);
                int cascadeMask = csm.NextStaggeredCascadeMask();
                csm.Update(sunShineDir, in view, in proj, nearP, farP, splitLambda, cascadeMask);
                g.Enable(EnableCap.DepthTest);
                g.DepthFunc(DepthFunction.Less);
                SceneRenderer.RenderCascadedShadowPass(g, res.Depth, res.Cache, csm, restoreFb, cascadeMask);
                g.Viewport(0, 0, (uint)viewportW, (uint)viewportH);
                csm.NoteRendered(sunShineDir, camPos, in view, ShadowCasterMotion.Version);
            }
            activeCsm = csm;
            shadowFbo = csm.Cascades[0].FBO;
            shadowVP = csm.LightVPs[0];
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
        foreach (var b in go.Behaviors.Each())
            if (b is Terrain t && t.Enabled) { t.UpdateLOD(cam); break; }
        foreach (var c in go.Children.Each()) WalkTerrain(c, cam);
    }

    static void WalkTree(GameObject go, SN.Vector3 cam)
    {
        if (!go.Enabled) return;
        foreach (var b in go.Behaviors.Each())
            if (b is TreeLOD tl && tl.Enabled) { tl.UpdateLOD(cam); break; }
        foreach (var c in go.Children.Each()) WalkTree(c, cam);
    }

    static void WalkMeshLod(GameObject go, SN.Vector3 cam)
    {
        if (!go.Enabled) return;
        foreach (var b in go.Behaviors.Each())
            if (b is MeshLodGroup m && m.Enabled) m.UpdateLOD(cam);
        foreach (var c in go.Children.Each()) WalkMeshLod(c, cam);
    }

    public static void RenderPlanetSurface(
        GL g, ViewRenderResources res,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        SN.Vector3 camPos, SN.Vector3 lightDir, float diffuseK, float ambient,
        bool lightIsPoint, SN.Vector3 lightPosW, float lightRange,
        GPUFramebuffer? shadowFbo, SN.Matrix4x4 shadowVP, SN.Vector3 sunSD,
        SN.Vector3 lightColor, Light? light, SN.Vector3 fallbackSun,
        CascadedShadowMap? cascadedShadow = null,
        bool allowWholePlanetForestCanopies = false,
        bool planetGBufferAvailable = false)
    {
        if (res.Cache == null || res.PlanetTerrain == null || res.Standard == null) return;

        FrameProfile.Enter(FrameProfile.Part.PlanetGround);
        if (!planetGBufferAvailable) res.GpuTimers?.Begin(GpuPass.PlanetGround);
        foreach (var planet in PlanetTerrain.ActivePlanets)
        {
            if (planet?.Config == null) continue;
            if (IsDistantCelestialPlanet(planet, camPos)) continue;
            // Drawn into the G-buffer by RenderPlanetTerrainGBuffer; vegetation below stays forward.
            if (TerrainRenderPaths.PlanetDrawsDeferred(planet.RenderPath, planetGBufferAvailable)) continue;
            var pc = planet.GetWorldCenter();
            var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
            var planetLit = ShadowSampling.SelectLit(g, res.PlanetTerrain, ShaderSources.Paths.PlanetTerrainVert, ShaderSources.Paths.PlanetTerrainFrag);
            SceneRenderer.RenderPlanetTerrain(g, planetLit, res.Cache, view, proj, planet, atmo,
                lightDir, diffuseK, camPos, pc, shadowFbo, shadowVP, cascadedShadow: cascadedShadow);
        }
        FrameProfile.Enter(FrameProfile.Part.PlanetPlants);
        res.GpuTimers?.Begin(GpuPass.PlanetTrees);
        SceneRenderer.RenderPlanetVegetationAfterTerrain(g, res.Standard, res.Cache, view, proj, camPos,
            lightDir, diffuseK, ambient, lightIsPoint, lightPosW, lightRange,
            shadowFbo, shadowVP, sunSD, isES: res.IsES, lightColor: lightColor, cascadedShadow: cascadedShadow,
            allowWholePlanetForestCanopies: allowWholePlanetForestCanopies, timers: res.GpuTimers);
        res.GpuTimers?.Begin(GpuPass.Overlays);
    }

    /// <summary>
    /// Draws planets that resolve to <see cref="TerrainRenderPath.Deferred"/> into the bound G-buffer. Returns
    /// whether the planet G-buffer shader was available; pass it to <see cref="RenderPlanetSurface"/> so those
    /// planets are not drawn again forward.
    /// </summary>
    static bool RenderPlanetTerrainGBuffer(
        GL g, ViewRenderResources res,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        SN.Vector3 camPos, SN.Vector3 lightDir, float diffuseK, float ambient,
        GPUFramebuffer? shadowFbo, SN.Matrix4x4 shadowVP,
        Light? light, SN.Vector3 fallbackSun, CascadedShadowMap? cascadedShadow)
    {
        if (res.Cache == null || res.PlanetTerrain == null) return false;
        bool any = false;
        foreach (var planet in PlanetTerrain.ActivePlanets)
        {
            if (planet?.Config != null && !IsDistantCelestialPlanet(planet, camPos)
                && TerrainRenderPaths.PlanetDrawsDeferred(planet.RenderPath, deferredAvailable: true))
            {
                any = true;
                break;
            }
        }
        if (!any) return false;
        var shader = res.RequestPlanetTerrainGBuffer();
        if (shader == null) return false;

        res.GpuTimers?.Begin(GpuPass.PlanetGround);
        using var dbg = GlDebug.Group(g, "Planet Terrain G-Buffer");
        FrameProfile.Enter(FrameProfile.Part.PlanetGround);
        foreach (var planet in PlanetTerrain.ActivePlanets)
        {
            if (planet?.Config == null || IsDistantCelestialPlanet(planet, camPos)
                || !TerrainRenderPaths.PlanetDrawsDeferred(planet.RenderPath, deferredAvailable: true)) continue;
            var pc = planet.GetWorldCenter();
            var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
            SceneRenderer.RenderPlanetTerrain(g, shader, res.Cache, view, proj, planet, atmo,
                lightDir, diffuseK, camPos, pc, shadowFbo, shadowVP, cascadedShadow: cascadedShadow);
        }
        FrameProfile.Enter(FrameProfile.Part.Scene);
        return true;
    }

    /// <summary>
    /// Opaque scene texture for physically based water (Unity's opaque texture): blits the color and depth of
    /// <paramref name="sceneTarget"/> when a water that refracts or traces reflections is on screen. Nothing is
    /// copied when drawing straight to the presentation framebuffer (water keeps its alpha-blended look).
    /// </summary>
    static void CopyOpaqueSceneForWater(GL g, ViewRenderResources res, GPUFramebuffer? sceneTarget, in SN.Matrix4x4 viewProj,
        out GPUTexture? opaqueColor, out GPUTexture? opaqueDepth)
    {
        opaqueColor = null;
        opaqueDepth = null;
        if (sceneTarget?.ColorTexture == null || !SceneRenderer.AnyVisibleWaterNeedsSceneCopy(in viewProj))
            return;
        if (g.GetInteger(GetPName.DrawFramebufferBinding) != (int)sceneTarget.Handle)
            return;
        res.EffectTargets ??= new SceneEffectTargets(g);
        res.EffectTargets.CopyFrom(sceneTarget, color: true, depth: true, out opaqueColor, out opaqueDepth);
    }

    static void RenderWorldEffects(
        GL g, ViewRenderResources res,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        SN.Vector3 camPos, SN.Vector3 lightDir, float diffuseK, float ambient,
        Light? light, Skybox? sky, SN.Vector3 fallbackSun,
        GPUFramebuffer? sceneTarget = null, SN.Vector3? lightColor = null)
    {
        if (res.Cache == null) return;

        FrameProfile.Enter(FrameProfile.Part.Water);
        if (res.Water != null)
        {
            var skyC = sky != null
                ? new SN.Vector3(sky.Top.R / 255f, sky.Top.G / 255f, sky.Top.B / 255f)
                : new SN.Vector3(0.5f, 0.6f, 0.8f);
            CopyOpaqueSceneForWater(g, res, sceneTarget, view * proj, out var opaqueColor, out var opaqueDepth);
            SceneRenderer.RenderWater(g, res.Water, res.Cache, view, proj, lightDir, ambient, diffuseK, camPos, skyC,
                opaqueColor, opaqueDepth, lightColor);
        }

        FrameProfile.Enter(FrameProfile.Part.Atmosphere);
        if (PlanetTerrain.ActivePlanets.Count > 0) res.GpuTimers?.Begin(GpuPass.Atmosphere);
        bool halfAtmo = PlanetSkyPass.TryRenderAtmosphere(g, res, sceneTarget, in view, in proj, camPos, light, fallbackSun, ambient);
        if (!halfAtmo && res.PlanetAtmosphere != null)
        {
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null || IsDistantCelestialPlanet(planet, camPos)) continue;
                var pc = planet.GetWorldCenter();
                var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
                SceneRenderer.RenderPlanetAtmosphere(g, res.PlanetAtmosphere, res.Cache, view, proj, planet, atmo, camPos, pc);
            }
        }
        if (res.PlanetRings != null)
        {
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null || IsDistantCelestialPlanet(planet, camPos)) continue;
                var pc = planet.GetWorldCenter();
                var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
                SceneRenderer.RenderPlanetRings(g, res.PlanetRings, res.Cache, view, proj, planet, atmo, camPos, pc);
            }
        }

        FrameProfile.Enter(FrameProfile.Part.Clouds);
        bool halfClouds = PlanetSkyPass.TryRenderClouds(g, res, sceneTarget, in view, in proj, camPos, light, fallbackSun, ambient);
        if (!halfClouds && res.PlanetCloud != null)
        {
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null || IsDistantCelestialPlanet(planet, camPos)) continue;
                var pc = planet.GetWorldCenter();
                var atmo = SceneRenderer.ResolvePlanetAtmosphere(planet, light, fallbackSun, ambient);
                SceneRenderer.RenderPlanetClouds(g, res.PlanetCloud, res.Cache, view, proj, planet, atmo, camPos, pc, Time.time);
            }
        }

        FrameProfile.Enter(FrameProfile.Part.PlanetWater);
        if (PlanetTerrain.ActivePlanets.Count > 0) res.GpuTimers?.Begin(GpuPass.PlanetWater);
        if (res.PlanetWater != null)
        {
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null || IsDistantCelestialPlanet(planet, camPos)) continue;
                var pc = planet.GetWorldCenter();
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

        using var dbg = GlDebug.Group(g, "Deferred Scene");
        FrameProfile.Enter(FrameProfile.Part.Scene);
        var temporal = res.TaaState;
        var mvShader = temporal?.WantsMotionVectors == true ? res.RequestGBufferMotion() : null;
        bool motionVectors = mvShader != null;
        var gbufferShader = mvShader ?? res.GBuffer;
        if (res.GBufferFbo == null) res.GBufferFbo = new GPUFramebuffer(g);
        if (res.GBufferW != W || res.GBufferH != H || res.GBufferHasVelocity != motionVectors
            || !res.GBufferFbo.GBufferComplete)
        {
            res.GBufferFbo.SetupGBuffer(W, H, withVelocity: motionVectors);
            // 4-target MRT can fail on some GLES drivers after a velocity realloc. Keep deferred with
            // depth-reprojected TAA rather than dropping the whole G-buffer.
            if (!res.GBufferFbo.GBufferComplete && motionVectors)
                res.GBufferFbo.SetupGBuffer(W, H, withVelocity: false);
            if (res.GBufferFbo.GBufferComplete)
            {
                bool resized = res.GBufferW != W || res.GBufferH != H;
                res.GBufferW = W; res.GBufferH = H;
                res.GBufferHasVelocity = motionVectors;
                if (resized)
                    InvalidateTemporalHistories(res);
            }
        }
        var frameGlobals = GlobalUniforms.ForContext(g);
        if (temporal != null) temporal.ApplyToGlobals(frameGlobals);
        else Temporal.TemporalState.ClearGlobals(frameGlobals);

        if (!res.GBufferFbo.GBufferComplete)
        {
            WarnGBufferIncomplete();
            return null;
        }
#if XBOX_UWP
        XboxRenderingRuntime.NoteGBufferFbo(true);
#endif

        res.GBufferFbo.Bind();
        g.ClearColor(0f, 0f, 0f, 0f);
        g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        if (res.GBufferFbo.VelocityTexture != null)
            ClearVelocityToUnknown(g);
        if (temporal?.WantsMotionVectors == true)
            temporal.MotionVectors.BeginFrame(WindSystem.Time, Time.time);
        try
        {
            SceneRenderer.RenderGBufferPass(g, gbufferShader!, res.Cache, view, proj, camPos, shadowFbo, shadowVP, sunSD, res.IsES,
                terrainGBufferShader: res.RequestTerrainGBuffer, motionVectors: motionVectors);
        }
        finally
        {
            temporal?.MotionVectors.EndFrame();
        }
        bool planetGBuffer = PlanetTerrain.ActivePlanets.Count > 0
            && RenderPlanetTerrainGBuffer(g, res, view, proj, camPos, SN.Vector3.Normalize(-L), diffuseK, ambient,
                shadowFbo, shadowVP, light, fallbackSun, cascadedShadow);
        res.GpuTimers?.Begin(GpuPass.Lighting);
        DecalGBufferPass.Render(g, res, in view, in proj, camPos);

        GPUTexture? ssaoResult = null;
        int specOcclusionMode = 0;
        bool useSSAO = postSettings?.SSAOEnabled == true;
        if (useSSAO && ProjectQualitySettings.Current.AoMethod == AmbientOcclusionMethod.Gtao)
        {
            res.Gtao ??= new Temporal.GtaoPass(g);
            ssaoResult = res.Gtao.Run(res, W, H, postSettings, in view, in proj);
            if (ssaoResult != null) specOcclusionMode = 1;
        }
        else
        {
            res.Gtao?.InvalidateHistory();
        }
        if (ssaoResult == null && useSSAO && res.Ssao != null && res.SsaoBlur != null)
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
            InvalidateTemporalHistories(res);
        }
#if XBOX_UWP
        if (!s_loggedXboxTargets)
        {
            s_loggedXboxTargets = true;
            XboxGpuProbe.LogChosenTargets(res);
        }
#endif

        bool prevHdr = SceneRenderer.HdrOutputActive;
        SceneRenderer.HdrOutputActive = res.SceneFbo.IsHdr;
        try
        {
        res.SceneFbo.Bind();
        g.ClearColor(0.12f, 0.12f, 0.15f, 1f);
        g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        Sky.RenderGPU(g, res.Sky, res.FsQuad, res.Cache, view, proj, skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);

        var lightDir = SN.Vector3.Normalize(-L);
        RenderDistantCelestialPlanets(g, res, in view, in proj, camPos, lightDir, diffuseK, ambient,
            light, fallbackSun, Time.time);

        g.BindVertexArray(res.FsQuad.VAO);
        float ssaoIntensity = postSettings != null ? postSettings.SSAOIntensity : 1f;
        Temporal.ClusteredLightSystem.Prepare(g, res, in view, in proj, camPos, W, H);
        // Probes are picked inside RenderDeferredLighting (best two, box-blended per pixel).
        var deferredLit = res.DeferredLight == null ? null : ShadowSampling.SelectLit(g, res.DeferredLight, ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.DeferredLightingFrag);
        SceneRenderer.RenderDeferredLighting(g, deferredLit ?? res.DeferredLight, res.FsQuad, res.GBufferFbo, ssaoResult, shadowFbo,
            view, proj, camPos, shadowVP, sunSD, ambient, 0.008f, ssaoIntensity, res.TiledLights, W, H,
            null, 0f, cascadedShadow, specOcclusionMode, res.Clusters);
        GPU.GlVertexArray.Unbind(g);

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

        if (PlanetTerrain.ActivePlanets.Count == 0) res.GpuTimers?.Begin(GpuPass.Overlays);
        if (res.Standard != null)
        {
            // Dedicated planet geometry must be in the scene color and depth before
            // glass blends against it. G-buffer wall depth already protects opaque meshes.
            SceneRenderer.RenderForwardOverlays(g, res.Standard, res.Cache, view, proj, camPos,
                lightDir, diffuseK, ambient, lightIsPoint, lightPosW, lightRange,
                shadowFbo, shadowVP, sunSD, terrainShader: LitTerrain(g, res), isES: res.IsES, lightColor: lightColor,
                cascadedShadow: cascadedShadow,
                drawWorldBeforeTransparency: PlanetTerrain.ActivePlanets.Count == 0 ? null : () =>
                    RenderPlanetSurface(g, res, view, proj, camPos, lightDir, diffuseK, ambient,
                        lightIsPoint, lightPosW, lightRange, shadowFbo, shadowVP, sunSD, lightColor,
                        light, fallbackSun, cascadedShadow, planetGBufferAvailable: planetGBuffer),
                terrainGBufferAvailable: res.TerrainGBufferReady);
        }

        RenderWorldEffects(g, res, view, proj, camPos, lightDir, diffuseK, ambient, light, sky, fallbackSun,
            sceneTarget: res.SceneFbo, lightColor: lightColor);
        }
        finally
        {
            SceneRenderer.HdrOutputActive = prevHdr;
        }

        return res.SceneFbo.ColorTexture;
    }

    static bool s_loggedXboxTargets;

    /// <summary>DRS reallocates G-buffer / scene targets; stale TAA, GTAO and SSR history must not stretch over the new size.</summary>
    public static void InvalidateTemporalHistories(ViewRenderResources res)
    {
        res.Gtao?.InvalidateHistory();
        res.TaaState?.InvalidateHistory();
        res.SsrHiZ?.InvalidateHistory();
    }

    /// <summary>
    /// Binds the forward scene target: the multisampled <see cref="Temporal.ForwardMsaaTarget"/> when
    /// <paramref name="msaaSamples"/> &gt; 1 and supported (resolve into <paramref name="sceneFbo"/> after the world),
    /// otherwise <paramref name="sceneFbo"/>. Returns true when MSAA is bound.
    /// </summary>
    public static bool BindForwardSceneTarget(GL g, ViewRenderResources res, GPUFramebuffer sceneFbo, int msaaSamples)
    {
        if (msaaSamples > 1)
        {
            res.ForwardMsaa ??= new Temporal.ForwardMsaaTarget(g);
            if (res.ForwardMsaa.Ensure(sceneFbo.Width, sceneFbo.Height, msaaSamples, sceneFbo.IsHdr))
            {
                res.ForwardMsaa.Bind();
                return true;
            }
        }
        sceneFbo.Bind();
        return false;
    }

    public static void RenderForwardWorld(
        GL g, ViewRenderResources res,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        SN.Vector3 camPos, SN.Vector3 L, float diffuseK, float ambient,
        bool lightIsPoint, SN.Vector3 lightPosW, float lightRange,
        GPUFramebuffer? shadowFbo, SN.Matrix4x4 shadowVP, SN.Vector3 sunSD,
        SN.Vector3 lightColor, Light? light, Skybox? sky, SN.Vector3 fallbackSun,
        CascadedShadowMap? cascadedShadow = null, GPUFramebuffer? sceneTarget = null)
    {
        if (res.Standard == null || res.Depth == null || res.Cache == null) return;
        using var dbg = GlDebug.Group(g, "Forward Scene");
        var lightDir = SN.Vector3.Normalize(-L);
        RenderDistantCelestialPlanets(g, res, in view, in proj, camPos, lightDir, diffuseK, ambient,
            light, fallbackSun, Time.time);
        FrameProfile.Enter(FrameProfile.Part.Scene);
        int clusterW = sceneTarget?.Width ?? 0, clusterH = sceneTarget?.Height ?? 0;
        if (clusterW <= 0 || clusterH <= 0)
        {
            Span<int> vpRect = stackalloc int[4];
            g.GetInteger(GetPName.Viewport, vpRect);
            clusterW = vpRect[2]; clusterH = vpRect[3];
        }
        Temporal.ClusteredLightSystem.Prepare(g, res, in view, in proj, camPos, clusterW, clusterH);
        var motionStore = sceneTarget != null && ForwardMotionWanted(res) ? res.TaaState!.MotionVectors : null;
        if (motionStore != null)
        {
            motionStore.BeginFrame(WindSystem.Time, Time.time);
            SceneRenderer.BeginForwardMotionCapture(motionStore);
        }
        try
        {
            SceneRenderer.RenderGPU(g, res.Standard, res.Depth, res.Cache,
                view, proj, lightDir, diffuseK, ambient,
                lightIsPoint, lightPosW, lightRange,
                shadowFbo, shadowVP, camPos, sunSD,
                terrainShader: LitTerrain(g, res), isES: res.IsES, lightColor: lightColor,
                cascadedShadow: cascadedShadow,
                drawWorldBeforeTransparency: PlanetTerrain.ActivePlanets.Count == 0 ? null : () =>
                    RenderPlanetSurface(g, res, view, proj, camPos, lightDir, diffuseK, ambient,
                        lightIsPoint, lightPosW, lightRange, shadowFbo, shadowVP, sunSD, lightColor,
                        light, fallbackSun, cascadedShadow));
        }
        finally
        {
            SceneRenderer.EndForwardMotionCapture();
        }
        RenderWorldEffects(g, res, view, proj, camPos, lightDir, diffuseK, ambient, light, sky, fallbackSun,
            sceneTarget: sceneTarget, lightColor: lightColor);
    }

    /// <summary>Forward TAA with motion vectors: the forward world records per-object motion for <see cref="RenderForwardVelocity"/>.</summary>
    static bool ForwardMotionWanted(ViewRenderResources res)
        => res.TaaState?.WantsMotionVectors == true && ProjectQualitySettings.Current.TaaForwardPath;

    /// <summary>
    /// Wind grass, forest, water and clouds need overlay velocity whenever motion-vector TAA is on.
    /// The quality flag stays optional on desktop; Xbox planet TAA enables overlays so blades do not
    /// flicker against a depth-only history.
    /// </summary>
    public static bool OverlayMotionWanted
    {
        get
        {
            var q = ProjectQualitySettings.Current;
            if (q.MotionVectorOverlays) return true;
#if XBOX_UWP
            return q.TemporalAA == TaaMode.MotionVectors && q.TaaOnPlanets;
#else
            return false;
#endif
        }
    }

    /// <summary>
    /// Forward-path per-object motion for TAA. Runs after the MSAA resolve (so it works with any sample count):
    /// moving and skinned opaque renderers recorded by <see cref="RenderForwardWorld"/> are redrawn into an RG16F
    /// velocity target over the single-sample scene depth. Returns null when motion-vector TAA is off or no float
    /// target is renderable; TAA then reprojects from depth only. <paramref name="proj"/> is the jittered projection.
    /// </summary>
    public static GPUTexture? RenderForwardVelocity(GL g, ViewRenderResources res, in SN.Matrix4x4 view,
        in SN.Matrix4x4 proj, SN.Vector3 camPos, float ambient, GPUFramebuffer? sceneFbo)
    {
        var temporal = res.TaaState;
        try
        {
            if (temporal == null || !ForwardMotionWanted(res) || sceneFbo?.DepthTexture == null || res.Cache == null)
                return null;
            var shader = res.RequestForwardVelocity();
            if (shader == null) return null;
            using var dbg = GlDebug.Group(g, "Forward velocity");
            res.ForwardVelocity ??= new Temporal.ForwardVelocityTarget(g);
            bool ok = SceneRenderer.RenderForwardVelocity(g, shader, res.Cache, res.ForwardVelocity,
                sceneFbo.DepthTexture, sceneFbo.Width, sceneFbo.Height, temporal, in view, in proj, camPos, ambient, res.IsES);
            if (ok && OverlayMotionWanted)
            {
                SceneRenderer.RenderOverlayVelocity(g, res.Cache, temporal, shader,
                    res.RequestGrassVelocity(), res.RequestForestVelocity(),
                    res.RequestPlanetWaterVelocity(), res.RequestWaterVelocity(),
                    res.RequestCloudVelocity(), res.RequestAtmosphereReactive(),
                    in view, in proj, camPos, res.IsES);
            }
            sceneFbo.Bind();
            return ok ? res.ForwardVelocity.Texture : null;
        }
        finally
        {
            temporal?.MotionVectors.EndFrame();
            SceneRenderer.ClearForwardVelocityItems();
        }
    }

    /// <summary>
    /// Deferred TAA: copy G-buffer velocity, then write motion for forward-drawn planet overlays
    /// (vegetation wind, clouds, water) and mark atmosphere reactive. Null keeps G-buffer velocity
    /// or depth reprojection when the float target is unavailable.
    /// </summary>
    static unsafe GPUTexture? RenderDeferredOverlayVelocity(
        GL g, ViewRenderResources res, int W, int H,
        in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos)
    {
        var temporal = res.TaaState;
        if (temporal == null || !temporal.WantsMotionVectors || res.Cache == null || res.FsQuad == null)
            return null;
        var sceneDepth = res.SceneFbo?.DepthTexture ?? res.GBufferFbo?.DepthTexture;
        if (sceneDepth == null) return null;

        using var dbg = GlDebug.Group(g, "Deferred overlay velocity");
        res.ForwardVelocity ??= new Temporal.ForwardVelocityTarget(g);
        if (!res.ForwardVelocity.Bind(sceneDepth, W, H))
            return null;

        var gbufVel = res.GBufferHasVelocity ? res.GBufferFbo?.VelocityTexture : null;
        var blit = gbufVel != null ? res.RequestVelocityBlit() : null;
        if (gbufVel != null && blit != null)
        {
            g.Disable(EnableCap.DepthTest);
            g.DepthMask(false);
            blit.Use();
            gbufVel.Bind(TextureUnit.Texture0);
            blit.SetTexture("uTex", 0);
            g.BindVertexArray(res.FsQuad.VAO);
            res.FsQuad.Draw();
            GPU.GlVertexArray.Unbind(g);
        }
        else
        {
            float* sentinel = stackalloc float[4] { Temporal.TemporalMath.InvalidVelocity + 1f, 0f, 0f, 1f };
            g.ClearBuffer(BufferKind.Color, 0, sentinel);
        }

        SceneRenderer.RenderOverlayVelocity(g, res.Cache, temporal, res.RequestForwardVelocity(),
            res.RequestGrassVelocity(), res.RequestForestVelocity(),
            res.RequestPlanetWaterVelocity(), res.RequestWaterVelocity(),
            res.RequestCloudVelocity(), res.RequestAtmosphereReactive(),
            in view, in proj, camPos, res.IsES);
        res.SceneFbo?.Bind();
        return res.ForwardVelocity.Texture;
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
        ref GPUTexture? finalSceneTex,
        CascadedShadowMap? cascadedShadow = null)
    {
        if (res.FsQuad == null) return;
        using var dbg = GlDebug.Group(g, "SSR / Volumetric Fog / TAA");
        finalSceneTex ??= res.SceneFbo?.ColorTexture;
        var depthTex = res.SceneFbo?.DepthTexture ?? res.GBufferFbo?.DepthTexture;

        // 1. SSR — screen-space reflections
        bool sceneIsHdr = res.SceneFbo?.IsHdr == true;
        bool ssrHiZActive = false;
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

            bool hiZDone = false;
            if (ProjectQualitySettings.Current.SsrMode == SsrMode.HiZ)
            {
                res.SsrHiZ ??= new Temporal.SsrHiZPass(g);
                hiZDone = res.SsrHiZ.Run(res, W, H, res.SceneFbo.ColorTexture, sceneIsHdr, in view, in proj, camPos,
                    postSettings, res.SsrFbo);
            }
            if (!hiZDone)
            {
                res.SsrFbo.Bind();
                g.BindVertexArray(res.FsQuad.VAO);
                SceneRenderer.RenderSSR(g, res.Ssr, res.FsQuad, res.SceneFbo.ColorTexture, res.GBufferFbo,
                    view, proj, camPos, W, H,
                    postSettings.SSRMaxRaySteps,
                    postSettings.SSRRoughnessCutoff,
                    postSettings.SSRMaxRayDistance);
                GPU.GlVertexArray.Unbind(g);
            }

            finalSceneTex = res.SsrFbo.ColorTexture;
            ssrHiZActive = hiZDone;
        }
        if (!ssrHiZActive) res.SsrHiZ?.InvalidateHistory();

        // 2. Volumetric Fog — ray-marched fullscreen pass (global volumetric fog or local FogVolumes)
        bool wantVolFog = (postSettings?.VolumetricFogEnabled == true)
            || (ProjectQualitySettings.Current.AllowVolumetricFog && FogVolume.HasAnyActive());
        if (res.VolFog != null && wantVolFog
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
                shadowFbo, shadowVP, postSettings ?? new PostProcessSettings(),
                (float)Time.time, cascadedShadow, stabilizeJitter: useTaa);
            GPU.GlVertexArray.Unbind(g);

            finalSceneTex = res.VolFogFbo.ColorTexture;
        }

        // 3. TAA — temporal resolve
        GPUTexture? overlayVelocity = null;
        if (useTaa && ProjectQualitySettings.Current.TemporalAA == TaaMode.MotionVectors && OverlayMotionWanted)
            overlayVelocity = RenderDeferredOverlayVelocity(g, res, W, H, in view, in proj, camPos);
        RunTemporalResolve(g, res, W, H, postSettings, useTaa, in invVpCurr, in prevVp, depthTex, sceneIsHdr,
            ref taaResetHistory, ref finalSceneTex, velocityOverride: overlayVelocity);

        if (ssrHiZActive && finalSceneTex != null)
            res.SsrHiZ!.CaptureHistory(res, finalSceneTex, W, H, sceneIsHdr);
    }

    /// <summary>
    /// TAA step shared by the deferred chain and the forward path (<see cref="ProjectQualitySettings.TaaForwardPath"/>).
    /// MotionVectors mode uses <see cref="Temporal.TemporalState.Resolve"/>; Legacy keeps the original resolve.
    /// </summary>
    public static void RunTemporalResolve(
        GL g, ViewRenderResources res, int W, int H, PostProcessSettings? postSettings,
        bool useTaa, in SN.Matrix4x4 invVpCurr, in SN.Matrix4x4 prevVp,
        GPUTexture? depthTex, bool sceneIsHdr,
        ref bool taaResetHistory, ref GPUTexture? finalSceneTex, GPUTexture? sceneAlphaTex = null,
        bool allowVelocity = true, GPUTexture? velocityOverride = null)
    {
        if (res.FsQuad == null) return;
        var mvShader = useTaa && ProjectQualitySettings.Current.TemporalAA == TaaMode.MotionVectors
            ? res.Optional(ShaderSources.Paths.TaaResolveMVFrag) : null;
        if (mvShader != null && finalSceneTex != null && depthTex != null)
        {
            using var dbgMv = GlDebug.Group(g, "TAA (motion vectors)");
            var temporal = res.EnsureTemporal();
            if (res.TaaTempFbo == null) res.TaaTempFbo = new GPUFramebuffer(g);
            if (res.TaaTempFbo.Width != W || res.TaaTempFbo.Height != H || res.TaaTempFbo.IsHdr != sceneIsHdr)
            {
                if (sceneIsHdr) res.TaaTempFbo.SetupHdrColorDepth(W, H);
                else res.TaaTempFbo.SetupColorDepth(W, H);
                taaResetHistory = true;
            }
            // FSR's RCAS sharpens after the upscale; sharpening twice halos.
            float sharpen = postSettings?.TAASharpen ?? 0.35f;
            if (ProjectQualitySettings.Current.Upscaler == UpscaleFilter.Fsr1) sharpen = 0f;
            var velocity = velocityOverride
                ?? (allowVelocity && res.GBufferHasVelocity ? res.GBufferFbo?.VelocityTexture : null);
            var sceneAlpha = sceneAlphaTex ?? res.SceneFbo?.ColorTexture;
            if (temporal.Resolve(mvShader, res.FsQuad, finalSceneTex, depthTex, velocity, sceneAlpha, res.TaaTempFbo,
                    W, H, sceneIsHdr, postSettings?.TAAFrameBlend ?? 0.12f, sharpen, taaResetHistory))
            {
                finalSceneTex = res.TaaTempFbo.ColorTexture;
                taaResetHistory = false;
            }
            return;
        }

        if (useTaa && res.TaaResolve != null && finalSceneTex != null && depthTex != null)
        {
            // History must keep the input's range: RGBA8 clamps HDR radiance and breaks the tone map.
            if (res.TaaHistoryFbo == null) res.TaaHistoryFbo = new GPUFramebuffer(g);
            if (res.TaaHistoryFbo.Width != W || res.TaaHistoryFbo.Height != H || res.TaaHistoryFbo.IsHdr != sceneIsHdr)
            {
                if (sceneIsHdr) res.TaaHistoryFbo.SetupHdrColorDepth(W, H);
                else res.TaaHistoryFbo.SetupColorDepth(W, H);
                taaResetHistory = true;
            }
            if (res.TaaTempFbo == null) res.TaaTempFbo = new GPUFramebuffer(g);
            if (res.TaaTempFbo.Width != W || res.TaaTempFbo.Height != H || res.TaaTempFbo.IsHdr != sceneIsHdr)
            {
                if (sceneIsHdr) res.TaaTempFbo.SetupHdrColorDepth(W, H);
                else res.TaaTempFbo.SetupColorDepth(W, H);
            }

            res.TaaTempFbo.Bind();
            g.Viewport(0, 0, (uint)W, (uint)H);
            g.Clear(ClearBufferMask.ColorBufferBit);
            g.BindVertexArray(res.FsQuad.VAO);
            SceneRenderer.RenderTemporalAA(g, res.TaaResolve, res.FsQuad, finalSceneTex,
                res.TaaHistoryFbo.ColorTexture, depthTex, invVpCurr, prevVp, W, H,
                postSettings?.TAAFrameBlend ?? 0.12f,
                postSettings?.TAASharpen ?? 0.35f,
                taaResetHistory);
            GPU.GlVertexArray.Unbind(g);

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

        using var dbg = GlDebug.Group(g, "Post Process + Present");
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
            GPU.GlVertexArray.Unbind(g);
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

        CameraPostInputs camera = default;
        if (postSettings?.MotionBlurEnabled == true)
        {
            bool moved = res.CameraMotion.Advance(in view, in proj, camPos, out var toPrevious);
            camera = camera with { HasMotion = moved, ClipToPreviousClip = toPrevious };
        }
        else
        {
            res.CameraMotion.Reset();
        }
        if (postSettings?.SunShaftsEnabled == true)
        {
            var sun = Light.FindMainLight();
            if (CameraPostEffects.TryProjectSun(sun, in view, in proj, out var sunUv))
                camera = camera with { HasSun = true, SunUv = sunUv, SunColor = ProjectQualitySettings.ColorToShader(sun!.GetFilteredColor01()) };
        }

        // FSR 1.0: post (and FXAA) run at scene size into an LDR target, then EASU + RCAS upscale to the output.
        bool wantFsr = ProjectQualitySettings.Current.Upscaler == UpscaleFilter.Fsr1;
#if XBOX_UWP
        // Series S presents at panel size; FSR1 reconstructs the scaled 3D target.
        wantFsr = true;
#endif
        bool fsr = wantFsr
                   && (W != outW || H != outH) && !SceneRenderer.IsDiagnosticDebugView
                   && Temporal.FsrPass.Available(res);
        if (fsr)
        {
            res.Fsr ??= new Temporal.FsrPass(g);
            fsr = res.Fsr.EnsureTargets(W, H, outW, outH);
        }
        uint chainFb = fsr ? res.Fsr!.InputFbo : targetFb;
        int chainW = fsr ? W : outW, chainH = fsr ? H : outH;

        // FXAA runs on the tone-mapped, display-encoded output, so the post pass renders to an
        // intermediate LDR target first.
        bool fxaa = postSettings?.FXAAEnabled == true && res.Fxaa != null && !SceneRenderer.IsDiagnosticDebugView;
        uint postFb = chainFb;
        if (fxaa)
        {
            res.FxaaFbo ??= new GPUFramebuffer(g);
            if (res.FxaaFbo.Width != chainW || res.FxaaFbo.Height != chainH)
                res.FxaaFbo.SetupColorDepth(chainW, chainH);
            postFb = res.FxaaFbo.Handle;
        }

        // Final PostProcess / Blit -> target framebuffer
        g.BindFramebuffer(FramebufferTarget.Framebuffer, postFb);
        if (fsr && !fxaa) GPUFramebuffer.DrawColorTo(g, postFb);
        g.Viewport(0, 0, (uint)chainW, (uint)chainH);
        g.Disable(EnableCap.DepthTest);
        g.ClearColor(0.12f, 0.12f, 0.15f, 1f);
        g.Clear(ClearBufferMask.ColorBufferBit);
        g.BindVertexArray(res.FsQuad.VAO);
        SceneRenderer.ApplyPostProcessing(g, res.PostProcess, finalSceneTex, W, H,
            postSettings, underwater, time, sceneDepthTex, hdrInput: hdrInput,
            bloomTexture: bloomTex, bloomLevels: bloomLevels, exposureTexture: exposureTex, camera: camera);

        if (fxaa && res.FxaaFbo?.ColorTexture != null)
        {
            g.BindFramebuffer(FramebufferTarget.Framebuffer, chainFb);
            g.Viewport(0, 0, (uint)chainW, (uint)chainH);
            GPUFramebuffer.DrawColorTo(g, chainFb);
            res.Fxaa!.Use();
            res.FxaaFbo.ColorTexture.Bind(TextureUnit.Texture0);
            res.Fxaa.SetTexture("uScene", 0);
            res.Fxaa.SetVector2("uTexelSize", 1f / chainW, 1f / chainH);
            g.Disable(EnableCap.DepthTest);
            g.Disable(EnableCap.Blend);
            g.Disable(EnableCap.CullFace);
            g.DrawArrays(PrimitiveType.Triangles, 0, 3);
            g.Enable(EnableCap.CullFace);
        }

        if (fsr)
        {
            res.Fsr!.Run(res, targetFb, W, H, outW, outH, ProjectQualitySettings.Current.FsrSharpness);
            g.BindVertexArray(res.FsQuad.VAO);
        }

        GPU.GlVertexArray.Unbind(g);
        g.Enable(EnableCap.DepthTest);
    }
}
