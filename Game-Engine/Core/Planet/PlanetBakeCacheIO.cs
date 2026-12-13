#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Game_Engine.Core.Planet;

/// <summary>
/// On-disk cache for <see cref="PlanetCubemapBaker.Bake"/> results. A full surface bake
/// walks the biome graph for every texel of six 512² faces and takes minutes on a large
/// recipe; the player stood on live-graph shells (and dug into a surface the coarse LOD
/// did not show) until it landed. Loading the same bake back takes well under a second.
///
/// Files live in <c>Library/Cache/PlanetBake</c> of the open project, keyed by the
/// compiled recipe hash, seed, radius and bake resolution. Dig deltas are not cached;
/// they come from the <c>.planetvox</c> sidecar as before.
/// </summary>
public static class PlanetBakeCacheIO
{
    public const int FormatVersion = 1;
    static readonly byte[] Magic = [(byte)'G', (byte)'E', (byte)'P', (byte)'B'];

    /// <summary>Project-local cache directory, or a per-user fallback when no project is open.</summary>
    public static string GetCacheDirectory()
    {
        try
        {
            var projRoot = ProjectService.Current?.RootPath;
            if (!string.IsNullOrWhiteSpace(projRoot) && Directory.Exists(projRoot))
                return Path.Combine(projRoot, "Library", "Cache", "PlanetBake");
        }
        catch { }

        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
                return Path.Combine(localAppData, "GameEngine", "PlanetBake");
        }
        catch { }

        return Path.Combine(Path.GetTempPath(), "GameEngine", "PlanetBake");
    }

    /// <summary>
    /// Everything the surface bake depends on that is not already folded into the
    /// recipe hash. A different value means a different cache file.
    /// </summary>
    public static ulong ComputeKey(PlanetConfig config, int resolution)
    {
        unchecked
        {
            const ulong prime = 1099511628211UL;
            ulong h = 14695981039346656037UL;
            void Mix(ulong v)
            {
                h ^= v;
                h *= prime;
            }
            Mix(config.RecipeHash);
            Mix((ulong)(uint)config.Seed);
            Mix((ulong)BitConverter.SingleToInt32Bits(config.Radius));
            Mix((ulong)BitConverter.SingleToInt32Bits(config.RidgeStrength));
            Mix((ulong)BitConverter.SingleToInt32Bits(config.BasinStrength));
            Mix((ulong)(config.UseFlowAccumulationRivers ? 1 : 0));
            Mix((ulong)BitConverter.SingleToInt32Bits(config.FlowRiverThreshold));
            Mix((ulong)(uint)resolution);
            Mix((ulong)(uint)FormatVersion);
            return h;
        }
    }

    public static string GetCachePath(string planetName, PlanetConfig config, int resolution)
    {
        string safe = string.IsNullOrWhiteSpace(planetName) ? "Planet" : planetName;
        foreach (char c in Path.GetInvalidFileNameChars())
            safe = safe.Replace(c, '_');
        return Path.Combine(GetCacheDirectory(), $"{safe}-{ComputeKey(config, resolution):x16}.surfbake");
    }

    /// <summary>Load a cached bake. False (and a reason) when there is none or it does not match.</summary>
    public static bool TryLoad(string path, PlanetConfig config, int resolution,
        out PlanetCubemapBaker.BakeResult result, out string? reason)
    {
        result = default;
        reason = null;
        try
        {
            if (!File.Exists(path))
            {
                reason = "no cache file";
                return false;
            }
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var r = new BinaryReader(fs);
            Span<byte> magic = stackalloc byte[4];
            if (r.Read(magic) != 4 || !magic.SequenceEqual(Magic))
            {
                reason = "bad magic";
                return false;
            }
            if (r.ReadInt32() != FormatVersion)
            {
                reason = "format version";
                return false;
            }
            if (r.ReadUInt64() != ComputeKey(config, resolution))
            {
                reason = "key mismatch";
                return false;
            }
            var surface = PlanetSurfaceCubemap.ReadBakedFrom(r);
            var climate = PlanetClimateAtlas.ReadFrom(r);
            if (surface.Resolution != Math.Clamp(resolution, PlanetSurfaceCubemap.MinResolution, PlanetSurfaceCubemap.MaxResolution))
            {
                reason = "resolution mismatch";
                return false;
            }
            result = new PlanetCubemapBaker.BakeResult(surface, climate);
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>Write a bake atomically (temp file then move). Failures are reported, never thrown.</summary>
    public static bool TrySave(string path, PlanetConfig config, int resolution,
        PlanetCubemapBaker.BakeResult result, out string? error)
    {
        error = null;
        string tmp = path + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var w = new BinaryWriter(fs))
            {
                w.Write(Magic);
                w.Write(FormatVersion);
                w.Write(ComputeKey(config, resolution));
                result.Surface.WriteBakedTo(w);
                result.Climate.WriteTo(w);
            }
            File.Move(tmp, path, overwrite: true);
            PruneStaleSiblings(path);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    /// <summary>Older bakes of the same planet (previous recipes) are ~25 MB each; keep only the current one.</summary>
    static void PruneStaleSiblings(string keepPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(keepPath);
            string name = Path.GetFileName(keepPath);
            int dash = name.LastIndexOf('-');
            if (string.IsNullOrEmpty(dir) || dash <= 0)
                return;
            string prefix = name.Substring(0, dash + 1);
            foreach (var f in Directory.EnumerateFiles(dir, prefix + "*.surfbake"))
            {
                if (!string.Equals(f, keepPath, StringComparison.OrdinalIgnoreCase))
                    File.Delete(f);
            }
        }
        catch { /* cache hygiene only */ }
    }

    // ── raw array helpers ─────────────────────────────────────────────────────

    public static void WriteFloats(BinaryWriter w, float[] data)
    {
        w.Write(data.Length);
        w.Write(MemoryMarshal.AsBytes(data.AsSpan()));
    }

    public static void ReadFloats(BinaryReader r, float[] into)
    {
        int n = r.ReadInt32();
        if (n != into.Length)
            throw new InvalidDataException($"float block {n} != {into.Length}");
        var bytes = MemoryMarshal.AsBytes(into.AsSpan());
        int read = 0;
        while (read < bytes.Length)
        {
            int got = r.Read(bytes.Slice(read));
            if (got <= 0)
                throw new EndOfStreamException();
            read += got;
        }
    }

    public static void ReadBytes(BinaryReader r, byte[] into, int count)
    {
        if (count != into.Length)
            throw new InvalidDataException($"byte block {count} != {into.Length}");
        int read = 0;
        while (read < count)
        {
            int got = r.Read(into, read, count - read);
            if (got <= 0)
                throw new EndOfStreamException();
            read += got;
        }
    }

    /// <summary>Floats in [0,1] stored as one byte each (splat weights).</summary>
    public static void WriteUnitBytes(BinaryWriter w, float[] data)
    {
        w.Write(data.Length);
        var buf = new byte[data.Length];
        for (int i = 0; i < data.Length; i++)
            buf[i] = (byte)Math.Clamp((int)(data[i] * 255f + 0.5f), 0, 255);
        w.Write(buf);
    }

    public static void ReadUnitBytes(BinaryReader r, float[] into)
    {
        int n = r.ReadInt32();
        if (n != into.Length)
            throw new InvalidDataException($"unit block {n} != {into.Length}");
        var buf = new byte[n];
        ReadBytes(r, buf, n);
        const float inv = 1f / 255f;
        for (int i = 0; i < n; i++)
            into[i] = buf[i] * inv;
    }
}
