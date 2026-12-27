#nullable enable
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>Box-style reflection probe: prefiltered cubemap sampled in deferred lighting.</summary>
[ComponentCategory("Rendering")]
public sealed class ReflectionProbe : Behavior
{
    /// <summary>Per-OpenGL-context cubemap and capture state (SceneView, GameView, and Player each have their own GL context).</summary>
    public sealed class ProbeGpuState
    {
        public GPUTexture? Cubemap { get; set; }
        public bool NeedsCapture { get; set; } = true;
        public bool HasCaptured { get; set; }
        public int FrameCounter { get; set; }
        /// <summary>Cubemap storage is RGBA16F.</summary>
        public bool IsHdr { get; set; }
        /// <summary>RGBA16F cubemap faces were not framebuffer-complete on this context; stay on RGBA8.</summary>
        public bool HdrUnsupported { get; set; }
        /// <summary>Mip chain holds GGX-prefiltered radiance (sampled with the roughness remap), not box mips.</summary>
        public bool GgxFiltered { get; set; }
        /// <summary>Last sampled mip level of <see cref="Cubemap"/>.</summary>
        public int MaxMip { get; set; }
        /// <summary>Diffuse irradiance / π of the last capture (valid when <see cref="HasAmbientSH"/>).</summary>
        public Game_Engine.Core.Rendering.SH9 AmbientSH { get; set; }
        public bool HasAmbientSH { get; set; }
    }

    public static readonly List<ReflectionProbe> ActiveProbes = new(4);
    public static IReadOnlyList<ReflectionProbe> All => ActiveProbes;

    private readonly ConditionalWeakTable<GL, ProbeGpuState> _gpuStates = new();

    /// <summary>Cubemap face resolution (power of two).</summary>
    [Persist] public int Resolution { get; set; } = 128;

    /// <summary>Extra specular IBL weight in deferred &amp; forward passes.</summary>
    [Persist] public float Intensity { get; set; } = 0.6f;

    [Persist] public ProbeRefreshMode Mode { get; set; } = ProbeRefreshMode.Baked;

    /// <summary>When Baked, capture once when scene loads; Realtime refreshes periodically.</summary>
    [Persist] public int RealtimeRefreshFrames { get; set; } = 60;

    /// <summary>World-axis-aligned influence / projection box size, centered on the probe plus <see cref="BoxOffset"/>.</summary>
    [Persist] public SN.Vector3 BoxSize { get; set; } = new(20f, 20f, 20f);

    [Persist] public SN.Vector3 BoxOffset { get; set; } = SN.Vector3.Zero;

    /// <summary>Parallax-correct reflections against the box (rooms / interiors). Only applies to pixels inside the box.</summary>
    [Persist] public bool BoxProjection { get; set; }

    /// <summary>Distance outside the box over which this probe fades out when blending with a second probe.</summary>
    [Persist] public float BlendDistance { get; set; } = 2f;

    /// <summary>Capture into an RGBA16F cubemap (linear HDR); falls back to RGBA8 where float targets are unsupported.</summary>
    [Persist] public bool Hdr { get; set; } = true;

    /// <summary>
    /// Mip chain filtering. Auto = GGX importance-sampled prefiltering (plus diffuse SH ambient) in Linear projects,
    /// the legacy box-filtered mips in Gamma.
    /// </summary>
    [Persist] public ProbeFiltering Filtering { get; set; } = ProbeFiltering.Auto;

    /// <summary>Resolved filtering for the active color space.</summary>
    public bool UsesGgx(bool linear) => Filtering == ProbeFiltering.GGX || (Filtering == ProbeFiltering.Auto && linear);

    /// <summary>First allocated GPU cubemap across active GL contexts (for Inspector display).</summary>
    [HideInInspector]
    public GPUTexture? GpuCubemap
    {
        get
        {
            foreach (var kv in _gpuStates)
            {
                if (kv.Value.Cubemap != null) return kv.Value.Cubemap;
            }
            return null;
        }
    }

    /// <summary>Whether any GL context still needs capture; setting true invalidates all contexts.</summary>
    public bool NeedsCapture
    {
        get
        {
            bool any = false;
            foreach (var kv in _gpuStates)
            {
                any = true;
                if (kv.Value.NeedsCapture) return true;
            }
            return !any;
        }
        set
        {
            if (value) InvalidateAllContexts();
            else
            {
                foreach (var kv in _gpuStates)
                    kv.Value.NeedsCapture = false;
            }
        }
    }

    public override void OnEnable()
    {
        base.OnEnable();
        if (!ActiveProbes.Contains(this))
            ActiveProbes.Add(this);
        InvalidateAllContexts();
    }

    public override void OnDisable()
    {
        ActiveProbes.Remove(this);
        foreach (var kv in _gpuStates)
        {
            kv.Value.Cubemap?.Dispose();
            kv.Value.Cubemap = null;
            kv.Value.HasCaptured = false;
            kv.Value.GgxFiltered = false;
            kv.Value.HasAmbientSH = false;
            kv.Value.NeedsCapture = true;
            kv.Value.FrameCounter = 0;
        }
        _gpuStates.Clear();
        base.OnDisable();
    }

    /// <summary>Mark all GL contexts as needing recapture on their next frame.</summary>
    public void InvalidateAllContexts()
    {
        foreach (var kv in _gpuStates)
            kv.Value.NeedsCapture = true;
    }

    /// <summary>Get or create the per-GL-context probe state.</summary>
    public ProbeGpuState GetState(GL gl) => _gpuStates.GetOrCreateValue(gl);

    /// <summary>Get the cubemap texture owned by <paramref name="gl"/>, or null if not allocated for that context.</summary>
    public GPUTexture? GetCubemap(GL gl) => _gpuStates.TryGetValue(gl, out var state) ? state.Cubemap : null;

    /// <summary>Whether <paramref name="gl"/> needs to capture this probe.</summary>
    public bool NeedsCaptureFor(GL gl) => !_gpuStates.TryGetValue(gl, out var state) || state.NeedsCapture;

    /// <summary>Whether <paramref name="gl"/> has a captured cubemap for this probe.</summary>
    public bool HasCapturedFor(GL gl) => _gpuStates.TryGetValue(gl, out var state) && state.HasCaptured;

    /// <summary>Mark this probe as captured for <paramref name="gl"/>.</summary>
    public void MarkCaptured(GL gl)
    {
        var state = _gpuStates.GetOrCreateValue(gl);
        state.NeedsCapture = false;
        state.HasCaptured = true;
    }

    /// <summary>Allocate cubemap storage for <paramref name="gl"/> (filled by <c>SceneRenderer.CaptureReflectionProbes</c>).</summary>
    public ProbeGpuState EnsureGpuResources(GL gl)
    {
        var state = _gpuStates.GetOrCreateValue(gl);
        int size = System.Math.Clamp(Resolution, 16, 512);
        bool hdr = Hdr && !state.HdrUnsupported;
        if (state.Cubemap != null && state.Cubemap.Width == size && state.IsHdr == hdr) return state;
        state.Cubemap?.Dispose();
        state.Cubemap = new GPUTexture(gl);
        if (hdr) state.Cubemap.CreateCubemapRgba16f(size);
        else state.Cubemap.CreateCubemapRgba8(size);
        state.IsHdr = hdr;
        state.NeedsCapture = true;
        state.HasCaptured = false;
        state.GgxFiltered = false;
        state.HasAmbientSH = false;
        return state;
    }

    /// <summary>Called when an RGBA16F cubemap cannot be rendered to on <paramref name="gl"/>: reallocate as RGBA8.</summary>
    public ProbeGpuState FallBackToLdr(GL gl)
    {
        var state = _gpuStates.GetOrCreateValue(gl);
        state.HdrUnsupported = true;
        return EnsureGpuResources(gl);
    }

    /// <summary>World-space box and capture position.</summary>
    public void GetWorldBox(out SN.Vector3 boxMin, out SN.Vector3 boxMax, out SN.Vector3 probePos)
    {
        var worldMat = gameObject != null ? SceneGraphUtil.AccumulateWorld(gameObject) : SN.Matrix4x4.Identity;
        probePos = new SN.Vector3(worldMat.M41, worldMat.M42, worldMat.M43);
        var half = SN.Vector3.Abs(BoxSize) * 0.5f;
        var center = probePos + BoxOffset;
        boxMin = center - half;
        boxMax = center + half;
    }

    /// <summary>1 inside the box, fading linearly to 0 at <paramref name="blendDistance"/> outside (mirrors <c>EnvInfluence</c> in GLSL).</summary>
    public static float Influence(SN.Vector3 p, SN.Vector3 boxMin, SN.Vector3 boxMax, float blendDistance)
    {
        var outside = SN.Vector3.Max(SN.Vector3.Max(boxMin - p, p - boxMax), SN.Vector3.Zero);
        float d = System.MathF.Max(outside.X, System.MathF.Max(outside.Y, outside.Z));
        return 1f - System.Math.Clamp(d / System.MathF.Max(blendDistance, 0.001f), 0f, 1f);
    }

    /// <summary>Weight of the second probe when blending two (mirrors <c>SampleReflectionProbes</c> in GLSL).</summary>
    public static float BlendWeight(float influence0, float influence1)
        => influence1 / System.MathF.Max(influence0 + influence1, 1e-4f);

    /// <summary>Selection score: boxes containing <paramref name="p"/> win, then nearer / stronger probes.</summary>
    public static float SelectionScore(float intensity, SN.Vector3 p, SN.Vector3 boxMin, SN.Vector3 boxMax, SN.Vector3 probePos)
    {
        var outside = SN.Vector3.Max(SN.Vector3.Max(boxMin - p, p - boxMax), SN.Vector3.Zero);
        float boxD2 = outside.LengthSquared();
        float centerD2 = SN.Vector3.DistanceSquared(p, probePos);
        return intensity / (1f + boxD2 * 0.05f + centerD2 * 0.002f);
    }

    public bool ShouldRefreshRealtime(GL gl)
    {
        if (Mode != ProbeRefreshMode.Realtime) return false;
        var state = _gpuStates.GetOrCreateValue(gl);
        if (!state.HasCaptured) return true;
        state.FrameCounter++;
        if (state.FrameCounter < System.Math.Max(1, RealtimeRefreshFrames)) return false;
        state.FrameCounter = 0;
        return true;
    }

    /// <summary>Pick strongest captured probe near the camera for <paramref name="gl"/> (box containment, then distance falloff).</summary>
    public static ReflectionProbe? GetBestForPosition(SN.Vector3 worldCam, GL gl)
        => GetBestTwoForPosition(worldCam, gl, out _);

    /// <summary>Best and second-best captured probes for <paramref name="worldCam"/> on <paramref name="gl"/>.</summary>
    public static ReflectionProbe? GetBestTwoForPosition(SN.Vector3 worldCam, GL gl, out ReflectionProbe? second)
    {
        ReflectionProbe? best = null;
        second = null;
        float bestScore = -1f, secondScore = -1f;
        foreach (var p in ActiveProbes)
        {
            if (p is not { IsActiveAndEnabled: true, gameObject: not null }) continue;
            if (!p._gpuStates.TryGetValue(gl, out var state) || state.Cubemap == null || !state.HasCaptured) continue;
            if (p.Intensity <= 0.001f) continue;
            p.GetWorldBox(out var bmin, out var bmax, out var pos);
            float score = SelectionScore(p.Intensity, worldCam, bmin, bmax, pos);
            if (score > bestScore)
            {
                second = best;
                secondScore = bestScore;
                bestScore = score;
                best = p;
            }
            else if (score > secondScore)
            {
                secondScore = score;
                second = p;
            }
        }
        return best;
    }
}

public enum ProbeRefreshMode
{
    Baked,
    Realtime
}

public enum ProbeFiltering
{
    /// <summary>GGX in Linear projects, Box in Gamma.</summary>
    Auto,
    /// <summary>Legacy glGenerateMipmap box chain.</summary>
    Box,
    /// <summary>GGX importance-sampled prefiltered chain (URP-style roughness → mip mapping).</summary>
    GGX,
}
