#nullable enable
using System;
using Game_Engine.Core.Rendering.GPU;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Xbox UWP deferred rollout: compile optional shaders, then clear <see cref="GameRenderPipeline.PreferForward"/>
/// when GBuffer + DeferredLight linked successfully. Override via <c>GAMEENGINE_XBOX_DEFERRED=0|1</c>.
/// Forward remains the fallback when link or G-buffer setup fails.
/// </summary>
public static class XboxRenderingRuntime
{
    /// <summary>Series S internal 3D height when the panel is larger. Present stays at panel size.</summary>
    public const int PreferredInternalHeight = 1080;

    /// <summary>Series S internal 3D width cap matching 1080p.</summary>
    public const int PreferredInternalWidth = 1920;

    /// <summary>When true, <see cref="ViewRenderResources"/> attempts to compile the deferred shader set on Xbox.</summary>
    public static bool AttemptDeferredCompile { get; private set; } = true;

    /// <summary>Debug: keep runtime deferred even if a frame-level fallback would prefer forward.</summary>
    public static bool ForceDeferredRuntime { get; set; }

    /// <summary>Set after shader init on Xbox when GBuffer and DeferredLight both linked.</summary>
    public static bool? DeferredShadersLinked { get; private set; }

    /// <summary>True after a complete G-buffer FBO has been allocated this session.</summary>
    public static bool DeferredFboReady { get; private set; }

    public static void ApplyLaunchOverrides()
    {
#if XBOX_UWP
        string? env = Environment.GetEnvironmentVariable("GAMEENGINE_XBOX_DEFERRED");
        if (string.Equals(env, "0", StringComparison.OrdinalIgnoreCase)
            || string.Equals(env, "false", StringComparison.OrdinalIgnoreCase))
            AttemptDeferredCompile = false;
        else if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            AttemptDeferredCompile = true;
#endif
    }

    public static void NoteDeferredCompileResult(bool gBufferOk, bool deferredLightOk)
    {
#if XBOX_UWP
        DeferredShadersLinked = gBufferOk && deferredLightOk;
#endif
    }

    /// <summary>Record that the live G-buffer FBO is complete so deferred stays the default.</summary>
    public static void NoteGBufferFbo(bool complete)
    {
#if XBOX_UWP
        if (complete) DeferredFboReady = true;
        if (complete && DeferredShadersLinked != false && AttemptDeferredCompile
            && ProjectRenderingSettings.UseDeferredRendering)
            GameRenderPipeline.PreferForward = false;
#endif
    }

    /// <summary>Sets <see cref="GameRenderPipeline.PreferForward"/> from compile results and project settings.</summary>
    public static void SyncPreferForward(ViewRenderResources res)
    {
#if XBOX_UWP
        bool shadersOk = res.GBuffer != null && res.DeferredLight != null;
        NoteDeferredCompileResult(res.GBuffer != null, res.DeferredLight != null);

        if (ForceDeferredRuntime && shadersOk)
        {
            GameRenderPipeline.PreferForward = false;
            return;
        }

        bool useDeferred = ProjectRenderingSettings.UseDeferredRendering
                           && AttemptDeferredCompile
                           && shadersOk;
        // Keep deferred once shaders linked. An incomplete FBO falls back per frame in GameRenderPipeline
        // and must not permanently pin PreferForward.
        if (res.GBufferFbo != null && !res.GBufferFbo.GBufferComplete && !DeferredFboReady)
            useDeferred = false;
        GameRenderPipeline.PreferForward = !useDeferred;
#endif
    }

    /// <summary>
    /// Internal 3D scale for a panel. Caps at 1080p when the swap chain is larger; never uses
    /// <see cref="PlayerFrameState.RenderScale"/> (that letterboxes the menu).
    /// </summary>
    public static float InternalRenderScale(int panelW, int panelH)
    {
        int w = Math.Max(1, panelW);
        int h = Math.Max(1, panelH);
        float scaleW = w > PreferredInternalWidth ? PreferredInternalWidth / (float)w : 1f;
        float scaleH = h > PreferredInternalHeight ? PreferredInternalHeight / (float)h : 1f;
        float scale = Math.Min(scaleW, scaleH);
        return Math.Clamp(scale, ProjectQualitySettings.MinRenderScale, 1f);
    }

    /// <summary>
    /// Xbox GPU timer queries are disabled, so DRS sees CPU frame time. A 16.67 ms budget parks a
    /// ~22 ms planet frame at <c>dynResMinScale</c> 0.6 (576×324 on a 960×540 swapchain).
    /// </summary>
    public const float DynamicResolutionBudgetFloorMs = 1000f / 30f;

    /// <summary>Keep the authored budget when it is already slower than 30 Hz.</summary>
    public static float DynamicResolutionBudgetMs(float authoredBudgetMs)
    {
        float budget = authoredBudgetMs > 0f && float.IsFinite(authoredBudgetMs)
            ? authoredBudgetMs
            : 1000f / 60f;
        return Math.Max(budget, DynamicResolutionBudgetFloorMs);
    }

    /// <summary>
    /// Lowest DRS multiplier on Xbox. A swapchain at or below 720p already is the Series S present
    /// size (QuerySize 960×540); dropping to 0.6 paints a 576×324 G-buffer. Larger panels may scale
    /// down, but not below 720p internal after <see cref="InternalRenderScale"/>.
    /// </summary>
    public static float DynamicResolutionMinScale(int panelW, int panelH, float authoredMin)
    {
        float cap = InternalRenderScale(panelW, panelH);
        float authored = float.IsFinite(authoredMin)
            ? Math.Clamp(authoredMin, ProjectQualitySettings.MinDynamicScale, 1f)
            : 0.6f;
        int w = Math.Max(1, panelW);
        int h = Math.Max(1, panelH);
        // 960×540 / 720p swapchains: DRS must not shrink an already-low internal target.
        if (h <= 720 || w <= 1280)
            return Math.Max(authored, cap);

        // qualityScale is later min'd with InternalRenderScale, so the DRS floor is relative to the panel.
        float minFor720 = 720f / h;
        float minScale = Math.Max(authored, minFor720);
        return Math.Clamp(minScale, ProjectQualitySettings.MinDynamicScale, 1f);
    }

    /// <summary>Runtime DRS limits so a desktop <c>rendering.json</c> cannot keep the 0.6 floor on Xbox.</summary>
    public static void ApplyDynamicResolutionPolicy(
        int panelW, int panelH,
        ref float minScale, ref float maxScale, ref float budgetMs)
    {
        minScale = DynamicResolutionMinScale(panelW, panelH, minScale);
        maxScale = Math.Clamp(maxScale, minScale, 1f);
        budgetMs = DynamicResolutionBudgetMs(budgetMs);
    }

    /// <summary>
    /// True when the camera is inside a planet sky shell. Surface cameras sit near the ground
    /// radius, which is already inside <c>ground + shell height</c>.
    /// </summary>
    public static bool CameraInsidePlanetSkyShell(float camDist, float groundRadius, float shellHeight)
    {
        float ground = MathF.Max(1f, groundRadius);
        float outer = ground + MathF.Max(1f, shellHeight);
        if (!float.IsFinite(camDist) || camDist < 0f) return false;
        return camDist <= outer * 1.02f;
    }

    /// <summary>
    /// Xbox ANGLE has rasterized only a band of the inner atmosphere/cloud sphere, leaving a
    /// faceted sky window. Drawing both sides of the shell fills that window. Desktop keeps
    /// the existing one-sided cull.
    /// </summary>
    public static bool PlanetSkyShellDrawBothSides(bool cameraInsideShell)
    {
#if XBOX_UWP
        return cameraInsideShell;
#else
        _ = cameraInsideShell;
        return false;
#endif
    }

    /// <summary>Conservative Xbox local-shadow budget: at most one spot, no cube shadows, atlas ≤ 1024.</summary>
    public static LocalShadowBudgetInfo ClampLocalShadowBudget(LocalShadowBudgetInfo budget)
    {
        if (!budget.Enabled) return budget;
        int atlas = Math.Min(budget.AtlasSize, 1024);
        atlas = Math.Max(ShadowAtlasPacker.CellsPerSide, atlas);
        return new LocalShadowBudgetInfo
        {
            MaxSpot = Math.Clamp(budget.MaxSpot, 0, 1),
            MaxPoint = 0,
            MaxTiles = budget.MaxTiles,
            AtlasSize = atlas,
            FixedTileSize = Math.Min(budget.FixedTileSize > 0 ? budget.FixedTileSize : 256, atlas / 4),
            Dynamic = budget.Dynamic,
            Cache = budget.Cache,
        };
    }
}
