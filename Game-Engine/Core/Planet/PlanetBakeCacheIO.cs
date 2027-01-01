#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;

namespace Game_Engine.Core.Planet;

/// <summary>
/// On-disk cache for <see cref="PlanetCubemapBaker.Bake"/> results. A full surface bake
/// walks the biome graph for every texel of six 512² faces and takes minutes on a large
/// recipe; the player stood on live-graph shells (and dug into a surface the coarse LOD
/// did not show) until it landed. Independent cache files can load in parallel.
///
/// Files live in <c>Library/Cache/PlanetBake</c> of the open project, keyed by the
/// compiled recipe hash, seed, radius and bake resolution. Dig deltas are not cached;
/// they come from the <c>.planetvox</c> sidecar as before.
/// </summary>
public static class PlanetBakeCacheIO
{
    public const int FormatVersion = 6;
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
            // Volcano height follows planet size since this was added. Only those planets bake again.
            if (config.ScalesVolcanoes())
                Mix(0x564F4C43414E4F31UL);
            return h;
        }
    }

    public static string GetCachePath(string planetName, PlanetConfig config, int resolution)
        => GetCachePath(planetName, ComputeKey(config, resolution));

    public static string GetCachePath(string planetName, ulong key)
    {
        string safe = string.IsNullOrWhiteSpace(planetName) ? "Planet" : planetName;
        foreach (char c in Path.GetInvalidFileNameChars())
            safe = safe.Replace(c, '_');
        return Path.Combine(GetCacheDirectory(), $"{safe}-{key:x16}.surfbake");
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
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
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
            // Checked before the arrays are read: a wrong file is hundreds of MB.
            int storedResolution = r.ReadInt32();
            fs.Seek(-sizeof(int), SeekOrigin.Current);
            if (storedResolution != ClampResolution(resolution))
            {
                reason = "resolution mismatch";
                return false;
            }
            var surface = PlanetSurfaceCubemap.ReadBakedFrom(r);
            var climate = PlanetClimateAtlas.ReadFrom(r);
            result = new PlanetCubemapBaker.BakeResult(surface, climate);
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    static int ClampResolution(int resolution)
        => Math.Clamp(resolution, PlanetSurfaceCubemap.MinResolution, PlanetSurfaceCubemap.MaxResolution);

    /// <summary>Count a loaded bake as recently used, so <see cref="PruneOldSiblings"/> keeps it.</summary>
    public static void Touch(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
        catch { /* cache hygiene only */ }
    }

    /// <summary>
    /// Write a bake atomically (temp file then move). Failures are reported, never thrown.
    /// <paramref name="key"/> and <paramref name="resolution"/> are the ones the bake was started
    /// with. The planet may have been resized since, and its current values describe other data.
    /// </summary>
    public static bool TrySave(string path, ulong key, int resolution,
        PlanetCubemapBaker.BakeResult result, out string? error)
    {
        error = null;
        if (result.Surface.Resolution != ClampResolution(resolution))
        {
            error = $"bake is {result.Surface.Resolution}, expected {ClampResolution(resolution)}";
            return false;
        }
        string tmp = path + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (var w = new BinaryWriter(fs))
            {
                w.Write(Magic);
                w.Write(FormatVersion);
                w.Write(key);
                result.Surface.WriteBakedTo(w);
                result.Climate.WriteTo(w);
            }
            File.Move(tmp, path, overwrite: true);
            PruneOldSiblings(path);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    /// <summary>
    /// Bakes kept per planet name. A 2048 bake is about 310 MB, but it takes minutes to make again,
    /// so resizing a planet and going back must not throw the first one away.
    /// </summary>
    public const int BakesKeptPerPlanet = 3;

    static void PruneOldSiblings(string keepPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(keepPath);
            string name = Path.GetFileName(keepPath);
            int dash = name.LastIndexOf('-');
            if (string.IsNullOrEmpty(dir) || dash <= 0)
                return;
            string prefix = name.Substring(0, dash + 1);
            var others = new System.Collections.Generic.List<FileInfo>();
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles(prefix + "*.surfbake"))
            {
                // "Moon-2-<key>" also matches the prefix of a planet named "Moon".
                if (f.Name.LastIndexOf('-') == dash
                    && !string.Equals(f.FullName, Path.GetFullPath(keepPath), StringComparison.OrdinalIgnoreCase))
                    others.Add(f);
            }
            others.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            for (int i = BakesKeptPerPlanet - 1; i < others.Count; i++)
                others[i].Delete();
        }
        catch { /* cache hygiene only */ }
    }

    // ── finished faces of a bake that is still running ───────────────────────

    static string FacePath(string path, int face) => $"{path}.face{face}";

    /// <summary>Keep one finished face, so a bake cut short by closing the editor does not start over.</summary>
    public static bool TrySaveFace(string path, ulong key, PlanetSurfaceCubemap surface, int face)
    {
        string file = FacePath(path, face), tmp = file + ".tmp";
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
                w.Write(key);
                w.Write(surface.Resolution);
                w.Write(face);
                surface.WriteFaceTo(w, face);
            }
            File.Move(tmp, file, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    public static bool TryLoadFace(string path, ulong key, PlanetSurfaceCubemap surface, int face)
    {
        try
        {
            string file = FacePath(path, face);
            if (!File.Exists(file))
                return false;
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var r = new BinaryReader(fs);
            Span<byte> magic = stackalloc byte[4];
            if (r.Read(magic) != 4 || !magic.SequenceEqual(Magic)
                || r.ReadInt32() != FormatVersion || r.ReadUInt64() != key
                || r.ReadInt32() != surface.Resolution || r.ReadInt32() != face)
                return false;
            surface.ReadFaceFrom(r, face);
            return true;
        }
        catch
        {
            // The face is baked over whatever was read.
            return false;
        }
    }

    public static void DeleteFaces(string path)
    {
        for (int f = 0; f < 6; f++)
        {
            try { File.Delete(FacePath(path, f)); }
            catch { /* cache hygiene only */ }
        }
    }

    /// <summary>Faces of bakes nobody came back to. Six of them are about 300 MB.</summary>
    public static void DeleteAbandonedFaces(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*.surfbake.face*"))
                if (DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(2))
                    f.Delete();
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
        var buf = ArrayPool<byte>.Shared.Rent(n);
        try
        {
            int read = 0;
            while (read < n)
            {
                int got = r.Read(buf, read, n - read);
                if (got <= 0)
                    throw new EndOfStreamException();
                read += got;
            }
            const float inv = 1f / 255f;
            for (int i = 0; i < n; i++)
                into[i] = buf[i] * inv;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
