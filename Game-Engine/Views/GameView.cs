#nullable enable
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Planet;
using Game_Engine.Core.Input;
using Game_Engine.Core.Networking;
using Game_Engine.Core.Physics;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using SN = System.Numerics;

namespace Game_Engine.Views
{
    public class GameView : OpenGlControlBase, Avalonia.Rendering.ICustomHitTest
    {
        // OpenGlControlBase renders via composition, not Avalonia visuals, so the control
        // isn't hit-testable by default.  Implement ICustomHitTest so pointer events work
        // over the entire surface.
        public bool HitTest(Point point) => true;


        public static readonly StyledProperty<GamePanel.GameState> StateProperty =
            AvaloniaProperty.Register<GameView, GamePanel.GameState>(
                nameof(State), GamePanel.GameState.Stopped);

        public GamePanel.GameState State
        {
            get => GetValue(StateProperty);
            set => SetValue(StateProperty, value);
        }

        // Tracks whether any GameView instance is actively running Play mode.
        private static int s_playingViewCount;
        public static bool IsAnyViewPlaying => System.Threading.Volatile.Read(ref s_playingViewCount) > 0;
        public static event Action? AnyPlayingStateChanged;

        #region GPU Resources
        private GLContext? _glCtx;
        private ViewRenderResources? _res;
        private SN.Matrix4x4 _prevViewProj = SN.Matrix4x4.Identity;
        private bool _taaResetHistory = true;
        private SN.Vector3 _taaLook;
        private bool _hasTaaLook;
        private bool _taaCamInSolid;
        private int _taaFrameCounter;
        #endregion

        #region Clocks & State
        readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromMilliseconds(16.666) };
        readonly DispatcherTimer _fixedTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
        readonly Stopwatch _updateWatch = new();
        readonly Stopwatch _fixedWatch = new();
        readonly Stopwatch _frameWatch = new();
        readonly Stopwatch _fpsTick = new();
        readonly Stopwatch _fpsWindow = new();

        double _msFrameLast, _msFrameEma;
        int _fpsFrames;
        double _fpsDisplay;

        bool _awakened, _started, _collidersWarm, _needsWarm;
        bool _registeredAsPlaying;

        readonly FixedStepper _fixedStepper = new()
        {
            BeforeStep = () => Profiler.Begin("Physics"),
            AfterStep = () => Profiler.End(),
        };

        SN.Vector2 _lastMouse;
        bool _hasLastMouse;
        IPointer? _capturedPointer;

        string? _playSnapshotPath;
        List<PlayModeUndoRemap.Node>? _playUndoCapture;
        /// <summary>Project .scene path before play snapshot overwrote <see cref="SceneService.CurrentScenePath"/>; restored after load.</summary>
        string? _scenePathBeforePlay;
        readonly System.Collections.Generic.List<string> _additivePathsBeforePlay = new();
        // Cache material textures across play snapshot save/restore so they survive serialization
        private Dictionary<string, List<object>>? _snapshotMaterialTextures;

        Skybox? _sky;
        Light? _light;
        readonly List<Camera> _cams = new(4);

        static readonly Color FallbackSkyTop = Color.FromRgb(0x1f, 0x1f, 0x1f);
        static readonly Color FallbackSkyBot = Color.FromRgb(0x0a, 0x0a, 0x0a);
        static readonly Typeface HudTypeface = new("Segoe UI");
        static readonly IBrush HudText = Brushes.White;
        static readonly IBrush HudBg = new SolidColorBrush(Color.FromArgb(0x80, 0x00, 0x00, 0x00));

        // LOD throttling: updating all terrain/tree/planet LOD every rendered frame is expensive.
        // We update at a fixed cadence or when the camera moves enough.
        const double LOD_UPDATE_INTERVAL_SEC = 0.10; // 10 Hz (flat terrain / trees)
        const double PLANET_LOD_UPDATE_INTERVAL_SEC = 0.10; // 10 Hz planet streaming
        // The quadtree refines one level per update, so this cadence is the floor on how
        // fast the ground under a spawning player reaches full detail (chunk builds are
        // ~0.4 s each on worker threads; the update itself is ~1 ms).
        const double PLAY_PLANET_LOD_UPDATE_INTERVAL_SEC = 0.10;
        const float LOD_UPDATE_MOVE_THRESHOLD = 2.0f;
        const float PLANET_LOD_MOVE_THRESHOLD = 2.0f;
        const float PLAY_PLANET_LOD_MOVE_THRESHOLD = 18f;
        const float PLANET_FAST_APPROACH_SPEED = 40f;
        const double MAX_RENDER_DT_SEC = 0.10;
        const double RENDER_GAP_LOD_PAUSE_SEC = 0.25;
        const int PLAYMODE_MAX_PLANET_LOD_DEPTH = 5;
        const int PLAYMODE_LARGE_PLANET_LOD_DEPTH = PlanetConfig.MaxLodDepthCap;
        double _lodAccumSec;
        double _planetLodAccumSec;
        SN.Vector3 _lastLodCamPos = new(float.NaN);
        SN.Vector3 _lastPlanetLodCamPos = new(float.NaN);

        // Shadow throttling: render shadow map less frequently and reuse cached map.
        const double SHADOW_UPDATE_INTERVAL_SEC = 0.35;
        const float SHADOW_UPDATE_MOVE_THRESHOLD = 6f;
        double _shadowAccumSec;
        SN.Vector3 _lastShadowCamPos = new(float.NaN);
        bool _hasShadowMap;
        int _gpuCacheMaintainCounter;
        bool _underwaterFxLatch;
        UnderwaterState? _underwaterFxCached;
        #endregion

        // Render gating: prevent RequestNextFrameRendering() from piling up.
        // Avalonia's OpenGlControlBase compositing is expensive if frames queue.
        // We only request a new render after OnOpenGlRender has completed the previous one.
        private volatile bool _renderInFlight;
        // A free-running timer drifts against the display and misses refreshes, so a finished render queues the next update.
        const double RENDER_STALL_MS = 100.0;
        bool _paceByRender;
        bool _tickQueued;
        long _lastRenderStamp;
        TopLevel? _playKeyHost;
        TopLevel? _playPointerHost;

        public GameView()
        {
            ClipToBounds = true;

            _updateTimer.Tick += (_, __) =>
            {
                // With VSync each finished render starts the next update; the timer only covers
                // the first frame and a view that is not being drawn (hidden tab, minimized).
                if (_paceByRender && (_renderInFlight || _tickQueued)
                    && Stopwatch.GetElapsedTime(_lastRenderStamp).TotalMilliseconds < RENDER_STALL_MS)
                    return;
                RunFrameTick();
            };
            ApplyQualityFramePacing();
            ProjectQualitySettings.Changed += () => Dispatcher.UIThread.Post(ApplyQualityFramePacing);
            _fixedTimer.Interval = TimeSpan.FromMilliseconds(8);
            _fixedTimer.Tick += (_, __) =>
            {
                Game_Engine.Core.Diagnostics.MainThreadWatch.Enter("game fixed update");
                try
                {
                    TickFixedUpdate();
                }
                finally
                {
                    Game_Engine.Core.Diagnostics.MainThreadWatch.Leave();
                }
            };

            AttachedToVisualTree += (_, __) =>
            {
                SceneService.Changed -= OnSceneServiceChanged;
                SceneService.Changed += OnSceneServiceChanged;
                SceneService.FrameRequested -= OnSceneFrameRequested;
                SceneService.FrameRequested += OnSceneFrameRequested;
                SceneService.SceneReplaced -= OnSceneServiceReplaced;
                SceneService.SceneReplaced += OnSceneServiceReplaced;
                _sceneCachesDirty = true;
            };
            DetachedFromVisualTree += (_, __) =>
            {
                SceneService.Changed -= OnSceneServiceChanged;
                SceneService.FrameRequested -= OnSceneFrameRequested;
                SceneService.SceneReplaced -= OnSceneServiceReplaced;
            };

            StateProperty.Changed.AddClassHandler<GameView>((s, e) => s.OnStateChanged());

            Focusable = true;
            AttachedToVisualTree += (_, __) => Focus();
            // Don't kill mouse look on LostFocus — layout cascades from FPS text updates
            // or property changes can cause transient focus shifts.  Mouse look is released
            // by Escape or when the game stops (OnStateChanged).
            DetachedFromVisualTree += (_, __) => ExitLookAndClear();

            AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
            AddHandler(InputElement.KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);
            // Use Tunnel routing to guarantee events arrive even if the OpenGL base
            // class marks them as handled during the bubble phase.
            AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, OnPointerPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            AddHandler(Avalonia.Input.InputElement.PointerReleasedEvent, OnPointerReleased, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            AddHandler(Avalonia.Input.InputElement.PointerMovedEvent, OnPointerMoved, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            AddHandler(Avalonia.Input.InputElement.PointerWheelChangedEvent, OnPointerWheel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            AddHandler(Control.ContextRequestedEvent, OnPlayContextRequested, RoutingStrategies.Tunnel);

            RebuildSceneCaches();
            _fpsTick.Restart();
            _fpsWindow.Restart();
        }

        #region OpenGL Lifecycle
        protected override void OnOpenGlInit(GlInterface gl)
        {
            base.OnOpenGlInit(gl);
            try
            {
                _glCtx = new GLContext(name => gl.GetProcAddress(name));
                var g = _glCtx.GL;
                bool es = _glCtx.IsES;

                Debug.WriteLine($"[GameView] GL context: {_glCtx.VersionString} (ES={es})");

                _res = new ViewRenderResources();
                int shadowRes = ProjectQualitySettings.Current.EffectiveShadowResolution(Light.FindMainLight()?.ShadowResolution ?? 2048);
                _res.Initialize(g, es, shadowResolution: shadowRes, includeEditorShaders: false, includeDeferred: true, csmResolution: shadowRes);

                Debug.WriteLine($"[GameView] OpenGL initialized OK — all shaders compiled (deferred pipeline).");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GameView] GL init failed: {ex}");
                Log.Error(ex, "[GameView] GL init failed");
            }
        }

        protected override void OnOpenGlDeinit(GlInterface gl)
        {
            UpdatePlayingRegistration(isPlaying: false);
            var g = _glCtx?.GL;
            if (g != null)
            {
                SceneRenderer.DisposeStaticGlResources(g);
                CustomShaderCache.ClearContext(g);
            }
            _res?.Dispose();
            _res = null;
            _glCtx?.Dispose();
            _glCtx = null;
            _hasShadowMap = false;
            _shadowAccumSec = 0.0;
            _lastShadowCamPos = new SN.Vector3(float.NaN);
            base.OnOpenGlDeinit(gl);
        }

        static void WalkTreeLOD(GameObject go, SN.Vector3 cam)
        {
            if (!go.Enabled) return;
            if (go.HideInHierarchy) return;
            foreach (var b in go.Behaviors.Each())
                if (b is TreeLOD tl && tl.Enabled) { tl.UpdateLOD(cam); break; }
            foreach (var c in go.Children.Each()) WalkTreeLOD(c, cam);
        }

        static void WalkMeshLodGroup(GameObject go, SN.Vector3 cam)
        {
            if (!go.Enabled) return;
            foreach (var b in go.Behaviors.Each())
                if (b is MeshLodGroup mg && mg.Enabled) mg.UpdateLOD(cam);
            foreach (var c in go.Children.Each()) WalkMeshLodGroup(c, cam);
        }

        static void WalkTerrainLOD(GameObject go, SN.Vector3 cam)
        {
            if (!go.Enabled) return;
            foreach (var b in go.Behaviors.Each())
                if (b is Terrain t && t.Enabled) { t.UpdateLOD(cam); break; }
            foreach (var c in go.Children.Each()) WalkTerrainLOD(c, cam);
        }

        static void CollectPlanetProfilerStats(out int planetCount, out int chunkCount, out int activeJobs, out int pendingJobs)
        {
            planetCount = 0;
            chunkCount = 0;
            activeJobs = 0;
            pendingJobs = 0;

            var planets = PlanetTerrain.ActivePlanets;
            for (int i = 0; i < planets.Count; i++)
            {
                var p = planets[i];
                if (p == null || !p.IsActiveAndEnabled) continue;
                planetCount++;
                chunkCount += p.ActiveChunkCount;
                activeJobs += p.ActiveGenerationJobs;
                pendingJobs += p.PendingMeshJobs;
            }
        }

        // Shadows can be disabled at runtime to boost framerate on weak GPUs
        public static readonly StyledProperty<bool> ShowShadowsProperty =
            AvaloniaProperty.Register<GameView, bool>(nameof(ShowShadows), defaultValue: true);
        public bool ShowShadows { get => GetValue(ShowShadowsProperty); set => SetValue(ShowShadowsProperty, value); }

        /// <summary>
        /// Avalonia presents through its compositor, so there is no swap-interval control here. VSync on keeps
        /// the 60 Hz tick; off (or a frame cap) changes the tick that drives Update and render requests.
        /// </summary>
        void ApplyQualityFramePacing()
        {
            var q = ProjectQualitySettings.Current;
            _paceByRender = q.VSync && (q.TargetFrameRate <= 0 || q.TargetFrameRate >= 60);
            _updateTimer.Interval = TimeSpan.FromMilliseconds(
                ProjectQualitySettings.FrameIntervalMs(q.VSync, q.TargetFrameRate, minIntervalMs: 4.0));
        }

        /// <summary>One game update, then a render request unless the previous render is still pending.</summary>
        void RunFrameTick()
        {
            Game_Engine.Core.Diagnostics.MainThreadWatch.Enter("game update");
            try
            {
                TickUpdate();
            }
            finally
            {
                FrameProfile.Enter(FrameProfile.Part.Other);
                Game_Engine.Core.Diagnostics.MainThreadWatch.Leave();
            }
            // Avalonia's compositing is expensive if renders queue up.
            if (!_renderInFlight)
            {
                _renderInFlight = true;
                RequestNextFrameRendering();
            }
        }

        /// <summary>Queue the next update behind pending input, so a slow scene cannot starve the editor.</summary>
        void QueueNextTick()
        {
            _lastRenderStamp = Stopwatch.GetTimestamp();
            if (!_paceByRender || _tickQueued || State != GamePanel.GameState.Playing) return;
            _tickQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _tickQueued = false;
                if (State == GamePanel.GameState.Playing && _updateTimer.IsEnabled)
                    RunFrameTick();
            }, DispatcherPriority.Input);
        }

        // Section timing for HUD diagnostics
        private double _tSetup, _tShadow, _tScene;

        protected override void OnOpenGlRender(GlInterface gl, int fb)
        {
            var res = _res;
            if (_glCtx == null || res == null)
                return;

            res.RefreshIfDirty();
            if (res.Standard == null || res.Sky == null || res.FsQuad == null || res.Cache == null)
                return;
            if (_sceneCachesDirty)
                RebuildSceneCaches();

            if (!SceneRenderer.TryBeginViewRender())
            {
                _renderInFlight = false;
                Dispatcher.UIThread.Post(RequestNextFrameRendering, DispatcherPriority.Render);
                return;
            }
            Game_Engine.Core.Diagnostics.MainThreadWatch.Enter("game render");
            try
            {
                SceneRenderer.SkipPlanetVegetationDraws = false;
                SceneRenderer.SkipPlanetAtmosphereClouds = false;
                SceneRenderer.SkipPlanetLeafShadows = false;
                var g = _glCtx.GL;

            // Flush any GL errors accumulated by the other view's rendering.
            while (g.GetError() != GLEnum.NoError) { }

            // Same reveal gate as Scene View: do not import scene models before the Hierarchy paints.
            if (SceneService.EditorRevealPending)
            {
                double revealScale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
                int revealW = Math.Max(1, (int)(Bounds.Width * revealScale));
                int revealH = Math.Max(1, (int)(Bounds.Height * revealScale));
                g.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
                g.Viewport(0, 0, (uint)revealW, (uint)revealH);
                g.ClearColor(0.08f, 0.08f, 0.10f, 1f);
                g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                return;
            }

            // Programs the scene needs later compile in the background after load (time-budgeted per frame).
            bool prewarmPending = res.PumpShaderPrewarm(GameRenderPipeline.UseDeferred(res));

            // Full GPU cache flush requested (e.g. after loading a new scene).
            if (res.Cache.FlushRequested)
            {
                res.Cache.FlushAll();
            }

            _frameWatch.Restart();
            var sec = Stopwatch.StartNew();

            double rawDt = _fpsTick.IsRunning ? _fpsTick.Elapsed.TotalSeconds : 0.0;
            _fpsTick.Restart();
            bool renderGap = rawDt > RENDER_GAP_LOD_PAUSE_SEC;
            double dt = Math.Min(Math.Max(0.0, rawDt), MAX_RENDER_DT_SEC);
            UpdateFps(dt);

            // Wind system update
            WindSystem.Update((float)Math.Min(dt, 0.1));

            double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            double Wdip = Math.Max(1.0, Bounds.Width);
            double Hdip = Math.Max(1.0, Bounds.Height);
            int W = Math.Max(1, (int)(Wdip * scaling));
            int H = Math.Max(1, (int)(Hdip * scaling));

            // Bind Avalonia's framebuffer and reset essential GL state.
            g.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
            g.Viewport(0, 0, (uint)W, (uint)H);
            g.Enable(EnableCap.DepthTest);
            g.DepthFunc(DepthFunction.Less);
            g.Disable(EnableCap.Blend);
            g.ColorMask(true, true, true, true);
            g.DepthMask(true);

            // --- EDITOR MODE: dark screen (paused still shows the frozen play frame) ---
            if (State == GamePanel.GameState.Stopped)
            {
                g.ClearColor(0.07f, 0.08f, 0.09f, 1f);
                g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

                // IMPORTANT: Clean up GL state even on early return.
                // Both views share the same GL context; dirty state here
                // can permanently corrupt the SceneView's rendering.
                g.UseProgram(0);
                ShaderProgram.NotifyProgramUnbound(g);
                g.BindVertexArray(0);
                g.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
                g.BindBuffer(BufferTargetARB.ElementArrayBuffer, 0);
                g.Disable(EnableCap.DepthTest);
                g.Disable(EnableCap.CullFace);
                g.Disable(EnableCap.Blend);
                g.ActiveTexture(TextureUnit.Texture0);
                g.BindTexture(TextureTarget.Texture2D, 0);

                _frameWatch.Stop();
                _msFrameLast = _frameWatch.Elapsed.TotalMilliseconds;
                Ema(ref _msFrameEma, _msFrameLast, 0.18);
                _renderInFlight = false;
                // Nothing else redraws a stopped view; keep the prewarm going at idle priority.
                if (prewarmPending)
                    DispatcherTimer.RunOnce(RequestNextFrameRendering, TimeSpan.FromMilliseconds(16), DispatcherPriority.Background);
                return;
            }

            Profiler.Begin("Render");
            BeginFrameBreakdown();

            // Quality render scale: the world renders at W×H off-screen; the present pass resamples to outW×outH.
            int outW = W, outH = H;
            var gpuTimers = res.GpuTimers;
            if (gpuTimers != null)
            {
                gpuTimers.Enabled = Profiler.Enabled || ProjectQualitySettings.Current.DynamicResolution;
                gpuTimers.BeginFrame();
            }
            float qualityScale = ProjectQualitySettings.Current.RenderScale
                * GameRenderPipeline.UpdateDynamicResolution(res, _msFrameEma);
            W = ProjectQualitySettings.ScaledDimension(outW, qualityScale);
            H = ProjectQualitySettings.ScaledDimension(outH, qualityScale);
            bool renderScaled = W != outW || H != outH;
            if (res.SceneW > 0 && (res.SceneW != W || res.SceneH != H))
            {
                _taaResetHistory = true;
                GameRenderPipeline.InvalidateTemporalHistories(res);
            }

            // --- SCENE SETUP ---
            var sky = _sky;
            var skyTop = sky?.Top ?? FallbackSkyTop;
            var skyBot = sky?.Bottom ?? FallbackSkyBot;
            SN.Vector3? planetSkyUp = null;
            Texture2D? skyTex = sky?.Texture;
            float skyMix = sky != null ? Math.Clamp(sky.TextureBlend, 0f, 1f) : 0f;
            float skyYaw = sky?.Yaw ?? 0f;

            // Sun direction (toward the sun): from Yaw + SunElevation
            SN.Vector3? sunDir = null;
            if (sky != null)
            {
                float elevRad = Math.Clamp(sky.SunElevation, 1f, 89f) * MathF.PI / 180f;
                float yawRad  = sky.Yaw * MathF.PI / 180f;
                var baseSun = new SN.Vector3(0f, MathF.Sin(elevRad), MathF.Cos(elevRad));
                var rotY = SN.Matrix4x4.CreateFromAxisAngle(SN.Vector3.UnitY, yawRad);
                sunDir = SN.Vector3.Normalize(SN.Vector3.Transform(baseSun, rotY));
            }

            // Lighting
            float Ambient = Math.Clamp(sky?.Ambient ?? 0f, 0f, 1f);
            var light = _light;
            SN.Vector3 L = SN.Vector3.UnitY;
            float DiffuseK = 0f;
            bool lightIsPoint = false;
            SN.Vector3 lightPosW = SN.Vector3.Zero;
            float lightRange = 0f;
            SN.Vector3 lightColorNorm = new SN.Vector3(1f, 1f, 1f);

            if (light?.gameObject != null)
            {
                // Match deferred dir/local packing: radiance = color * Intensity.
                DiffuseK = Math.Max(light.GetShaderIntensity(), 0.001f);
                lightColorNorm = light.GetFilteredColor01();
                var m = TransformUtil.WorldFromTransform(light.gameObject.Transform);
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
            var fallbackPlanetSunDir = SN.Vector3.Normalize(-L);
            if (fallbackPlanetSunDir.LengthSquared() < 1e-5f)
                fallbackPlanetSunDir = SN.Vector3.Normalize(new SN.Vector3(-0.35f, 0.60f, 0.45f));

            // Camera
            var cams = _cams;
            Camera? cam = PlayViewUtil.ResolveCamera(cams) ?? PlayViewUtil.ResolveCamera();

            SN.Matrix4x4 view, proj;
            if (cam != null)
            {
                view = cam.GetViewMatrix();
                proj = cam.GetProjectionMatrix(new Size(Wdip, Hdip));
            }
            else
            {
                float maxPlanetR = 0f;
                SN.Vector3 planetCenter = SN.Vector3.Zero;
                foreach (var p in PlanetTerrain.ActivePlanets)
                {
                    if (p?.Config == null || !p.IsActiveAndEnabled) continue;
                    float r = p.Config.EffectiveWorldRadius;
                    if (r > maxPlanetR)
                    {
                        maxPlanetR = r;
                        planetCenter = p.GetWorldCenter();
                    }
                }

                float aspect = (float)(Wdip / Math.Max(1, Hdip));
                if (maxPlanetR > 1f)
                {
                    var eye = planetCenter + new SN.Vector3(0f, maxPlanetR * 0.35f, maxPlanetR * 2.5f);
                    view = SN.Matrix4x4.CreateLookAt(eye, planetCenter, SN.Vector3.UnitY);
                    proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(
                        60f * MathF.PI / 180f, aspect, 0.1f, MathF.Max(50000f, maxPlanetR * 20f));
                }
                else
                {
                    view = SN.Matrix4x4.CreateLookAt(new SN.Vector3(0, 5, 10), SN.Vector3.Zero, SN.Vector3.UnitY);
                    proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(60f * MathF.PI / 180f, aspect, 0.1f, 1000f);
                }
            }

            // Camera position
            SN.Matrix4x4.Invert(view, out var invView);
            var camPos = new SN.Vector3(invView.M41, invView.M42, invView.M43);
            SN.Vector3 planetLodCamPos = ResolvePlanetLodCameraPos(camPos, cam);

            // If camera is inside a planet atmosphere shell, suppress skybox stars/textures.
            foreach (var planet in PlanetTerrain.ActivePlanets)
            {
                if (planet?.Config == null || planet.gameObject == null || !planet.IsActiveAndEnabled) continue;
                var atmo = planet.Atmosphere;
                if (atmo == null || !atmo.Enabled) continue;

                var p = planet.gameObject.Transform.Position;
                var center = new SN.Vector3((float)p.X, (float)p.Y, (float)p.Z);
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

            // Match planet terrain: inside an atmosphere shell, use PlanetAtmosphere ambient for deferred + forward overlays.
            SceneRenderer.TryApplyPlanetAtmosphereAmbient(camPos, light, ref Ambient);

            // --- CLEAR ---
            g.ClearColor(0.12f, 0.12f, 0.15f, 1f);
            g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

            // --- SKY ---
            // The deferred path draws its own sky into the scene target and the present pass covers this framebuffer.
            bool skyInSceneOnly = res.PostProcess != null && GameRenderPipeline.UseDeferred(res);
            if (!skyInSceneOnly)
                Sky.RenderGPU(g, res.Sky, res.FsQuad, res.Cache, view, proj,
                    skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);

            _tSetup = sec.Elapsed.TotalMilliseconds; sec.Restart();
            FrameProfile.Enter(FrameProfile.Part.Shadows);

            // --- SHADOW MAP PASS (4-cascade CSM on desktop, single map fallback for point/Xbox) ---
            SN.Matrix4x4 shadowVP = SN.Matrix4x4.Identity;
            GPUFramebuffer? shadowFBO = null;
            CascadedShadowMap? activeCsm = null;
            bool shadowsActive = ShowShadows && GameRenderPipeline.ShadowsActive(_light);
            if (!shadowsActive)
                _hasShadowMap = false;
            if (shadowsActive && (res.CascadedShadow != null || res.Shadow != null) && res.Depth != null)
            {
                var sunShineDir = fallbackPlanetSunDir;

                _shadowAccumSec += Math.Max(0.0, dt);
                bool movedFar = false;
                if (!float.IsNaN(_lastShadowCamPos.X))
                {
                    var d = camPos - _lastShadowCamPos;
                    movedFar = d.LengthSquared() >= SHADOW_UPDATE_MOVE_THRESHOLD * SHADOW_UPDATE_MOVE_THRESHOLD;
                }
                bool updateShadow = !_hasShadowMap
                    || (movedFar && _shadowAccumSec >= (res.CascadedShadow != null ? 0.16 : SHADOW_UPDATE_INTERVAL_SEC))
                    || (!lightIsPoint && res.CascadedShadow != null && _shadowAccumSec >= 0.30)
                    || _shadowAccumSec >= 0.55;

                if (updateShadow)
                {
                    _shadowAccumSec = 0.0;
                    _lastShadowCamPos = camPos;
                    GameRenderPipeline.RenderShadowMaps(g, res, (uint)fb, W, H,
                        in view, in proj, camPos, sunShineDir, lightIsPoint,
                        out shadowFBO, out shadowVP, out activeCsm, _light);
                    _hasShadowMap = true;
                }
                else if (!lightIsPoint && res.CascadedShadow != null)
                {
                    activeCsm = res.CascadedShadow;
                    shadowFBO = res.CascadedShadow.Cascades[0].FBO;
                    shadowVP = res.CascadedShadow.LightVPs[0];
                }
                else if (res.Shadow != null)
                {
                    shadowVP = res.Shadow.LightVP;
                    shadowFBO = res.Shadow.FBO;
                }
            }

            // Capture up to 1 pending ReflectionProbe cubemap per frame before main passes
            SceneRenderer.CaptureReflectionProbes(g, res,
                SN.Vector3.Normalize(-L), DiffuseK, Ambient,
                lightIsPoint, lightPosW, lightRange,
                shadowFBO, in shadowVP, fallbackPlanetSunDir, lightColorNorm, _light,
                skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, fallbackPlanetSunDir, planetSkyUp);

            _tShadow = sec.Elapsed.TotalMilliseconds; sec.Restart();
            FrameProfile.Enter(FrameProfile.Part.SceneLod);

            // --- UNDERWATER DETECTION ---
            // Surface swim stays dry. Planet post only once the head is under
            // the water table — not while floating on the crust waterline.
            var rawUnderwater = UnderwaterQuery.GetState(camPos);
            if (!UnderwaterQuery.PlanetSwimFxActive())
                rawUnderwater = null;
            if (rawUnderwater.HasValue)
            {
                if (rawUnderwater.Value.Depth >= 0.28f)
                    _underwaterFxLatch = true;
                else if (rawUnderwater.Value.Depth <= 0.10f)
                    _underwaterFxLatch = false;
                _underwaterFxCached = rawUnderwater;
            }
            else
            {
                _underwaterFxLatch = false;
                _underwaterFxCached = null;
            }
            var underwater = _underwaterFxLatch ? _underwaterFxCached : null;

            // --- POST-PROCESSING setup (global + local volume blending) ---
            var postSettings = ProjectQualitySettings.Current.ResolvePost(camPos);
            bool usePostFX = (postSettings != null || underwater != null || SceneRenderer.DebugViewMode == RenderDebugMode.ToneMapCompare) && res.PostProcess != null;
            double planetLodMs = 0.0;

            bool shouldUpdateLod = false;
            _lodAccumSec += Math.Max(0.0, dt);
            if (_lodAccumSec >= LOD_UPDATE_INTERVAL_SEC)
                shouldUpdateLod = true;

            if (!float.IsNaN(_lastLodCamPos.X))
            {
                var d = camPos - _lastLodCamPos;
                if (d.LengthSquared() >= LOD_UPDATE_MOVE_THRESHOLD * LOD_UPDATE_MOVE_THRESHOLD)
                    shouldUpdateLod = true;
            }
            else
            {
                shouldUpdateLod = true;
            }

            bool shouldUpdatePlanetLod = false;
            _planetLodAccumSec += Math.Max(0.0, dt);
            double planetLodInterval = State == GamePanel.GameState.Playing
                ? PLAY_PLANET_LOD_UPDATE_INTERVAL_SEC
                : PLANET_LOD_UPDATE_INTERVAL_SEC;
            float planetLodMove = State == GamePanel.GameState.Playing
                ? PLAY_PLANET_LOD_MOVE_THRESHOLD
                : PLANET_LOD_MOVE_THRESHOLD;
            if (_planetLodAccumSec >= planetLodInterval)
                shouldUpdatePlanetLod = true;
            if (!float.IsNaN(_lastPlanetLodCamPos.X))
            {
                var pd = planetLodCamPos - _lastPlanetLodCamPos;
                float pDist = pd.Length();
                if (pDist >= planetLodMove)
                    shouldUpdatePlanetLod = true;
                float elapsed = Math.Max(1e-3f, (float)_planetLodAccumSec);
                if (pDist / elapsed >= PLANET_FAST_APPROACH_SPEED)
                    shouldUpdatePlanetLod = true;
            }
            else
            {
                shouldUpdatePlanetLod = true;
            }

            long streamingT0 = Stopwatch.GetTimestamp();
            TerrainStreamer.SyncAll(planetLodCamPos);

            if (shouldUpdateLod)
            {
                var lodSw = Stopwatch.StartNew();
                _lodAccumSec = 0.0;
                _lastLodCamPos = camPos;

                foreach (var root in SceneService.Root) WalkTerrainLOD(root, camPos);
                foreach (var root in SceneService.Root) WalkTreeLOD(root, camPos);
                foreach (var root in SceneService.Root) WalkMeshLodGroup(root, camPos);
                lodSw.Stop();
                planetLodMs = lodSw.Elapsed.TotalMilliseconds;
            }

            FrameProfile.Enter(FrameProfile.Part.PlanetLod);
            if (shouldUpdatePlanetLod && !SceneService.EditorRevealPending)
            {
                _planetLodAccumSec = 0.0;
                _lastPlanetLodCamPos = planetLodCamPos;
                bool allowPlanetLodChanges = !renderGap;
                foreach (var planet in PlanetTerrain.ActivePlanets)
                {
                    if (planet?.Config != null)
                    {
                        int depthCap = PlanetConfig.LodDepthForWorldRadius(
                            planet.Config.EffectiveWorldRadius, planet.Config.ChunkSize);
                        depthCap = Math.Max(PLAYMODE_MAX_PLANET_LOD_DEPTH, depthCap);
                        depthCap = Math.Min(depthCap, PLAYMODE_LARGE_PLANET_LOD_DEPTH);
                        planet.Config.MaxLodDepth = Math.Clamp(planet.Config.MaxLodDepth, 4, depthCap);
                    }
                    planet?.RefreshLodAroundCamera(planetLodCamPos, allowPlanetLodChanges);
                }
            }

            FrameProfile.Enter(FrameProfile.Part.PlantStreaming);
            if (!SceneService.EditorRevealPending)
                PlanetVegetationSystem.TickAllStreaming(planetLodCamPos, (float)dt);
            FrameProfile.Enter(FrameProfile.Part.Scene);
            double streamingMs = (Stopwatch.GetTimestamp() - streamingT0) * 1000.0 / Stopwatch.Frequency;

            var sunSD = fallbackPlanetSunDir;

            // Deferred rendering stays active even when PostProcessVolume is active (renders into SceneFbo,
            // then runs SSR / Volumetric Fog / TAA / DepthOfField / PostProcess cleanly).
            bool onPlanet = PlanetTerrain.ActivePlanets.Count > 0;
            bool useDeferred = GameRenderPipeline.UseDeferred(res);
            bool deferredForTaa = useDeferred && (res.GBufferFbo == null || res.GBufferFbo.GBufferComplete);
            bool useTaa = GameRenderPipeline.TemporalAAActive(postSettings, deferredForTaa, onPlanet)
                && (deferredForTaa || res.PostProcess != null);
            if (cam != null && cam.InvalidateTemporalHistory)
            {
                _taaResetHistory = true;
                cam.InvalidateTemporalHistory = false;
            }
            bool camInSolid = CameraInsidePlanetSolid(camPos);
            if (camInSolid || _taaCamInSolid)
                _taaResetHistory = true;
            _taaCamInSolid = camInSolid;
            var camLook = new SN.Vector3(-invView.M31, -invView.M32, -invView.M33);
            if (camLook.LengthSquared() > 1e-8f)
            {
                camLook = SN.Vector3.Normalize(camLook);
                if (useTaa && _hasTaaLook && SN.Vector3.Dot(_taaLook, camLook) < 0.93f)
                    _taaResetHistory = true;
                _taaLook = camLook;
                _hasTaaLook = true;
            }
            var projNoJitter = proj;
            GameRenderPipeline.PrepareTemporalAA(useTaa, ref _taaFrameCounter, _taaResetHistory,
                in _prevViewProj, in view, ref proj, W, H,
                out var viewProjNoJitter, out var invVpCurr, out var prevVp, res.EnsureTemporal());

            GPUTexture? finalSceneTex = null;
            GPUTexture? sceneDepthTex = null;
            double planetRenderMs = 0;
            long postFxT0 = 0;

            gpuTimers?.Begin(GpuPass.Scene);
            if (!useDeferred)
            {
                if (!useTaa) _taaResetHistory = true;
                int msaaSamples = ProjectQualitySettings.Current.MsaaSamples;
                // Linear color space needs the post pass for the sRGB encode; TAA and MSAA need an off-screen scene.
                bool offscreen = (usePostFX || renderScaled || ProjectQualitySettings.LinearActive || useTaa || msaaSamples > 1)
                    && res.PostProcess != null;
                bool msaa = false;
                if (offscreen)
                {
                    if (res.SceneFbo == null) res.SceneFbo = new GPUFramebuffer(g);
                    if (res.SceneW != W || res.SceneH != H)
                    {
                        res.SceneFbo.SetupHdrColorDepth(W, H);
                        res.SceneW = W; res.SceneH = H;
                    }
                    msaa = GameRenderPipeline.BindForwardSceneTarget(g, res, res.SceneFbo, msaaSamples);
                    g.ClearColor(0.12f, 0.12f, 0.15f, 1f);
                    g.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                    Sky.RenderGPU(g, res.Sky, res.FsQuad, res.Cache, view, proj,
                        skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);
                }

                bool prevHdrF = SceneRenderer.HdrOutputActive;
                SceneRenderer.HdrOutputActive = offscreen && res.SceneFbo?.IsHdr == true;
                var planetRenderSwF = Stopwatch.StartNew();
                try
                {
                    GameRenderPipeline.RenderForwardWorld(g, res,
                        view, proj, camPos, L, DiffuseK, Ambient,
                        lightIsPoint, lightPosW, lightRange,
                        shadowFBO, shadowVP, sunSD, lightColorNorm, _light, _sky, fallbackPlanetSunDir, activeCsm,
                        sceneTarget: offscreen ? res.SceneFbo : null);
                }
                finally
                {
                    SceneRenderer.HdrOutputActive = prevHdrF;
                }
                planetRenderSwF.Stop();
                planetRenderMs = planetRenderSwF.Elapsed.TotalMilliseconds;

                if (res.Canvas != null && res.Cache != null)
                {
                    var viewProj = view * proj;
                    foreach (var wc in Core.Component.UI.Canvas.All)
                    {
                        if (wc.IsActiveAndEnabled && wc.RenderMode == Core.Component.UI.CanvasRenderMode.WorldSpace)
                            res.Canvas.RenderWorldCanvas(wc, in viewProj, res.Cache);
                    }
                }

                if (msaa) res.ForwardMsaa!.Resolve(res.SceneFbo!);
                finalSceneTex = offscreen ? res.SceneFbo?.ColorTexture : null;
                sceneDepthTex = offscreen ? res.SceneFbo?.DepthTexture : null;
                if (useTaa && offscreen)
                {
                    gpuTimers?.Begin(GpuPass.Post);
                    var fwdVelocity = GameRenderPipeline.RenderForwardVelocity(g, res, in view, in proj, camPos, Ambient, res.SceneFbo);
                    GameRenderPipeline.RunTemporalResolve(g, res, W, H, postSettings, true, in invVpCurr, in prevVp,
                        sceneDepthTex, res.SceneFbo?.IsHdr == true, ref _taaResetHistory, ref finalSceneTex,
                        res.SceneFbo?.ColorTexture, allowVelocity: false, velocityOverride: fwdVelocity);
                }
                _prevViewProj = viewProjNoJitter;
            }
            else
            {

            // ═══════════ DEFERRED RENDERING PIPELINE ═══════════
            var planetRenderSw = Stopwatch.StartNew();
            finalSceneTex = GameRenderPipeline.RenderDeferred(g, res, W, H,
                view, proj, camPos, L, DiffuseK, Ambient,
                lightIsPoint, lightPosW, lightRange,
                shadowFBO, shadowVP, sunSD, lightColorNorm, _light, _sky,
                skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw,
                postSettings, fallbackPlanetSunDir, planetSkyUp, activeCsm);
            planetRenderSw.Stop();
            planetRenderMs = planetRenderSw.Elapsed.TotalMilliseconds;
            if (finalSceneTex == null && skyInSceneOnly)
            {
                g.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
                g.Viewport(0, 0, (uint)outW, (uint)outH);
                Sky.RenderGPU(g, res.Sky, res.FsQuad, res.Cache, view, proj,
                    skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);
            }
            sceneDepthTex = res.SceneFbo?.DepthTexture ?? res.GBufferFbo?.DepthTexture;

            // WORLD-SPACE UI CANVASES (rendered in 3D space before post-processing)
            if (res.Canvas != null && res.Cache != null)
            {
                var viewProj = view * proj;
                foreach (var wc in Core.Component.UI.Canvas.All)
                {
                    if (wc.IsActiveAndEnabled && wc.RenderMode == Core.Component.UI.CanvasRenderMode.WorldSpace)
                        res.Canvas.RenderWorldCanvas(wc, in viewProj, res.Cache);
                }
            }

            // Shared SSR -> Volumetric Fog -> TAA chain
            postFxT0 = Stopwatch.GetTimestamp();
            FrameProfile.Enter(FrameProfile.Part.Post);
            gpuTimers?.Begin(GpuPass.Post);
            GameRenderPipeline.RunPostDeferredEffects(g, res, W, H,
                in view, in proj, camPos, sunSD, lightColorNorm,
                shadowFBO, in shadowVP, postSettings,
                useTaa, in invVpCurr, in prevVp, ref _taaResetHistory, ref finalSceneTex, activeCsm);

            _prevViewProj = viewProjNoJitter;

            } // end deferred branch

            long postFxT1 = useDeferred ? 0 : Stopwatch.GetTimestamp();
            FrameProfile.Enter(FrameProfile.Part.Particles);

            // PARTICLES — composited into the scene color before post so they are tone mapped / encoded
            // with the frame. World emitters depth-test against the scene; weather stays a full overlay.
            bool particlesDone = false;
            if (finalSceneTex != null)
            {
                gpuTimers?.Begin(GpuPass.Particles);
                particlesDone = GameRenderPipeline.RenderParticlesIntoScene(g, res, res.SceneFbo,
                    finalSceneTex, sceneDepthTex, in view, in projNoJitter, W, H);
            }

            gpuTimers?.Begin(GpuPass.Present);
            FrameProfile.Enter(FrameProfile.Part.Post);
            // DEPTH OF FIELD + POST-PROCESSING → Avalonia framebuffer
            if (finalSceneTex != null)
            {
                bool hdrInput = res.SceneFbo?.IsHdr == true;
                GameRenderPipeline.RunPostProcessAndPresent(g, res, (uint)fb, W, H,
                    in view, in projNoJitter, camPos, finalSceneTex, sceneDepthTex,
                    usePostFX ? postSettings : null, usePostFX ? underwater : null,
                    usePostFX ? (float)Core.Time.time : 0f, hdrInput: hdrInput,
                    presentW: outW, presentH: outH);
            }

            // Fallback: no offscreen scene (forward, Gamma, no post) — draw over the presented frame.
            if (!particlesDone && res.Particle != null && res.Cache != null)
            {
                gpuTimers?.Begin(GpuPass.Particles);
                bool presented = finalSceneTex != null;
                var depthFbo = presented ? (res.SceneFbo ?? res.GBufferFbo) : null;
                SceneRenderer.RenderPlayViewParticles(g, res.Particle, res.Cache, view, projNoJitter, fb, outW, outH, depthFbo);
            }
            double postFxMs = (Stopwatch.GetTimestamp() - (useDeferred ? postFxT0 : postFxT1)) * 1000.0 / Stopwatch.Frequency;

            _tScene = sec.Elapsed.TotalMilliseconds;

            // CANVAS UI OVERLAY — draw screen-space UI canvases on top of everything (native resolution)
            long uiT0 = Stopwatch.GetTimestamp();
            gpuTimers?.Begin(GpuPass.Ui);
            FrameProfile.Enter(FrameProfile.Part.Ui);
            if (res.Canvas != null && res.Cache != null)
            {
                g.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
                g.Viewport(0, 0, (uint)outW, (uint)outH);
                res.Canvas.RenderOverlays(outW, outH, res.Cache);
            }
            gpuTimers?.End();
            double uiMs = (Stopwatch.GetTimestamp() - uiT0) * 1000.0 / Stopwatch.Frequency;

            if (Profiler.Enabled)
            {
                CollectPlanetProfilerStats(out int planetCount, out int chunkCount, out int activeJobs, out int pendingJobs);
                Profiler.SetPlanetStats(planetCount, chunkCount, activeJobs, pendingJobs, planetLodMs, planetRenderMs);
                Profiler.SetRenderPassTimings(_tShadow, streamingMs, planetRenderMs, postFxMs, uiMs);
                if (gpuTimers != null)
                    Profiler.SetGpuPassTimings(gpuTimers);
            }

            Profiler.End(); // end "Render"
            FrameProfile.Enter(FrameProfile.Part.Finish);

            if (res.Cache != null && ++_gpuCacheMaintainCounter >= 120)
            {
                _gpuCacheMaintainCounter = 0;
                res.Cache.Maintain(maxEntries: 384, maxReleasesPerFrame: 96);
            }

            g.Flush();

            // Restore Avalonia's FB and clean up GL state for compositing.
            // Unbind ALL texture units to prevent stale G-buffer/FBO textures from
            // bleeding into the Scene View (both views share the same GL context).
            g.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fb);
            g.UseProgram(0);
            ShaderProgram.NotifyProgramUnbound(g);
            g.BindVertexArray(0);
            g.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
            g.BindBuffer(BufferTargetARB.ElementArrayBuffer, 0);
            g.Disable(EnableCap.DepthTest);
            g.Disable(EnableCap.CullFace);
            g.Disable(EnableCap.Blend);
            for (int unit = 0; unit < 8; unit++)
            {
                g.ActiveTexture(TextureUnit.Texture0 + unit);
                g.BindTexture(TextureTarget.Texture2D, 0);
            }
            g.ActiveTexture(TextureUnit.Texture0);

            _frameWatch.Stop();
            _msFrameLast = _frameWatch.Elapsed.TotalMilliseconds;
            Ema(ref _msFrameEma, _msFrameLast, 0.18);

            Profiler.EndFrame();
            EndFrameBreakdown(gpuTimers, W, H, outW, outH);

                // Signal the update timer that this render is done — it can request the next one.
                _renderInFlight = false;
            }
            finally
            {
                SceneRenderer.EndViewRender();
                _renderInFlight = false;
                QueueNextTick();
                Game_Engine.Core.Diagnostics.MainThreadWatch.Leave();
            }
        }
        #endregion

        #region Frame breakdown log
        const double FRAME_BREAKDOWN_INTERVAL_SEC = 10.0;
        readonly Stopwatch _breakdownWatch = new();

        /// <summary>
        /// While playing with the profiler open, logs where the frame time goes every few seconds.
        /// "other" is everything outside the game itself: editor UI, presenting, and waiting for the display or GPU.
        /// </summary>
        void BeginFrameBreakdown()
        {
            if (State != GamePanel.GameState.Playing || !Profiler.Enabled)
            {
                _breakdownWatch.Reset();
                return;
            }
            if (!_breakdownWatch.IsRunning)
            {
                _breakdownWatch.Restart();
                FrameProfile.StartWindow();
            }
            FrameProfile.Enter(FrameProfile.Part.Sky);
        }

        void EndFrameBreakdown(GpuPassTimers? gpu, int w, int h, int outW, int outH)
        {
            if (!_breakdownWatch.IsRunning) return;
            FrameProfile.EndFrame();
            if (_breakdownWatch.Elapsed.TotalSeconds < FRAME_BREAKDOWN_INTERVAL_SEC) return;
            _breakdownWatch.Restart();

            Log.Info($"[FrameProfile] {_fpsDisplay:F0} FPS, rendering {w}x{h} for {outW}x{outH}; {DescribeGpu(gpu)}");
            Log.Info("[FrameProfile]   " + PostEffectsStatus.Describe());
            foreach (var line in FrameProfile.TakeReport())
                Log.Info("[FrameProfile]   " + line);
        }
        #endregion

        // Average and slowest GPU time of every pass since the last report.
        static string DescribeGpu(GpuPassTimers? gpu)
        {
            if (gpu is not { IsWorking: true }) return "GPU timers unavailable";
            var text = new System.Text.StringBuilder("GPU ms, average (slowest):");
            // GpuPass.Count is the array size, not a pass; asking for it threw and took the editor down.
            for (var pass = GpuPass.Shadow; pass < GpuPass.Count; pass++)
                text.Append(CultureInfo.InvariantCulture, $" {pass} {gpu.GetAverageMs(pass):F1} ({gpu.GetMaxMs(pass):F1})");
            gpu.ResetWindow();
            return text.ToString();
        }

        #region 2D HUD overlay (after GL render)
        public override void Render(DrawingContext ctx)
        {
            // Material warm-up runs outside GL context to avoid blocking GPU work.
            // During reveal the Hierarchy still has to paint, and RepairScene walks the new tree.
            if (!SceneService.EditorRevealPending)
            {
                MaterialRebind.RepairScene();
                if (MaterialRebind.NeedsMoreFrames)
                    Dispatcher.UIThread.Post(RequestNextFrameRendering, DispatcherPriority.Render);
            }

            base.Render(ctx);
            DrawFpsHud(ctx);
        }

        TextLayout? _hudLine1, _hudLine2;
        double _hudWidth;
        long _hudBuiltAt;

        // The numbers change every frame; laying the text out four times a second is enough to read them.
        void RefreshHudText()
        {
            long now = Stopwatch.GetTimestamp();
            if (_hudLine1 != null && now - _hudBuiltAt < Stopwatch.Frequency / 4) return;
            _hudBuiltAt = now;
            string line1 = $"FPS:{_fpsDisplay:F0}  GL:{_msFrameEma:F1}ms  Sh:{_tShadow:F0} M:{_tScene:F0}";
            string? line2 = null;
            if (Profiler.SampleScripts && Profiler.LatestTopScriptCount > 0)
            {
                var top = Profiler.GetLatestTopScript(0);
                line2 = $"Scripts:{Profiler.LatestScriptsMs:F1}ms  {top.TypeName} {top.Ms:F1}";
            }
            _hudLine1?.Dispose();
            _hudLine2?.Dispose();
            _hudLine1 = new TextLayout(line1, HudTypeface, HudFont, HudText);
            _hudLine2 = line2 == null ? null : new TextLayout(line2, HudTypeface, HudFont, HudText);
            _hudWidth = Math.Max(line1.Length, line2?.Length ?? 0) * HudFont * 0.62;
        }

        const double HudFont = 12;

        void DrawFpsHud(DrawingContext ctx)
        {
            RefreshHudText();
            const double padX = 8, padY = 6;
            int lines = _hudLine2 == null ? 1 : 2;
            double lineH = HudFont * 1.4;
            double w = _hudWidth + padX * 2, h = lineH * lines + padY * 2;
            var bg = new Rect(6, 6, Math.Ceiling(w), Math.Ceiling(h));
            ctx.FillRectangle(HudBg, bg);
            _hudLine1!.Draw(ctx, new Point(bg.X + padX, bg.Y + padY));
            _hudLine2?.Draw(ctx, new Point(bg.X + padX, bg.Y + padY + lineH));
        }
        #endregion

        #region Scene caches & helpers
        bool _sceneCachesDirty;

        // Edits fire Changed many times per frame; the camera/light/sky scan runs once at the next render.
        void OnSceneServiceChanged()
        {
            if (State == GamePanel.GameState.Playing)
                return;
            _sceneCachesDirty = true;
            _needsWarm = true;
            RequestNextFrameRendering();
        }

        void OnSceneFrameRequested()
        {
            if (State == GamePanel.GameState.Stopped)
                return;
            RequestNextFrameRendering();
        }

        // Full scene replacement: request a full GPU cache flush on the next render pass
        void OnSceneServiceReplaced()
        {
            if (_res?.Cache != null) _res.Cache.FlushRequested = true;
            _sceneCachesDirty = true;
            SceneRenderer.ResetBiomeTexDebug();
            Avalonia.Threading.Dispatcher.UIThread.Post(RequestNextFrameRendering,
                Avalonia.Threading.DispatcherPriority.Render);
        }

        void RebuildSceneCaches()
        {
            _sceneCachesDirty = false;
            _sky = SceneQuery.FindBehaviors<Skybox>().FirstOrDefault();
            _light = PlayViewUtil.ResolveForwardLight();
            _cams.Clear();
            foreach (var c in SceneQuery.FindBehaviors<Camera>()) _cams.Add(c);
        }

        static void Ema(ref double acc, double sample, double a)
        { acc = acc <= 0 ? sample : (1 - a) * acc + a * sample; }

        static bool CameraInsidePlanetSolid(SN.Vector3 camPos)
        {
            var planets = PlanetTerrain.ActivePlanets;
            for (int i = 0; i < planets.Count; i++)
            {
                var p = planets[i];
                if (p?.gameObject == null || !p.IsActiveAndEnabled)
                    continue;
                if (p.TrySampleWorldDensity(camPos, out float d) && d <= 0f)
                    return true;
            }
            return false;
        }

        static SN.Vector3 ResolvePlanetLodCameraPos(SN.Vector3 camPos, Camera? cam)
        {
            if (cam != null && !CameraInsidePlanetSolid(camPos))
                return camPos;

            if (PlanetPlayerSpawner.TryGetPlayLodSeedPosition(out var seedPos))
                return seedPos;

            float maxPlanetR = 0f;
            SN.Vector3 planetCenter = SN.Vector3.Zero;
            foreach (var p in PlanetTerrain.ActivePlanets)
            {
                if (p?.Config == null || !p.IsActiveAndEnabled) continue;
                float r = p.Config.EffectiveWorldRadius;
                if (r > maxPlanetR)
                {
                    maxPlanetR = r;
                    planetCenter = p.GetWorldCenter();
                }
            }

            if (maxPlanetR > 1f)
                return planetCenter + new SN.Vector3(0f, maxPlanetR * 0.35f, maxPlanetR * 2.5f);

            return camPos;
        }

        void UpdateFps(double dt)
        {
            _fpsFrames++;
            if (!_fpsWindow.IsRunning) _fpsWindow.Restart();
            if (_fpsWindow.ElapsedMilliseconds >= 500)
            {
                _fpsDisplay = _fpsFrames / _fpsWindow.Elapsed.TotalSeconds;
                _fpsFrames = 0; _fpsWindow.Restart();
            }
        }
        #endregion

        #region Input

        void ExitLookAndClear()
        {
            if (_capturedPointer != null) { try { _capturedPointer.Capture(null); } catch { } _capturedPointer = null; }
            _hasLastMouse = false;
            Cursor = Cursor.Default;
            Input.ClearAll(); Input.FeedMouseDelta(0, 0);
            Input.PlayViewportCaptureActive = false;
        }

        void OnKeyDown(object? s, KeyEventArgs e)
        {
            if (State != GamePanel.GameState.Playing) return;
            if (e.Handled) return;
            var code = KeyMap.FromAvalonia(e.Key);
            Input.FeedKeyDown(code);
            // While a world-space UIInputField is focused, consume keys so editor/scene
            // hotkeys (and sibling panels) cannot steal letters / Backspace.
            if (Core.Component.UI.UIInputField.AnyFocused)
            {
                bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                Input.PushFieldEdit(code, shift, e.KeyModifiers.HasFlag(KeyModifiers.Control));
                e.Handled = true;
                return;
            }
            if (IsGameplayKey(e.Key))
                e.Handled = true;
        }

        void OnKeyUp(object? s, KeyEventArgs e)
        {
            if (State != GamePanel.GameState.Playing) return;
            Input.FeedKeyUp(KeyMap.FromAvalonia(e.Key));
            if (IsGameplayKey(e.Key) || Core.Component.UI.UIInputField.AnyFocused)
                e.Handled = true;
        }

        static bool IsGameplayKey(Key key) =>
            key is Key.W or Key.A or Key.S or Key.D
                or Key.Up or Key.Down or Key.Left or Key.Right
                or Key.Space or Key.LeftShift or Key.RightShift
                or Key.D0 or Key.D1 or Key.D2 or Key.D3 or Key.D4
                or Key.D5 or Key.D6 or Key.D7 or Key.D8 or Key.D9
                or Key.NumPad0 or Key.NumPad1 or Key.NumPad2 or Key.NumPad3 or Key.NumPad4
                or Key.NumPad5 or Key.NumPad6 or Key.NumPad7 or Key.NumPad8 or Key.NumPad9;

        void BindPlayKeyboard()
        {
            UnbindPlayKeyboard();
            _playKeyHost = TopLevel.GetTopLevel(this);
            if (_playKeyHost == null) return;
            _playKeyHost.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
            _playKeyHost.AddHandler(InputElement.KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);
        }

        void BindPlayPointer()
        {
            UnbindPlayPointer();
            _playPointerHost = TopLevel.GetTopLevel(this);
            if (_playPointerHost == null) return;
            _playPointerHost.AddHandler(InputElement.PointerPressedEvent, OnHostPointerPressed, RoutingStrategies.Tunnel);
            _playPointerHost.AddHandler(InputElement.PointerReleasedEvent, OnHostPointerReleased, RoutingStrategies.Tunnel);
            _playPointerHost.AddHandler(InputElement.PointerMovedEvent, OnHostPointerMoved, RoutingStrategies.Tunnel);
        }

        void UnbindPlayPointer()
        {
            if (_playPointerHost == null) return;
            _playPointerHost.RemoveHandler(InputElement.PointerPressedEvent, OnHostPointerPressed);
            _playPointerHost.RemoveHandler(InputElement.PointerReleasedEvent, OnHostPointerReleased);
            _playPointerHost.RemoveHandler(InputElement.PointerMovedEvent, OnHostPointerMoved);
            _playPointerHost = null;
        }

        bool IsPointerOverGameView(PointerEventArgs e)
        {
            if (Bounds.Width <= 0 || Bounds.Height <= 0) return false;
            var pos = e.GetPosition(this);
            return pos.X >= 0 && pos.Y >= 0 && pos.X <= Bounds.Width && pos.Y <= Bounds.Height;
        }

        bool IsCursorOverGameView() => IsPointerOver && Bounds.Width > 0 && Bounds.Height > 0;

        float PlayUiScale() => (float)(TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0);

        void FeedPlayUiPointer(float dipX, float dipY)
        {
            float s = PlayUiScale();
            Input.FeedMousePosition(dipX * s, dipY * s);
            Input.FeedViewportSize(
                Math.Max(1f, (float)Bounds.Width * s),
                Math.Max(1f, (float)Bounds.Height * s));
        }

        void FeedPlayPointerButtons(PointerPoint pt)
        {
            if (pt.Properties.IsLeftButtonPressed) Input.FeedMouseButtonDown(Core.Input.MouseButton.Left);
            if (pt.Properties.IsMiddleButtonPressed) Input.FeedMouseButtonDown(Core.Input.MouseButton.Middle);
            if (pt.Properties.IsRightButtonPressed) Input.FeedMouseButtonDown(Core.Input.MouseButton.Right);
        }

        void TryPlayPlanetSculpt(PointerPoint pt)
        {
            if (!Input.WorldInputEnabled) return;
            if (Core.Rendering.UI.UIEventSystem.PointerOverUI) return;
            if (State != GamePanel.GameState.Playing) return;
            var props = pt.Properties;
            bool shift = Input.GetKey(KeyCode.LeftShift);
            bool dig = props.IsLeftButtonPressed && !shift;
            bool build = props.IsRightButtonPressed || (props.IsLeftButtonPressed && shift);
            if (!dig && !build) return;
            // Survival (and anything else) can leave DigEnabled/BuildEnabled false or disable
            // the tool — don't carve through the Game-view pointer path anyway.
            bool allowed = false;
            foreach (var tool in SceneQuery.FindBehaviors<PlanetTool>())
            {
                if (tool == null || !tool.IsActiveAndEnabled) continue;
                if ((dig && tool.DigEnabled) || (build && tool.BuildEnabled))
                {
                    allowed = true;
                    break;
                }
            }
            if (!allowed) return;
            PlanetTool.ApplyLookStroke(dig, build);
        }

        void OnHostPointerPressed(object? s, PointerPressedEventArgs e)
        {
            if (State != GamePanel.GameState.Playing || !IsPointerOverGameView(e)) return;
            OnPointerPressed(this, e);
        }

        void OnHostPointerReleased(object? s, PointerReleasedEventArgs e)
        {
            if (State != GamePanel.GameState.Playing) return;
            if (!ReferenceEquals(_capturedPointer, e.Pointer) && !IsPointerOverGameView(e)) return;
            OnPointerReleased(this, e);
        }

        void OnHostPointerMoved(object? s, PointerEventArgs e)
        {
            if (State != GamePanel.GameState.Playing) return;
            if (!ReferenceEquals(_capturedPointer, e.Pointer) && !IsPointerOverGameView(e)) return;
            OnPointerMoved(this, e);
        }

        void UnbindPlayKeyboard()
        {
            if (_playKeyHost == null) return;
            _playKeyHost.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
            _playKeyHost.RemoveHandler(InputElement.KeyUpEvent, OnKeyUp);
            _playKeyHost = null;
        }

        void OnPlayContextRequested(object? s, ContextRequestedEventArgs e)
        {
            if (State != GamePanel.GameState.Playing) return;
            e.Handled = true;
        }

        /// <summary>Touch-screen pointers go to <see cref="Input.FeedTouch"/>; Input emulates the mouse from the first finger.</summary>
        bool TryFeedPlayTouch(PointerEventArgs e, Core.Input.TouchPhase phase)
        {
            if (e.Pointer.Type != PointerType.Touch) return false;
            var pos = e.GetPosition(this);
            float s = PlayUiScale();
            Input.FeedViewportSize(Math.Max(1f, (float)Bounds.Width * s), Math.Max(1f, (float)Bounds.Height * s));
            Input.FeedTouch(e.Pointer.Id, (float)pos.X * s, (float)pos.Y * s, phase);
            return true;
        }

        void OnPointerPressed(object? s, PointerPressedEventArgs e)
        {
            if (State != GamePanel.GameState.Playing) return;
            Focus();
            if (TryFeedPlayTouch(e, Core.Input.TouchPhase.Began)) return;
            var pt = e.GetCurrentPoint(this);
            var pos = e.GetPosition(this);
            FeedPlayUiPointer((float)pos.X, (float)pos.Y);
            float uiScale = PlayUiScale();
            Core.Rendering.UI.UIEventSystem.TryFocusInput(
                Math.Max(1f, (float)Bounds.Width * uiScale),
                Math.Max(1f, (float)Bounds.Height * uiScale));
            _lastMouse = new SN.Vector2((float)pos.X, (float)pos.Y);
            _hasLastMouse = true;
            FeedPlayPointerButtons(pt);
            TryPlayPlanetSculpt(pt);
            if (pt.Properties.IsRightButtonPressed)
                e.Handled = true;
            e.Pointer.Capture(this);
            _capturedPointer = e.Pointer;
            Input.PlayViewportCaptureActive = true;
        }

        void OnPointerReleased(object? s, PointerReleasedEventArgs e)
        {
            if (State != GamePanel.GameState.Playing) return;
            if (TryFeedPlayTouch(e, Core.Input.TouchPhase.Ended)) return;
            var pt = e.GetCurrentPoint(this);
            if (!pt.Properties.IsLeftButtonPressed) Input.FeedMouseButtonUp(Core.Input.MouseButton.Left);
            if (!pt.Properties.IsMiddleButtonPressed) Input.FeedMouseButtonUp(Core.Input.MouseButton.Middle);
            if (!pt.Properties.IsRightButtonPressed) Input.FeedMouseButtonUp(Core.Input.MouseButton.Right);
            if (ReferenceEquals(_capturedPointer, e.Pointer))
            {
                try { e.Pointer.Capture(null); } catch { }
                _capturedPointer = null;
                Input.PlayViewportCaptureActive = false;
            }
        }

        void OnPointerMoved(object? s, PointerEventArgs e)
        {
            if (State != GamePanel.GameState.Playing) return;
            if (TryFeedPlayTouch(e, Core.Input.TouchPhase.Moved)) return;
            var p = e.GetPosition(this);
            var cur = new SN.Vector2((float)p.X, (float)p.Y);
            if (_hasLastMouse)
                Input.FeedMouseDelta(cur.X - _lastMouse.X, cur.Y - _lastMouse.Y);
            _lastMouse = cur;
            _hasLastMouse = true;
            FeedPlayUiPointer(cur.X, cur.Y);

            var pt = e.GetCurrentPoint(this);
            FeedPlayPointerButtons(pt);
            TryPlayPlanetSculpt(pt);
        }

        void OnPointerWheel(object? s, PointerWheelEventArgs e)
        {
            if (State != GamePanel.GameState.Playing) return;
            Input.FeedMouseScroll((float)e.Delta.Y);
        }
        #endregion

        #region State management
        void UpdatePlayingRegistration(bool isPlaying)
        {
            if (isPlaying)
            {
                if (_registeredAsPlaying) return;
                _registeredAsPlaying = true;
                System.Threading.Interlocked.Increment(ref s_playingViewCount);
                AnyPlayingStateChanged?.Invoke();
                return;
            }

            if (!_registeredAsPlaying) return;
            _registeredAsPlaying = false;
            System.Threading.Interlocked.Decrement(ref s_playingViewCount);
            AnyPlayingStateChanged?.Invoke();
        }

        void OnStateChanged()
        {
            UpdatePlayingRegistration(State == GamePanel.GameState.Playing);
            if (State != GamePanel.GameState.Playing)
                Game_Engine.Core.Diagnostics.MainThreadWatch.GameUpdateNotExpected();
            switch (State)
            {
                case GamePanel.GameState.Playing:
                    SceneService.PlayMode = true;
                    AudioManager.SetHostPaused(false);
                    ScriptTypeReload.EnsureLatestLoaded();
                    bool freshPlay = !_awakened || ScriptTypeReload.NeedsFreshPlay;
                    if (freshPlay)
                    {
                        ScriptTypeReload.RematerializeScene();
                        ScriptTypeReload.NeedsFreshPlay = false;
                        DiscardPlaySnapshot();
                        _awakened = false;
                        _started = false;
                    }
                    EnsurePlaySnapshot();
                    if (freshPlay)
                    {
                        // Resuming from Pause keeps clocks, timeScale and running coroutines.
                        Core.Physics.PhysicsSettings.ApplyForPlay();
                        Core.Time.Reset();
                        _fixedStepper.Reset();
                        CoroutineScheduler.Clear();
                        RuntimeLifecycle.Begin();
                    }
                    else if (!RuntimeLifecycle.IsPlaying)
                        RuntimeLifecycle.Begin();
                    NavMesh.EnsureBakedForPlay();
                    PlanetPlayerSpawner.EnsurePlayModeControllers();
                    EnsureAwakeStart();
                    PlanetPlayerSpawner.EnsurePlanetToolsOnPlayers();
                    _needsWarm = true; Focus();
                    BindPlayKeyboard();
                    BindPlayPointer();
                    SceneRenderer.ResetBiomeTexDebug();
                    _updateWatch.Restart(); _fixedWatch.Restart();
                    Input.ClearAll();
                    _updateTimer.Start();
                    _fpsTick.Restart(); _fpsWindow.Restart();
                    RebuildSceneCaches();
                    break;
                case GamePanel.GameState.Paused:
                    SceneService.PlayMode = false;
                    AudioManager.SetHostPaused(true);
                    UnbindPlayKeyboard();
                    UnbindPlayPointer();
                    _fixedTimer.Stop(); _updateTimer.Stop(); break;
                case GamePanel.GameState.Stopped:
                {
                    SceneService.PlayMode = false;
                    RuntimeLifecycle.End();
                    UnbindPlayKeyboard();
                    UnbindPlayPointer();
                    // Capture selection before LoadFromFile: SceneService.SceneReplaced (e.g. SceneView)
                    // clears SelectionService, so ReSelectAfterRestore cannot read the old Current afterward.
                    string? restoreSelName = SelectionService.Current?.Name;

                    _fixedTimer.Stop(); _updateTimer.Stop();
                    _updateWatch.Reset(); _fixedWatch.Reset();
                    Game_Engine.Core.AudioBackend.StopAll();   // kill all audio immediately
                    AudioManager.SetHostPaused(false);
                    CoroutineScheduler.Clear();

                    // Only tear down + reload when we have a play snapshot (Enter Play created one).
                    // Otherwise __OnDestroy runs without ReplaceAll → every Behavior.Enabled stays false.
                    if (_playSnapshotPath != null)
                    {
                        CallOnDestroyAll();
                        PostProcessVolume.ClearAll();
                        Core.Component.UI.Canvas.ClearAll();
                        Light.ClearAll();
                        SceneManager.Reset();
                        RestorePlaySnapshot();
                        EndUndoPlaySession(sceneWasReloaded: true);
                        // After scene restore, re-bind selection (SceneReplaced may have cleared Current).
                        ReSelectAfterRestore(restoreSelName);
                    }
                    else
                        EndUndoPlaySession(sceneWasReloaded: false);

                    SceneRenderer.ResetBiomeTexDebug();
                    ScriptTypeReload.NeedsFreshPlay = true;
                    _awakened = _started = false; _collidersWarm = false; _needsWarm = true;
                    if (_capturedPointer != null) { try { _capturedPointer.Capture(null); } catch { } _capturedPointer = null; }
                    _hasLastMouse = false;
                    Input.ClearAll();
                    break;
                }
            }
            _renderInFlight = false; // Reset gate so first frame renders immediately
            RequestNextFrameRendering();
        }

        void DiscardPlaySnapshot()
        {
            if (_playSnapshotPath == null) return;
            EndUndoPlaySession(sceneWasReloaded: false);
            try { System.IO.File.Delete(_playSnapshotPath); } catch { }
            _playSnapshotPath = null;
            _scenePathBeforePlay = null;
            _additivePathsBeforePlay.Clear();
            _snapshotMaterialTextures = null;
        }

        void EnsurePlaySnapshot()
        {
            if (_playSnapshotPath != null) return;
            // Cache material textures before snapshot — serialization doesn't preserve them
            _snapshotMaterialTextures = CacheMaterialTextures();
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"GE_PlaySnapshot_{Guid.NewGuid():N}.scene");
            // Save without SceneService.SaveToFile so CurrentScenePath stays the user's project scene.
            _scenePathBeforePlay = SceneService.CurrentScenePath;
            var additive = SceneManager.GetAdditiveRootSet();
            var roots = new System.Collections.Generic.List<GameObject>();
            foreach (var go in SceneService.Root)
            {
                if (go.IsRuntimeGenerated) continue;
                if (additive.Contains(go)) continue;
                roots.Add(go);
            }
            SceneSerialization.SaveScene(tmp, roots);
            _additivePathsBeforePlay.Clear();
            _additivePathsBeforePlay.AddRange(SceneManager.GetLoadedAdditivePaths());
            _playSnapshotPath = tmp;
            _playUndoCapture = PlayModeUndoRemap.Capture(roots);
            UndoService.BeginPlaySession();
        }

        /// <summary>Restore edit-mode undo history after Stop, pointing it at the reloaded objects.</summary>
        void EndUndoPlaySession(bool sceneWasReloaded)
        {
            if (!sceneWasReloaded || _playUndoCapture == null)
            {
                _playUndoCapture = null;
                UndoService.EndPlaySession(null);
                return;
            }
            var additive = SceneManager.GetAdditiveRootSet();
            var restored = new System.Collections.Generic.List<GameObject>();
            foreach (var go in SceneService.Root)
                if (!additive.Contains(go)) restored.Add(go);
            var map = PlayModeUndoRemap.BuildMap(_playUndoCapture, restored);
            _playUndoCapture = null;
            UndoService.EndPlaySession(map);
        }

        void RestorePlaySnapshot()
        {
            if (_playSnapshotPath == null) return;
            SceneService.LoadFromFile(_playSnapshotPath);
            foreach (var path in _additivePathsBeforePlay)
                SceneManager.LoadAdditiveImmediate(path);
            _additivePathsBeforePlay.Clear();
            SceneService.SetCurrentScenePath(_scenePathBeforePlay);
            _scenePathBeforePlay = null;
            // Re-apply cached material textures and transparent flags
            if (_snapshotMaterialTextures != null)
            {
                RestoreMaterialTextures(_snapshotMaterialTextures);
                _snapshotMaterialTextures = null;
            }
            try { System.IO.File.Delete(_playSnapshotPath); } catch { }
            _playSnapshotPath = null; _collidersWarm = false; _needsWarm = true;

        }

        /// <summary>
        /// After scene restore, find a GO with the same name as the previously selected one
        /// and re-select it so the inspector refreshes with the new (restored) instance.
        /// Pass <paramref name="nameFromBeforeRestore"/> — selection is often cleared during
        /// <see cref="SceneService.SceneReplaced"/> before this runs.
        /// </summary>
        void ReSelectAfterRestore(string? nameFromBeforeRestore)
        {
            string? name = nameFromBeforeRestore;
            if (string.IsNullOrEmpty(name))
            {
                SelectionService.Touch();
                return;
            }
            GameObject? match = null;
            foreach (var root in SceneService.Root)
            {
                match = FindByName(root, name);
                if (match != null) break;
            }
            SelectionService.Set(match); // re-select (or clear if not found)
        }

        static GameObject? FindByName(GameObject go, string name)
        {
            if (go.Name == name) return go;
            foreach (var c in go.Children.Each())
            {
                var found = FindByName(c, name);
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>
        /// Walk the scene graph and cache each Material's Textures list and Transparent flag,
        /// keyed by a unique identity string (GameObject path + material index).
        /// </summary>
        static Dictionary<string, List<object>> CacheMaterialTextures()
        {
            var cache = new Dictionary<string, List<object>>();
            foreach (var root in SceneService.Root)
                CacheMaterialTexturesRecursive(root, "", cache);
            return cache;
        }

        static void CacheMaterialTexturesRecursive(GameObject go, string parentPath, Dictionary<string, List<object>> cache)
        {
            string path = string.IsNullOrEmpty(parentPath) ? go.Name : (parentPath + "/" + go.Name);
            int mrIndex = 0;
            foreach (var b in go.Behaviors.Each())
            {
                if (b is MeshRenderer mr)
                {
                    var mat = mr.Material;
                    if (mat != null && mat.Textures.Count > 0)
                    {
                        string key = $"{path}##MR{mrIndex}";
                        cache[key] = new List<object>(mat.Textures);
                        // Also store the transparent flag
                        cache[$"{key}##T"] = new List<object> { mat.Transparent };
                    }
                    mrIndex++;
                }
            }
            foreach (var child in go.Children.Each())
                CacheMaterialTexturesRecursive(child, path, cache);
        }

        static void RestoreMaterialTextures(Dictionary<string, List<object>> cache)
        {
            foreach (var root in SceneService.Root)
                RestoreMaterialTexturesRecursive(root, "", cache);
        }

        static void RestoreMaterialTexturesRecursive(GameObject go, string parentPath, Dictionary<string, List<object>> cache)
        {
            string path = string.IsNullOrEmpty(parentPath) ? go.Name : (parentPath + "/" + go.Name);
            int mrIndex = 0;
            foreach (var b in go.Behaviors.Each())
            {
                if (b is MeshRenderer mr)
                {
                    var mat = mr.Material;
                    if (mat != null)
                    {
                        string key = $"{path}##MR{mrIndex}";
                        if (cache.TryGetValue(key, out var texList) && texList.Count > 0)
                        {
                            mat.Textures.Clear();
                            foreach (var t in texList) mat.Textures.Add(t);
                        }
                        if (cache.TryGetValue($"{key}##T", out var flagList) && flagList.Count > 0 && flagList[0] is bool trans)
                        {
                            mat.Transparent = trans;
                        }
                    }
                    mrIndex++;
                }
            }
            foreach (var child in go.Children.Each())
                RestoreMaterialTexturesRecursive(child, path, cache);
        }

        void EnsureAwakeStart()
        {
            if (!_awakened) { SceneService.ForEachActiveBehavior(b => b.__Awake()); _awakened = true; }
            if (!_started) { SceneService.ForEachActiveBehavior(b => b.__Start()); _started = true; }
        }

        void WarmAllColliders()
        {
            if (_collidersWarm) return;
            foreach (var root in SceneService.Root)
                Traverse(root, b =>
                {
                    if (b is Collider c)
                    {
                        var t = c.GetType();
                        string[] names = { "EnsureReady", "EnsureBaked", "Bake", "Precompute", "Rebuild", "SyncFromTransform", "Warm" };
                        foreach (var n in names)
                        {
                            var m = t.GetMethod(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                            if (m != null) { try { m.Invoke(c, null); } catch { } break; }
                        }
                    }
                });
            _collidersWarm = true;
        }

        static void Traverse(GameObject go, Action<Behavior> a)
        {
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
                a(behaviors[i]);
            var children = go.Children;
            for (int i = 0; i < children.Count; i++)
                Traverse(children[i], a);
        }
        #endregion

        #region Update / FixedUpdate
        void TickUpdate()
        {
            if (State != GamePanel.GameState.Playing) return;

            // Process any deferred scene load queued by SceneManager.LoadScene()
            if (SceneManager.HasPendingLoad)
            {
                SceneManager.ProcessPendingLoad(
                    callOnDestroyAll: () => CallOnDestroyAll(),
                    clearRegistries: () =>
                    {
                        PostProcessVolume.ClearAll();
                        Core.Component.UI.Canvas.ClearAll();
                        Light.ClearAll();
                        Core.Rendering.UI.UIEventSystem.Reset();
                        Input.ClearAll();
                    },
                    rebuildCaches: () =>
                    {
                        _needsWarm = true;
                        _collidersWarm = false;
                        RebuildSceneCaches();
                    },
                    callAwakeStart: () =>
                    {
                        _awakened = false; _started = false;
                        EnsureAwakeStart();
                    });
            }

            if (_needsWarm) { WarmAllColliders(); _needsWarm = false; }

            LoadingScreen.Tick();

            Profiler.BeginFrame();

            var rawDt = _updateWatch.IsRunning ? _updateWatch.Elapsed.TotalSeconds : 0.0;
            _updateWatch.Restart();
            RuntimeLifecycle.Tick();
            FrameProfile.Enter(FrameProfile.Part.Physics);
            _fixedStepper.Advance(rawDt);
            FrameProfile.Enter(FrameProfile.Part.Scripts);
            RuntimeLifecycle.FlushPendingStarts();

            var dt = Math.Min(rawDt, Core.Time.maximumDeltaTime);
            Core.Time.BeginUpdate(dt);
            Input.NewFrame((float)dt);
            Input.PollHardwareHeldKeys();
            if (State == GamePanel.GameState.Playing)
            {
                bool pollMouse = _capturedPointer != null || IsCursorOverGameView();
                Input.PollPlayMouseButtons(pollMouse);
            }

            // UI overlay is drawn in framebuffer pixels. Mouse / hit-tests must use that space.
            float uiScale = PlayUiScale();
            float uiW = Math.Max(1f, (float)Bounds.Width * uiScale);
            float uiH = Math.Max(1f, (float)Bounds.Height * uiScale);
            Input.FeedViewportSize(uiW, uiH);

            // Process UI events before game scripts so scripts can query UI state.
            Core.Rendering.UI.UIEventSystem.ProcessEvents(uiW, uiH);
            if (!Core.Component.UI.UIInputField.AnyFocused)
                Input.DiscardFieldEdits();

            if (NetworkManager.IsActive)
                NetworkManager.Update();

            Profiler.Begin("Scripts");
            SceneService.TickActiveBehaviors(Profiler.ScriptPhase.Update);
            CoroutineScheduler.TickUpdate();
            SceneService.TickActiveBehaviors(Profiler.ScriptPhase.LateUpdate);
            CoroutineScheduler.TickEndOfFrame();
            Profiler.PublishScriptCosts();
            Profiler.End();

            Profiler.Begin("Audio");
            AudioManager.UpdateListenerTransform();
            Profiler.End();

            Input.EndFrame();
        }

        /// <summary>Advances a single fixed + update frame while paused and triggers a viewport redraw.</summary>
        public void StepOneFrame()
        {
            if (State != GamePanel.GameState.Paused) return;
            if (_needsWarm) { WarmAllColliders(); _needsWarm = false; }

            double stepDt = Core.Time.FixedStep;
            Profiler.Begin("Physics");
            Rigidbody.RestoreSimulatedPoses();
            FixedStepper.Step(stepDt);
            Rigidbody.InterpolatePoses(1f);
            Profiler.End();
            RuntimeLifecycle.FlushPendingStarts();

            Profiler.BeginFrame();
            Core.Time.BeginUpdate(stepDt);
            Input.NewFrame((float)stepDt);

            float uiScale = PlayUiScale();
            float uiW = Math.Max(1f, (float)Bounds.Width * uiScale);
            float uiH = Math.Max(1f, (float)Bounds.Height * uiScale);
            Input.FeedViewportSize(uiW, uiH);
            Core.Rendering.UI.UIEventSystem.ProcessEvents(uiW, uiH);

            if (NetworkManager.IsActive)
                NetworkManager.Update();

            Profiler.Begin("Scripts");
            SceneService.TickActiveBehaviors(Profiler.ScriptPhase.Update);
            CoroutineScheduler.TickUpdate();
            SceneService.TickActiveBehaviors(Profiler.ScriptPhase.LateUpdate);
            CoroutineScheduler.TickEndOfFrame();
            Profiler.PublishScriptCosts();
            Profiler.End();

            Profiler.Begin("Audio");
            AudioManager.UpdateListenerTransform();
            Profiler.End();

            Input.EndFrame();
            RequestNextFrameRendering();
        }

        /// <summary>Fixed steps run from <see cref="TickUpdate"/> through the shared <see cref="FixedStepper"/>; the timer is never started.</summary>
        void TickFixedUpdate() { }

        void CallOnDestroyAll() => SceneService.ForEachActiveBehavior(b => b.__OnDestroy());
        #endregion
    }
}
