#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering.Temporal;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Per-view detector of moved shadow casters for cached local shadow tiles. Each scan compares every
/// shadow-casting mesh object's world matrix and mesh with the previous scan and records the old and new
/// bounds of anything that moved, changed mesh, appeared or disappeared; skinned meshes always count as moved.
/// Owned by one <see cref="GPU.LocalShadowAtlas"/>, so it needs no global frame tick and works with several views.
/// Explicit <see cref="ShadowCasterMotion"/> reports still apply on top (terrain edits, procedural geometry).
/// </summary>
public sealed class ShadowCasterTracker
{
    /// <summary>Moved bounds kept per scan; past this every query answers "moved" (conservative).</summary>
    public const int MaxReports = 4096;

    /// <summary>Skinned bounds come from the bind pose, so they are inflated to cover animated limbs.</summary>
    public const float SkinnedRadiusScale = 1.5f;

    sealed class Entry
    {
        public SN.Matrix4x4 World;
        public object? Mesh;
        public SN.Vector4 Bounds;
        public long Seen;
    }

    readonly Dictionary<object, Entry> _entries = new(ReferenceEqualityComparer.Instance);
    readonly List<SN.Vector4> _moved = new(64);
    readonly List<object> _evict = new();
    long _scan;
    bool _overflow;

    /// <summary>Objects tracked after the last scan.</summary>
    public int TrackedCount => _entries.Count;

    /// <summary>Bounds recorded by the last scan.</summary>
    public int MovedCount => _moved.Count;

    public bool Overflow => _overflow;

    /// <summary>Walk the open scene (same filters as the shadow pass) and record what moved since the last scan.</summary>
    public void Scan()
    {
        BeginScan();
        foreach (var root in SceneService.Root)
            Visit(root, SN.Matrix4x4.Identity);
        EndScan();
    }

    public void BeginScan()
    {
        _scan++;
        _moved.Clear();
        _overflow = false;
    }

    /// <summary>
    /// Record one caster for this scan. <paramref name="bounds"/> is its world sphere (xyz, w = radius);
    /// <paramref name="mesh"/> identifies its geometry; <paramref name="alwaysMoved"/> marks deforming casters.
    /// </summary>
    public void Observe(object key, in SN.Matrix4x4 world, SN.Vector4 bounds, object? mesh, bool alwaysMoved)
    {
        if (!_entries.TryGetValue(key, out var e))
        {
            e = new Entry();
            _entries[key] = e;
            Report(bounds);
        }
        else if (alwaysMoved || !ReferenceEquals(e.Mesh, mesh) || !MotionVectorStore.MatrixNearlyEqual(e.World, world))
        {
            Report(e.Bounds);
            Report(bounds);
        }
        e.World = world;
        e.Mesh = mesh;
        e.Bounds = bounds;
        e.Seen = _scan;
    }

    /// <summary>Casters not observed this scan were disabled or destroyed: their old bounds count as moved.</summary>
    public void EndScan()
    {
        foreach (var kv in _entries)
        {
            if (kv.Value.Seen == _scan) continue;
            Report(kv.Value.Bounds);
            _evict.Add(kv.Key);
        }
        for (int i = 0; i < _evict.Count; i++) _entries.Remove(_evict[i]);
        _evict.Clear();
    }

    /// <summary>True when a caster recorded by the last scan overlaps the sphere.</summary>
    public bool AnyMovedNear(SN.Vector3 center, float radius)
    {
        if (_overflow) return true;
        radius = MathF.Max(0f, radius);
        for (int i = 0; i < _moved.Count; i++)
        {
            var b = _moved[i];
            float rr = radius + b.W;
            float dx = b.X - center.X, dy = b.Y - center.Y, dz = b.Z - center.Z;
            if (dx * dx + dy * dy + dz * dz <= rr * rr) return true;
        }
        return false;
    }

    public void Clear()
    {
        _entries.Clear();
        _moved.Clear();
        _overflow = false;
    }

    void Report(SN.Vector4 bounds)
    {
        if (!float.IsFinite(bounds.X) || !float.IsFinite(bounds.Y) || !float.IsFinite(bounds.Z) || !float.IsFinite(bounds.W)
            || _moved.Count >= MaxReports)
        {
            _overflow = true;
            return;
        }
        _moved.Add(bounds);
    }

    void Visit(GameObject go, in SN.Matrix4x4 parentWorld)
    {
        if (!go.Enabled) return;
        if (go.Name != null && (go.Name.StartsWith("PlanetChunk_", StringComparison.Ordinal) || go.Name == "PlanetWater"))
            return;

        var world = TransformUtil.WorldFromTransform(go.Transform) * parentWorld;

        var behaviors = go.Behaviors;
        bool casts = false, skinned = false;
        for (int i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] is MeshRenderer { Enabled: true, CastShadows: true } mr)
            {
                casts = true;
                if (mr is SkinnedMeshRenderer) skinned = true;
            }
        }
        if (casts)
        {
            Mesh? first = null;
            var bounds = SN.Vector4.Zero;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is not MeshFilter { Enabled: true, Mesh: { } mesh }) continue;
                var s = SceneRenderer.MeshWorldSphere(mesh, in world);
                bounds = first == null ? s : Union(bounds, s);
                first ??= mesh;
            }
            if (first != null)
            {
                if (skinned) bounds.W *= SkinnedRadiusScale;
                Observe(go, in world, bounds, first, skinned);
            }
        }

        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
            Visit(children[i], in world);
    }

    static SN.Vector4 Union(SN.Vector4 a, SN.Vector4 b)
    {
        var ca = new SN.Vector3(a.X, a.Y, a.Z);
        var cb = new SN.Vector3(b.X, b.Y, b.Z);
        float d = SN.Vector3.Distance(ca, cb);
        if (d + b.W <= a.W) return a;
        if (d + a.W <= b.W) return b;
        float r = (d + a.W + b.W) * 0.5f;
        var c = d > 1e-6f ? ca + (cb - ca) * ((r - a.W) / d) : ca;
        return new SN.Vector4(c, r);
    }
}
