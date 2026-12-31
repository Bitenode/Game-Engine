#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game_Engine.Core.Physics;
using Game_Engine.Core.Planet;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// Baked 3D light-probe volume for interior and cave lighting.
/// Stores per-probe sky visibility (alpha) and local bounce irradiance (RGB) inside an oriented
/// box volume (respecting full transform rotation so it aligns cleanly on spherical planets).
/// Bound per-pixel via a 3D RGBA8 texture in deferred lighting and trilinearly sampled on forward draws.
/// </summary>
[ComponentCategory("Rendering")]
public sealed class LightProbeVolume : Behavior
{
    public const int MinGridDim = 2;
    public const int MaxGridDim = 32;

    static readonly List<LightProbeVolume> s_active = new();
    public static IReadOnlyList<LightProbeVolume> ActiveVolumes => s_active;

    /// <summary>
    /// Enables automatic camera-following cave sky occlusion when no manual <see cref="LightProbeVolume"/>
    /// covers the camera near a <see cref="PlanetTerrain"/>. Outdoor pixels stay at skyVis = 1.0.
    /// </summary>
    public static bool AutoPlanetCaveOcclusion { get; set; } = true;

    [Persist] public Vector3 Size { get; set; } = new(24, 12, 24);
    [Persist, Range(MinGridDim, MaxGridDim)] public int GridX { get; set; } = 8;
    [Persist, Range(MinGridDim, MaxGridDim)] public int GridY { get; set; } = 6;
    [Persist, Range(MinGridDim, MaxGridDim)] public int GridZ { get; set; } = 8;
    [Persist, Range(0f, 1f)] public float Strength { get; set; } = 1.0f;
    [Persist, Range(0f, 0.5f)] public float MinAmbientFloor { get; set; } = 0.06f;
    [Persist, Range(0.05f, 20f)] public float BlendDistance { get; set; } = 2.0f;
    [Persist, Range(0f, 2f)] public float BounceIntensity { get; set; } = 0.65f;
    [Persist, Range(8, 64)] public int BakeRayCount { get; set; } = 24;
    [Persist] public float MaxRayDistance { get; set; } = 40f;
    [Persist] public bool BakeOnLoad { get; set; } = true;
    [Persist] public int Priority { get; set; } = 0;

    [Persist, HideInInspector] public string BakedDataBase64 { get; set; } = "";
    [Persist, HideInInspector] public int BakedGridX { get; set; }
    [Persist, HideInInspector] public int BakedGridY { get; set; }
    [Persist, HideInInspector] public int BakedGridZ { get; set; }

    byte[]? _rgba;
    int _dataRevision;
    bool _floatingOriginSubscribed;
    bool _pendingAutoBake;
    int _autoBakeCursor;
    byte[]? _autoBakeScratch;
    SN.Vector3[]? _autoBakeDirs;
    int _autoGx, _autoGy, _autoGz;

    readonly ConditionalWeakTable<GL, GpuProbeTex> _gpuByContext = new();
    static readonly ConditionalWeakTable<GL, GPUTexture> s_fallback3DByContext = new();

    sealed class GpuProbeTex
    {
        public GPUTexture? Texture;
        public int UploadedRevision = -1;
    }

    public bool HasBakedData => _rgba != null && BakedGridX >= MinGridDim && BakedGridY >= MinGridDim && BakedGridZ >= MinGridDim
        && _rgba.Length == BakedGridX * BakedGridY * BakedGridZ * 4;

    public int ProbeCount => HasBakedData ? BakedGridX * BakedGridY * BakedGridZ : 0;

    public override void Awake()
    {
        Register();
        EnsureDataLoaded();
    }

    public override void OnEnable()
    {
        base.OnEnable();
        Register();
        EnsureDataLoaded();
    }

    public override void OnDisable()
    {
        Unregister();
        base.OnDisable();
    }

    public override void OnDestroy()
    {
        Unregister();
    }

    void Register()
    {
        if (!s_active.Contains(this))
            s_active.Add(this);
        if (!_floatingOriginSubscribed)
        {
            _floatingOriginSubscribed = true;
            FloatingOrigin.OriginRebased += OnOriginRebased;
        }
    }

    void Unregister()
    {
        s_active.Remove(this);
        if (_floatingOriginSubscribed)
        {
            _floatingOriginSubscribed = false;
            FloatingOrigin.OriginRebased -= OnOriginRebased;
        }
    }

    void OnOriginRebased(SN.Vector3 delta)
    {
        // WorldToUvwMatrix reads live Transform.LocalToWorldMatrix; nothing stale to fix here.
    }

    void EnsureDataLoaded()
    {
        if (HasBakedData) return;
        if (!string.IsNullOrWhiteSpace(BakedDataBase64)
            && BakedGridX >= MinGridDim && BakedGridY >= MinGridDim && BakedGridZ >= MinGridDim)
        {
            try
            {
                var bytes = Convert.FromBase64String(BakedDataBase64);
                if (bytes.Length == BakedGridX * BakedGridY * BakedGridZ * 4)
                {
                    _rgba = bytes;
                    _dataRevision++;
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[LightProbeVolume] Failed to decode baked probes: {ex.Message}");
            }
        }
        if (BakeOnLoad && gameObject != null)
            _pendingAutoBake = true;
    }

    public override void Update()
    {
        if (!_pendingAutoBake || HasBakedData || gameObject == null) return;
        StepIncrementalBake(maxProbesPerFrame: 24);
    }

    void StepIncrementalBake(int maxProbesPerFrame)
    {
        if (_autoBakeScratch == null)
        {
            _autoGx = Math.Clamp(GridX, MinGridDim, MaxGridDim);
            _autoGy = Math.Clamp(GridY, MinGridDim, MaxGridDim);
            _autoGz = Math.Clamp(GridZ, MinGridDim, MaxGridDim);
            _autoBakeScratch = new byte[_autoGx * _autoGy * _autoGz * 4];
            _autoBakeDirs = BuildHemisphereDirections(Math.Clamp(BakeRayCount, 8, 64));
            _autoBakeCursor = 0;
        }

        int total = _autoGx * _autoGy * _autoGz;
        var world = gameObject!.Transform.LocalToWorldMatrix;
        float sx = MathF.Max(0.1f, (float)(Size?.X ?? 24.0));
        float sy = MathF.Max(0.1f, (float)(Size?.Y ?? 12.0));
        float sz = MathF.Max(0.1f, (float)(Size?.Z ?? 24.0));
        float maxDist = MathF.Max(1f, MaxRayDistance);

        int end = Math.Min(total, _autoBakeCursor + Math.Max(1, maxProbesPerFrame));
        for (int idx = _autoBakeCursor; idx < end; idx++)
        {
            int ix = idx % _autoGx;
            int iy = (idx / _autoGx) % _autoGy;
            int iz = idx / (_autoGx * _autoGy);
            float vx = (ix + 0.5f) / _autoGx - 0.5f;
            float vy = (iy + 0.5f) / _autoGy - 0.5f;
            float vz = (iz + 0.5f) / _autoGz - 0.5f;
            var worldP = SN.Vector3.Transform(new SN.Vector3(vx * sx, vy * sy, vz * sz), world);
            var (skyVis, bounce) = SampleProbeEnvironment(worldP, _autoBakeDirs!, maxDist, null, null);
            int o = idx * 4;
            _autoBakeScratch[o + 0] = ToByte01(bounce.X);
            _autoBakeScratch[o + 1] = ToByte01(bounce.Y);
            _autoBakeScratch[o + 2] = ToByte01(bounce.Z);
            _autoBakeScratch[o + 3] = ToByte01(skyVis);
        }

        _autoBakeCursor = end;
        if (_autoBakeCursor >= total)
        {
            _rgba = _autoBakeScratch;
            BakedGridX = _autoGx;
            BakedGridY = _autoGy;
            BakedGridZ = _autoGz;
            BakedDataBase64 = Convert.ToBase64String(_rgba);
            _autoBakeScratch = null;
            _autoBakeDirs = null;
            _pendingAutoBake = false;
            _dataRevision++;
        }
    }

    /// <summary>Compute world-to-UVW [0,1]^3 matrix respecting full transform TRS and <see cref="Size"/>.</summary>
    public SN.Matrix4x4 GetWorldToUvwMatrix()
    {
        var world = gameObject != null ? gameObject.Transform.LocalToWorldMatrix : SN.Matrix4x4.Identity;
        float sx = MathF.Max(0.1f, (float)(Size?.X ?? 24.0));
        float sy = MathF.Max(0.1f, (float)(Size?.Y ?? 12.0));
        float sz = MathF.Max(0.1f, (float)(Size?.Z ?? 24.0));

        // Local box spans [-sx/2, +sx/2], [-sy/2, +sy/2], [-sz/2, +sz/2].
        // Map local point -> uvw in [0, 1]^3: uvw = local / size + 0.5.
        var uvwToLocal = SN.Matrix4x4.CreateTranslation(-0.5f, -0.5f, -0.5f) * SN.Matrix4x4.CreateScale(sx, sy, sz);
        var uvwToWorld = uvwToLocal * world;
        return SN.Matrix4x4.Invert(uvwToWorld, out var worldToUvw) ? worldToUvw : SN.Matrix4x4.Identity;
    }

    public SN.Vector3 GetHalfExtentsWorld()
    {
        var world = gameObject != null ? gameObject.Transform.LocalToWorldMatrix : SN.Matrix4x4.Identity;
        float rx = new SN.Vector3(world.M11, world.M12, world.M13).Length();
        float ry = new SN.Vector3(world.M21, world.M22, world.M23).Length();
        float rz = new SN.Vector3(world.M31, world.M32, world.M33).Length();
        return new SN.Vector3(
            MathF.Max(0.05f, (float)(Size?.X ?? 24.0) * 0.5f * rx),
            MathF.Max(0.05f, (float)(Size?.Y ?? 12.0) * 0.5f * ry),
            MathF.Max(0.05f, (float)(Size?.Z ?? 24.0) * 0.5f * rz));
    }

    /// <summary>
    /// Bake sky visibility and local light bounce for every probe in the 3D grid by casting
    /// upper-hemisphere rays against <see cref="CollisionWorld"/> and any nearby <see cref="PlanetTerrain"/> crust.
    /// </summary>
    public void Bake(Func<SN.Vector3, SN.Vector3, float, bool>? customOccluder = null)
    {
        int gx = Math.Clamp(GridX, MinGridDim, MaxGridDim);
        int gy = Math.Clamp(GridY, MinGridDim, MaxGridDim);
        int gz = Math.Clamp(GridZ, MinGridDim, MaxGridDim);
        int rayCount = Math.Clamp(BakeRayCount, 8, 64);
        float maxDist = MathF.Max(1f, MaxRayDistance);

        var world = gameObject != null ? gameObject.Transform.LocalToWorldMatrix : SN.Matrix4x4.Identity;
        float sx = MathF.Max(0.1f, (float)(Size?.X ?? 24.0));
        float sy = MathF.Max(0.1f, (float)(Size?.Y ?? 12.0));
        float sz = MathF.Max(0.1f, (float)(Size?.Z ?? 24.0));

        var bytes = new byte[gx * gy * gz * 4];
        var dirs = BuildHemisphereDirections(rayCount);

        // Snapshot nearby active local lights for subtle indirect interior bounce.
        var localLights = new List<(SN.Vector3 pos, float range, SN.Vector3 col)>();
        foreach (var l in Light.AllLights)
        {
            if (l is not { IsActiveAndEnabled: true, gameObject: not null }) continue;
            if (l.Type == LightType.Directional) continue;
            var lp = l.gameObject.Transform.WorldPosition;
            var col = ProjectQualitySettings.ColorToShader(l.GetFilteredColor01()) * MathF.Min(l.GetShaderIntensity(), 8f);
            localLights.Add((lp, MathF.Max(0.5f, l.Range), col));
        }

        for (int iz = 0; iz < gz; iz++)
        {
            float vz = (iz + 0.5f) / gz - 0.5f;
            for (int iy = 0; iy < gy; iy++)
            {
                float vy = (iy + 0.5f) / gy - 0.5f;
                for (int ix = 0; ix < gx; ix++)
                {
                    float vx = (ix + 0.5f) / gx - 0.5f;
                    var localP = new SN.Vector3(vx * sx, vy * sy, vz * sz);
                    var worldP = SN.Vector3.Transform(localP, world);

                    var (skyVis, bounce) = SampleProbeEnvironment(worldP, dirs, maxDist, localLights, customOccluder);

                    int idx = ((iz * gy + iy) * gx + ix) * 4;
                    bytes[idx + 0] = ToByte01(bounce.X);
                    bytes[idx + 1] = ToByte01(bounce.Y);
                    bytes[idx + 2] = ToByte01(bounce.Z);
                    bytes[idx + 3] = ToByte01(skyVis);
                }
            }
        }

        _rgba = bytes;
        BakedGridX = gx;
        BakedGridY = gy;
        BakedGridZ = gz;
        BakedDataBase64 = Convert.ToBase64String(bytes);
        _dataRevision++;
        SceneService.NotifyChanged();
    }

    /// <summary>Assign raw RGBA8 probe data directly (useful for procedural generators and unit tests).</summary>
    public void SetBakedData(int gx, int gy, int gz, byte[] rgba)
    {
        if (gx < MinGridDim || gy < MinGridDim || gz < MinGridDim)
            throw new ArgumentOutOfRangeException(nameof(gx));
        if (rgba == null || rgba.Length != gx * gy * gz * 4)
            throw new ArgumentException("RGBA buffer length must equal gx * gy * gz * 4.", nameof(rgba));

        _rgba = (byte[])rgba.Clone();
        BakedGridX = gx;
        BakedGridY = gy;
        BakedGridZ = gz;
        BakedDataBase64 = Convert.ToBase64String(_rgba);
        _dataRevision++;
    }

    /// <summary>
    /// Trilinearly sample this volume at <paramref name="worldPos"/>.
    /// Returns false when outside the volume bounds or unbaked.
    /// </summary>
    public bool TrySample(SN.Vector3 worldPos, out float skyVis, out SN.Vector3 bounce, out float edgeWeight)
    {
        skyVis = 1f;
        bounce = SN.Vector3.Zero;
        edgeWeight = 0f;

        if (!HasBakedData || _rgba == null) return false;

        var worldToUvw = GetWorldToUvwMatrix();
        var uvw = SN.Vector3.Transform(worldPos, worldToUvw);
        if (uvw.X < 0f || uvw.X > 1f || uvw.Y < 0f || uvw.Y > 1f || uvw.Z < 0f || uvw.Z > 1f)
            return false;

        var half = GetHalfExtentsWorld();
        float bx = Math.Clamp(BlendDistance / MathF.Max(0.1f, half.X * 2f), 0.01f, 0.49f);
        float by = Math.Clamp(BlendDistance / MathF.Max(0.1f, half.Y * 2f), 0.01f, 0.49f);
        float bz = Math.Clamp(BlendDistance / MathF.Max(0.1f, half.Z * 2f), 0.01f, 0.49f);

        float wx = SmoothEdge(uvw.X, bx);
        float wy = SmoothEdge(uvw.Y, by);
        float wz = SmoothEdge(uvw.Z, bz);
        edgeWeight = wx * wy * wz;
        if (edgeWeight <= 1e-4f) return false;

        var rgba = SampleTrilinear(_rgba, BakedGridX, BakedGridY, BakedGridZ, uvw);
        float rawSky = MathF.Max(rgba.W, Math.Clamp(MinAmbientFloor, 0f, 1f));
        float str = Math.Clamp(Strength, 0f, 1f);
        skyVis = 1f + (rawSky - 1f) * (edgeWeight * str);
        bounce = new SN.Vector3(rgba.X, rgba.Y, rgba.Z) * (edgeWeight * BounceIntensity);
        return true;
    }

    /// <summary>Evaluate all active manual volumes (and optional automatic planet cave grid) at <paramref name="worldPos"/>.</summary>
    public static void SampleWorld(SN.Vector3 worldPos, out float skyVis, out SN.Vector3 bounce)
    {
        skyVis = 1f;
        bounce = SN.Vector3.Zero;

        LightProbeVolume? best = null;
        float bestSky = 1f;
        SN.Vector3 bestBounce = SN.Vector3.Zero;
        float bestWeight = 0f;
        int bestPrio = int.MinValue;

        for (int i = 0; i < s_active.Count; i++)
        {
            var vol = s_active[i];
            if (vol == null || !vol.IsActiveAndEnabled || !vol.HasBakedData) continue;
            if (!vol.TrySample(worldPos, out float sv, out var b, out float w)) continue;
            if (best == null || vol.Priority > bestPrio || (vol.Priority == bestPrio && w > bestWeight))
            {
                best = vol;
                bestSky = sv;
                bestBounce = b;
                bestWeight = w;
                bestPrio = vol.Priority;
            }
        }

        if (best != null)
        {
            skyVis = bestSky;
            bounce = bestBounce;
            return;
        }

        if (AutoPlanetCaveOcclusion && PlanetCaveProbeCache.TrySample(worldPos, out float caveSky, out var caveBounce))
        {
            skyVis = caveSky;
            bounce = caveBounce;
        }
    }

    /// <summary>
    /// Bind the most relevant active <see cref="LightProbeVolume"/> (or automatic planet cave volume)
    /// to <paramref name="shader"/> using a 2×2×2 trilinear uniform array (0 extra texture units so
    /// GLES 3.0 / ANGLE stays strictly within MAX_TEXTURE_IMAGE_UNITS = 16).
    /// </summary>
    public static void BindToDeferredShader(GL gl, ShaderProgram shader, SN.Vector3 camPos, int unit = 15)
    {
        if (shader.GetUniformLocation("uHasLightProbe") < 0) return;

        Span<SN.Vector4> corners = stackalloc SN.Vector4[8];
        LightProbeVolume? chosen = PickVolumeForCamera(camPos);
        if (chosen != null && chosen.HasBakedData && chosen._rgba != null)
        {
            ExtractTrilinearCorners(chosen._rgba, chosen.BakedGridX, chosen.BakedGridY, chosen.BakedGridZ, corners);
            shader.SetInt("uHasLightProbe", 1);
            shader.SetMatrix4("uLightProbeWorldToUvw", chosen.GetWorldToUvwMatrix());
            var half = chosen.GetHalfExtentsWorld();
            float minDim = MathF.Max(0.2f, MathF.Min(half.X, MathF.Min(half.Y, half.Z)) * 2f);
            float blendNorm = Math.Clamp(chosen.BlendDistance / minDim, 0.01f, 0.49f);
            shader.SetVector4("uLightProbeParams",
                Math.Clamp(chosen.Strength, 0f, 1f),
                Math.Clamp(chosen.MinAmbientFloor, 0f, 1f),
                blendNorm,
                Math.Clamp(chosen.BounceIntensity, 0f, 2f));
            shader.SetVector4Array("uLightProbeCells", corners);
            return;
        }

        // Automatic camera-following planet cave sky occlusion (amortized incremental bake).
        if (AutoPlanetCaveOcclusion && PlanetCaveProbeCache.TryBind(shader, camPos, corners))
            return;

        shader.SetInt("uHasLightProbe", 0);
        shader.SetMatrix4("uLightProbeWorldToUvw", SN.Matrix4x4.Identity);
        shader.SetVector4("uLightProbeParams", 0f, 1f, 0.1f, 0f);
    }

    internal static void ExtractTrilinearCorners(byte[] rgba, int gx, int gy, int gz, Span<SN.Vector4> corners8)
    {
        // Sample the 8 octant centers (0.25 / 0.75) of the baked 3D grid so the 2x2x2 trilinear
        // representation captures indoor/outdoor gradients cleanly across X, Y, Z with 0 samplers.
        for (int iz = 0; iz < 2; iz++)
        {
            float vz = iz == 0 ? 0.25f : 0.75f;
            for (int iy = 0; iy < 2; iy++)
            {
                float vy = iy == 0 ? 0.25f : 0.75f;
                for (int ix = 0; ix < 2; ix++)
                {
                    float vx = ix == 0 ? 0.25f : 0.75f;
                    corners8[(iz << 2) | (iy << 1) | ix] = SampleTrilinear(rgba, gx, gy, gz, new SN.Vector3(vx, vy, vz));
                }
            }
        }
    }

    /// <summary>Bind per-object trilinearly sampled interior probe values for forward shaders (0 extra texture units).</summary>
    public static void BindForwardSample(ShaderProgram shader, SN.Vector3 worldPos)
    {
        if (shader.GetUniformLocation("uHasLightProbeSample") < 0) return;
        SampleWorld(worldPos, out float skyVis, out var bounce);
        bool active = skyVis < 0.999f || bounce.LengthSquared() > 1e-6f;
        shader.SetInt("uHasLightProbeSample", active ? 1 : 0);
        shader.SetVector4("uLightProbeSample", skyVis, bounce.X, bounce.Y, bounce.Z);
    }

#if !PLAYER
    /// <summary>Custom inspector adding a live Bake button and probe status above the default properties.</summary>
    public Avalonia.Controls.Control BuildInspector(Game_Engine.Views.InspectorContext ctx)
    {
        var panel = new Avalonia.Controls.StackPanel { Spacing = 6 };
        var status = new Avalonia.Controls.TextBlock
        {
            Text = HasBakedData
                ? $"Baked: {BakedGridX}×{BakedGridY}×{BakedGridZ} ({ProbeCount} probes)"
                : "Not baked yet (click Bake Light Probes or enable BakeOnLoad).",
            Opacity = 0.85,
            FontSize = 12,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        var bakeBtn = new Avalonia.Controls.Button
        {
            Content = "Bake Light Probes",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        bakeBtn.Click += (_, _) =>
        {
            Bake();
            status.Text = HasBakedData
                ? $"Baked: {BakedGridX}×{BakedGridY}×{BakedGridZ} ({ProbeCount} probes)"
                : "Bake failed.";
        };
        panel.Children.Add(bakeBtn);
        panel.Children.Add(status);
        panel.Children.Add(ctx.DefaultInspector());
        return panel;
    }
#endif

    static LightProbeVolume? PickVolumeForCamera(SN.Vector3 camPos)
    {
        LightProbeVolume? best = null;
        int bestPrio = int.MinValue;
        float bestDistSq = float.PositiveInfinity;

        for (int i = 0; i < s_active.Count; i++)
        {
            var v = s_active[i];
            if (v == null || !v.IsActiveAndEnabled || !v.HasBakedData || v.gameObject == null) continue;

            var uvw = SN.Vector3.Transform(camPos, v.GetWorldToUvwMatrix());
            // Consider volumes the camera is inside or within 1x volume radius of.
            float dx = MathF.Max(0f, MathF.Max(-uvw.X, uvw.X - 1f));
            float dy = MathF.Max(0f, MathF.Max(-uvw.Y, uvw.Y - 1f));
            float dz = MathF.Max(0f, MathF.Max(-uvw.Z, uvw.Z - 1f));
            float uvwDistSq = dx * dx + dy * dy + dz * dz;
            if (uvwDistSq > 4.0f) continue;

            bool inside = uvwDistSq <= 1e-6f;
            int effPrio = v.Priority + (inside ? 1000 : 0);
            if (best == null || effPrio > bestPrio || (effPrio == bestPrio && uvwDistSq < bestDistSq))
            {
                best = v;
                bestPrio = effPrio;
                bestDistSq = uvwDistSq;
            }
        }
        return best;
    }

    GPUTexture? GetOrUploadGpuTexture(GL gl)
    {
        if (!HasBakedData || _rgba == null) return null;
        var entry = _gpuByContext.GetOrCreateValue(gl);
        if (entry.Texture == null)
            entry.Texture = new GPUTexture(gl);
        if (entry.UploadedRevision != _dataRevision)
        {
            entry.Texture.Upload3DRgba8(BakedGridX, BakedGridY, BakedGridZ, _rgba);
            entry.UploadedRevision = _dataRevision;
        }
        return entry.Texture;
    }

    internal static GPUTexture GetFallback3D(GL gl)
    {
        return s_fallback3DByContext.GetValue(gl, g =>
        {
            var tex = new GPUTexture(g);
            tex.Upload3DRgba8(1, 1, 1, new byte[] { 0, 0, 0, 255 });
            return tex;
        });
    }

    internal static (float skyVis, SN.Vector3 bounce) SampleProbeEnvironment(
        SN.Vector3 worldP,
        SN.Vector3[] hemiDirs,
        float maxDist,
        List<(SN.Vector3 pos, float range, SN.Vector3 col)>? localLights,
        Func<SN.Vector3, SN.Vector3, float, bool>? customOccluder)
    {
        // Align hemisphere "up" to local planet radial up when near a planet.
        PlanetTerrain? nearestPlanet = null;
        float nearestAlt = float.PositiveInfinity;
        SN.Vector3 up = SN.Vector3.UnitY;

        var planets = PlanetTerrain.ActivePlanets;
        for (int i = 0; i < planets.Count; i++)
        {
            var p = planets[i];
            if (p == null || !p.IsActiveAndEnabled) continue;
            var c = p.GetWorldCenter();
            float r = MathF.Max(1f, (p.Config?.Radius ?? p.Radius) * p.GetWorldRadiusScale());
            var d = worldP - c;
            float len = d.Length();
            float alt = MathF.Abs(len - r);
            if (alt < r * 0.5f && alt < nearestAlt)
            {
                nearestAlt = alt;
                nearestPlanet = p;
                up = len > 1e-4f ? d / len : SN.Vector3.UnitY;
            }
        }

        // Build tangent basis around up
        var refAxis = MathF.Abs(up.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        var east = SN.Vector3.Normalize(SN.Vector3.Cross(refAxis, up));
        var north = SN.Vector3.Normalize(SN.Vector3.Cross(up, east));

        int visible = 0;
        for (int r = 0; r < hemiDirs.Length; r++)
        {
            var ld = hemiDirs[r];
            var rayDir = SN.Vector3.Normalize(east * ld.X + up * ld.Y + north * ld.Z);
            bool hit = customOccluder != null
                ? customOccluder(worldP, rayDir, maxDist)
                : IsSkyRayOccluded(worldP, rayDir, maxDist, nearestPlanet);
            if (!hit) visible++;
        }
        float skyVis = hemiDirs.Length > 0 ? (float)visible / hemiDirs.Length : 1f;

        // Subtle indirect bounce from nearby active local lights
        SN.Vector3 bounce = SN.Vector3.Zero;
        if (localLights != null && localLights.Count > 0)
        {
            for (int i = 0; i < localLights.Count; i++)
            {
                var (lp, range, col) = localLights[i];
                var toL = lp - worldP;
                float dist = toL.Length();
                if (dist >= range || dist < 1e-4f) continue;
                float t = 1f - dist / range;
                float atten = t * t * 0.35f;
                var dir = toL / dist;
                bool blocked = customOccluder != null
                    ? customOccluder(worldP, dir, dist - 0.15f)
                    : IsPhysicsOccluded(worldP + dir * 0.12f, dir, MathF.Max(0.05f, dist - 0.2f));
                if (!blocked)
                    bounce += col * atten;
            }
            bounce = new SN.Vector3(Math.Clamp(bounce.X, 0f, 1f), Math.Clamp(bounce.Y, 0f, 1f), Math.Clamp(bounce.Z, 0f, 1f));
        }

        return (skyVis, bounce);
    }

    static bool IsPhysicsOccluded(SN.Vector3 origin, SN.Vector3 dir, float maxDist)
    {
        if (!CollisionWorld.Raycast(origin, dir, maxDist, out var hit, -1, QueryTriggerInteraction.Ignore))
            return false;
        if (hit.Collider is PlanetCollider)
            return false;
        return hit.Distance > 0.05f && hit.Distance < maxDist;
    }

    static bool IsSkyRayOccluded(SN.Vector3 origin, SN.Vector3 dir, float maxDist, PlanetTerrain? planet)
    {
        if (IsPhysicsOccluded(origin + dir * 0.12f, dir, maxDist))
            return true;

        if (planet != null && planet.Config != null)
        {
            // March coarse steps through planet crust/cave density to detect cave ceilings & overhangs.
            float step = MathF.Min(maxDist / 8f, 3.5f);
            float dist = 0.75f;
            for (int s = 0; s < 8 && dist < maxDist; s++, dist += step)
            {
                var p = origin + dir * dist;
                if (planet.TrySampleWorldDensity(p, out float density) && density < 0f)
                    return true;
                step *= 1.25f;
            }
        }
        return false;
    }

    internal static SN.Vector3[] BuildHemisphereDirections(int count)
    {
        var dirs = new SN.Vector3[count];
        const float goldenAngle = 2.39996323f;
        for (int i = 0; i < count; i++)
        {
            // Bias slightly toward upper sky (y in [0.08, 1.0]) so walls + ceiling strongly attenuate sky.
            float y = 0.08f + 0.92f * ((i + 0.5f) / count);
            float r = MathF.Sqrt(MathF.Max(0f, 1f - y * y));
            float theta = goldenAngle * i;
            dirs[i] = new SN.Vector3(MathF.Cos(theta) * r, y, MathF.Sin(theta) * r);
        }
        return dirs;
    }

    static float SmoothEdge(float u, float blend)
    {
        float d = MathF.Min(u, 1f - u);
        if (d <= 0f) return 0f;
        if (d >= blend) return 1f;
        float t = d / blend;
        return t * t * (3f - 2f * t);
    }

    static SN.Vector4 SampleTrilinear(byte[] rgba, int gx, int gy, int gz, SN.Vector3 uvw)
    {
        float fx = Math.Clamp(uvw.X * gx - 0.5f, 0f, gx - 1f);
        float fy = Math.Clamp(uvw.Y * gy - 0.5f, 0f, gy - 1f);
        float fz = Math.Clamp(uvw.Z * gz - 0.5f, 0f, gz - 1f);

        int x0 = (int)MathF.Floor(fx), x1 = Math.Min(gx - 1, x0 + 1);
        int y0 = (int)MathF.Floor(fy), y1 = Math.Min(gy - 1, y0 + 1);
        int z0 = (int)MathF.Floor(fz), z1 = Math.Min(gz - 1, z0 + 1);

        float tx = fx - x0, ty = fy - y0, tz = fz - z0;

        SN.Vector4 Read(int x, int y, int z)
        {
            int idx = ((z * gy + y) * gx + x) * 4;
            const float inv = 1f / 255f;
            return new SN.Vector4(rgba[idx] * inv, rgba[idx + 1] * inv, rgba[idx + 2] * inv, rgba[idx + 3] * inv);
        }

        var c000 = Read(x0, y0, z0); var c100 = Read(x1, y0, z0);
        var c010 = Read(x0, y1, z0); var c110 = Read(x1, y1, z0);
        var c001 = Read(x0, y0, z1); var c101 = Read(x1, y0, z1);
        var c011 = Read(x0, y1, z1); var c111 = Read(x1, y1, z1);

        var c00 = SN.Vector4.Lerp(c000, c100, tx);
        var c10 = SN.Vector4.Lerp(c010, c110, tx);
        var c01 = SN.Vector4.Lerp(c001, c101, tx);
        var c11 = SN.Vector4.Lerp(c011, c111, tx);

        var c0 = SN.Vector4.Lerp(c00, c10, ty);
        var c1 = SN.Vector4.Lerp(c01, c11, ty);
        return SN.Vector4.Lerp(c0, c1, tz);
    }

    static byte ToByte01(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

    /// <summary>
    /// Amortized camera-following 3D sky-occlusion grid for planet caves and overhangs.
    /// Activates only when the camera is near/below a planet surface crust, baking a small
    /// slice of probes per frame so there is never a main-thread hitch.
    /// </summary>
    internal static class PlanetCaveProbeCache
    {
        const int GX = 8, GY = 6, GZ = 8;
        const float BoxWidth = 36f;
        const float BoxHeight = 24f;
        const float RecenterDist = 9f;
        const int ProbesPerFrame = 24;

        static readonly byte[] s_rgba = new byte[GX * GY * GZ * 4];
        static readonly SN.Vector3[] s_dirs = BuildHemisphereDirections(14);
        static readonly ConditionalWeakTable<GL, GpuProbeTex> s_gpu = new();

        static SN.Vector3 s_anchor;
        static SN.Matrix4x4 s_uvwToWorld = SN.Matrix4x4.Identity;
        static SN.Matrix4x4 s_worldToUvw = SN.Matrix4x4.Identity;
        static bool s_initialized;
        static bool s_hasAnyOcclusion;
        static int s_cursor;
        static int s_revision;
        static bool s_subscribed;

        static void EnsureSubscribed()
        {
            if (s_subscribed) return;
            s_subscribed = true;
            FloatingOrigin.OriginRebased += OnRebase;
            SceneService.SceneReplaced += Reset;
        }

        static void OnRebase(SN.Vector3 delta)
        {
            if (!s_initialized) return;
            s_anchor += delta;
            var shift = SN.Matrix4x4.CreateTranslation(delta);
            s_uvwToWorld *= shift;
            if (!SN.Matrix4x4.Invert(s_uvwToWorld, out s_worldToUvw))
                s_initialized = false;
        }

        public static void Reset()
        {
            s_initialized = false;
            s_hasAnyOcclusion = false;
            s_cursor = 0;
            for (int i = 0; i < s_rgba.Length; i += 4)
            {
                s_rgba[i] = 0; s_rgba[i + 1] = 0; s_rgba[i + 2] = 0; s_rgba[i + 3] = 255;
            }
            s_revision++;
        }

        static PlanetTerrain? FindNearPlanet(SN.Vector3 camPos, out SN.Vector3 up, out bool nearOrInCave)
        {
            up = SN.Vector3.UnitY;
            nearOrInCave = false;
            var planets = PlanetTerrain.ActivePlanets;
            for (int i = 0; i < planets.Count; i++)
            {
                var p = planets[i];
                if (p == null || !p.IsActiveAndEnabled || p.Config == null) continue;
                var c = p.GetWorldCenter();
                float scale = p.GetWorldRadiusScale();
                float baseR = MathF.Max(1f, p.Config.Radius * scale);
                var toCam = camPos - c;
                float dist = toCam.Length();
                if (dist > baseR + MathF.Max(220f, baseR * 0.2f)) continue;
                up = dist > 1e-4f ? toCam / dist : SN.Vector3.UnitY;
                float surfR = p.SampleStandWorldRadius(up);
                // Engage when camera is below or within 18m of surface so cave mouths & interiors darken smoothly.
                if (dist <= surfR + 18f)
                {
                    nearOrInCave = true;
                    return p;
                }
            }
            return null;
        }

        static void StepUpdate(SN.Vector3 camPos, PlanetTerrain planet, SN.Vector3 up)
        {
            EnsureSubscribed();

            if (!s_initialized || SN.Vector3.DistanceSquared(camPos, s_anchor) > RecenterDist * RecenterDist)
            {
                s_anchor = camPos;
                var refAxis = MathF.Abs(up.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
                var east = SN.Vector3.Normalize(SN.Vector3.Cross(refAxis, up));
                var north = SN.Vector3.Normalize(SN.Vector3.Cross(up, east));
                var rot = new SN.Matrix4x4(
                    east.X, east.Y, east.Z, 0f,
                    up.X, up.Y, up.Z, 0f,
                    north.X, north.Y, north.Z, 0f,
                    camPos.X, camPos.Y, camPos.Z, 1f);
                var uvwToLocal = SN.Matrix4x4.CreateTranslation(-0.5f, -0.5f, -0.5f)
                               * SN.Matrix4x4.CreateScale(BoxWidth, BoxHeight, BoxWidth);
                s_uvwToWorld = uvwToLocal * rot;
                SN.Matrix4x4.Invert(s_uvwToWorld, out s_worldToUvw);

                // Initialize to outdoor unoccluded white so probes never pop black while baking.
                for (int i = 0; i < s_rgba.Length; i += 4)
                {
                    s_rgba[i] = 0; s_rgba[i + 1] = 0; s_rgba[i + 2] = 0; s_rgba[i + 3] = 255;
                }
                s_cursor = 0;
                s_hasAnyOcclusion = false;
                s_initialized = true;
                s_revision++;
            }

            int total = GX * GY * GZ;
            if (s_cursor >= total) return;

            int end = Math.Min(total, s_cursor + ProbesPerFrame);
            for (int idx = s_cursor; idx < end; idx++)
            {
                int ix = idx % GX;
                int iy = (idx / GX) % GY;
                int iz = idx / (GX * GY);
                var uvw = new SN.Vector3((ix + 0.5f) / GX, (iy + 0.5f) / GY, (iz + 0.5f) / GZ);
                var worldP = SN.Vector3.Transform(uvw, s_uvwToWorld);

                var (skyVis, _) = SampleProbeEnvironment(worldP, s_dirs, 28f, null, null);
                byte sv = ToByte01(skyVis);
                if (sv < 245) s_hasAnyOcclusion = true;
                int o = idx * 4;
                s_rgba[o] = 0; s_rgba[o + 1] = 0; s_rgba[o + 2] = 0; s_rgba[o + 3] = sv;
            }
            s_cursor = end;
            s_revision++;
        }

        public static bool TryBind(ShaderProgram shader, SN.Vector3 camPos, Span<SN.Vector4> corners8)
        {
            var planet = FindNearPlanet(camPos, out var up, out bool nearOrInCave);
            if (planet == null || !nearOrInCave) return false;

            StepUpdate(camPos, planet, up);
            if (!s_initialized || !s_hasAnyOcclusion) return false;

            ExtractTrilinearCorners(s_rgba, GX, GY, GZ, corners8);
            shader.SetInt("uHasLightProbe", 1);
            shader.SetMatrix4("uLightProbeWorldToUvw", s_worldToUvw);
            shader.SetVector4("uLightProbeParams", 0.92f, 0.08f, 0.15f, 0f);
            shader.SetVector4Array("uLightProbeCells", corners8);
            return true;
        }

        public static bool TrySample(SN.Vector3 worldPos, out float skyVis, out SN.Vector3 bounce)
        {
            skyVis = 1f;
            bounce = SN.Vector3.Zero;
            if (!s_initialized || !s_hasAnyOcclusion) return false;
            var uvw = SN.Vector3.Transform(worldPos, s_worldToUvw);
            if (uvw.X < 0f || uvw.X > 1f || uvw.Y < 0f || uvw.Y > 1f || uvw.Z < 0f || uvw.Z > 1f)
                return false;
            float w = SmoothEdge(uvw.X, 0.15f) * SmoothEdge(uvw.Y, 0.15f) * SmoothEdge(uvw.Z, 0.15f);
            if (w <= 1e-4f) return false;
            var rgba = SampleTrilinear(s_rgba, GX, GY, GZ, uvw);
            skyVis = 1f + (MathF.Max(rgba.W, 0.08f) - 1f) * (w * 0.92f);
            return true;
        }
    }
}
