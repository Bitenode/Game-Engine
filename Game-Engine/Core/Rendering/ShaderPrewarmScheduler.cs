#nullable enable
using System;
using Game_Engine.Core.Rendering.GPU;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Per-view driver of <see cref="ShaderLibrary"/> prewarm: lists the programs the loaded scene will need
/// (<see cref="ShaderPrewarmList"/>), waits a few frames after a load so the first frames are not delayed, then
/// compiles within <see cref="FrameBudgetMs"/> per frame (parallel when the driver has
/// <c>KHR_parallel_shader_compile</c>, otherwise one synchronous program per frame; binaries come from the
/// program binary cache when present). Rebuilds the list when the scene, the active quality settings, the render path
/// or the shader reload generation change.
/// </summary>
public sealed class ShaderPrewarmScheduler
{
    public const double FrameBudgetMs = ShaderPrewarm.DefaultFrameBudgetMs;

    /// <summary>Frames to wait after (re)building the list before compiling starts.</summary>
    public const int StartDelayFrames = 3;

    /// <summary>Set false to disable load-time prewarm (programs then compile on first use, as before).</summary>
    public static bool Enabled { get; set; } = true;

    long _sceneGen = long.MinValue;
    long _reloadGen = long.MinValue;
    ProjectQualitySettings? _quality;
    bool _deferred;
    bool _sceneKnown;
    int _delay;
    bool _reported = true;

    /// <summary>Programs queued from the last list.</summary>
    public int LastScheduled { get; private set; }

    /// <summary>
    /// Records what the list was built from and returns true when they differ from the last ones: a scene load, new active
    /// quality settings, a render path switch, a shader reload, or objects appearing in a previously empty scene.
    /// </summary>
    public bool UpdateInputs(long sceneGen, ProjectQualitySettings quality, bool deferred, long reloadGen, bool sceneKnown)
    {
        bool changed = sceneGen != _sceneGen || !ReferenceEquals(quality, _quality) || deferred != _deferred
            || reloadGen != _reloadGen || (sceneKnown && !_sceneKnown);
        if (!changed) return false;
        _sceneGen = sceneGen;
        _quality = quality;
        _deferred = deferred;
        _reloadGen = reloadGen;
        _sceneKnown = sceneKnown;
        return true;
    }

    /// <summary>Rebuild the list if needed and advance compilation. Returns true while work remains (including the start delay).</summary>
    public bool Tick(Silk.NET.OpenGL.GL gl, ViewRenderResources res, bool deferred, out bool didWork)
    {
        didWork = false;
        var lib = res.Shaders;
        if (!Enabled || lib == null) return false;

        var quality = ProjectQualitySettings.Current;
        long sceneGen = SceneService.SceneGeneration;
        bool sceneKnown = SceneService.Root.Count > 0;
        if (UpdateInputs(sceneGen, quality, deferred, lib.ReloadGeneration, sceneKnown))
        {
            var features = sceneKnown ? ScenePrewarmFeatures.Scan(SceneService.Root) : ScenePrewarmFeatures.Unknown;
            var list = ShaderPrewarmList.Build(quality, deferred, features, res.TerrainVariant);
            LastScheduled = lib.BeginPrewarm(list);
            if (sceneKnown)
            {
                var custom = ShaderPrewarmList.CollectCustomShaders(SceneService.Root, deferred);
                LastScheduled += lib.BeginPrewarmCustom(custom);
            }
            if (LastScheduled > 0)
            {
                _delay = StartDelayFrames;
                _reported = false;
                string mode = ShaderParallelCompile.IsSupported(gl) ? "parallel" : "budgeted";
                Log.Info($"[Shader] Prewarming {LastScheduled} program(s) ({mode}, scene {(features.Known ? "scanned" : "unknown")}).");
            }
        }

        if (lib.IsPrewarmComplete)
        {
            ReportOnce(lib);
            return false;
        }
        if (_delay > 0)
        {
            _delay--;
            return true;
        }

        didWork = true;
        bool done = lib.PumpPrewarm(FrameBudgetMs);
        if (done) ReportOnce(lib);
        return !done;
    }

    void ReportOnce(ShaderLibrary lib)
    {
        if (_reported) return;
        _reported = true;
        Log.Info($"[Shader] Prewarm done ({lib.PrewarmCompletedCount} compiled, {lib.PrewarmFailedCount} failed in total).");
    }
}
