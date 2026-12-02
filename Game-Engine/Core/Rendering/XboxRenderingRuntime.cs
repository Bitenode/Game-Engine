#nullable enable
using System;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Xbox UWP deferred rollout: compile optional shaders, then clear <see cref="GameRenderPipeline.PreferForward"/>
/// only when GBuffer + DeferredLight linked successfully. Override via <c>GAMEENGINE_XBOX_DEFERRED=0|1</c>.
/// </summary>
public static class XboxRenderingRuntime
{
    /// <summary>When true, <see cref="ViewRenderResources"/> attempts to compile the deferred shader set on Xbox.</summary>
    public static bool AttemptDeferredCompile { get; private set; } = true;

    /// <summary>Debug: keep runtime deferred even if a frame-level fallback would prefer forward.</summary>
    public static bool ForceDeferredRuntime { get; set; }

    /// <summary>Set after shader init on Xbox when GBuffer and DeferredLight both linked.</summary>
    public static bool? DeferredShadersLinked { get; private set; }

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
        GameRenderPipeline.PreferForward = !useDeferred;
#endif
    }
}