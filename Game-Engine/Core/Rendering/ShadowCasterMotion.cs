#nullable enable
using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// World-space bounds of shadow casters that moved recently, used by <see cref="GPU.LocalShadowAtlas"/>
/// to decide whether a cached local shadow tile is still valid. Bounds reported during the current and
/// the previous frame both count, so a report that lands after the shadow pass is still seen next frame.
/// GL-free and thread-safe.
/// </summary>
public static class ShadowCasterMotion
{
    /// <summary>Reports kept per frame; past this every query answers "moved" (conservative).</summary>
    public const int MaxReportsPerFrame = 4096;

    static readonly object s_lock = new();
    static List<SN.Vector4> s_current = new(64);
    static List<SN.Vector4> s_previous = new(64);
    static bool s_currentOverflow;
    static bool s_previousOverflow;
    static long s_frame;
    static int s_version;

    /// <summary>Incremented by <see cref="BeginFrame"/>.</summary>
    public static long Frame { get { lock (s_lock) return s_frame; } }

    /// <summary>Incremented by <see cref="InvalidateAll"/>; caches compare it to drop every cached tile.</summary>
    public static int Version { get { lock (s_lock) return s_version; } }

    /// <summary>Start a new frame: the current reports become the previous frame's.</summary>
    public static void BeginFrame()
    {
        lock (s_lock)
        {
            (s_previous, s_current) = (s_current, s_previous);
            s_current.Clear();
            s_previousOverflow = s_currentOverflow;
            s_currentOverflow = false;
            s_frame++;
        }
    }

    /// <summary>A shadow caster inside this sphere moved, appeared or disappeared this frame.</summary>
    public static void ReportMovedBounds(SN.Vector3 center, float radius)
    {
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z) || float.IsNaN(radius))
        {
            lock (s_lock) s_currentOverflow = true;
            return;
        }
        lock (s_lock)
        {
            if (s_current.Count >= MaxReportsPerFrame) { s_currentOverflow = true; return; }
            s_current.Add(new SN.Vector4(center, MathF.Max(0f, radius)));
        }
    }

    /// <summary>True when any caster reported movement this frame or the previous one.</summary>
    public static bool AnyMoved()
    {
        lock (s_lock)
        {
            if (s_currentOverflow || s_previousOverflow) return true;
            return s_current.Count > 0 || s_previous.Count > 0;
        }
    }

    /// <summary>True when a caster reported this or the previous frame overlaps the sphere.</summary>
    public static bool AnyMovedNear(SN.Vector3 center, float radius)
    {
        lock (s_lock)
        {
            if (s_currentOverflow || s_previousOverflow) return true;
            return Overlaps(s_current, center, radius) || Overlaps(s_previous, center, radius);
        }
    }

    /// <summary>Drop every cached local shadow (scene load, objects spawned or destroyed, settings change).</summary>
    public static void InvalidateAll()
    {
        lock (s_lock) s_version++;
    }

    /// <summary>Forget all reports (tests / scene teardown). Keeps <see cref="Frame"/> and <see cref="Version"/>.</summary>
    public static void Reset()
    {
        lock (s_lock)
        {
            s_current.Clear();
            s_previous.Clear();
            s_currentOverflow = false;
            s_previousOverflow = false;
        }
    }

    static bool Overlaps(List<SN.Vector4> list, SN.Vector3 c, float r)
    {
        r = MathF.Max(0f, r);
        for (int i = 0; i < list.Count; i++)
        {
            var b = list[i];
            float rr = r + b.W;
            float dx = b.X - c.X, dy = b.Y - c.Y, dz = b.Z - c.Z;
            if (dx * dx + dy * dy + dz * dz <= rr * rr) return true;
        }
        return false;
    }
}

/// <summary>Everything about a local light that changes its shadow depth tiles.</summary>
public struct LocalShadowSignature
{
    public SN.Vector3 Position;
    /// <summary>Spot direction (ignored for point lights).</summary>
    public SN.Vector3 Direction;
    public float Range;
    public float InnerAngle;
    public float OuterAngle;
    public float Bias;
    public bool IsPoint;
    public int TileSize;

    public const float Epsilon = 1e-4f;

    public readonly bool Matches(in LocalShadowSignature o)
    {
        if (IsPoint != o.IsPoint || TileSize != o.TileSize) return false;
        if (!Near(Position, o.Position) || !Near(Range, o.Range) || !Near(Bias, o.Bias)) return false;
        if (IsPoint) return true;
        return Near(Direction, o.Direction) && Near(InnerAngle, o.InnerAngle) && Near(OuterAngle, o.OuterAngle);
    }

    static bool Near(float a, float b) => MathF.Abs(a - b) <= Epsilon * MathF.Max(1f, MathF.Abs(a));
    static bool Near(SN.Vector3 a, SN.Vector3 b) => Near(a.X, b.X) && Near(a.Y, b.Y) && Near(a.Z, b.Z);
}

/// <summary>Cache decisions for <see cref="GPU.LocalShadowAtlas"/> (pure, unit-tested).</summary>
public static class LocalShadowCache
{
    /// <summary>Cached tiles are re-rendered at least this often (frames) to pick up unreported changes.</summary>
    public const int DefaultRefreshFrames = 60;

    /// <summary>
    /// True when a light's tiles must be re-rendered this frame: caching off, nothing cached yet, the light
    /// changed, a caster moved inside its range, or the cached tiles are older than <paramref name="refreshFrames"/>.
    /// </summary>
    public static bool NeedsRender(bool cacheEnabled, bool hasCachedTiles, in LocalShadowSignature previous,
        in LocalShadowSignature current, bool casterMovedNear, long framesSinceRender, int refreshFrames)
    {
        if (!cacheEnabled || !hasCachedTiles) return true;
        if (!previous.Matches(in current)) return true;
        if (casterMovedNear) return true;
        if (refreshFrames > 0 && framesSinceRender >= refreshFrames) return true;
        return framesSinceRender < 0;
    }
}
