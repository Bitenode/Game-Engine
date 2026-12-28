#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// One depth atlas holding the point/spot light shadows of a view. Spot lights use one perspective tile;
/// point lights use six 90° tiles (+X −X +Y −Y +Z −Z) in consecutive slots. Tiles are power-of-two squares
/// placed by <see cref="ShadowAtlasPacker"/> (fixed legacy size, or sized from screen coverage with
/// <see cref="ProjectQualitySettings.DynamicShadowResolution"/>). With <see cref="ProjectQualitySettings.CacheStaticShadows"/>
/// a light's tiles are only re-rendered when it or a nearby caster changed (<see cref="ShadowCasterTracker"/> scans the
/// scene each frame; <see cref="ShadowCasterMotion"/> takes explicit reports).
/// Sampled by <c>Common/LocalShadows.glsl</c> in the forward and deferred lighting shaders.
/// </summary>
public sealed class LocalShadowAtlas : IDisposable
{
    /// <summary>Atlas of the view currently rendering on this thread (set by <see cref="ViewRenderResources.RefreshIfDirty"/>).</summary>
    [ThreadStatic] static LocalShadowAtlas? s_active;
    public static LocalShadowAtlas? Active { get => s_active; set => s_active = value; }

    /// <summary>Skip lights whose influence sphere starts farther than this from the camera.</summary>
    public static float MaxShadowDistance { get; set; } = 80f;

    /// <summary>Cached tiles are re-rendered at least this often (frames) when shadow caching is on.</summary>
    public static int CacheRefreshFrames { get; set; } = LocalShadowCache.DefaultRefreshFrames;

    // A view that stops rendering local shadows (e.g. shadows toggled off) must not keep sampling an old atlas.
    const long StaleAfterMs = 1500;
    const int MaxTileSlots = LocalShadowPlanner.MaxTilesDesktop;
    const int Faces = LocalShadowPlanner.TilesPerPoint;

    static readonly SN.Vector3[] s_faceDirs =
    {
        SN.Vector3.UnitX, -SN.Vector3.UnitX, SN.Vector3.UnitY, -SN.Vector3.UnitY, SN.Vector3.UnitZ, -SN.Vector3.UnitZ,
    };
    static readonly SN.Vector3[] s_faceUps =
    {
        -SN.Vector3.UnitY, -SN.Vector3.UnitY, SN.Vector3.UnitZ, -SN.Vector3.UnitZ, -SN.Vector3.UnitY, -SN.Vector3.UnitY,
    };

    sealed class CacheEntry
    {
        public LocalShadowSignature Signature;
        /// <summary>The depth tiles at <see cref="Rects"/> hold this light's shadow.</summary>
        public bool Valid;
        public bool IsPoint;
        /// <summary>Tile size the light asked for (allocation may be smaller when the atlas was full).</summary>
        public int RequestedSize;
        public int TileSize;
        public long RenderedFrame;
        public long SeenFrame;
        public readonly ShadowAtlasRect[] Rects = new ShadowAtlasRect[Faces];
        public readonly SN.Matrix4x4[] VP = new SN.Matrix4x4[Faces];
    }

    readonly GL _gl;
    GPUFramebuffer? _fbo;
    ShadowAtlasPacker? _packer;
    int _atlasSize;
    int _tileCount;
    long _lastRenderTick;
    long _frame;
    long _motionFrame = -1;
    int _motionVersion;
    int _limitedUniforms = -1;
    readonly SN.Matrix4x4[] _vp = new SN.Matrix4x4[MaxTileSlots];
    readonly SN.Vector4[] _params = new SN.Vector4[MaxTileSlots];
    readonly SN.Vector4[] _rects = new SN.Vector4[MaxTileSlots];
    readonly ShadowAtlasRect[] _tileRects = new ShadowAtlasRect[MaxTileSlots];
    readonly bool[] _renderTile = new bool[MaxTileSlots];
    readonly Light?[] _tileLights = new Light?[MaxTileSlots];
    readonly List<Light> _candLights = new(32);
    LocalShadowCandidate[] _cands = new LocalShadowCandidate[32];
    int[] _planSlots = new int[32];
    int[] _slots = new int[32];
    int[] _sizes = new int[32];
    bool[] _keep = new bool[32];
    ShadowAtlasRect[] _lightRects = new ShadowAtlasRect[32 * Faces];
    readonly Dictionary<Light, CacheEntry> _cache = new(ReferenceEqualityComparer.Instance);
    readonly List<Light> _evict = new();
    readonly List<CacheEntry> _rendered = new(MaxTileSlots);
    readonly SN.Vector4[] _planes = new SN.Vector4[6];
    readonly ShadowCasterTracker _casters = new();
    bool _casterScanReady;

    /// <summary>Scan shadow casters once and report whether any moved. <see cref="Render"/> reuses this scan.</summary>
    public bool PrepareCasterScan()
    {
        _casters.Scan();
        _casterScanReady = true;
        return _casters.Overflow || _casters.MovedCount > 0;
    }

    public LocalShadowAtlas(GL gl) => _gl = gl;

    public GL Gl => _gl;

    /// <summary>Tiles holding valid shadows (0 when nothing was rendered recently).</summary>
    public int TileCount => _tileCount > 0 && Environment.TickCount64 - _lastRenderTick < StaleAfterMs ? _tileCount : 0;

    /// <summary>Atlas edge in texels (0 before the first frame with local shadows).</summary>
    public int AtlasSize => _fbo != null ? _atlasSize : 0;

    /// <summary>First atlas tile of <paramref name="light"/> in the active atlas for <paramref name="gl"/>, or -1.</summary>
    public static int ActiveSlotFor(GL gl, Light light)
    {
        var a = s_active;
        if (a == null || !ReferenceEquals(a._gl, gl)) return -1;
        int count = a.TileCount;
        for (int i = 0; i < count; i++)
            if (ReferenceEquals(a._tileLights[i], light)) return i;
        return -1;
    }

    /// <summary>
    /// Bind the active atlas to <paramref name="unit"/> and upload tile matrices/params/rects. Always assigns
    /// the sampler unit so it never aliases unit 0 (ANGLE rejects mixed sampler types on one unit).
    /// </summary>
    public static void BindActive(GL gl, ShaderProgram shader, int unit)
    {
        shader.SetTexture("uLocalShadowAtlas", unit);
        var a = s_active;
        int count = a != null && ReferenceEquals(a._gl, gl) ? a.TileCount : 0;
        var depth = a?._fbo?.DepthTexture;
        if (count == 0 || depth == null)
        {
            ShadowSampling.BindFallback(gl, unit);
            shader.SetInt("uLocalShadowTileCount", 0);
            return;
        }
        depth.Bind(TextureUnit.Texture0 + unit);
        shader.SetInt("uLocalShadowTileCount", count);
        shader.SetMatrix4Array("uLocalShadowVP", a!._vp.AsSpan(0, count));
        shader.SetVector4Array("uLocalShadowParams", a._params.AsSpan(0, count));
        shader.SetVector4Array("uLocalShadowRect", a._rects.AsSpan(0, count));
    }

    /// <summary>Plan and render this frame's local shadows. Restores <paramref name="restoreFb"/> and the viewport.</summary>
    public void Render(ShaderProgram depthShader, ResourceCache cache, in SN.Matrix4x4 view, in SN.Matrix4x4 proj,
        SN.Vector3 camPos, uint restoreFb, int viewportW, int viewportH)
    {
        _tileCount = 0;
        Array.Clear(_tileLights);
        _frame++;
        if (_limitedUniforms < 0) _limitedUniforms = DetectLimitedUniforms(_gl) ? 1 : 0;
        bool missedMotion = SyncMotion();
        var budget = LocalShadowPlanner.ResolveBudget(ProjectQualitySettings.Current, _limitedUniforms == 1);
#if XBOX_UWP
        budget = XboxRenderingRuntime.ClampLocalShadowBudget(budget);
#endif
        if (!budget.Enabled) { _cache.Clear(); _casterScanReady = false; return; }

        GatherCandidates(view * proj, in view, in proj, camPos, viewportH, in budget);
        int n = _candLights.Count;
        if (n == 0) { _cache.Clear(); _casterScanReady = false; return; }

        int planned = LocalShadowPlanner.Plan(_cands.AsSpan(0, n), budget.MaxSpot, budget.MaxPoint, _planSlots.AsSpan(0, n), budget.MaxTiles);
        if (planned <= 0) { _cache.Clear(); _casterScanReady = false; return; }

        EnsureAtlas(budget.AtlasSize);
        if (_fbo?.DepthTexture == null || _packer == null) { _casterScanReady = false; return; }

        bool caching = budget.Cache;
        if (!caching || missedMotion) InvalidateCache();
        if (caching)
        {
            if (!_casterScanReady) _casters.Scan();
        }
        else if (_casters.TrackedCount > 0) _casters.Clear();
        _casterScanReady = false;

        int tiles = PackLights(n, caching, budget.Dynamic);
        if (tiles <= 0) { _cache.Clear(); return; }

        _rendered.Clear();
        bool anyRender = false;
        for (int i = 0; i < n; i++)
        {
            int slot = _slots[i];
            if (slot < 0) continue;
            var light = _candLights[i];
            bool isPoint = _cands[i].IsPoint;
            int faces = isPoint ? Faces : 1;
            int size = _sizes[i];
            var sig = BuildSignature(light, isPoint, size);
            if (!_cache.TryGetValue(light, out var e))
            {
                e = new CacheEntry();
                _cache[light] = e;
            }
            e.SeenFrame = _frame;

            bool render = true;
            if (caching && _keep[i] && e.Valid)
            {
                bool moved = _casters.AnyMovedNear(sig.Position, sig.Range)
                             || ShadowCasterMotion.AnyMovedNear(sig.Position, sig.Range);
                render = LocalShadowCache.NeedsRender(true, true, in e.Signature, in sig, moved, _frame - e.RenderedFrame, CacheRefreshFrames);
            }

            BuildTiles(light, slot, size);
            for (int f = 0; f < faces; f++)
            {
                int t = slot + f;
                _tileRects[t] = _lightRects[i * Faces + f];
                _rects[t] = _tileRects[t].ToUv(_atlasSize);
                _renderTile[t] = render;
                if (render) e.VP[f] = _vp[t];
                else _vp[t] = e.VP[f];
            }
            _tileLights[slot] = light;

            if (!render) continue;
            anyRender = true;
            e.Valid = false;
            e.Signature = sig;
            e.IsPoint = isPoint;
            e.TileSize = size;
            e.RequestedSize = _cands[i].TileSize;
            for (int f = 0; f < faces; f++) e.Rects[f] = _lightRects[i * Faces + f];
            _rendered.Add(e);
        }
        EvictUnseen();

        if (anyRender)
        {
            _fbo.Bind();
            _gl.Enable(EnableCap.ScissorTest);
            _gl.Enable(EnableCap.DepthTest);
            _gl.DepthFunc(DepthFunction.Less);
            _gl.DepthMask(true);
            try
            {
                // Only re-rendered tiles are cleared: cached tiles keep last frame's depth.
                for (int t = 0; t < tiles; t++)
                {
                    if (!_renderTile[t]) continue;
                    var r = _tileRects[t];
                    _gl.Viewport(r.X, r.Y, (uint)r.Size, (uint)r.Size);
                    _gl.Scissor(r.X, r.Y, (uint)r.Size, (uint)r.Size);
                    _gl.Clear(ClearBufferMask.DepthBufferBit);
                    SceneRenderer.RenderShadowPass(_gl, depthShader, cache, in _vp[t]);
                }
                for (int i = 0; i < _rendered.Count; i++)
                {
                    _rendered[i].Valid = caching;
                    _rendered[i].RenderedFrame = _frame;
                }
            }
            finally
            {
                _gl.Disable(EnableCap.ScissorTest);
                _fbo.Unbind(restoreFb);
                if (viewportW > 0 && viewportH > 0)
                    _gl.Viewport(0, 0, (uint)viewportW, (uint)viewportH);
            }
        }

        _tileCount = tiles;
        _lastRenderTick = Environment.TickCount64;
    }

    /// <summary>Allocate atlas tiles for the planned lights; cached lights keep their rects. Returns the tile count.</summary>
    int PackLights(int n, bool caching, bool allowShrink)
    {
        var packer = _packer!;
        var cands = _cands.AsSpan(0, n);
        var slots = _slots.AsSpan(0, n);
        var sizes = _sizes.AsSpan(0, n);
        var keep = _keep.AsSpan(0, n);
        var rects = _lightRects.AsSpan(0, n * Faces);

        packer.Clear();
        ResetPackInputs(n);
        if (caching)
        {
            for (int i = 0; i < n; i++)
            {
                if (slots[i] < 0 || !_cache.TryGetValue(_candLights[i], out var e)) continue;
                if (!e.Valid || e.IsPoint != cands[i].IsPoint || e.RequestedSize != cands[i].TileSize) continue;
                if (!TryReserve(packer, e)) continue;
                keep[i] = true;
                sizes[i] = e.TileSize;
                int faces = e.IsPoint ? Faces : 1;
                for (int f = 0; f < faces; f++) rects[i * Faces + f] = e.Rects[f];
            }
        }

        if (!LocalShadowPlanner.Pack(packer, cands, slots, sizes, keep, allowShrink, rects))
        {
            // Cached rects fragmented the atlas: repack everything (those lights re-render this frame).
            packer.Clear();
            ResetPackInputs(n);
            LocalShadowPlanner.Pack(packer, cands, slots, sizes, keep, allowShrink, rects);
        }
        return LocalShadowPlanner.CompactSlots(cands, slots);
    }

    void ResetPackInputs(int n)
    {
        for (int i = 0; i < n; i++)
        {
            _slots[i] = _planSlots[i];
            _sizes[i] = _cands[i].TileSize;
            _keep[i] = false;
        }
    }

    static bool TryReserve(ShadowAtlasPacker packer, CacheEntry e)
    {
        int faces = e.IsPoint ? Faces : 1;
        for (int f = 0; f < faces; f++)
        {
            if (packer.TryReserve(in e.Rects[f])) continue;
            for (int g = 0; g < f; g++) packer.Free(in e.Rects[g]);
            return false;
        }
        return true;
    }

    /// <summary>True when cached tiles can't be trusted: motion frames were skipped or everything was invalidated.</summary>
    bool SyncMotion()
    {
        long frame = ShadowCasterMotion.Frame;
        int version = ShadowCasterMotion.Version;
        bool missed = version != _motionVersion || (_motionFrame >= 0 && frame - _motionFrame > 1);
        _motionFrame = frame;
        _motionVersion = version;
        return missed;
    }

    void InvalidateCache()
    {
        foreach (var e in _cache.Values) e.Valid = false;
    }

    void EvictUnseen()
    {
        _evict.Clear();
        foreach (var kv in _cache)
            if (kv.Value.SeenFrame != _frame) _evict.Add(kv.Key);
        for (int i = 0; i < _evict.Count; i++) _cache.Remove(_evict[i]);
        _evict.Clear();
    }

    void GatherCandidates(in SN.Matrix4x4 viewProj, in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos,
        int viewportH, in LocalShadowBudgetInfo budget)
    {
        ExtractPlanes(in viewProj, _planes);
        _candLights.Clear();
        bool dynamic = budget.Dynamic && viewportH > 0;
        var lights = Light.AllLights;
        for (int i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            if (l is not { Enabled: true, gameObject: not null } || l.Type == LightType.Directional) continue;
            if (!l.CastShadows || l.Intensity <= 0.01f || l.Range <= 0.05f || l.ShadowStrength <= 0.001f) continue;
            var p = l.GetWorldPosition();
            float dist = SN.Vector3.Distance(p, camPos);
            if (dist - l.Range > MaxShadowDistance) continue;
            if (!SphereVisible(p, l.Range)) continue;

            bool isPoint = l.Type == LightType.Point;
            int size = budget.FixedTileSize;
            if (dynamic)
            {
                int prev = _cache.TryGetValue(l, out var e) ? e.RequestedSize : 0;
                float px = LocalShadowPlanner.ProjectedRadiusPixels(p, l.Range, in view, in proj, viewportH);
                size = LocalShadowPlanner.TileSizeForScreenRadius(px, budget.AtlasSize, isPoint, prev);
            }

            int n = _candLights.Count;
            EnsureCapacity(n + 1);
            _cands[n] = new LocalShadowCandidate
            {
                IsPoint = isPoint,
                Score = LocalShadowPlanner.Score(l.Intensity, l.Range, dist),
                TileSize = size,
            };
            _candLights.Add(l);
        }
    }

    void EnsureCapacity(int count)
    {
        if (count <= _cands.Length) return;
        int len = Math.Max(count, _cands.Length * 2);
        Array.Resize(ref _cands, len);
        Array.Resize(ref _planSlots, len);
        Array.Resize(ref _slots, len);
        Array.Resize(ref _sizes, len);
        Array.Resize(ref _keep, len);
        Array.Resize(ref _lightRects, len * Faces);
    }

    static SN.Vector3 SpotDirection(Light light)
    {
        var dir = light.GetWorldDirection();
        return dir.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(dir) : -SN.Vector3.UnitZ;
    }

    static LocalShadowSignature BuildSignature(Light light, bool isPoint, int size) => new()
    {
        Position = light.GetWorldPosition(),
        Direction = isPoint ? SN.Vector3.Zero : SpotDirection(light),
        Range = MathF.Max(0.1f, light.Range),
        InnerAngle = light.InnerAngle,
        OuterAngle = light.OuterAngle,
        Bias = light.ShadowBias,
        IsPoint = isPoint,
        TileSize = size,
    };

    void BuildTiles(Light light, int slot, int tileSize)
    {
        var pos = light.GetWorldPosition();
        float range = MathF.Max(0.1f, light.Range);
        float near = Math.Clamp(range * 0.01f, 0.02f, 0.5f);
        float bias = Math.Clamp(light.ShadowBias, 0f, 5f);
        float strength = Math.Clamp(light.ShadowStrength, 0f, 1f);
        float res = Math.Max(1, tileSize);

        if (light.Type == LightType.Point)
        {
            var proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI * 0.5f, 1f, near, range);
            float texel = 2f / res;
            for (int f = 0; f < Faces; f++)
            {
                var v = SN.Matrix4x4.CreateLookAt(pos, pos + s_faceDirs[f], s_faceUps[f]);
                _vp[slot + f] = v * proj;
                _params[slot + f] = new SN.Vector4(bias, strength, texel, 1f);
            }
            return;
        }

        var dir = SpotDirection(light);
        var up = MathF.Abs(SN.Vector3.Dot(dir, SN.Vector3.UnitY)) > 0.99f ? SN.Vector3.UnitZ : SN.Vector3.UnitY;
        float halfAngle = Math.Clamp(light.OuterAngle, 1f, 85f) * MathF.PI / 180f;
        float fov = MathF.Min(halfAngle * 2f + 0.05f, MathF.PI * 0.95f);
        var spotView = SN.Matrix4x4.CreateLookAt(pos, pos + dir, up);
        var spotProj = SN.Matrix4x4.CreatePerspectiveFieldOfView(fov, 1f, near, range);
        _vp[slot] = spotView * spotProj;
        _params[slot] = new SN.Vector4(bias, strength, 2f * MathF.Tan(fov * 0.5f) / res, 0f);
    }

    void EnsureAtlas(int atlasSize)
    {
        if (_fbo != null && _atlasSize == atlasSize && _fbo.DepthComplete) return;
        _fbo?.Dispose();
        _fbo = null;
        _atlasSize = atlasSize;
        try
        {
            _fbo = new GPUFramebuffer(_gl);
            _fbo.SetupDepthOnly(atlasSize, atlasSize);
            if (!_fbo.DepthComplete || _fbo.DepthTexture == null)
            {
                Game_Engine.Core.Log.Warning($"[LocalShadows] Atlas {atlasSize} incomplete; local lights stay unshadowed");
                _fbo.Dispose();
                _fbo = null;
                return;
            }
            if (_packer == null) _packer = new ShadowAtlasPacker(atlasSize);
            else _packer.Reset(atlasSize);
            _cache.Clear();
        }
        catch (Exception ex)
        {
            Game_Engine.Core.Log.Warning("[LocalShadows] Atlas allocate failed: " + ex.GetType().Name + "; local lights stay unshadowed");
            try { _fbo?.Dispose(); } catch { }
            _fbo = null;
        }
    }

    static bool DetectLimitedUniforms(GL gl)
    {
#if XBOX_UWP
        return true;
#else
        if (ShaderLibrary.TryGet(gl, out var lib) && lib != null)
            return lib.IsES;
        try
        {
            var ver = gl.GetStringS(StringName.Version);
            return ver != null && ver.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
#endif
    }

    bool SphereVisible(SN.Vector3 c, float r)
    {
        for (int i = 0; i < 6; i++)
        {
            var p = _planes[i];
            if (p.X * c.X + p.Y * c.Y + p.Z * c.Z + p.W < -r) return false;
        }
        return true;
    }

    static void ExtractPlanes(in SN.Matrix4x4 m, SN.Vector4[] planes)
    {
        planes[0] = new SN.Vector4(m.M14 + m.M11, m.M24 + m.M21, m.M34 + m.M31, m.M44 + m.M41);
        planes[1] = new SN.Vector4(m.M14 - m.M11, m.M24 - m.M21, m.M34 - m.M31, m.M44 - m.M41);
        planes[2] = new SN.Vector4(m.M14 + m.M12, m.M24 + m.M22, m.M34 + m.M32, m.M44 + m.M42);
        planes[3] = new SN.Vector4(m.M14 - m.M12, m.M24 - m.M22, m.M34 - m.M32, m.M44 - m.M42);
        planes[4] = new SN.Vector4(m.M13, m.M23, m.M33, m.M43);
        planes[5] = new SN.Vector4(m.M14 - m.M13, m.M24 - m.M23, m.M34 - m.M33, m.M44 - m.M43);
        for (int i = 0; i < 6; i++)
        {
            var p = planes[i];
            float len = MathF.Sqrt(p.X * p.X + p.Y * p.Y + p.Z * p.Z);
            if (len > 1e-8f) planes[i] = p / len;
        }
    }

    public void Dispose()
    {
        _fbo?.Dispose();
        _fbo = null;
        _tileCount = 0;
        _cache.Clear();
        if (ReferenceEquals(s_active, this)) s_active = null;
    }
}
