#nullable enable
using System;
using Game_Engine.Core.Component;

namespace Game_Engine.Core.Rendering;

/// <summary>Named quality presets. <see cref="Custom"/> means the values were edited by hand.</summary>
public enum QualityLevel { Low, Medium, High, Ultra, Custom }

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

    // ── Runtime instance ──

    static ProjectQualitySettings s_current = CreatePreset(QualityLevel.Medium);

    /// <summary>Settings in effect for the open project (or the player's installed project).</summary>
    public static ProjectQualitySettings Current => s_current;

    /// <summary>Raised after <see cref="SetCurrent"/> replaces the active settings.</summary>
    public static event Action? Changed;

    public static void SetCurrent(ProjectQualitySettings settings)
    {
        var copy = settings.Clone();
        copy.Normalize();
        s_current = copy;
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

    public ProjectQualitySettings Clone() => (ProjectQualitySettings)MemberwiseClone();

    /// <summary>Clamp every field into its supported range.</summary>
    public void Normalize()
    {
        ShadowResolutionCap = Math.Clamp(ShadowResolutionCap, MinShadowResolution, MaxShadowResolution);
        MaxCascades = Math.Clamp(MaxCascades, 1, 4);
        RenderScale = float.IsFinite(RenderScale) ? Math.Clamp(RenderScale, MinRenderScale, MaxRenderScale) : 1f;
        TargetFrameRate = Math.Clamp(TargetFrameRate, 0, MaxTargetFrameRate);
        if (!Enum.IsDefined(Level)) Level = QualityLevel.Custom;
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
