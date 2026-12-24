#nullable enable
using System;
using Game_Engine.Core.Component;

namespace Game_Engine.Core.Rendering;

/// <summary>Optional post effects, for reporting which run.</summary>
[Flags]
public enum PostEffect
{
    None = 0,
    Bloom = 1 << 0,
    AmbientOcclusion = 1 << 1,
    Reflections = 1 << 2,
    TemporalAA = 1 << 3,
    Fog = 1 << 4,
    VolumetricFog = 1 << 5,
    DepthOfField = 1 << 6,
    AutoExposure = 1 << 7,
    Vignette = 1 << 8,
    MotionBlur = 1 << 9,
    SunShafts = 1 << 10,
    Sharpen = 1 << 11,
    ChromaticAberration = 1 << 12,
    FilmGrain = 1 << 13,
}

/// <summary>
/// Why post effects do or do not run in the last play-view frame. The quality settings only allow or cap effects;
/// a <see cref="PostProcessVolume"/> (or <see cref="ProjectQualitySettings.DefaultPostEffects"/>) asks for them.
/// </summary>
public static class PostEffectsStatus
{
    static bool s_hasSource, s_fromDefaults, s_engineVolume;
    static PostEffect s_requested, s_running;

    public static PostEffect Running => s_running;
    public static PostEffect Blocked => s_requested & ~s_running;

    internal static void Set(bool hasSource, bool fromDefaults, bool engineVolume, PostEffect requested, PostEffect running)
    {
        s_hasSource = hasSource;
        s_fromDefaults = fromDefaults;
        s_engineVolume = engineVolume;
        s_requested = requested;
        s_running = running;
    }

    /// <summary>The optional effects <paramref name="p"/> turns on.</summary>
    public static PostEffect EffectsOf(PostProcessSettings? p)
    {
        if (p == null) return PostEffect.None;
        var e = PostEffect.None;
        if (p.BloomEnabled) e |= PostEffect.Bloom;
        if (p.SSAOEnabled) e |= PostEffect.AmbientOcclusion;
        if (p.SSREnabled) e |= PostEffect.Reflections;
        if (p.TAAEnabled) e |= PostEffect.TemporalAA;
        if (p.FogEnabled) e |= PostEffect.Fog;
        if (p.VolumetricFogEnabled) e |= PostEffect.VolumetricFog;
        if (p.DepthOfFieldEnabled) e |= PostEffect.DepthOfField;
        if (p.AutoExposureEnabled) e |= PostEffect.AutoExposure;
        if (p.VignetteEnabled) e |= PostEffect.Vignette;
        if (p.MotionBlurEnabled) e |= PostEffect.MotionBlur;
        if (p.SunShaftsEnabled) e |= PostEffect.SunShafts;
        if (p.SharpenEnabled) e |= PostEffect.Sharpen;
        if (p.ChromaticAberrationEnabled) e |= PostEffect.ChromaticAberration;
        if (p.FilmGrainEnabled) e |= PostEffect.FilmGrain;
        return e;
    }

    /// <summary>One line for the log and the quality window. Allocates: call it when showing it, not per frame.</summary>
    public static string Describe()
    {
        if (!s_hasSource)
            return "Post effects: none, because no Post Process Volume is active in the scene. The quality settings only allow effects; "
                + "add a Post Process Volume, or turn on Default effects in the quality settings.";
        string source = s_fromDefaults ? "project default set"
            : s_engineVolume ? "the planet player's built-in volume; add your own Post Process Volume to its camera, or turn on Default effects, for more"
            : "Post Process Volume";
        string text = $"Post effects on ({source}): {(s_running == PostEffect.None ? "none" : s_running.ToString())}";
        return Blocked == PostEffect.None ? text + "." : $"{text}; turned off by the quality settings: {Blocked}.";
    }
}