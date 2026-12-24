#nullable enable
using System;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// Render passes timed on the GPU. Only the newest result per pass is kept, so work split across a frame
/// needs its own entry: screen-space effects (<see cref="Post"/>) and the final tone map / upscale (<see cref="Present"/>), which
/// particles split apart, are timed separately.
/// </summary>
public enum GpuPass
{
    Shadow,
    /// <summary>Opaque meshes: the G-buffer, or the forward scene walk.</summary>
    Scene,
    /// <summary>Decals, ambient occlusion, sky and deferred lighting.</summary>
    Lighting,
    PlanetGround,
    /// <summary>Planet canopies, trees and scatter.</summary>
    PlanetTrees,
    PlanetGrass,
    /// <summary>Forward and transparent meshes drawn after the planet, and scene water.</summary>
    Overlays,
    /// <summary>Planet atmosphere, rings and clouds.</summary>
    Atmosphere,
    PlanetWater,
    Post,
    Particles,
    Present,
    Ui,
    Count
}

/// <summary>Reads one query slot for <see cref="GpuTimerRing.Harvest"/>.</summary>
public interface IGpuQueryReader
{
    bool IsAvailable(int slot);
    double ReadMs(int slot);
}

/// <summary>
/// Ring of query slots for one pass. A slot is acquired when a measurement starts and stays
/// pending until its result is harvested a frame or two later, so reading never stalls the GPU.
/// When every slot is still pending the pass is simply not measured that frame.
/// </summary>
public sealed class GpuTimerRing
{
    readonly bool[] _pending;
    int _next;

    public GpuTimerRing(int size = 3)
    {
        _pending = new bool[Math.Max(1, size)];
    }

    public int Size => _pending.Length;

    public int PendingCount
    {
        get
        {
            int n = 0;
            foreach (bool p in _pending) if (p) n++;
            return n;
        }
    }

    /// <summary>Claim the next slot, or -1 when the oldest slot has not been read back yet.</summary>
    public int TryAcquire()
    {
        if (_pending[_next]) return -1;
        int slot = _next;
        _pending[slot] = true;
        _next = (slot + 1) % _pending.Length;
        return slot;
    }

    /// <summary>Drop a slot without reading it (measurement abandoned or results invalid).</summary>
    public void Release(int slot)
    {
        if ((uint)slot < (uint)_pending.Length) _pending[slot] = false;
    }

    public void ReleaseAll() => Array.Clear(_pending);

    /// <summary>
    /// Read finished slots oldest-first, stopping at the first one whose result is not ready
    /// (results complete in issue order). Returns how many were read; <paramref name="latestMs"/>
    /// is the newest result, or -1 when none were ready.
    /// </summary>
    public int Harvest<TReader>(ref TReader reader, out double latestMs) where TReader : struct, IGpuQueryReader
    {
        latestMs = -1;
        int read = 0;
        for (int i = 0; i < _pending.Length; i++)
        {
            int slot = (_next + i) % _pending.Length;
            if (!_pending[slot]) continue;
            if (!reader.IsAvailable(slot)) break;
            latestMs = reader.ReadMs(slot);
            _pending[slot] = false;
            read++;
        }
        return read;
    }
}

/// <summary>
/// GL_TIME_ELAPSED timers for the main play-view passes. Results lag one to two frames.
/// Created only when the context supports timer queries (desktop GL 3.3+, or ES with
/// <c>GL_EXT_disjoint_timer_query</c>); otherwise <see cref="TryCreate"/> returns null.
/// </summary>
public sealed class GpuPassTimers : IDisposable
{
    const int RingSize = 3;
    const GLEnum GpuDisjointExt = (GLEnum)0x8FBB;

    readonly GL _gl;
    readonly bool _es;
    readonly uint[] _queries = new uint[(int)GpuPass.Count * RingSize];
    readonly GpuTimerRing[] _rings = new GpuTimerRing[(int)GpuPass.Count];
    readonly double[] _latestMs = new double[(int)GpuPass.Count];
    readonly bool[] _issuedThisFrame = new bool[(int)GpuPass.Count];
    readonly double[] _windowSum = new double[(int)GpuPass.Count];
    readonly double[] _windowMax = new double[(int)GpuPass.Count];
    int _windowFrames;
    int _activePass = -1;
    bool _hasResult;

    /// <summary>Only issue queries while true (hosts tie this to <see cref="Profiler.Enabled"/>).</summary>
    public bool Enabled { get; set; }

    GpuPassTimers(GL gl, bool es)
    {
        _gl = gl;
        _es = es;
        for (int i = 0; i < _rings.Length; i++) _rings[i] = new GpuTimerRing(RingSize);
        for (int i = 0; i < _queries.Length; i++) _queries[i] = gl.GenQuery();
    }

    public static GpuPassTimers? TryCreate(GL gl, bool es)
    {
#if XBOX_UWP
        return null;
#else
        try
        {
            if (es && !HasExtension(gl, "GL_EXT_disjoint_timer_query"))
                return null;
            while (gl.GetError() != GLEnum.NoError) { }
            var timers = new GpuPassTimers(gl, es);
            uint probe = timers._queries[0];
            gl.BeginQuery(QueryTarget.TimeElapsed, probe);
            gl.EndQuery(QueryTarget.TimeElapsed);
            if (gl.GetError() != GLEnum.NoError)
            {
                timers.Dispose();
                while (gl.GetError() != GLEnum.NoError) { }
                return null;
            }
            return timers;
        }
        catch
        {
            return null;
        }
#endif
    }

    static bool HasExtension(GL gl, string name)
    {
        int count = gl.GetInteger(GetPName.NumExtensions);
        for (int i = 0; i < count; i++)
        {
            if (string.Equals(gl.GetStringS(StringName.Extensions, (uint)i), name, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // GpuPass.Count and any other value outside the timed passes reads 0 instead of throwing on the render thread.
    bool TryIndex(GpuPass pass, out int index)
    {
        index = (int)pass;
        return (uint)index < (uint)_latestMs.Length;
    }

    /// <summary>Latest GPU time for <paramref name="pass"/> in milliseconds (0 until a result arrives).</summary>
    public double GetMs(GpuPass pass) => TryIndex(pass, out int i) ? _latestMs[i] : 0;

    /// <summary>
    /// Average milliseconds per frame since <see cref="ResetWindow"/>. Passes that do not run every frame
    /// (shadow maps refresh a few times a second) read 0 in most single samples; this spreads their cost.
    /// </summary>
    public double GetAverageMs(GpuPass pass) => _windowFrames > 0 && TryIndex(pass, out int i) ? _windowSum[i] / _windowFrames : 0;

    /// <summary>Longest single measurement since <see cref="ResetWindow"/>.</summary>
    public double GetMaxMs(GpuPass pass) => TryIndex(pass, out int i) ? _windowMax[i] : 0;

    /// <summary>Sum of the newest results of every pass that draws the world (all but shadows, effects, particles, present and UI).</summary>
    public double WorldMs
    {
        get
        {
            double ms = 0;
            for (var p = GpuPass.Scene; p <= GpuPass.PlanetWater; p++) ms += _latestMs[(int)p];
            return ms;
        }
    }

    /// <summary>Start a new averaging window.</summary>
    public void ResetWindow()
    {
        Array.Clear(_windowSum);
        Array.Clear(_windowMax);
        _windowFrames = 0;
    }

    /// <summary>True once at least one query result has been read back.</summary>
    public bool IsWorking => _hasResult;

    /// <summary>Read back any finished queries. Call once per frame before the first <see cref="Begin"/>.</summary>
    public void BeginFrame()
    {
        if (_activePass >= 0) End();

        if (_es && _gl.GetInteger(GpuDisjointExt) != 0)
        {
            // A disjoint event (clock change, context switch) invalidates every in-flight timer.
            foreach (var ring in _rings) ring.ReleaseAll();
            Array.Clear(_issuedThisFrame);
            return;
        }

        _windowFrames++;
        for (int p = 0; p < _rings.Length; p++)
        {
            var reader = new Reader(_gl, _queries, p * RingSize);
            if (_rings[p].Harvest(ref reader, out double ms) > 0)
            {
                _latestMs[p] = ms;
                _windowSum[p] += reader.TotalMs;
                if (reader.MaxMs > _windowMax[p]) _windowMax[p] = reader.MaxMs;
                _hasResult = true;
            }
            else if (!_issuedThisFrame[p] && _rings[p].PendingCount == 0)
            {
                _latestMs[p] = 0;
            }
            _issuedThisFrame[p] = false;
        }
    }

    /// <summary>
    /// Start timing <paramref name="pass"/>. Ends any other pass still open (timers cannot nest);
    /// calling it again for the pass that is already open keeps that measurement running.
    /// </summary>
    public void Begin(GpuPass pass)
    {
        if (!Enabled || !TryIndex(pass, out _)) return;
        if (_activePass == (int)pass) return;
        if (_activePass >= 0) End();
        int slot = _rings[(int)pass].TryAcquire();
        if (slot < 0) return;
        _gl.BeginQuery(QueryTarget.TimeElapsed, _queries[(int)pass * RingSize + slot]);
        _activePass = (int)pass;
        _issuedThisFrame[(int)pass] = true;
    }

    public void End()
    {
        if (_activePass < 0) return;
        _gl.EndQuery(QueryTarget.TimeElapsed);
        _activePass = -1;
    }

    public void Dispose()
    {
        try
        {
            if (_activePass >= 0) _gl.EndQuery(QueryTarget.TimeElapsed);
            foreach (uint q in _queries)
                if (q != 0) _gl.DeleteQuery(q);
        }
        catch { }
        _activePass = -1;
        Array.Clear(_queries);
    }

    struct Reader : IGpuQueryReader
    {
        /// <summary>Everything read through this instance (a late harvest can return two frames at once).</summary>
        public double TotalMs, MaxMs;

        readonly GL _gl;
        readonly uint[] _queries;
        readonly int _base;

        public Reader(GL gl, uint[] queries, int baseIndex)
        {
            _gl = gl;
            _queries = queries;
            _base = baseIndex;
            TotalMs = MaxMs = 0;
        }

        public bool IsAvailable(int slot)
        {
            _gl.GetQueryObject(_queries[_base + slot], QueryObjectParameterName.ResultAvailable, out uint available);
            return available != 0;
        }

        public double ReadMs(int slot)
        {
            _gl.GetQueryObject(_queries[_base + slot], QueryObjectParameterName.Result, out uint ns);
            double ms = ns / 1_000_000.0;
            TotalMs += ms;
            if (ms > MaxMs) MaxMs = ms;
            return ms;
        }
    }
}
