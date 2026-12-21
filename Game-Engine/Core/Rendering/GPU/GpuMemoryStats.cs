#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// Estimated GPU memory held by engine textures and meshes. Upload sites report the size of
/// each owner's current allocation (replacing any previous size for that owner); dispose sites
/// release it. Totals are read by the profiler.
/// </summary>
public static class GpuMemoryStats
{
    static readonly object s_gate = new();
    static readonly Dictionary<object, long> s_textures = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<object, long> s_meshes = new(ReferenceEqualityComparer.Instance);
    static long s_textureBytes;
    static long s_meshBytes;

    public static long TextureBytes => Interlocked.Read(ref s_textureBytes);
    public static long MeshBytes => Interlocked.Read(ref s_meshBytes);

    public static int TextureCount { get { lock (s_gate) return s_textures.Count; } }
    public static int MeshCount { get { lock (s_gate) return s_meshes.Count; } }

    /// <summary>Record that <paramref name="owner"/> now holds <paramref name="bytes"/> of texture memory.</summary>
    public static void SetTexture(object owner, long bytes) => Set(s_textures, ref s_textureBytes, owner, bytes);

    public static void ReleaseTexture(object owner) => Release(s_textures, ref s_textureBytes, owner);

    /// <summary>Record that <paramref name="owner"/> now holds <paramref name="bytes"/> of vertex/index buffer memory.</summary>
    public static void SetMesh(object owner, long bytes) => Set(s_meshes, ref s_meshBytes, owner, bytes);

    public static void ReleaseMesh(object owner) => Release(s_meshes, ref s_meshBytes, owner);

    /// <summary>
    /// Estimated bytes for a <paramref name="width"/>×<paramref name="height"/> texture with
    /// <paramref name="layers"/> layers (6 for cubemaps). A full mip chain adds one third.
    /// </summary>
    public static long EstimateTextureBytes(int width, int height, int bytesPerPixel, bool mipmapped, int layers = 1)
    {
        if (width <= 0 || height <= 0 || bytesPerPixel <= 0 || layers <= 0) return 0;
        long b = (long)width * height * bytesPerPixel * layers;
        return mipmapped ? b * 4 / 3 : b;
    }

    /// <summary>Forget all tracked allocations (tests, or a full context teardown).</summary>
    public static void Reset()
    {
        lock (s_gate)
        {
            s_textures.Clear();
            s_meshes.Clear();
            Interlocked.Exchange(ref s_textureBytes, 0);
            Interlocked.Exchange(ref s_meshBytes, 0);
        }
    }

    static void Set(Dictionary<object, long> map, ref long total, object owner, long bytes)
    {
        if (owner == null) return;
        bytes = Math.Max(0, bytes);
        lock (s_gate)
        {
            map.TryGetValue(owner, out long old);
            if (bytes == 0) map.Remove(owner);
            else map[owner] = bytes;
            Interlocked.Add(ref total, bytes - old);
        }
    }

    static void Release(Dictionary<object, long> map, ref long total, object owner)
    {
        if (owner == null) return;
        lock (s_gate)
        {
            if (map.Remove(owner, out long old))
                Interlocked.Add(ref total, -old);
        }
    }
}
