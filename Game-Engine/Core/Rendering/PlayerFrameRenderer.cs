#nullable enable
using System;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering
{
    /// <summary>One play-mode GL frame. Desktop <c>PlayerView</c> and the Xbox host both call this.</summary>
    public static class PlayerFrameRenderer
    {
        static readonly Color FallbackSkyTop = Color.FromRgb(0x1f, 0x1f, 0x1f);
        static readonly Color FallbackSkyBot = Color.FromRgb(0x0a, 0x0a, 0x0a);

        public static void Render(GL g, PlayerFrameState s, int fb)
        {
            s.Res?.RefreshIfDirty();
            if (s.Res?.Standard == null || s.Res.Sky == null || s.Res.FsQuad == null || s.Res.Cache == null)
                return;

            FrameProfile.Enter(FrameProfile.Part.Sky);
            while (g.GetError() != GLEnum.NoError) { }

            // Programs the scene needs later compile in the background after load (time-budgeted per frame).
            s.Res.PumpShaderPrewarm(GameRenderPipeline.UseDeferred(s.Res));

            s.FrameWatch.Restart();
            double dt = s.FpsTick.IsRunning ? s.FpsTick.Elapsed.TotalSeconds : 0.0;
            s.FpsTick.Restart();
            UpdateFps(s, dt);
            WindSystem.Update((float)Math.Min(dt, 0.1));

            double Wdip = Math.Max(1.0, s.WidthDip);
            double Hdip = Math.Max(1.0, s.HeightDip);
            int outW = Math.Max(1, (int)(Wdip * s.RenderScale));
            int outH = Math.Max(1, (int)(Hdip * s.RenderScale));

            var timers = s.Res!.GpuTimers;
            if (timers != null)
            {
                timers.Enabled = Profiler.Enabled || ProjectQualitySettings.Current.DynamicResolution;
                timers.BeginFrame();
            }
            // Quality render scale (times the dynamic resolution scale): the world renders off-screen at W×H and
            // the present pass resamples to outW×outH. Xbox keeps frame.RenderScale at 1 so the menu is not letterboxed.
            float qualityScale = ProjectQualitySettings.Current.RenderScale
                * GameRenderPipeline.UpdateDynamicResolution(s.Res, s.MsFrameEma, outW, outH);
#if XBOX_UWP
            qualityScale = Math.Min(qualityScale, XboxRenderingRuntime.InternalRenderScale(outW, outH));
#endif
            int W = ProjectQualitySettings.ScaledDimension(outW, qualityScale);
            int H = ProjectQualitySettings.ScaledDimension(outH, qualityScale);
            bool renderScaled = W != outW || H != outH;
            if (s.Res != null && s.SceneW > 0 && (s.SceneW != W || s.SceneH != H))
            {
                s.TaaResetHistory = true;
                GameRenderPipeline.InvalidateTemporalHistories(s.Res);
            }

            g.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
            g.Viewport(0, 0, (uint)outW, (uint)outH);
            g.Disable(EnableCap.ScissorTest);
            g.Enable(EnableCap.DepthTest);
            g.DepthFunc(DepthFunction.Less);
            g.Disable(EnableCap.Blend);
            g.ColorMask(true, true, true, true);
            g.DepthMask(true);

            if (!s.Playing)
            {
                g.ClearColor(0f, 0f, 0f, 1f);
                g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                Cleanup(g, s, fb);
                return;
            }

            var sky = s.Sky;
            var skyTop = sky?.Top ?? FallbackSkyTop;
            var skyBot = sky?.Bottom ?? FallbackSkyBot;
            Texture2D? skyTex = sky?.Texture;
            float skyMix = sky != null ? Math.Clamp(sky.TextureBlend, 0f, 1f) : 0f;
            float skyYaw = sky?.Yaw ?? 0f;
            SN.Vector3? planetSkyUp = null;

            SN.Vector3? sunDir = null;
            if (sky != null)
            {
                float elevRad = Math.Clamp(sky.SunElevation, 1f, 89f) * MathF.PI / 180f;
                float yawRad = sky.Yaw * MathF.PI / 180f;
                var baseSun = new SN.Vector3(0f, MathF.Sin(elevRad), MathF.Cos(elevRad));
                var rotY = SN.Matrix4x4.CreateFromAxisAngle(SN.Vector3.UnitY, yawRad);
                sunDir = SN.Vector3.Normalize(SN.Vector3.Transform(baseSun, rotY));
            }

            float ambient = Math.Clamp(sky?.Ambient ?? 0f, 0f, 1f);
            var light = s.Light;
            SN.Vector3 L = SN.Vector3.UnitY;
            float diffuseK = 0f;
            bool lightIsPoint = false;
            SN.Vector3 lightPosW = SN.Vector3.Zero;
            float lightRange = 0f;
            SN.Vector3 lightColorNorm = new SN.Vector3(1f, 1f, 1f);
            if (light?.gameObject != null)
            {
                // Match deferred: radiance = color * Intensity.
                diffuseK = Math.Max(light.GetShaderIntensity(), 0.001f);
                lightColorNorm = light.GetFilteredColor01();
                var m = SceneGraphUtil.AccumulateWorld(light.gameObject);
                if (light.Type == LightType.Directional)
                {
                    var fwd = SN.Vector3.Normalize(new SN.Vector3(m.M13, m.M23, m.M33));
                    L = -fwd;
                }
                else
                {
                    lightIsPoint = true;
                    lightPosW = SN.Vector3.Transform(SN.Vector3.Zero, m);
                    lightRange = Math.Max(0.001f, light.Range);
                }
            }

            Camera? cam = PlayViewUtil.ResolveCamera(s.Cameras);
            SN.Matrix4x4 view, proj;
            if (cam != null)
            {
                view = cam.GetViewMatrix();
                proj = cam.GetProjectionMatrix(new Size(Wdip, Hdip));
            }
            else
            {
                view = SN.Matrix4x4.CreateLookAt(new SN.Vector3(0, 5, 10), SN.Vector3.Zero, SN.Vector3.UnitY);
                proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(60f * MathF.PI / 180f, (float)(Wdip / Math.Max(1, Hdip)), 0.1f, 1000f);
            }

            SN.Matrix4x4.Invert(view, out var invView);
            var camPos = new SN.Vector3(invView.M41, invView.M42, invView.M43);

            // Same rule as the editor's Game view: inside a planet's atmosphere shell the space
            // panorama is replaced by that atmosphere's zenith/horizon colors. Dropping only the
            // panorama left the scene skybox's own near-black gradient as the sky.
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null || planet.gameObject == null || !planet.IsActiveAndEnabled) continue;
                var atmo = planet.Atmosphere;
                if (atmo == null || !atmo.Enabled) continue;

                var pp = planet.gameObject.Transform.Position;
                var center = new SN.Vector3((float)pp.X, (float)pp.Y, (float)pp.Z);
                float groundR = atmo.GroundRadiusOverride > 0.01f ? atmo.GroundRadiusOverride : planet.Config.EffectiveWorldRadius;
                float atmoR = groundR + planet.Config.SkyShellHeight(atmo.AtmosphereHeight);
                if ((camPos - center).LengthSquared() <= atmoR * atmoR)
                {
                    skyTex = null;
                    skyMix = 0f;
                    var top = atmo.ZenithTint;
                    var bot = atmo.HorizonTint;
                    skyTop = Color.FromRgb((byte)Math.Clamp((int)(top.X * 255f), 0, 255), (byte)Math.Clamp((int)(top.Y * 255f), 0, 255), (byte)Math.Clamp((int)(top.Z * 255f), 0, 255));
                    skyBot = Color.FromRgb((byte)Math.Clamp((int)(bot.X * 255f), 0, 255), (byte)Math.Clamp((int)(bot.Y * 255f), 0, 255), (byte)Math.Clamp((int)(bot.Z * 255f), 0, 255));
                    var up = camPos - center;
                    if (up.LengthSquared() > 1f)
                        planetSkyUp = up;
                    break;
                }
            }
            SceneRenderer.TryApplyPlanetAtmosphereAmbient(camPos, light, ref ambient);

            g.ClearColor(0.12f, 0.12f, 0.15f, 1f);
            g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

            var res = s.Res!;
            // The deferred path draws its own sky into the scene target and the present pass covers this framebuffer.
            bool skyInSceneOnly = res.PostProcess != null && GameRenderPipeline.UseDeferred(res);
            if (!skyInSceneOnly)
                Sky.RenderGPU(g, res.Sky!, res.FsQuad!, res.Cache!, view, proj, skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);

            FrameProfile.Enter(FrameProfile.Part.Shadows);
            var sunSD = -(sunDir ?? SN.Vector3.Normalize(new SN.Vector3(-0.35f, 0.60f, 0.45f)));
            var fallbackPlanetSunDir = sunSD.LengthSquared() > 1e-8f
                ? SN.Vector3.Normalize(sunSD)
                : SN.Vector3.Normalize(new SN.Vector3(-0.35f, 0.60f, 0.45f));

            GameRenderPipeline.RenderShadowMaps(g, res, (uint)fb, W, H,
                in view, in proj, camPos, fallbackPlanetSunDir, lightIsPoint,
                out GPUFramebuffer? shadowFBO, out SN.Matrix4x4 shadowVP, out CascadedShadowMap? activeCsm, light);

            // Capture up to 1 pending ReflectionProbe cubemap per frame before main passes
            SceneRenderer.CaptureReflectionProbes(g, res,
                SN.Vector3.Normalize(-L), diffuseK, ambient,
                lightIsPoint, lightPosW, lightRange,
                shadowFBO, in shadowVP, sunSD, lightColorNorm, light,
                skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, fallbackPlanetSunDir, planetSkyUp);

            FrameProfile.Enter(FrameProfile.Part.Other);
            var underwater = UnderwaterQuery.GetState(camPos);
            var postSettings = ProjectQualitySettings.Current.ResolvePost(camPos);
            bool usePostFX = (postSettings != null || underwater != null) && res.PostProcess != null;
            bool useDeferred = GameRenderPipeline.UseDeferred(res);
            bool onPlanet = PlanetTerrain.ActivePlanets.Count > 0;
            // If last frame's G-buffer died, treat TAA as the forward path so Halton jitter is not
            // presented unresolved when deferred is skipped. RenderDeferred still retries the FBO.
            bool deferredForTaa = useDeferred && (res.GBufferFbo == null || res.GBufferFbo.GBufferComplete);
            bool useTaa = GameRenderPipeline.TemporalAAActive(postSettings, deferredForTaa, onPlanet)
                && (deferredForTaa || res.PostProcess != null);

            if (cam != null && cam.InvalidateTemporalHistory)
            {
                s.TaaResetHistory = true;
                cam.InvalidateTemporalHistory = false;
            }
            var projNoJitter = proj;
            GameRenderPipeline.PrepareTemporalAA(useTaa, ref s.TaaFrameCounter, s.TaaResetHistory,
                in s.PrevViewProj, in view, ref proj, W, H,
                out var viewProjNoJitter, out var invVpCurr, out var prevVp, res.EnsureTemporal());

            GameRenderPipeline.UpdateLod(camPos);

            FrameProfile.Enter(FrameProfile.Part.Scene);
            GPUTexture? finalSceneTex = null;
            GPUTexture? sceneDepthTex = null;
            bool deferredActive = false;
            timers?.Begin(GpuPass.Scene);
            if (useDeferred)
            {
                finalSceneTex = GameRenderPipeline.RenderDeferred(g, res, W, H,
                    view, proj, camPos, L, diffuseK, ambient,
                    lightIsPoint, lightPosW, lightRange,
                    shadowFBO, shadowVP, sunSD, lightColorNorm, light, sky,
                    skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw,
                    postSettings, fallbackPlanetSunDir, planetSkyUp, activeCsm);
                if (finalSceneTex != null)
                {
                    deferredActive = true;
                    s.SceneFbo = res.SceneFbo;
                    s.SceneW = res.SceneW;
                    s.SceneH = res.SceneH;
                    sceneDepthTex = res.SceneFbo?.DepthTexture ?? res.GBufferFbo?.DepthTexture;

                    FrameProfile.Enter(FrameProfile.Part.WorldUi);
                    if (res.Canvas != null && res.Cache != null)
                    {
                        var viewProj = view * proj;
                        foreach (var wc in Component.UI.Canvas.All)
                        {
                            if (wc.IsActiveAndEnabled && wc.RenderMode == Component.UI.CanvasRenderMode.WorldSpace)
                                res.Canvas.RenderWorldCanvas(wc, in viewProj, res.Cache);
                        }
                    }

                    timers?.Begin(GpuPass.Post);
                    GameRenderPipeline.RunPostDeferredEffects(g, res, W, H,
                        in view, in proj, camPos, sunSD, lightColorNorm,
                        shadowFBO, in shadowVP, postSettings,
                        useTaa, in invVpCurr, in prevVp, ref s.TaaResetHistory, ref finalSceneTex, activeCsm);
                    s.PrevViewProj = viewProjNoJitter;
                }
                else
                {
                    WarnDeferredFallback();
                }
            }

            if (!deferredActive)
            {
                bool forwardTaa = useTaa && GameRenderPipeline.TemporalAAActive(postSettings, false, onPlanet);
                if (!forwardTaa) s.TaaResetHistory = true;
                int msaaSamples = ProjectQualitySettings.Current.MsaaSamples;
                // Linear color space needs the post pass for the sRGB encode; TAA and MSAA need an off-screen scene.
                bool offscreen = usePostFX
                    || ((renderScaled || ProjectQualitySettings.LinearActive || forwardTaa || msaaSamples > 1)
                        && res.PostProcess != null);
                bool msaa = false;
                if (offscreen)
                {
                    if (s.SceneFbo == null) s.SceneFbo = new GPUFramebuffer(g);
                    if (s.SceneW != W || s.SceneH != H)
                    {
                        s.SceneFbo.SetupHdrColorDepth(W, H);
                        s.SceneW = W;
                        s.SceneH = H;
                    }
                    msaa = GameRenderPipeline.BindForwardSceneTarget(g, res, s.SceneFbo, msaaSamples);
                    g.ClearColor(0.12f, 0.12f, 0.15f, 1f);
                    g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                    Sky.RenderGPU(g, res.Sky!, res.FsQuad!, res.Cache!, view, proj, skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);
                }
                else if (skyInSceneOnly)
                {
                    g.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
                    g.Viewport(0, 0, (uint)outW, (uint)outH);
                    Sky.RenderGPU(g, res.Sky!, res.FsQuad!, res.Cache!, view, proj, skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);
                }

                bool prevHdrP = SceneRenderer.HdrOutputActive;
                SceneRenderer.HdrOutputActive = offscreen && s.SceneFbo?.IsHdr == true;
                try
                {
                    GameRenderPipeline.RenderForwardWorld(g, res,
                        view, proj, camPos, L, diffuseK, ambient,
                        lightIsPoint, lightPosW, lightRange,
                        shadowFBO, shadowVP, sunSD, lightColorNorm, light, sky, fallbackPlanetSunDir, activeCsm,
                        sceneTarget: offscreen ? s.SceneFbo : null);
                }
                finally
                {
                    SceneRenderer.HdrOutputActive = prevHdrP;
                }

                FrameProfile.Enter(FrameProfile.Part.WorldUi);
                if (res.Canvas != null && res.Cache != null)
                {
                    var viewProj = view * proj;
                    foreach (var wc in Component.UI.Canvas.All)
                    {
                        if (wc.IsActiveAndEnabled && wc.RenderMode == Component.UI.CanvasRenderMode.WorldSpace)
                            res.Canvas.RenderWorldCanvas(wc, in viewProj, res.Cache);
                    }
                }

                if (msaa) res.ForwardMsaa!.Resolve(s.SceneFbo!);
                finalSceneTex = offscreen ? s.SceneFbo?.ColorTexture : null;
                sceneDepthTex = offscreen ? s.SceneFbo?.DepthTexture : null;

                timers?.Begin(GpuPass.Post);
                // Forward-path Volumetric Fog (does not require G-Buffer; only needs scene color + depth)
                bool wantFwdVolFog = (postSettings?.VolumetricFogEnabled == true)
                    || (ProjectQualitySettings.Current.AllowVolumetricFog && FogVolume.HasAnyActive());
                if (usePostFX && res.VolFog != null && res.FsQuad != null
                    && wantFwdVolFog
                    && finalSceneTex != null && sceneDepthTex != null)
                {
                    if (res.VolFogFbo == null) res.VolFogFbo = new GPUFramebuffer(g);
                    if (res.VolFogFbo.Width != W || res.VolFogFbo.Height != H)
                    {
                        if (s.SceneFbo?.IsHdr == true)
                            res.VolFogFbo.SetupHdrColorDepth(W, H);
                        else
                            res.VolFogFbo.SetupColorDepth(W, H);
                    }

                    res.VolFogFbo.Bind();
                    g.ClearColor(0f, 0f, 0f, 1f);
                    g.Clear(ClearBufferMask.ColorBufferBit);

                    g.BindVertexArray(res.FsQuad.VAO);
                    SceneRenderer.RenderVolumetricFog(g, res.VolFog, res.FsQuad,
                        finalSceneTex, sceneDepthTex,
                        view, proj, camPos,
                        sunSD, lightColorNorm,
                        shadowFBO, shadowVP, postSettings ?? new PostProcessSettings(),
                        (float)Time.time, activeCsm, stabilizeJitter: forwardTaa);
                    GPU.GlVertexArray.Unbind(g);

                    finalSceneTex = res.VolFogFbo.ColorTexture;
                }

                if (forwardTaa && offscreen)
                {
                    var fwdVelocity = GameRenderPipeline.RenderForwardVelocity(g, res, in view, in proj, camPos, ambient, s.SceneFbo);
                    GameRenderPipeline.RunTemporalResolve(g, res, W, H, postSettings, true, in invVpCurr, in prevVp,
                        sceneDepthTex, s.SceneFbo?.IsHdr == true, ref s.TaaResetHistory, ref finalSceneTex,
                        s.SceneFbo?.ColorTexture, allowVelocity: false, velocityOverride: fwdVelocity);
                }

                s.PrevViewProj = viewProjNoJitter;
            }

            bool presenting = finalSceneTex != null && res.PostProcess != null;
            bool particlesDone = false;
            if (presenting)
            {
                FrameProfile.Enter(FrameProfile.Part.Particles);
                timers?.Begin(GpuPass.Particles);
                particlesDone = GameRenderPipeline.RenderParticlesIntoScene(g, res,
                    deferredActive ? res.SceneFbo : s.SceneFbo, finalSceneTex!, sceneDepthTex,
                    in view, in projNoJitter, W, H);
            }

            FrameProfile.Enter(FrameProfile.Part.Post);
            timers?.Begin(GpuPass.Present);
            if (presenting)
            {
                bool hdrInput;
                if (finalSceneTex == res.VolFogFbo?.ColorTexture)
                    hdrInput = res.VolFogFbo.IsHdr;
                else if (finalSceneTex == res.SsrFbo?.ColorTexture)
                    hdrInput = res.SsrFbo.IsHdr;
                else if (finalSceneTex == res.TaaTempFbo?.ColorTexture)
                    hdrInput = res.TaaTempFbo.IsHdr;
                else
                    hdrInput = (deferredActive ? res.SceneFbo?.IsHdr : s.SceneFbo?.IsHdr) == true;

                GameRenderPipeline.RunPostProcessAndPresent(g, res, (uint)fb, W, H,
                    in view, in projNoJitter, camPos, finalSceneTex, sceneDepthTex,
                    usePostFX ? postSettings : null, usePostFX ? underwater : null,
                    usePostFX ? (float)Time.time : 0f, hdrInput: hdrInput, presentW: outW, presentH: outH);
            }

            if (!particlesDone && res.Particle != null && res.Cache != null)
            {
                FrameProfile.Enter(FrameProfile.Part.Particles);
                timers?.Begin(GpuPass.Particles);
                var depthFbo = presenting ? (deferredActive ? (res.SceneFbo ?? res.GBufferFbo) : s.SceneFbo) : null;
                SceneRenderer.RenderPlayViewParticles(g, res.Particle, res.Cache, view, projNoJitter, fb, outW, outH, depthFbo);
            }

            FrameProfile.Enter(FrameProfile.Part.Ui);
            timers?.Begin(GpuPass.Ui);
            g.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
            g.Viewport(0, 0, (uint)outW, (uint)outH);
            if (res.Canvas != null && res.Cache != null)
                res.Canvas.RenderOverlays(outW, outH, res.Cache);
            timers?.End();
            if (timers != null && Profiler.Enabled)
                Profiler.SetGpuPassTimings(timers);

            FrameProfile.Enter(FrameProfile.Part.Finish);
            g.Flush();
            Cleanup(g, s, fb);
        }

        static void Cleanup(GL g, PlayerFrameState s, int fb)
        {
            g.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
            g.UseProgram(0);
            ShaderProgram.NotifyProgramUnbound(g);
            GPU.GlVertexArray.Unbind(g);
            g.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
            g.BindBuffer(BufferTargetARB.ElementArrayBuffer, 0);
            g.Disable(EnableCap.DepthTest);
            g.Disable(EnableCap.CullFace);
            g.Disable(EnableCap.Blend);
            g.ActiveTexture(TextureUnit.Texture0);
            g.BindTexture(TextureTarget.Texture2D, 0);
            s.FrameWatch.Stop();
            s.MsFrameLast = s.FrameWatch.Elapsed.TotalMilliseconds;
            s.MsFrameEma = s.MsFrameEma <= 0 ? s.MsFrameLast : (1 - 0.18) * s.MsFrameEma + 0.18 * s.MsFrameLast;
            s.RenderInFlight = false;
        }

        static void UpdateFps(PlayerFrameState s, double dt)
        {
            s.FpsFrames++;
            if (!s.FpsWindow.IsRunning) s.FpsWindow.Restart();
            if (s.FpsWindow.ElapsedMilliseconds >= 500)
            {
                s.FpsDisplay = s.FpsFrames / s.FpsWindow.Elapsed.TotalSeconds;
                s.FpsFrames = 0;
                s.FpsWindow.Restart();
            }
        }

        static long s_lastDeferredFallbackWarnMs;

        static void WarnDeferredFallback()
        {
            long now = Environment.TickCount64;
            if (s_lastDeferredFallbackWarnMs != 0 && now - s_lastDeferredFallbackWarnMs < 1000)
                return;
            s_lastDeferredFallbackWarnMs = now;
            Log.Warning("[Player] Deferred pass unavailable; forward fallback");
        }

        public static void RebuildSceneCaches(PlayerFrameState s)
        {
            s.Sky = SceneQuery.FindBehaviors<Skybox>().FirstOrDefault();
            s.Light = PlayViewUtil.ResolveForwardLight();
            s.Cameras.Clear();
            foreach (var c in SceneQuery.FindBehaviors<Camera>()) s.Cameras.Add(c);
        }
    }
}
