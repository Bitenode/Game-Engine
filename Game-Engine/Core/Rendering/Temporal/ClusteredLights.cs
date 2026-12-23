#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>
/// GL-free 3D cluster grid math: exponential depth slices and conservative sphere → cluster ranges.
/// Mirrored by <c>Common/ClusteredLights.glsl</c>.
/// </summary>
public readonly struct ClusterGrid
{
    public const int DefaultX = 16, DefaultY = 9, DefaultZ = 24;
    public const float MaxClusterDepth = 1000f;

    public int X { get; }
    public int Y { get; }
    public int Z { get; }
    public float Near { get; }
    public float Far { get; }
    /// <summary>slice = floor(log(viewDepth) · Scale + Bias).</summary>
    public float Scale { get; }
    public float Bias { get; }

    public ClusterGrid(int x, int y, int z, float near, float far)
    {
        X = Math.Max(1, x); Y = Math.Max(1, y); Z = Math.Max(1, z);
        Near = Math.Max(1e-3f, near);
        Far = Math.Max(Near * 1.01f, Math.Min(far, MaxClusterDepth));
        float logRatio = MathF.Log(Far / Near);
        Scale = Z / logRatio;
        Bias = -Z * MathF.Log(Near) / logRatio;
    }

    public int Count => X * Y * Z;

    /// <summary>Depth slice of a positive view depth (clamped to the grid).</summary>
    public int Slice(float viewDepth)
    {
        if (viewDepth <= Near) return 0;
        int s = (int)MathF.Floor(MathF.Log(viewDepth) * Scale + Bias);
        return Math.Clamp(s, 0, Z - 1);
    }

    /// <summary>Near view depth of slice <paramref name="s"/> (inverse of <see cref="Slice"/>).</summary>
    public float SliceNear(int s) => Near * MathF.Pow(Far / Near, s / (float)Z);

    public int Index(int x, int y, int z) => (z * Y + y) * X + x;

    /// <summary>
    /// Conservative cluster range of a world-space sphere for row-vector <paramref name="view"/> and
    /// <paramref name="proj"/>. Returns false when the sphere is entirely behind the camera or beyond the grid.
    /// </summary>
    public bool SphereRange(SN.Vector3 centerW, float radius, in SN.Matrix4x4 view, in SN.Matrix4x4 proj,
        out int x0, out int y0, out int z0, out int x1, out int y1, out int z1)
    {
        x0 = y0 = z0 = x1 = y1 = z1 = 0;
        var cv = SN.Vector3.Transform(centerW, view);
        float depth = -cv.Z;
        if (depth + radius <= Near * 0.5f) return false;
        if (depth - radius > Far) return false;
        z0 = Slice(depth - radius);
        z1 = Slice(depth + radius);

        // Screen bounds from the view-space AABB corners (clamped in front of the near plane).
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        bool straddles = depth - radius < Near;
        if (!straddles)
        {
            for (int i = 0; i < 8; i++)
            {
                var p = new SN.Vector3(
                    cv.X + ((i & 1) == 0 ? -radius : radius),
                    cv.Y + ((i & 2) == 0 ? -radius : radius),
                    cv.Z + ((i & 4) == 0 ? -radius : radius));
                var clip = SN.Vector4.Transform(new SN.Vector4(p, 1f), proj);
                if (clip.W <= 1e-4f) { straddles = true; break; }
                float nx = clip.X / clip.W, ny = clip.Y / clip.W;
                minX = MathF.Min(minX, nx); maxX = MathF.Max(maxX, nx);
                minY = MathF.Min(minY, ny); maxY = MathF.Max(maxY, ny);
            }
        }
        if (straddles)
        {
            x0 = 0; y0 = 0; x1 = X - 1; y1 = Y - 1;
            return true;
        }
        if (maxX < -1f || minX > 1f || maxY < -1f || minY > 1f) return false;
        x0 = Math.Clamp((int)MathF.Floor((minX * 0.5f + 0.5f) * X), 0, X - 1);
        x1 = Math.Clamp((int)MathF.Floor((maxX * 0.5f + 0.5f) * X), 0, X - 1);
        y0 = Math.Clamp((int)MathF.Floor((minY * 0.5f + 0.5f) * Y), 0, Y - 1);
        y1 = Math.Clamp((int)MathF.Floor((maxY * 0.5f + 0.5f) * Y), 0, Y - 1);
        return true;
    }

    /// <summary>Cluster of a screen UV (0..1) and positive view depth (what the shader computes per pixel).</summary>
    public int ClusterOf(float u, float v, float viewDepth)
    {
        int cx = Math.Clamp((int)(u * X), 0, X - 1);
        int cy = Math.Clamp((int)(v * Y), 0, Y - 1);
        return Index(cx, cy, Slice(viewDepth));
    }
}

/// <summary>
/// CPU-built clustered light lists (Tier 1 item 13) for GLES 3.0 (no compute): light data, per-cluster
/// (offset, count) headers and the light index list are packed into one RGBA32F texture of width
/// <see cref="TexWidth"/>, sampled with <c>texelFetch</c> by deferred lighting and forward Standard.frag.
/// </summary>
public sealed class ClusteredLightSystem : IDisposable
{
    [ThreadStatic] static ClusteredLightSystem? s_active;
    /// <summary>System of the view rendering on this thread (set by <c>ViewRenderResources.RefreshIfDirty</c>).</summary>
    public static ClusteredLightSystem? Active { get => s_active; set => s_active = value; }

    public const int TexWidth = 1024;
    public const int TexelsPerLight = 4;

    readonly GL _gl;
    GPUTexture? _tex;
    int _texRows;
    float[] _data = Array.Empty<float>();
    int[] _counts = Array.Empty<int>();
    int[] _lists = Array.Empty<int>();
    readonly List<Light> _lights = new(256);

    public ClusterGrid Grid { get; private set; }
    public int LightCount { get; private set; }
    public int HeaderBase { get; private set; }
    public int IndexBase { get; private set; }
    public int MaxPerCluster { get; private set; }
    /// <summary>Built this frame and safe to bind.</summary>
    public bool Ready { get; private set; }
    public int ScreenW { get; private set; } = 1;
    public int ScreenH { get; private set; } = 1;

    public ClusteredLightSystem(GL gl) { _gl = gl; }

    /// <summary>
    /// Build clusters for this view. Caps come from <see cref="ProjectQualitySettings.MaxVisibleLights"/> and
    /// <see cref="ProjectQualitySettings.MaxLightsPerCluster"/>; lights are taken nearest-first when over budget.
    /// </summary>
    public void Build(in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos, int screenW, int screenH)
    {
        ScreenW = Math.Max(1, screenW);
        ScreenH = Math.Max(1, screenH);
        var q = ProjectQualitySettings.Current;
        GameRenderPipeline.ExtractNearFar(in proj, out float near, out float far);
        Grid = new ClusterGrid(ClusterGrid.DefaultX, ClusterGrid.DefaultY, ClusterGrid.DefaultZ, near, far);
        int maxLights = Math.Clamp(q.MaxVisibleLights, 1, ProjectQualitySettings.MaxVisibleLightsCap);
        MaxPerCluster = Math.Clamp(q.MaxLightsPerCluster, 1, ProjectQualitySettings.MaxLightsPerClusterCap);

        _lights.Clear();
        foreach (var L in Light.AllLights)
        {
            if (L is not { IsActiveAndEnabled: true, gameObject: not null }) continue;
            if (L.Type == LightType.Directional) continue;
            _lights.Add(L);
        }
        if (_lights.Count > maxLights)
        {
            _lights.Sort((a, b) => SN.Vector3.DistanceSquared(a.GetWorldPosition(), camPos)
                .CompareTo(SN.Vector3.DistanceSquared(b.GetWorldPosition(), camPos)));
            _lights.RemoveRange(maxLights, _lights.Count - maxLights);
        }
        LightCount = _lights.Count;

        int clusters = Grid.Count;
        if (_counts.Length < clusters) _counts = new int[clusters];
        Array.Clear(_counts, 0, clusters);
        if (_lists.Length < clusters * MaxPerCluster) _lists = new int[clusters * MaxPerCluster];

        for (int li = 0; li < LightCount; li++)
        {
            var L = _lights[li];
            if (!Grid.SphereRange(L.GetWorldPosition(), Math.Max(0.25f, L.Range) * 1.02f, in view, in proj,
                    out int x0, out int y0, out int z0, out int x1, out int y1, out int z1))
                continue;
            for (int z = z0; z <= z1; z++)
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                int c = Grid.Index(x, y, z);
                int n = _counts[c];
                if (n >= MaxPerCluster) continue;
                _lists[c * MaxPerCluster + n] = li;
                _counts[c] = n + 1;
            }
        }

        int totalIdx = 0;
        for (int c = 0; c < clusters; c++) totalIdx += _counts[c];
        HeaderBase = LightCount * TexelsPerLight;
        IndexBase = HeaderBase + clusters;
        int texels = IndexBase + (totalIdx + 3) / 4;
        int rows = Math.Max(1, (texels + TexWidth - 1) / TexWidth);
        int floats = rows * TexWidth * 4;
        if (_data.Length < floats) _data = new float[floats];

        PackLights();
        int offset = 0;
        for (int c = 0; c < clusters; c++)
        {
            int h = (HeaderBase + c) * 4;
            _data[h] = offset;
            _data[h + 1] = _counts[c];
            _data[h + 2] = 0f;
            _data[h + 3] = 0f;
            for (int k = 0; k < _counts[c]; k++)
                _data[IndexBase * 4 + offset + k] = _lists[c * MaxPerCluster + k];
            offset += _counts[c];
        }

        Upload(rows);
        Ready = true;
    }

    /// <summary>Stop binding clusters (feature switched off); forward/deferred fall back to their old paths.</summary>
    public void Invalidate() => Ready = false;

    /// <summary>
    /// Build clusters for this frame when <see cref="ProjectQualitySettings.ClusteredLighting"/> is on (creating the
    /// system on first use), or invalidate them when it is off.
    /// </summary>
    public static void Prepare(GL gl, ViewRenderResources res, in SN.Matrix4x4 view, in SN.Matrix4x4 proj,
        SN.Vector3 camPos, int w, int h)
    {
        if (!ProjectQualitySettings.Current.ClusteredLighting)
        {
            res.Clusters?.Invalidate();
            return;
        }
        res.Clusters ??= new ClusteredLightSystem(gl);
        Active = res.Clusters;
        res.Clusters.Build(in view, in proj, camPos, w, h);
    }

    void PackLights()
    {
        bool linear = ProjectQualitySettings.LinearActive;
        for (int i = 0; i < LightCount; i++)
        {
            var L = _lights[i];
            int b = i * TexelsPerLight * 4;
            var p = L.GetWorldPosition();
            _data[b + 0] = p.X; _data[b + 1] = p.Y; _data[b + 2] = p.Z; _data[b + 3] = Math.Max(0.001f, L.Range);
            var color = ProjectQualitySettings.ColorToShader(L.GetFilteredColor01());
            _data[b + 4] = color.X; _data[b + 5] = color.Y; _data[b + 6] = color.Z; _data[b + 7] = L.GetShaderIntensity();
            var dir = SN.Vector3.Normalize(L.GetWorldDirection());
            _data[b + 8] = dir.X; _data[b + 9] = dir.Y; _data[b + 10] = dir.Z;
            _data[b + 11] = L.Type == LightType.Spot ? 1f : 0f;
            _data[b + 12] = MathF.Cos(Math.Clamp(L.InnerAngle, 0.5f, 89f) * MathF.PI / 180f);
            _data[b + 13] = MathF.Cos(Math.Clamp(L.OuterAngle, 1f, 90f) * MathF.PI / 180f);
            _data[b + 14] = LocalShadowAtlas.ActiveSlotFor(_gl, L);
            _data[b + 15] = L.GetFalloffMode(linear);
        }
    }

    unsafe void Upload(int rows)
    {
        if (_tex == null || _texRows < rows)
        {
            _tex?.Dispose();
            _tex = new GPUTexture(_gl);
            _texRows = Math.Max(rows, _texRows + 8);
            _tex.CreateRgbaFloat32(TexWidth, _texRows);
        }
        _gl.BindTexture(TextureTarget.Texture2D, _tex.Handle);
        fixed (float* p = _data)
            _gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, (uint)TexWidth, (uint)rows, PixelFormat.Rgba, PixelType.Float, p);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Binds the cluster texture and the grid uniforms of <c>Common/ClusteredLights.glsl</c>.</summary>
    public void Bind(ShaderProgram sh, int unit, int screenW = 0, int screenH = 0)
    {
        if (_tex == null) return;
        _tex.Bind(TextureUnit.Texture0 + unit);
        sh.SetTexture("uClusterTex", unit);
        sh.SetVector4("uClusterDims", Grid.X, Grid.Y, Grid.Z, MaxPerCluster);
        sh.SetVector4("uClusterZ", Grid.Scale, Grid.Bias, Grid.Near, Grid.Far);
        sh.SetVector4("uClusterBases", LightCount, HeaderBase, IndexBase, 0f);
        sh.SetVector2("uClusterScreen", screenW > 0 ? screenW : ScreenW, screenH > 0 ? screenH : ScreenH);
    }

    /// <summary>Re-binds only the texture (other passes may have used the unit between draws).</summary>
    public void BindTexture(int unit) => _tex?.Bind(TextureUnit.Texture0 + unit);

    public void Dispose()
    {
        _tex?.Dispose();
        _tex = null;
        Ready = false;
    }
}
