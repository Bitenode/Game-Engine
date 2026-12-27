#nullable enable
using System;
using Game_Engine.Core.Rendering.GPU;
using Game_Engine.Core.Rendering.Temporal;
using Game_Engine.Core.Rendering.UI;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// GPU programs, caches, and framebuffers owned by a viewport (SceneView, GameView, PlayerView, Xbox).
/// Built-in shaders are compiled and owned by <see cref="Shaders"/> (<see cref="ShaderLibrary"/>) so
/// variant caching, line-mapped diagnostics, binary caching, and live hot-reload work uniformly.
/// </summary>
public sealed class ViewRenderResources : IDisposable
{
    public ShaderLibrary? Shaders { get; private set; }
    public GlobalUniforms? Globals { get; private set; }

    public ShaderProgram? Standard, Depth, Sky, Terrain, Particle, Water;
    public ShaderProgram? PlanetTerrain, PlanetWater, PlanetWaterfall, PlanetAtmosphere, PlanetRings, PlanetCloud, PlanetForestCanopy, PostProcess, DepthOfField;
    public ShaderProgram? GBuffer, DeferredLight, Ssao, SsaoBlur, Ssr, VolFog, TaaResolve, DepthCopy;
    public ShaderProgram? Grid, Wireframe;
    /// <summary>Optional passes: null when their shader failed to compile (callers fall back).</summary>
    public ShaderProgram? BloomShader, ExposureShader, DecalShader, Fxaa;

    public FullscreenQuad? FsQuad;
    public ResourceCache? Cache;
    public ShadowMapGPU? Shadow;
    public CascadedShadowMap? CascadedShadow;
    public CanvasRenderer? Canvas;
    public TiledLightTextureSystem? TiledLights;
    public LocalShadowAtlas? LocalShadows;
    public BloomChain? Bloom;
    public DecalRenderer? Decals;
    public GPUFramebuffer? SceneFbo, GBufferFbo, SsaoFbo, SsaoBlurFbo;
    public GPUFramebuffer? SsrFbo, VolFogFbo, TaaHistoryFbo, TaaTempFbo;
    public GPUFramebuffer? DofTempFbo, DofOutFbo, FxaaFbo;
    /// <summary>Opaque scene copy and half-resolution particle targets (created on first use).</summary>
    public SceneEffectTargets? EffectTargets;
    public uint ProbeCaptureFbo, ProbeCaptureDepthRbo;
    public int ProbeCaptureSize;
    public int SceneW, SceneH, GBufferW, GBufferH;
    public bool IsES { get; set; }

    /// <summary>GPU pass timers (null when the context has no timer queries).</summary>
    public GpuPassTimers? GpuTimers { get; private set; }

    // ── Milestone 3 features (created on first use) ──
    public TemporalState? TaaState;
    public GtaoPass? Gtao;
    public SsrHiZPass? SsrHiZ;
    public FsrPass? Fsr;
    public ForwardMsaaTarget? ForwardMsaa;
    public ForwardVelocityTarget? ForwardVelocity;
    public ClusteredLightSystem? Clusters;
    public DecalGBufferPass? DecalGBuffer;
    public DynamicResolution DynamicRes { get; } = new();
    /// <summary>Previous camera, for motion blur.</summary>
    public CameraMotionHistory CameraMotion { get; } = new();
    /// <summary>G-buffer was allocated with the velocity target (RT3).</summary>
    public bool GBufferHasVelocity;

    public TemporalState EnsureTemporal() => TaaState ??= new TemporalState(_gl!);

    readonly System.Collections.Generic.Dictionary<(string, string, ShaderVariantKey), ShaderProgram?> _optional = new();
    long _optionalGen = -1;

    /// <summary>
    /// Optional fullscreen (or <paramref name="vert"/>) program compiled on first request and cached per reload
    /// generation; null when the deferred set is not built or compilation failed (callers fall back).
    /// </summary>
    public ShaderProgram? Optional(string frag, ShaderVariantKey? variant = null, string? vert = null)
    {
        var lib = Shaders;
        if (lib == null) return null;
        if (_optionalGen != lib.ReloadGeneration)
        {
            _optional.Clear();
            _optionalGen = lib.ReloadGeneration;
        }
        var key = (vert ?? "", frag, variant ?? ShaderVariantKey.Empty);
        if (_optional.TryGetValue(key, out var prog)) return prog;
        prog = lib.GetBuiltin(vert ?? ShaderSources.Paths.FullscreenVert, frag, variant, throwOnInitialError: false);
        _optional[key] = prog;
        return prog;
    }

    static readonly ShaderVariantKey s_motionVectorsVariant = ShaderVariantKey.Of(("MOTION_VECTORS", null));
    static readonly ShaderVariantKey s_overlayCutoutVariant = ShaderVariantKey.Of(("MOTION_VECTORS", null), ("OVERLAY_CUTOUT", null));

    /// <summary><c>MOTION_VECTORS</c> variant of the G-buffer program (previous transforms → RT3 velocity).</summary>
    public ShaderProgram? RequestGBufferMotion()
        => GBuffer == null ? null : Optional(ShaderSources.Paths.GBufferFrag, s_motionVectorsVariant, ShaderSources.Paths.GBufferVert);

    /// <summary>Forward-path velocity program (<c>MOTION_VECTORS</c> Standard vertex shader + velocity output).</summary>
    public ShaderProgram? RequestForwardVelocity()
        => Optional(ShaderSources.Paths.ForwardVelocityFrag, s_motionVectorsVariant, ShaderSources.Paths.StandardVert);

    public ShaderProgram? RequestGrassVelocity()
        => Optional(ShaderSources.Paths.OverlayVelocityFrag, s_overlayCutoutVariant, ShaderSources.Paths.PlanetGpuGrassVert);

    public ShaderProgram? RequestForestVelocity()
        => Optional(ShaderSources.Paths.OverlayVelocityFrag, s_motionVectorsVariant, ShaderSources.Paths.PlanetForestCanopyVert);

    public ShaderProgram? RequestPlanetWaterVelocity()
        => Optional(ShaderSources.Paths.OverlayVelocityFrag, s_motionVectorsVariant, ShaderSources.Paths.PlanetWaterVert);

    public ShaderProgram? RequestWaterVelocity()
        => Optional(ShaderSources.Paths.OverlayVelocityFrag, s_motionVectorsVariant, ShaderSources.Paths.WaterVert);

    public ShaderProgram? RequestCloudVelocity()
        => Optional(ShaderSources.Paths.PlanetCloudsVelocityFrag, null, ShaderSources.Paths.PlanetCloudsVert);

    public ShaderProgram? RequestAtmosphereReactive()
        => Optional(ShaderSources.Paths.ReactiveVelocityFrag, null, ShaderSources.Paths.PlanetAtmosphereVert);

    public ShaderProgram? RequestVelocityBlit()
        => Optional(ShaderSources.Paths.BlitFrag);

    internal static ShaderVariantKey MotionVectorsVariant => s_motionVectorsVariant;

    /// <summary>Incremented whenever <see cref="EnsureShadowConfig"/> rebuilds the shadow maps.</summary>
    public int ShadowGeneration { get; private set; }

    /// <summary>When false, <see cref="Dispose"/> does not free GPU objects.</summary>
    public bool OwnsResources { get; set; } = true;

    private GL? _gl;
    private bool _includeEditorShaders;
    private bool _includeDeferred;
    private bool _includeVolFog;
    private ShaderVariantKey _terrainVariant = ShaderVariantKey.Empty;
    private long _seenReloadGen;
    private bool _terrainGBufferRequested, _planetTerrainGBufferRequested;
    private ShaderProgram? _terrainGBuffer, _planetTerrainGBuffer;

    /// <summary>
    /// <c>GBUFFER_PASS</c> variant of the terrain shader, compiled on first request (only scenes with a deferred
    /// terrain pay for it). Null when the deferred set is not built or the variant failed to compile.
    /// </summary>
    public ShaderProgram? RequestTerrainGBuffer()
    {
        if (!_terrainGBufferRequested)
        {
            _terrainGBufferRequested = true;
            CompileTerrainGBufferShaders(logProgress: true);
        }
        return _terrainGBuffer;
    }

    /// <summary><c>GBUFFER_PASS</c> variant of the planet terrain shader; same rules as <see cref="RequestTerrainGBuffer"/>.</summary>
    public ShaderProgram? RequestPlanetTerrainGBuffer()
    {
        if (!_planetTerrainGBufferRequested)
        {
            _planetTerrainGBufferRequested = true;
            CompileTerrainGBufferShaders(logProgress: true);
        }
        return _planetTerrainGBuffer;
    }

    /// <summary>Terrain G-buffer variant already compiled (no compile is triggered).</summary>
    public bool TerrainGBufferReady => _terrainGBuffer != null;

    /// <summary>Base terrain variant of this view (texture-unit dependent).</summary>
    public ShaderVariantKey TerrainVariant => _terrainVariant;

    /// <summary><paramref name="terrainVariant"/> plus <c>GBUFFER_PASS</c> (the key the deferred terrain pass compiles).</summary>
    public static ShaderVariantKey TerrainGBufferVariant(ShaderVariantKey terrainVariant)
    {
        var defines = new System.Collections.Generic.Dictionary<string, string?>(StringComparer.Ordinal);
        if (terrainVariant.ToDictionary() is { } baseDefines)
            foreach (var kv in baseDefines) defines[kv.Key] = kv.Value;
        defines["GBUFFER_PASS"] = null;
        return ShaderVariantKey.FromDefines(defines);
    }

    /// <summary>Background compilation of lazily used programs (see <see cref="ShaderPrewarmScheduler"/>).</summary>
    public ShaderPrewarmScheduler Prewarm { get; } = new();

    /// <summary>
    /// Advance the shader prewarm for this view (re-planned on scene / quality changes) within its per-frame budget.
    /// Call at the start of a frame, before any draw. Returns true while work remains.
    /// </summary>
    public bool PumpShaderPrewarm(bool deferred)
    {
        if (_gl == null || Shaders == null) return false;
        bool pending = Prewarm.Tick(_gl, this, deferred, out bool didWork);
        if (didWork)
            ShaderProgram.NotifyProgramUnbound(_gl);
        return pending;
    }

    private void CompileTerrainGBufferShaders(bool logProgress)
    {
        var lib = Shaders;
        if (lib == null || !_includeDeferred || GBuffer == null || DeferredLight == null) return;

        if (_terrainGBufferRequested)
        {
            if (logProgress) Game_Engine.Core.Log.Info("[Shader] terrain-gbuffer");
            _terrainGBuffer = lib.GetBuiltin(ShaderSources.Paths.TerrainVert, ShaderSources.Paths.TerrainFrag,
                TerrainGBufferVariant(_terrainVariant), throwOnInitialError: false);
        }
        if (_planetTerrainGBufferRequested)
        {
            if (logProgress) Game_Engine.Core.Log.Info("[Shader] planet-gbuffer");
            _planetTerrainGBuffer = lib.GetBuiltin(ShaderSources.Paths.PlanetTerrainVert, ShaderSources.Paths.PlanetTerrainFrag,
                ShaderVariantKey.Of(("GBUFFER_PASS", null)), throwOnInitialError: false);
        }
    }

    public void Initialize(
        GL g,
        bool es,
        int shadowResolution = 768,
        bool includeEditorShaders = false,
        bool includeDeferred = true,
        bool includeVolFog = true,
        int csmResolution = 1024)
    {
        _gl = g;
        IsES = es;
        _includeEditorShaders = includeEditorShaders;
#if XBOX_UWP
        bool attemptDeferred = ProjectRenderingSettings.UseDeferredRendering
                               && XboxRenderingRuntime.AttemptDeferredCompile
                               && includeDeferred;
        _includeDeferred = attemptDeferred;
        _includeVolFog = includeVolFog || attemptDeferred;
        bool isXbox = true;
#else
        _includeDeferred = includeDeferred;
        _includeVolFog = includeVolFog || includeDeferred;
        bool isXbox = false;
#endif

        Shaders = ShaderLibrary.GetOrCreate(g, es, isXbox);
        Globals = GlobalUniforms.GetOrCreate(g, es);
        Globals.BindAll();

        int terrainUnits = g.GetInteger(GLEnum.MaxTextureImageUnits);
        _terrainVariant = ShaderSources.TerrainVariantForUnits(terrainUnits);

        CompileBuiltinShaders(logProgress: true);
        _seenReloadGen = Shaders.ReloadGeneration;

        FsQuad = new FullscreenQuad(g);
        Cache = new ResourceCache(g);
        GpuCompressionCaps.Initialize(g);
        if (_includeDeferred)
        TiledLights = new TiledLightTextureSystem(g);
        Shadow = new ShadowMapGPU(g, shadowResolution, shadowResolution);
#if XBOX_UWP
        // Cheap 2-cascade CSM: keep under Dev Mode App VRAM / shadow-pass stalls.
        // Host default is 2×384 @ MaxShadowDistance 120 (see XboxGameLoop); clamp still
        // allows bumping back to 512 without desktop changes.
        if (csmResolution > 0)
        {
            int xboxCsmRes = Math.Clamp(csmResolution, 256, 512);
            CascadedShadow = new CascadedShadowMap(g, cascadeCount: 2, resolution: xboxCsmRes);
            CascadedShadow.MaxShadowDistance = 120f;
            Game_Engine.Core.Log.Info(
                $"[Shadows] Xbox CSM budget: 2×{xboxCsmRes}, MaxShadowDistance={CascadedShadow.MaxShadowDistance:0}, fallback single-map {shadowResolution}");
        }
#else
        if (csmResolution > 0)
        {
            var quality = ProjectQualitySettings.Current;
            CascadedShadow = new CascadedShadowMap(g,
                cascadeCount: quality.EffectiveCascadeCount(4),
                resolution: quality.EffectiveShadowResolution(csmResolution));
        }
#endif
        try
        {
            LocalShadows = new LocalShadowAtlas(g);
#if XBOX_UWP
            Game_Engine.Core.Log.Info("[Shadows] Xbox local shadow atlas enabled (≤1024, 1 spot, no cube shadows until first allocate)");
#endif
        }
        catch (Exception ex)
        {
            LocalShadows = null;
            Game_Engine.Core.Log.Warning("[Shadows] Local shadow atlas unavailable: " + ex.GetType().Name + "; local lights stay unshadowed");
        }
        Bloom = new BloomChain(g);
        Decals = new DecalRenderer(g, this);
        Canvas = new CanvasRenderer(g, Shaders);
        GpuTimers = GpuPassTimers.TryCreate(g, es);
    }

    /// <summary>
    /// Rebuild the cascaded (and single fallback) shadow maps when the requested per-cascade
    /// resolution or cascade count differs from what is allocated. Cheap when nothing changed.
    /// </summary>
    public bool EnsureShadowConfig(int resolution, int cascadeCount)
    {
        if (_gl == null) return false;
#if XBOX_UWP
        resolution = Math.Clamp(resolution, 256, 512);
        cascadeCount = Math.Clamp(cascadeCount, 1, 2);
#else
        resolution = Math.Clamp(resolution, ProjectQualitySettings.MinShadowResolution, ProjectQualitySettings.MaxShadowResolution);
        cascadeCount = Math.Clamp(cascadeCount, 1, 4);
#endif
        bool changed = false;
        if (CascadedShadow != null
            && (CascadedShadow.CascadeCount != cascadeCount || CascadedShadow.Cascades[0].Width != resolution))
        {
            float maxDist = CascadedShadow.MaxShadowDistance;
            CascadedShadow.Dispose();
            CascadedShadow = new CascadedShadowMap(_gl, cascadeCount, resolution) { MaxShadowDistance = maxDist };
            changed = true;
        }
        if (Shadow != null && Shadow.Width != resolution)
        {
            var lightVp = Shadow.LightVP;
            Shadow.Dispose();
            Shadow = new ShadowMapGPU(_gl, resolution, resolution) { LightVP = lightVp };
            changed = true;
        }
        if (changed)
        {
            ShadowGeneration++;
            Game_Engine.Core.Log.Info($"[Shadows] Rebuilt shadow maps: {CascadedShadow?.CascadeCount ?? 0}×{resolution}");
        }
        return changed;
    }

    /// <summary>
    /// If any watched <c>.glsl</c> file changed on disk, recompile only the affected shaders
    /// and update the cached program properties (preserving the previous valid shader on error).
    /// Zero overhead on normal frames (single volatile read).
    /// </summary>
    public void RefreshIfDirty()
    {
        // Re-assert UBO bindings and reset cached program handle at the start of each frame
        // (Avalonia's compositor or another viewport may have changed GL program/UBO state).
        if (_gl != null)
            ShaderProgram.NotifyProgramUnbound(_gl);
        Globals?.BindAll();
        LocalShadowAtlas.Active = LocalShadows;
        DecalRenderer.Active = Decals;
        MotionVectorStore.Active = TaaState?.MotionVectors;
        ClusteredLightSystem.Active = Clusters;

        if (Shaders == null)
            return;

        long gen = Shaders.ReloadGeneration;
        if (gen == _seenReloadGen)
            return;

        _seenReloadGen = gen;
        CompileBuiltinShaders(logProgress: false);
    }

    private void CompileBuiltinShaders(bool logProgress)
    {
        var lib = Shaders;
        if (lib == null) return;

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] standard");
        Standard = lib.GetBuiltin(ShaderSources.Paths.StandardVert, ShaderSources.Paths.StandardFrag);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] depth");
        Depth = lib.GetBuiltin(ShaderSources.Paths.DepthOnlyVert, ShaderSources.Paths.DepthOnlyFrag);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] sky");
        Sky = lib.GetBuiltin(ShaderSources.Paths.SkyVert, ShaderSources.Paths.SkyFrag);

        if (_includeEditorShaders)
        {
            if (logProgress) Game_Engine.Core.Log.Info("[Shader] grid");
            Grid = lib.GetBuiltin(ShaderSources.Paths.GridVert, ShaderSources.Paths.GridFrag);
            if (logProgress) Game_Engine.Core.Log.Info("[Shader] wireframe");
            Wireframe = lib.GetBuiltin(ShaderSources.Paths.WireframeVert, ShaderSources.Paths.WireframeFrag);
        }

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] terrain");
        Terrain = lib.GetBuiltin(ShaderSources.Paths.TerrainVert, ShaderSources.Paths.TerrainFrag, _terrainVariant);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] particle");
        Particle = lib.GetBuiltin(ShaderSources.Paths.ParticleVert, ShaderSources.Paths.ParticleFrag);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] water");
        Water = lib.GetBuiltin(ShaderSources.Paths.WaterVert, ShaderSources.Paths.WaterFrag);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] planet");
        PlanetTerrain = lib.GetBuiltin(ShaderSources.Paths.PlanetTerrainVert, ShaderSources.Paths.PlanetTerrainFrag);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] planet-water");
        PlanetWater = lib.GetBuiltin(ShaderSources.Paths.PlanetWaterVert, ShaderSources.Paths.PlanetWaterFrag);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] planet-atmosphere");
        PlanetAtmosphere = lib.GetBuiltin(ShaderSources.Paths.PlanetAtmosphereVert, ShaderSources.Paths.PlanetAtmosphereFrag);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] planet-cloud");
        PlanetCloud = lib.GetBuiltin(ShaderSources.Paths.PlanetCloudsVert, ShaderSources.Paths.PlanetCloudsFrag, throwOnInitialError: false);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] planet-rings");
        PlanetRings = lib.GetBuiltin(ShaderSources.Paths.PlanetRingsVert, ShaderSources.Paths.PlanetRingsFrag, throwOnInitialError: false);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] planet-forest-canopy");
        PlanetForestCanopy = lib.GetBuiltin(ShaderSources.Paths.PlanetForestCanopyVert, ShaderSources.Paths.PlanetForestCanopyFrag, throwOnInitialError: false);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] planet-waterfall");
        PlanetWaterfall = lib.GetBuiltin(ShaderSources.Paths.PlanetWaterfallVert, ShaderSources.Paths.PlanetWaterfallFrag, throwOnInitialError: false);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] post");
        PostProcess = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.PostProcessFrag);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] dof");
        DepthOfField = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.DepthOfFieldFrag, throwOnInitialError: false);

        if (logProgress) Game_Engine.Core.Log.Info("[Shader] bloom/exposure/decal");
        BloomShader = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.BloomFrag, throwOnInitialError: false);
        ExposureShader = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.ExposureFrag, throwOnInitialError: false);
        DecalShader = lib.GetBuiltin(ShaderSources.Paths.DecalVert, ShaderSources.Paths.DecalFrag, throwOnInitialError: false);
        Fxaa = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.FxaaFrag, throwOnInitialError: false);

        if (_includeVolFog && !_includeDeferred)
        {
            if (logProgress) Game_Engine.Core.Log.Info("[Shader] volfog");
            VolFog = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.VolumetricFogFrag, throwOnInitialError: false);
        }

        if (_includeDeferred)
        {
#if XBOX_UWP
            bool softLink = true;
#else
            bool softLink = false;
#endif
            if (logProgress) Game_Engine.Core.Log.Info("[Shader] gbuffer");
            var gSw = System.Diagnostics.Stopwatch.StartNew();
            GBuffer = lib.GetBuiltin(ShaderSources.Paths.GBufferVert, ShaderSources.Paths.GBufferFrag,
                throwOnInitialError: !softLink);
            gSw.Stop();
            if (logProgress) Game_Engine.Core.Log.Info($"[Shader] gbuffer done in {gSw.ElapsedMilliseconds} ms"
                                                       + (GBuffer == null ? " (link failed)" : ""));

            if (logProgress) Game_Engine.Core.Log.Info("[Shader] deferred-light");
            var dlSw = System.Diagnostics.Stopwatch.StartNew();
            DeferredLight = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.DeferredLightingFrag,
                throwOnInitialError: !softLink);
            dlSw.Stop();
            if (logProgress) Game_Engine.Core.Log.Info($"[Shader] deferred-light done in {dlSw.ElapsedMilliseconds} ms"
                                                         + (DeferredLight == null ? " (link failed)" : ""));
            XboxRenderingRuntime.NoteDeferredCompileResult(GBuffer != null, DeferredLight != null);

            bool coreDeferred = GBuffer != null && DeferredLight != null;
#if XBOX_UWP
            if (!coreDeferred)
            {
                if (logProgress)
                    Game_Engine.Core.Log.Info("[Shader] deferred post-stack skipped (core link failed)");
            }
            else
#endif
            {
                if (logProgress) Game_Engine.Core.Log.Info("[Shader] ssao");
                Ssao = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.SSAOFrag, throwOnInitialError: false);
                SsaoBlur = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.SSAOBlurFrag, throwOnInitialError: false);

                if (logProgress) Game_Engine.Core.Log.Info("[Shader] ssr");
                Ssr = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.SSRFrag, throwOnInitialError: false);

                if (logProgress) Game_Engine.Core.Log.Info("[Shader] volfog");
                VolFog = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.VolumetricFogFrag, throwOnInitialError: false);

                if (logProgress) Game_Engine.Core.Log.Info("[Shader] taa");
                TaaResolve = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.TaaResolveFrag, throwOnInitialError: false);
#if XBOX_UWP
                // Motion-vector TAA (depth fallback inside the resolve when velocity RT fails).
                Optional(ShaderSources.Paths.TaaResolveMVFrag);
#endif
#if XBOX_UWP
                DepthCopy = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.DepthCopyFrag, throwOnInitialError: false);
#else
                DepthCopy = lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, ShaderSources.Paths.DepthCopyFrag);
#endif
            }
            CompileTerrainGBufferShaders(logProgress);
        }
        else if (logProgress)
        {
#if XBOX_UWP
            Game_Engine.Core.Log.Info("[Shader] deferred set skipped"
                + (XboxRenderingRuntime.AttemptDeferredCompile ? " (UseDeferredRendering off?)" : " (compile disabled)"));
#endif
        }
    }

    public void Dispose()
    {
        if (!OwnsResources) return;

        SceneFbo?.Dispose(); SceneFbo = null; SceneW = 0; SceneH = 0;
        GBufferFbo?.Dispose(); GBufferFbo = null; GBufferW = 0; GBufferH = 0;
        SsaoFbo?.Dispose(); SsaoFbo = null;
        SsaoBlurFbo?.Dispose(); SsaoBlurFbo = null;
        SsrFbo?.Dispose(); SsrFbo = null;
        VolFogFbo?.Dispose(); VolFogFbo = null;
        TaaHistoryFbo?.Dispose(); TaaHistoryFbo = null;
        TaaTempFbo?.Dispose(); TaaTempFbo = null;
        DofTempFbo?.Dispose(); DofTempFbo = null;
        DofOutFbo?.Dispose(); DofOutFbo = null;
        FxaaFbo?.Dispose(); FxaaFbo = null;
        EffectTargets?.Dispose(); EffectTargets = null;
        TaaState?.Dispose(); TaaState = null;
        Gtao?.Dispose(); Gtao = null;
        SsrHiZ?.Dispose(); SsrHiZ = null;
        Fsr?.Dispose(); Fsr = null;
        ForwardMsaa?.Dispose(); ForwardMsaa = null;
        ForwardVelocity?.Dispose(); ForwardVelocity = null;
        Clusters?.Dispose(); Clusters = null;
        DecalGBuffer?.Dispose(); DecalGBuffer = null;
        GBufferHasVelocity = false;

        if (_gl != null)
        {
            if (ProbeCaptureDepthRbo != 0) { _gl.DeleteRenderbuffer(ProbeCaptureDepthRbo); ProbeCaptureDepthRbo = 0; }
            if (ProbeCaptureFbo != 0) { _gl.DeleteFramebuffer(ProbeCaptureFbo); ProbeCaptureFbo = 0; }
            ProbeCaptureSize = 0;
        }

        GpuTimers?.Dispose(); GpuTimers = null;
        Canvas?.Dispose(); Canvas = null;
        TiledLights?.Dispose(); TiledLights = null;
        LocalShadows?.Dispose(); LocalShadows = null;
        Bloom?.Dispose(); Bloom = null;
        Decals?.Dispose(); Decals = null;
        CascadedShadow?.Dispose(); CascadedShadow = null;
        Shadow?.Dispose(); Shadow = null;
        Cache?.Dispose(); Cache = null;
        FsQuad?.Dispose(); FsQuad = null;

        // GlobalUniforms owns the per-context UBOs (FrameGlobals, LightingGlobals, BoneGlobals).
        Globals?.Dispose();
        Globals = null;

        // ShaderLibrary owns and deletes every ShaderProgram compiled for this GL context.
        Shaders?.Dispose();
        Shaders = null;

        Standard = Depth = Sky = Terrain = Particle = Water = null;
        PlanetTerrain = PlanetWater = PlanetWaterfall = PlanetAtmosphere = PlanetRings = PlanetCloud = PlanetForestCanopy = PostProcess = DepthOfField = null;
        GBuffer = DeferredLight = Ssao = SsaoBlur = Ssr = VolFog = TaaResolve = DepthCopy = null;
        _terrainGBuffer = _planetTerrainGBuffer = null;
        Grid = Wireframe = null;
        BloomShader = ExposureShader = DecalShader = Fxaa = null;
    }
}
