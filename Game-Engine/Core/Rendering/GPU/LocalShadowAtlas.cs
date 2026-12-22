#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// One depth atlas (4×4 tiles) holding the point/spot light shadows of a view. Spot lights use one
/// perspective tile; point lights use six 90° tiles (+X −X +Y −Y +Z −Z). Sampled by
/// <c>Common/LocalShadows.glsl</c> in the forward and deferred lighting shaders.
/// </summary>
public sealed class LocalShadowAtlas : IDisposable
{
    /// <summary>Atlas of the view currently rendering on this thread (set by <see cref="ViewRenderResources.RefreshIfDirty"/>).</summary>
    [ThreadStatic] static LocalShadowAtlas? s_active;
    public static LocalShadowAtlas? Active { get => s_active; set => s_active = value; }

    /// <summary>Skip lights whose influence sphere starts farther than this from the camera.</summary>
    public static float MaxShadowDistance { get; set; } = 80f;

    // A view that stops rendering local shadows (e.g. shadows toggled off) must not keep sampling an old atlas.
    const long StaleAfterMs = 1500;

    static readonly SN.Vector3[] s_faceDirs =
    {
        SN.Vector3.UnitX, -SN.Vector3.UnitX, SN.Vector3.UnitY, -SN.Vector3.UnitY, SN.Vector3.UnitZ, -SN.Vector3.UnitZ,
    };
    static readonly SN.Vector3[] s_faceUps =
    {
        -SN.Vector3.UnitY, -SN.Vector3.UnitY, SN.Vector3.UnitZ, -SN.Vector3.UnitZ, -SN.Vector3.UnitY, -SN.Vector3.UnitY,
    };

    readonly GL _gl;
    GPUFramebuffer? _fbo;
    int _tileRes;
    int _tileCount;
    long _lastRenderTick;
    readonly SN.Matrix4x4[] _vp = new SN.Matrix4x4[LocalShadowPlanner.MaxTiles];
    readonly SN.Vector4[] _params = new SN.Vector4[LocalShadowPlanner.MaxTiles];
    readonly Light?[] _tileLights = new Light?[LocalShadowPlanner.MaxTiles];
    readonly List<Light> _candLights = new(32);
    LocalShadowCandidate[] _cands = new LocalShadowCandidate[32];
    int[] _slots = new int[32];
    readonly SN.Vector4[] _planes = new SN.Vector4[6];

    public LocalShadowAtlas(GL gl) => _gl = gl;

    public GL Gl => _gl;

    /// <summary>Tiles holding valid shadows (0 when nothing was rendered recently).</summary>
    public int TileCount => _tileCount > 0 && Environment.TickCount64 - _lastRenderTick < StaleAfterMs ? _tileCount : 0;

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
    /// Bind the active atlas to <paramref name="unit"/> and upload tile matrices/params. Always assigns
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
            shader.SetInt("uLocalShadowTileCount", 0);
            return;
        }
        depth.Bind(TextureUnit.Texture0 + unit);
        shader.SetInt("uLocalShadowTileCount", count);
        shader.SetMatrix4Array("uLocalShadowVP", a!._vp.AsSpan(0, count));
        shader.SetVector4Array("uLocalShadowParams", a._params.AsSpan(0, count));
    }

    /// <summary>Plan and render this frame's local shadows. Restores <paramref name="restoreFb"/> and the viewport.</summary>
    public void Render(ShaderProgram depthShader, ResourceCache cache, in SN.Matrix4x4 view, in SN.Matrix4x4 proj,
        SN.Vector3 camPos, uint restoreFb, int viewportW, int viewportH)
    {
        _tileCount = 0;
        Array.Clear(_tileLights);
        ProjectQualitySettings.Current.LocalShadowBudget(out int maxSpot, out int maxPoint, out int tileRes);
        if (maxSpot + maxPoint <= 0 || tileRes <= 0) return;

        GatherCandidates(view * proj, camPos);
        if (_candLights.Count == 0) return;

        int tiles = LocalShadowPlanner.Plan(_cands.AsSpan(0, _candLights.Count), maxSpot, maxPoint, _slots.AsSpan(0, _candLights.Count));
        if (tiles <= 0) return;

        EnsureAtlas(tileRes);
        if (_fbo?.DepthTexture == null) return;

        for (int i = 0; i < _candLights.Count; i++)
        {
            int slot = _slots[i];
            if (slot < 0) continue;
            var light = _candLights[i];
            BuildTiles(light, slot);
            _tileLights[slot] = light;
        }

        _fbo.Bind();
        _gl.Enable(EnableCap.ScissorTest);
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthFunc(DepthFunction.Less);
        _gl.DepthMask(true);
        try
        {
            for (int t = 0; t < tiles; t++)
            {
                var origin = LocalShadowPlanner.TileOrigin(t);
                int x = (int)MathF.Round(origin.X * _fbo.Width);
                int y = (int)MathF.Round(origin.Y * _fbo.Height);
                _gl.Viewport(x, y, (uint)_tileRes, (uint)_tileRes);
                _gl.Scissor(x, y, (uint)_tileRes, (uint)_tileRes);
                _gl.Clear(ClearBufferMask.DepthBufferBit);
                SceneRenderer.RenderShadowPass(_gl, depthShader, cache, in _vp[t]);
            }
        }
        finally
        {
            _gl.Disable(EnableCap.ScissorTest);
            _fbo.Unbind(restoreFb);
            if (viewportW > 0 && viewportH > 0)
                _gl.Viewport(0, 0, (uint)viewportW, (uint)viewportH);
        }

        _tileCount = tiles;
        _lastRenderTick = Environment.TickCount64;
    }

    void GatherCandidates(in SN.Matrix4x4 viewProj, SN.Vector3 camPos)
    {
        ExtractPlanes(in viewProj, _planes);
        _candLights.Clear();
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

            int n = _candLights.Count;
            if (n >= _cands.Length)
            {
                Array.Resize(ref _cands, n * 2);
                Array.Resize(ref _slots, n * 2);
            }
            _cands[n] = new LocalShadowCandidate
            {
                IsPoint = l.Type == LightType.Point,
                Score = LocalShadowPlanner.Score(l.Intensity, l.Range, dist),
            };
            _candLights.Add(l);
        }
    }

    void BuildTiles(Light light, int slot)
    {
        var pos = light.GetWorldPosition();
        float range = MathF.Max(0.1f, light.Range);
        float near = Math.Clamp(range * 0.01f, 0.02f, 0.5f);
        float bias = Math.Clamp(light.ShadowBias, 0f, 5f);
        float strength = Math.Clamp(light.ShadowStrength, 0f, 1f);

        if (light.Type == LightType.Point)
        {
            var proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI * 0.5f, 1f, near, range);
            float texel = 2f / _tileRes;
            for (int f = 0; f < LocalShadowPlanner.TilesPerPoint; f++)
            {
                var v = SN.Matrix4x4.CreateLookAt(pos, pos + s_faceDirs[f], s_faceUps[f]);
                _vp[slot + f] = v * proj;
                _params[slot + f] = new SN.Vector4(bias, strength, texel, 1f);
            }
            return;
        }

        var dir = light.GetWorldDirection();
        dir = dir.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(dir) : -SN.Vector3.UnitZ;
        var up = MathF.Abs(SN.Vector3.Dot(dir, SN.Vector3.UnitY)) > 0.99f ? SN.Vector3.UnitZ : SN.Vector3.UnitY;
        float halfAngle = Math.Clamp(light.OuterAngle, 1f, 85f) * MathF.PI / 180f;
        float fov = MathF.Min(halfAngle * 2f + 0.05f, MathF.PI * 0.95f);
        var spotView = SN.Matrix4x4.CreateLookAt(pos, pos + dir, up);
        var spotProj = SN.Matrix4x4.CreatePerspectiveFieldOfView(fov, 1f, near, range);
        _vp[slot] = spotView * spotProj;
        _params[slot] = new SN.Vector4(bias, strength, 2f * MathF.Tan(fov * 0.5f) / _tileRes, 0f);
    }

    void EnsureAtlas(int tileRes)
    {
        if (_fbo != null && _tileRes == tileRes) return;
        _fbo?.Dispose();
        _tileRes = tileRes;
        _fbo = new GPUFramebuffer(_gl);
        _fbo.SetupDepthOnly(tileRes * LocalShadowPlanner.Grid, tileRes * LocalShadowPlanner.Grid);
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
        if (ReferenceEquals(s_active, this)) s_active = null;
    }
}
