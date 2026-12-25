#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;

namespace Game_Engine.Core.Rendering;

/// <summary>Named quality presets. <see cref="Custom"/> means the values were edited by hand.</summary>
public enum QualityLevel { Low, Medium, High, Ultra, Custom }

/// <summary>Platforms that can carry their own quality tier (like one URP asset per platform).</summary>
public enum QualityPlatform { Desktop, Android, Xbox }

/// <summary>
/// SSAO cap applied on top of the post-processing volumes: <see cref="Off"/> disables it, <see cref="Low"/> /
/// <see cref="Medium"/> cap the kernel at 8 / 16 samples, <see cref="High"/> keeps the volume's values.
/// </summary>
public enum SsaoQuality { Off, Low, Medium, High }

/// <summary>
/// Lighting color space. <see cref="Gamma"/> lights sRGB values directly (legacy look);
/// <see cref="Linear"/> decodes color textures/uniforms to linear, lights in linear and encodes to sRGB on present.
/// </summary>
public enum RenderColorSpace { Gamma, Linear }

/// <summary>
/// Temporal AA resolve. <see cref="Legacy"/> reprojects from depth with a min/max clamp (the pre-velocity-buffer look);
/// <see cref="MotionVectors"/> uses the velocity buffer, Catmull-Rom history, variance clipping and disocclusion rejection.
/// </summary>
public enum TaaMode { Legacy, MotionVectors }

/// <summary>Screen-space ambient occlusion technique used when the tier and a volume enable AO.</summary>
public enum AmbientOcclusionMethod { Ssao, Gtao }

/// <summary>Screen-space reflection tracer: <see cref="Legacy"/> linear march, <see cref="HiZ"/> depth-pyramid tracing.</summary>
public enum SsrMode { Legacy, HiZ }

/// <summary>Filter used to resample a render-scaled scene to the output size.</summary>
public enum UpscaleFilter { Bilinear, Fsr1 }

/// <summary>
/// Per-project quality options (shadows, render scale, frame pacing). Persisted inside
/// <c>ProjectSettings/rendering.json</c> by <see cref="ProjectRenderingSettings"/>, so the
/// standalone player picks them up through the same copy/install path as the deferred flag.
/// All helpers here are GL-free so the logic stays unit-testable.
/// </summary>
public sealed class ProjectQualitySettings
{
    public const int MinShadowResolution = 256;
    public const int MaxShadowResolution = 4096;
    public const float MinRenderScale = 0.5f;
    public const float MaxRenderScale = 2f;
    public const int MaxTargetFrameRate = 500;

    public QualityLevel Level { get; set; } = QualityLevel.Medium;

    /// <summary>Master switch for real-time shadows in the Game View and player.</summary>
    public bool ShadowsEnabled { get; set; } = true;

    /// <summary>Upper bound for any light's <see cref="Light.ShadowResolution"/> (per cascade).</summary>
    public int ShadowResolutionCap { get; set; } = 1024;

    /// <summary>Upper bound for any light's <see cref="Light.CascadeCount"/> (1-4).</summary>
    public int MaxCascades { get; set; } = 4;

    /// <summary>Scene render-target scale relative to the viewport (0.5-2.0). UI stays at native resolution.</summary>
    public float RenderScale { get; set; } = 1f;

    /// <summary>Pace frames to the display (60 Hz tick). Off lets the frame cap (or nothing) drive the tick.</summary>
    public bool VSync { get; set; } = true;

    /// <summary>Frame-rate cap in frames per second. 0 = no cap.</summary>
    public int TargetFrameRate { get; set; }

    /// <summary>Not preset-controlled. Projects without the key load as <see cref="RenderColorSpace.Gamma"/>.</summary>
    public RenderColorSpace ColorSpace { get; set; } = RenderColorSpace.Gamma;

    // ── Tier caps (not preset-controlled; defaults keep the pre-tier behaviour) ──

    public const int MaxMipLimit = 3;
    public const int MinTextureSizeCap = 64;
    public const int MaxTextureSizeCap = 16384;
    public const float MinLodBias = 0.25f;
    public const float MaxLodBias = 4f;
    public const float MaxShadowDistanceCap = 5000f;
    public const int MaxVolumetricFogSteps = 128;

    /// <summary>
    /// MSAA sample count (1, 2, 4 or 8) for the forward path's off-screen scene target (resolved before post).
    /// The deferred path ignores it; clamped to the driver's <c>GL_MAX_SAMPLES</c>.
    /// </summary>
    public int MsaaSamples { get; set; } = 1;

    // ── Milestone 3 (temporal / scale). Defaults keep the previous look; new projects get ApplyModernDefaults. ──

    public const int MaxVisibleLightsCap = 1024;
    public const int MaxLightsPerClusterCap = 64;
    public const float MinDynamicScale = 0.25f;

    /// <summary>Temporal AA resolve used when TAA is on.</summary>
    public TaaMode TemporalAA { get; set; } = TaaMode.Legacy;

    /// <summary>Allow TAA on the forward path (needs an off-screen scene; Xbox deferred uses the G-buffer velocity target).</summary>
    public bool TaaForwardPath { get; set; }

    /// <summary>Allow TAA while planets are in the scene (they write motion vectors in the G-buffer).</summary>
    public bool TaaOnPlanets { get; set; }

    /// <summary>
    /// Redraw wind vegetation, clouds and water into the velocity buffer so motion-vector TAA ghosts less on them.
    /// Draws that geometry a second time every frame, so it is off by default, also for new projects.
    /// </summary>
    public bool MotionVectorOverlays { get; set; }

    /// <summary>AO technique. GTAO adds specular occlusion and temporal accumulation; SSAO is the legacy hemisphere kernel.</summary>
    public AmbientOcclusionMethod AoMethod { get; set; } = AmbientOcclusionMethod.Ssao;

    /// <summary>SSR tracer when SSR is on.</summary>
    public SsrMode SsrMode { get; set; } = SsrMode.Legacy;

    /// <summary>Upscaler for a render scale below 1 (and dynamic resolution).</summary>
    public UpscaleFilter Upscaler { get; set; } = UpscaleFilter.Bilinear;

    /// <summary>FSR1 RCAS sharpness, 0 (off) to 1 (strongest).</summary>
    public float FsrSharpness { get; set; } = 0.8f;

    /// <summary>Scale the render resolution between the min/max scale to hold <see cref="DynamicResolutionTargetMs"/>.</summary>
    public bool DynamicResolution { get; set; }

    /// <summary>Lowest dynamic scale (multiplies <see cref="RenderScale"/>).</summary>
    public float DynamicResolutionMinScale { get; set; } = 0.6f;

    /// <summary>Highest dynamic scale (multiplies <see cref="RenderScale"/>).</summary>
    public float DynamicResolutionMaxScale { get; set; } = 1f;

    /// <summary>GPU frame-time budget in ms. 0 derives it from the frame cap / VSync interval.</summary>
    public float DynamicResolutionTargetMs { get; set; }

    /// <summary>3D clustered point/spot lighting shared by deferred, forward, particles and fog (off = legacy tiles + per-object lists).</summary>
    public bool ClusteredLighting { get; set; }

    /// <summary>Point/spot lights considered per view on the clustered path.</summary>
    public int MaxVisibleLights { get; set; } = 512;

    /// <summary>Lights stored per cluster on the clustered path (extra lights in a crowded cluster are dropped, weakest last).</summary>
    public int MaxLightsPerCluster { get; set; } = 32;

    /// <summary>Size local shadow atlas tiles from each light's screen coverage instead of one fixed tile size.</summary>
    public bool DynamicShadowResolution { get; set; }

    /// <summary>Reuse a local light's shadow tile while the light and nearby geometry stay still.</summary>
    public bool CacheStaticShadows { get; set; }

    /// <summary>
    /// Deferred path: projected decals write albedo and roughness into the G-buffer before lighting (lit, shadowed).
    /// Off keeps the legacy unlit alpha-blended pass over the lit scene.
    /// </summary>
    public bool GBufferDecals { get; set; }

    /// <summary>Directional shadow distance in world units. 0 keeps the engine default (160 desktop, 120 Xbox).</summary>
    public float ShadowDistance { get; set; }

    /// <summary>Longest edge for material textures (larger ones skip their top mips). 0 = no cap.</summary>
    public int MaxTextureSize { get; set; }

    /// <summary>Material texture mip limit: 0 full resolution, 1 half, 2 quarter, 3 eighth (Unity "Texture Quality").</summary>
    public int TextureMipLimit { get; set; }

    /// <summary>LOD distance multiplier: above 1 keeps detailed meshes further away, below 1 switches sooner.</summary>
    public float LodBias { get; set; } = 1f;

    /// <summary>Point/spot lights per object on the forward path (1-8).</summary>
    public int MaxLightsPerObject { get; set; } = ForwardLightSelector.MaxPerObject;

    /// <summary>Shadowed spot lights in the local shadow atlas. -1 derives it from <see cref="ShadowResolutionCap"/>.</summary>
    public int MaxShadowedSpotLights { get; set; } = -1;

    /// <summary>
    /// Shadowed point lights in the local shadow atlas: 0-2 with the fixed atlas, 0-5 with
    /// <see cref="DynamicShadowResolution"/> on desktop. -1 derives it from <see cref="ShadowResolutionCap"/>.
    /// </summary>
    public int MaxShadowedPointLights { get; set; } = -1;

    public SsaoQuality Ssao { get; set; } = SsaoQuality.High;

    /// <summary>When false, screen-space reflections stay off even if a volume enables them.</summary>
    public bool AllowSsr { get; set; } = true;

    public bool AllowBloom { get; set; } = true;

    public bool AllowVolumetricFog { get; set; } = true;

    /// <summary>Ray-march step cap for volumetric fog. 0 = use the volume's step count.</summary>
    public int VolumetricFogMaxSteps { get; set; }

    public const int MaxFogLocalLightsCap = 16;

    /// <summary>
    /// Volumetric fog in-scattering from clustered point/spot lights: lights evaluated per ray-march sample
    /// (on at most <see cref="Temporal.FogLocalLights.MaxSamples"/> samples per ray). 0 = off (sun-only fog).
    /// Needs <see cref="ClusteredLighting"/>.
    /// </summary>
    public int VolumetricFogLocalLights { get; set; }

    public bool AllowTaa { get; set; } = true;

    /// <summary>
    /// When false the optional post effects (bloom, SSAO, SSR, TAA, depth of field, volumetric fog, vignette,
    /// auto exposure) are disabled. Tone mapping, color grading and FXAA still run so the look is kept.
    /// </summary>
    public bool AllowPostProcessing { get; set; } = true;

    public bool AllowMotionBlur { get; set; } = true;

    public bool AllowSunShafts { get; set; } = true;

    /// <summary>
    /// Run a small default set (bloom, ambient occlusion, temporal AA) when no authored post-processing volume is
    /// active: there is none, or only the one the planet player brings. Off by default: without it such a scene runs
    /// no ambient occlusion, reflections, volumetric fog or temporal AA, whatever the tier allows.
    /// </summary>
    public bool DefaultPostEffects { get; set; }

    // ── Per-platform overrides ──

    Dictionary<QualityPlatform, ProjectQualitySettings> _overrides = new();

    /// <summary>Platforms with their own tier. Others use these (base) settings.</summary>
    public IEnumerable<QualityPlatform> OverriddenPlatforms => _overrides.Keys;

    /// <summary>The platform's own tier, or null when it uses the base settings.</summary>
    public ProjectQualitySettings? GetOverride(QualityPlatform platform)
        => _overrides.TryGetValue(platform, out var s) ? s : null;

    /// <summary>Give <paramref name="platform"/> its own tier (a copy is stored) or, with null, return it to the base settings.</summary>
    public void SetOverride(QualityPlatform platform, ProjectQualitySettings? tier)
    {
        if (tier == null) { _overrides.Remove(platform); return; }
        var copy = tier.Clone();
        copy._overrides.Clear();
        copy.ColorSpace = ColorSpace;
        _overrides[platform] = copy;
    }

    /// <summary>Flat settings in effect on <paramref name="platform"/>: its tier when it has one, else the base values.</summary>
    public ProjectQualitySettings ResolveFor(QualityPlatform platform)
    {
        var source = GetOverride(platform) ?? this;
        var r = (ProjectQualitySettings)source.MemberwiseClone();
        r._overrides = new Dictionary<QualityPlatform, ProjectQualitySettings>();
        r.ColorSpace = ColorSpace;
        r.Normalize();
        return r;
    }

    /// <summary>
    /// Recommended starting tier when a platform override is first enabled. Android trades resolution and
    /// screen-space effects for frame time; Xbox mirrors the Series S deferred budget the renderer enforces
    /// (2-cascade CSM clamp ≤512, 120 m shadows, 16-sample SSAO, 1080p internal + FSR1).
    /// </summary>
    public static ProjectQualitySettings CreatePlatformDefaults(QualityPlatform platform, ProjectQualitySettings? baseline = null)
    {
        var s = (baseline ?? CreatePreset(QualityLevel.Medium)).ResolveFor(QualityPlatform.Desktop);
        switch (platform)
        {
            case QualityPlatform.Android:
                s.ShadowsEnabled = true; s.ShadowResolutionCap = 1024; s.MaxCascades = 2; s.ShadowDistance = 60f;
                s.RenderScale = 0.85f; s.VSync = true; s.TargetFrameRate = 0; s.MsaaSamples = 1;
                s.MaxTextureSize = 2048; s.TextureMipLimit = 0; s.LodBias = 0.75f;
                s.MaxLightsPerObject = 4; s.MaxShadowedSpotLights = 1; s.MaxShadowedPointLights = 0;
                s.Ssao = SsaoQuality.Low; s.AllowSsr = false; s.AllowBloom = true;
                s.AllowVolumetricFog = false; s.VolumetricFogMaxSteps = 16; s.AllowTaa = false; s.AllowPostProcessing = true;
                s.AllowMotionBlur = false; s.AllowSunShafts = false;
                s.MaxVisibleLights = 128; s.MaxLightsPerCluster = 16; s.VolumetricFogLocalLights = 0;
                if (s.TemporalAA == TaaMode.MotionVectors) s.Upscaler = UpscaleFilter.Fsr1;
                break;
            case QualityPlatform.Xbox:
                s.ShadowsEnabled = true; s.ShadowResolutionCap = 512; s.MaxCascades = 2; s.ShadowDistance = 120f;
                s.RenderScale = 1f; s.MsaaSamples = 1;
                s.MaxTextureSize = 0; s.TextureMipLimit = 0; s.LodBias = 1f;
                s.MaxLightsPerObject = ForwardLightSelector.MaxPerObject; s.MaxShadowedSpotLights = 1; s.MaxShadowedPointLights = 0;
                s.Ssao = SsaoQuality.Medium; s.AllowSsr = true; s.AllowBloom = true;
                s.AllowVolumetricFog = true; s.VolumetricFogMaxSteps = 0; s.AllowTaa = true; s.AllowPostProcessing = true;
                s.AllowMotionBlur = true; s.AllowSunShafts = true;
                s.MaxVisibleLights = 256; s.MaxLightsPerCluster = 24;
                s.VolumetricFogLocalLights = Math.Min(s.VolumetricFogLocalLights, 4);
                s.TaaOnPlanets = true;
                s.TaaForwardPath = true;
                s.MotionVectorOverlays = true;
                s.Upscaler = UpscaleFilter.Fsr1;
                s.DynamicResolution = true;
                break;
        }
        s.RefreshLevelFromValues();
        return s;
    }

    /// <summary>The platform this binary runs on (player builds) — the editor reports <see cref="QualityPlatform.Desktop"/>.</summary>
    public static QualityPlatform RuntimePlatform =>
#if ANDROID
        QualityPlatform.Android;
#elif XBOX_UWP
        QualityPlatform.Xbox;
#else
        QualityPlatform.Desktop;
#endif

    static QualityPlatform s_activePlatform = RuntimePlatform;

    /// <summary>Platform whose tier <see cref="Current"/> resolves to: the runtime platform, or the editor's preview choice.</summary>
    public static QualityPlatform ActivePlatform => s_activePlatform;

    /// <summary>Editor preview: resolve <see cref="Current"/> as if running on <paramref name="platform"/>.</summary>
    public static void SetPreviewPlatform(QualityPlatform platform)
    {
        if (s_activePlatform == platform) return;
        s_activePlatform = platform;
        s_current = s_authored.ResolveFor(platform);
        Changed?.Invoke();
    }

    /// <summary>True when the active project renders in <see cref="RenderColorSpace.Linear"/>.</summary>
    public static bool LinearActive => s_current.ColorSpace == RenderColorSpace.Linear;

    // ── Runtime instance ──

    static ProjectQualitySettings s_authored = CreatePreset(QualityLevel.Medium);
    static ProjectQualitySettings s_current = CreatePreset(QualityLevel.Medium);

    /// <summary>
    /// Flat settings in effect for the open project (or the player's installed project) on <see cref="ActivePlatform"/>.
    /// Renderer code reads this; it never carries platform overrides.
    /// </summary>
    public static ProjectQualitySettings Current => s_current;

    /// <summary>The project's settings as saved: base values plus per-platform overrides. Editors edit this.</summary>
    public static ProjectQualitySettings Authored => s_authored;

    /// <summary>Raised after <see cref="SetCurrent"/> replaces the active settings.</summary>
    public static event Action? Changed;

    public static void SetCurrent(ProjectQualitySettings settings)
    {
        var copy = settings.Clone();
        copy.Normalize();
        s_authored = copy;
        s_current = copy.ResolveFor(s_activePlatform);
        Changed?.Invoke();
    }

    // ── Presets ──

    public static ProjectQualitySettings CreatePreset(QualityLevel level)
    {
        var s = new ProjectQualitySettings();
        s.ApplyPreset(level);
        return s;
    }

    /// <summary>Overwrite every preset-controlled field. <see cref="QualityLevel.Custom"/> only changes <see cref="Level"/>.</summary>
    public void ApplyPreset(QualityLevel level)
    {
        Level = level;
        switch (level)
        {
            case QualityLevel.Low:
                ShadowsEnabled = true; ShadowResolutionCap = 512; MaxCascades = 2;
                RenderScale = 0.75f; VSync = true; TargetFrameRate = 0;
                break;
            case QualityLevel.Medium:
                ShadowsEnabled = true; ShadowResolutionCap = 1024; MaxCascades = 4;
                RenderScale = 1f; VSync = true; TargetFrameRate = 0;
                break;
            case QualityLevel.High:
                ShadowsEnabled = true; ShadowResolutionCap = 2048; MaxCascades = 4;
                RenderScale = 1f; VSync = true; TargetFrameRate = 0;
                break;
            case QualityLevel.Ultra:
                ShadowsEnabled = true; ShadowResolutionCap = 4096; MaxCascades = 4;
                RenderScale = 1f; VSync = true; TargetFrameRate = 0;
                break;
        }
    }

    /// <summary>True when every preset-controlled field equals <paramref name="level"/>'s values.</summary>
    public bool MatchesPreset(QualityLevel level)
    {
        if (level == QualityLevel.Custom) return false;
        var p = CreatePreset(level);
        return ShadowsEnabled == p.ShadowsEnabled
               && ShadowResolutionCap == p.ShadowResolutionCap
               && MaxCascades == p.MaxCascades
               && MathF.Abs(RenderScale - p.RenderScale) < 0.001f
               && VSync == p.VSync
               && TargetFrameRate == p.TargetFrameRate;
    }

    /// <summary>Set <see cref="Level"/> to the matching preset, or <see cref="QualityLevel.Custom"/>.</summary>
    public void RefreshLevelFromValues()
    {
        for (var l = QualityLevel.Low; l < QualityLevel.Custom; l++)
        {
            if (MatchesPreset(l)) { Level = l; return; }
        }
        Level = QualityLevel.Custom;
    }

    /// <summary>
    /// Milestone 3 feature defaults for brand-new projects (motion-vector TAA on forward and planets, GTAO, Hi-Z SSR,
    /// FSR1, clustered lighting, screen-sized shadow tiles). Existing projects keep the legacy values.
    /// </summary>
    public void ApplyModernDefaults()
    {
        TemporalAA = TaaMode.MotionVectors;
        TaaForwardPath = true;
        TaaOnPlanets = true;
        AoMethod = AmbientOcclusionMethod.Gtao;
        SsrMode = SsrMode.HiZ;
        Upscaler = UpscaleFilter.Fsr1;
        ClusteredLighting = true;
        VolumetricFogLocalLights = 8;
        DynamicShadowResolution = true;
        GBufferDecals = true;
    }

    /// <summary>Deep copy (platform overrides included).</summary>
    public ProjectQualitySettings Clone()
    {
        var c = (ProjectQualitySettings)MemberwiseClone();
        c._overrides = new Dictionary<QualityPlatform, ProjectQualitySettings>();
        foreach (var kv in _overrides) c._overrides[kv.Key] = kv.Value.Clone();
        return c;
    }

    /// <summary>Clamp every field into its supported range.</summary>
    public void Normalize()
    {
        ShadowResolutionCap = Math.Clamp(ShadowResolutionCap, MinShadowResolution, MaxShadowResolution);
        MaxCascades = Math.Clamp(MaxCascades, 1, 4);
        RenderScale = float.IsFinite(RenderScale) ? Math.Clamp(RenderScale, MinRenderScale, MaxRenderScale) : 1f;
        TargetFrameRate = Math.Clamp(TargetFrameRate, 0, MaxTargetFrameRate);
        if (!Enum.IsDefined(Level)) Level = QualityLevel.Custom;
        if (!Enum.IsDefined(ColorSpace)) ColorSpace = RenderColorSpace.Gamma;

        MsaaSamples = MsaaSamples >= 8 ? 8 : MsaaSamples >= 4 ? 4 : MsaaSamples >= 2 ? 2 : 1;
        ShadowDistance = float.IsFinite(ShadowDistance) && ShadowDistance > 0f ? Math.Clamp(ShadowDistance, 1f, MaxShadowDistanceCap) : 0f;
        MaxTextureSize = MaxTextureSize <= 0 ? 0 : Math.Clamp(MaxTextureSize, MinTextureSizeCap, MaxTextureSizeCap);
        TextureMipLimit = Math.Clamp(TextureMipLimit, 0, MaxMipLimit);
        LodBias = float.IsFinite(LodBias) ? Math.Clamp(LodBias, MinLodBias, MaxLodBias) : 1f;
        MaxLightsPerObject = Math.Clamp(MaxLightsPerObject, 1, ForwardLightSelector.MaxPerObject);
        MaxShadowedSpotLights = MaxShadowedSpotLights < 0 ? -1 : Math.Min(MaxShadowedSpotLights, LocalShadowPlanner.MaxTilesDesktop);
        MaxShadowedPointLights = MaxShadowedPointLights < 0 ? -1 : Math.Min(MaxShadowedPointLights, LocalShadowPlanner.MaxTilesDesktop / LocalShadowPlanner.TilesPerPoint);
        if (!Enum.IsDefined(Ssao)) Ssao = SsaoQuality.High;
        VolumetricFogMaxSteps = VolumetricFogMaxSteps <= 0 ? 0 : Math.Clamp(VolumetricFogMaxSteps, 4, MaxVolumetricFogSteps);
        VolumetricFogLocalLights = Math.Clamp(VolumetricFogLocalLights, 0, MaxFogLocalLightsCap);

        if (!Enum.IsDefined(TemporalAA)) TemporalAA = TaaMode.Legacy;
        if (!Enum.IsDefined(AoMethod)) AoMethod = AmbientOcclusionMethod.Ssao;
        if (!Enum.IsDefined(SsrMode)) SsrMode = SsrMode.Legacy;
        if (!Enum.IsDefined(Upscaler)) Upscaler = UpscaleFilter.Bilinear;
        FsrSharpness = float.IsFinite(FsrSharpness) ? Math.Clamp(FsrSharpness, 0f, 1f) : 0.8f;
        DynamicResolutionMinScale = float.IsFinite(DynamicResolutionMinScale) ? Math.Clamp(DynamicResolutionMinScale, MinDynamicScale, 1f) : 0.6f;
        DynamicResolutionMaxScale = float.IsFinite(DynamicResolutionMaxScale)
            ? Math.Clamp(DynamicResolutionMaxScale, DynamicResolutionMinScale, 1f) : 1f;
        DynamicResolutionTargetMs = float.IsFinite(DynamicResolutionTargetMs) && DynamicResolutionTargetMs > 0f
            ? Math.Clamp(DynamicResolutionTargetMs, 2f, 100f) : 0f;
        MaxVisibleLights = Math.Clamp(MaxVisibleLights, 1, MaxVisibleLightsCap);
        MaxLightsPerCluster = Math.Clamp(MaxLightsPerCluster, 1, MaxLightsPerClusterCap);

        foreach (var kv in _overrides)
        {
            kv.Value._overrides.Clear();
            kv.Value.ColorSpace = ColorSpace;
            kv.Value.Normalize();
        }
    }

    // ── Tier application (GL-free) ──

    /// <summary>
    /// Clamp a blended post-processing snapshot to this tier (call on the per-frame copy from
    /// <see cref="PostProcessVolume.SampleBlended"/>, never on a volume).
    /// </summary>
    public void ApplyPostLimits(PostProcessSettings? p)
    {
        if (p == null) return;
        if (!AllowPostProcessing)
        {
            p.BloomEnabled = false;
            p.SSAOEnabled = false;
            p.SSREnabled = false;
            p.TAAEnabled = false;
            p.DepthOfFieldEnabled = false;
            p.VolumetricFogEnabled = false;
            p.VignetteEnabled = false;
            p.AutoExposureEnabled = false;
            p.SharpenEnabled = false;
            p.ChromaticAberrationEnabled = false;
            p.FilmGrainEnabled = false;
            p.MotionBlurEnabled = false;
            p.SunShaftsEnabled = false;
        }
        if (!AllowMotionBlur) p.MotionBlurEnabled = false;
        if (!AllowSunShafts) p.SunShaftsEnabled = false;
        if (!AllowBloom) p.BloomEnabled = false;
        if (!AllowSsr) p.SSREnabled = false;
        if (!AllowTaa) p.TAAEnabled = false;
        if (!AllowVolumetricFog) p.VolumetricFogEnabled = false;
        if (VolumetricFogMaxSteps > 0) p.VolumetricFogSteps = Math.Min(p.VolumetricFogSteps, VolumetricFogMaxSteps);
        switch (Ssao)
        {
            case SsaoQuality.Off: p.SSAOEnabled = false; break;
            case SsaoQuality.Low: p.SSAOSamples = Math.Min(p.SSAOSamples, 8); break;
            case SsaoQuality.Medium: p.SSAOSamples = Math.Min(p.SSAOSamples, 16); break;
        }
    }

    [ThreadStatic] static PostProcessSettings? s_defaultPost;

    /// <summary>
    /// Post effects for a play-view frame: the blended volumes, else the default set when
    /// <see cref="DefaultPostEffects"/> is on, limited to this tier. Null when nothing asks for effects.
    /// </summary>
    public PostProcessSettings? ResolvePost(System.Numerics.Vector3 cameraWorldPos)
    {
        var post = PostProcessVolume.SampleBlended(cameraWorldPos);
        bool engineVolume = post != null && PostProcessVolume.GetActive()?.IsEngineDefault == true;
        bool fromDefaults = DefaultPostEffects && (post == null || engineVolume);
        if (fromDefaults)
        {
            if (post == null)
            {
                post = s_defaultPost ??= new PostProcessSettings();
                post.BloomEnabled = true;
                post.BloomThreshold = 1f;
                post.BloomIntensity = 0.35f;
            }
            post.SSAOEnabled = true;
            post.SSAOSamples = 16;
            post.SSAOIntensity = 1f;
            post.TAAEnabled = true;
        }
        var requested = PostEffectsStatus.EffectsOf(post);
        ApplyPostLimits(post);
        PostEffectsStatus.Set(post != null, fromDefaults, engineVolume, requested, PostEffectsStatus.EffectsOf(post));
        return post;
    }

    /// <summary>Engine default directional shadow distance on <paramref name="platform"/> (what the renderer used before tiers).</summary>
    public static float DefaultShadowDistance(QualityPlatform platform) => platform == QualityPlatform.Xbox ? 120f : 160f;

    /// <summary>Directional shadow distance for the active platform: <see cref="ShadowDistance"/> or the engine default.</summary>
    public float EffectiveShadowDistance(QualityPlatform platform)
        => ShadowDistance > 0f ? ShadowDistance : DefaultShadowDistance(platform);

    /// <summary>GPU frame budget for dynamic resolution: <see cref="DynamicResolutionTargetMs"/>, else the frame cap, else 60 Hz.</summary>
    public float DynamicResolutionBudgetMs()
    {
        if (DynamicResolutionTargetMs > 0f && float.IsFinite(DynamicResolutionTargetMs)) return DynamicResolutionTargetMs;
        if (TargetFrameRate > 0) return 1000f / Math.Min(TargetFrameRate, MaxTargetFrameRate);
        return 1000f / 60f;
    }

    /// <summary>Forward lights per object under this tier, never above <paramref name="shaderMax"/>.</summary>
    public int EffectiveLightsPerObject(int shaderMax) => Math.Clamp(MaxLightsPerObject, 1, Math.Max(1, shaderMax));

    /// <summary>LOD selection distance: the true distance divided by <see cref="LodBias"/>.</summary>
    public float LodDistance(float distance)
        => distance / (float.IsFinite(LodBias) ? Math.Clamp(LodBias, MinLodBias, MaxLodBias) : 1f);

    /// <summary>True when material textures may be reduced (a mip limit or size cap is set).</summary>
    public bool LimitsTextures => TextureMipLimit > 0 || MaxTextureSize > 0;

    /// <summary>
    /// Top mips to drop for a <paramref name="width"/>×<paramref name="height"/> texture with <paramref name="levelCount"/>
    /// levels: the mip limit, then more until the longest edge fits <see cref="MaxTextureSize"/>. Keeps at least one level.
    /// </summary>
    public int TextureSkipLevels(int width, int height, int levelCount)
    {
        int last = Math.Max(0, levelCount - 1);
        int skip = Math.Min(TextureMipLimit, last);
        if (MaxTextureSize > 0)
        {
            while (skip < last && Math.Max(Math.Max(1, width >> skip), Math.Max(1, height >> skip)) > MaxTextureSize)
                skip++;
        }
        return skip;
    }

    // ── Color space helpers ──

    /// <summary>sRGB transfer decode of one channel (0-1).</summary>
    public static float SrgbToLinear(float c)
    {
        if (!(c > 0f)) return 0f;
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    /// <summary>sRGB transfer encode of one channel (0-1, linear values above 1 extrapolate).</summary>
    public static float LinearToSrgb(float c)
    {
        if (!(c > 0f)) return 0f;
        return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
    }

    /// <summary>Byte color to shader RGB: plain /255 in Gamma, sRGB-decoded in Linear.</summary>
    public static System.Numerics.Vector3 ColorToShader(byte r, byte g, byte b) => ColorToShader(r, g, b, LinearActive);

    public static System.Numerics.Vector3 ColorToShader(byte r, byte g, byte b, bool linear)
    {
        var v = new System.Numerics.Vector3(r / 255f, g / 255f, b / 255f);
        return linear ? new System.Numerics.Vector3(SrgbToLinear(v.X), SrgbToLinear(v.Y), SrgbToLinear(v.Z)) : v;
    }

    /// <summary>Authored 0-1 RGB to shader RGB (identity in Gamma). HDR intensity above 1 is kept as a multiplier.</summary>
    public static System.Numerics.Vector3 ColorToShader(System.Numerics.Vector3 srgb) => ColorToShader(srgb, LinearActive);

    public static System.Numerics.Vector3 ColorToShader(System.Numerics.Vector3 srgb, bool linear)
    {
        if (!linear) return srgb;
        float m = MathF.Max(srgb.X, MathF.Max(srgb.Y, srgb.Z));
        if (m <= 1f) return new System.Numerics.Vector3(SrgbToLinear(srgb.X), SrgbToLinear(srgb.Y), SrgbToLinear(srgb.Z));
        var n = srgb / m;
        return new System.Numerics.Vector3(SrgbToLinear(n.X), SrgbToLinear(n.Y), SrgbToLinear(n.Z)) * m;
    }

    // ── Pure helpers ──

    /// <summary>Clamp a requested shadow-map resolution to [<see cref="MinShadowResolution"/>, cap].</summary>
    public static int ClampShadowResolution(int requested, int cap)
    {
        int hi = Math.Clamp(cap, MinShadowResolution, MaxShadowResolution);
        if (requested <= 0) requested = hi;
        return Math.Clamp(requested, MinShadowResolution, hi);
    }

    /// <summary>Per-cascade resolution for a light under this project's cap.</summary>
    public int EffectiveShadowResolution(int lightRequested) => ClampShadowResolution(lightRequested, ShadowResolutionCap);

    /// <summary>Cascade count for a light under this project's cap.</summary>
    public int EffectiveCascadeCount(int lightRequested) => Math.Clamp(lightRequested, 1, Math.Clamp(MaxCascades, 1, 4));

    /// <summary>Clamp a light's cascade split lambda (0 = uniform, 1 = logarithmic).</summary>
    public static float ClampSplitLambda(float lambda) => float.IsFinite(lambda) ? Math.Clamp(lambda, 0f, 1f) : 0.75f;

    /// <summary>True when the main light should render a shadow pass this frame.</summary>
    public bool ShouldRenderShadows(Light? mainLight) => ShadowsEnabled && (mainLight == null || mainLight.CastShadows);

    /// <summary>
    /// Point/spot shadow budget derived from the shadow switch and resolution cap: how many spot and
    /// point lights may cast shadows and the per-tile resolution of the 4×4 local shadow atlas.
    /// </summary>
    public void LocalShadowBudget(out int maxSpot, out int maxPoint, out int tileResolution)
    {
        if (!ShadowsEnabled)
        {
            maxSpot = 0; maxPoint = 0; tileResolution = 0;
            return;
        }
        int cap = Math.Clamp(ShadowResolutionCap, MinShadowResolution, MaxShadowResolution);
        if (cap <= 512) { maxSpot = 1; maxPoint = 0; tileResolution = 256; }
        else if (cap <= 1024) { maxSpot = 2; maxPoint = 1; tileResolution = 512; }
        else if (cap <= 2048) { maxSpot = 4; maxPoint = 2; tileResolution = 512; }
        else { maxSpot = 4; maxPoint = 2; tileResolution = 1024; }
        if (MaxShadowedSpotLights >= 0) maxSpot = MaxShadowedSpotLights;
        if (MaxShadowedPointLights >= 0) maxPoint = Math.Min(MaxShadowedPointLights, LocalShadowPlanner.MaxTiles / LocalShadowPlanner.TilesPerPoint);
    }

    /// <summary>Scale a pixel dimension by <paramref name="renderScale"/> (clamped), never below 1.</summary>
    public static int ScaledDimension(int pixels, float renderScale)
    {
        float s = float.IsFinite(renderScale) ? Math.Clamp(renderScale, MinRenderScale, MaxRenderScale) : 1f;
        return Math.Max(1, (int)MathF.Round(Math.Max(1, pixels) * s));
    }

    /// <summary>
    /// Update/render tick interval for the play views. VSync on paces at 60 Hz (or slower when a cap
    /// is set); off runs at the cap, or as fast as <paramref name="minIntervalMs"/> allows when uncapped.
    /// </summary>
    public static double FrameIntervalMs(bool vsync, int targetFrameRate, double minIntervalMs = 1.0)
    {
        const double displayMs = 1000.0 / 60.0;
        double capMs = targetFrameRate > 0 ? 1000.0 / Math.Min(targetFrameRate, MaxTargetFrameRate) : 0.0;
        double ms = vsync ? Math.Max(displayMs, capMs) : (capMs > 0 ? capMs : minIntervalMs);
        return Math.Max(minIntervalMs, ms);
    }
}
