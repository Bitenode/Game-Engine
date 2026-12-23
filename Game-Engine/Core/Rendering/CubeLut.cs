#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering
{
    /// <summary>
    /// A 3D LUT read from an Adobe / DaVinci Resolve <c>.cube</c> file. Entries are RGB floats with red
    /// varying fastest. 1D LUTs are rejected.
    /// </summary>
    public sealed class CubeLut
    {
        public const int MinSize = 2;
        public const int MaxSize = 256;

        public string Title { get; }
        public int Size { get; }
        public SN.Vector3 DomainMin { get; }
        public SN.Vector3 DomainMax { get; }
        /// <summary>Size³ RGB triples, index = (b·Size + g)·Size + r.</summary>
        public float[] Data { get; }

        public CubeLut(string title, int size, SN.Vector3 domainMin, SN.Vector3 domainMax, float[] data)
        {
            if (size < MinSize || size > MaxSize) throw new ArgumentOutOfRangeException(nameof(size));
            if (data.Length != size * size * size * 3) throw new ArgumentException("LUT data length does not match size.", nameof(data));
            Title = title;
            Size = size;
            DomainMin = domainMin;
            DomainMax = domainMax;
            Data = data;
        }

        /// <summary>Parse <c>.cube</c> text. Throws <see cref="FormatException"/> on malformed or 1D input.</summary>
        public static CubeLut Parse(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            string title = "";
            int size = 0;
            var min = SN.Vector3.Zero;
            var max = SN.Vector3.One;
            float[]? data = null;
            int count = 0;

            using var reader = new StringReader(text);
            string? raw;
            int lineNo = 0;
            while ((raw = reader.ReadLine()) != null)
            {
                lineNo++;
                string line = raw.Trim();
                bool isTitle = line.StartsWith("TITLE", StringComparison.OrdinalIgnoreCase);
                int hash = isTitle ? -1 : line.IndexOf('#');
                if (hash >= 0) line = line.Substring(0, hash).Trim();
                if (line.Length == 0) continue;

                char first = line[0];
                if (char.IsLetter(first))
                {
                    var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    string key = parts[0].ToUpperInvariant();
                    switch (key)
                    {
                        case "TITLE":
                            title = ParseTitle(line.Substring(parts[0].Length));
                            break;
                        case "LUT_3D_SIZE":
                            if (data != null) throw Error(lineNo, "LUT_3D_SIZE after table data");
                            if (parts.Length < 2 || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out size)
                                || size < MinSize || size > MaxSize)
                                throw Error(lineNo, $"LUT_3D_SIZE must be {MinSize}..{MaxSize}");
                            break;
                        case "LUT_1D_SIZE":
                        case "LUT_1D_INPUT_RANGE":
                            throw Error(lineNo, "1D LUTs are not supported (need LUT_3D_SIZE)");
                        case "DOMAIN_MIN":
                            min = ParseVec(parts, lineNo);
                            break;
                        case "DOMAIN_MAX":
                            max = ParseVec(parts, lineNo);
                            break;
                        case "LUT_3D_INPUT_RANGE":
                            if (parts.Length < 3) throw Error(lineNo, "LUT_3D_INPUT_RANGE needs min and max");
                            float lo = ParseFloat(parts[1], lineNo), hi = ParseFloat(parts[2], lineNo);
                            min = new SN.Vector3(lo);
                            max = new SN.Vector3(hi);
                            break;
                        default:
                            // Unknown keyword (vendor extension): ignore.
                            break;
                    }
                    continue;
                }

                if (size == 0) throw Error(lineNo, "table data before LUT_3D_SIZE");
                data ??= new float[size * size * size * 3];
                var values = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (values.Length != 3) throw Error(lineNo, "expected 3 values per entry");
                if (count >= size * size * size) throw Error(lineNo, "more entries than LUT_3D_SIZE³");
                int o = count * 3;
                data[o] = ParseFloat(values[0], lineNo);
                data[o + 1] = ParseFloat(values[1], lineNo);
                data[o + 2] = ParseFloat(values[2], lineNo);
                count++;
            }

            if (size == 0) throw new FormatException("Missing LUT_3D_SIZE.");
            if (count != size * size * size)
                throw new FormatException($"Expected {size * size * size} entries, found {count}.");
            if (max.X <= min.X || max.Y <= min.Y || max.Z <= min.Z)
                throw new FormatException("DOMAIN_MAX must be greater than DOMAIN_MIN.");
            return new CubeLut(title, size, min, max, data!);
        }

        public static bool TryParse(string text, out CubeLut? lut, out string? error)
        {
            try
            {
                lut = Parse(text);
                error = null;
                return true;
            }
            catch (FormatException ex)
            {
                lut = null;
                error = ex.Message;
                return false;
            }
        }

        /// <summary>Trilinear lookup of <paramref name="c"/> (mapped through the domain, clamped).</summary>
        public SN.Vector3 Sample(SN.Vector3 c)
        {
            var t = (c - DomainMin) / (DomainMax - DomainMin);
            return SampleTrilinear(Data, Size, t);
        }

        /// <summary>
        /// Trilinear sample of a size³ RGB table at normalized <paramref name="t"/> (0 = first entry, 1 = last),
        /// the same footprint as a GPU 3D texture sampled at half-texel-corrected coordinates.
        /// </summary>
        public static SN.Vector3 SampleTrilinear(float[] data, int size, SN.Vector3 t)
        {
            int n = size - 1;
            float fx = Math.Clamp(t.X, 0f, 1f) * n, fy = Math.Clamp(t.Y, 0f, 1f) * n, fz = Math.Clamp(t.Z, 0f, 1f) * n;
            int x0 = Math.Min((int)fx, n - 1), y0 = Math.Min((int)fy, n - 1), z0 = Math.Min((int)fz, n - 1);
            float ax = fx - x0, ay = fy - y0, az = fz - z0;

            SN.Vector3 At(int x, int y, int z)
            {
                int i = ((z * size + y) * size + x) * 3;
                return new SN.Vector3(data[i], data[i + 1], data[i + 2]);
            }

            var c00 = SN.Vector3.Lerp(At(x0, y0, z0), At(x0 + 1, y0, z0), ax);
            var c10 = SN.Vector3.Lerp(At(x0, y0 + 1, z0), At(x0 + 1, y0 + 1, z0), ax);
            var c01 = SN.Vector3.Lerp(At(x0, y0, z0 + 1), At(x0 + 1, y0, z0 + 1), ax);
            var c11 = SN.Vector3.Lerp(At(x0, y0 + 1, z0 + 1), At(x0 + 1, y0 + 1, z0 + 1), ax);
            return SN.Vector3.Lerp(SN.Vector3.Lerp(c00, c10, ay), SN.Vector3.Lerp(c01, c11, ay), az);
        }

        static string ParseTitle(string rest)
        {
            rest = rest.Trim();
            if (rest.Length >= 2 && rest[0] == '"')
            {
                int end = rest.IndexOf('"', 1);
                return end > 0 ? rest.Substring(1, end - 1) : rest.Substring(1);
            }
            return rest;
        }

        static SN.Vector3 ParseVec(string[] parts, int lineNo)
        {
            if (parts.Length < 4) throw Error(lineNo, $"{parts[0]} needs 3 values");
            return new SN.Vector3(ParseFloat(parts[1], lineNo), ParseFloat(parts[2], lineNo), ParseFloat(parts[3], lineNo));
        }

        static float ParseFloat(string s, int lineNo)
        {
            if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || !float.IsFinite(v))
                throw Error(lineNo, $"invalid number '{s}'");
            return v;
        }

        static FormatException Error(int lineNo, string message) => new($"Line {lineNo}: {message}.");
    }

    /// <summary>
    /// Parsed <see cref="CubeLut"/>s by path. Paths resolve like other asset paths (absolute, project-relative,
    /// Assets-relative or remapped by <see cref="AssetPathRemap"/>); a file is re-read when its timestamp changes.
    /// </summary>
    public static class CubeLutCache
    {
        sealed class Entry
        {
            public string? Resolved;
            public DateTime Stamp;
            public CubeLut? Lut;
            public long CheckedTick;
        }

        static readonly Dictionary<string, Entry> s_cache = new(StringComparer.OrdinalIgnoreCase);
        const long RecheckMs = 1000;

        /// <summary>The LUT for <paramref name="path"/>, or null when unset, missing or malformed (logged once).</summary>
        public static CubeLut? Get(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string key = (ProjectService.Current?.RootPath ?? "") + "|" + path;
            long now = Environment.TickCount64;
            Entry? e;
            lock (s_cache)
            {
                if (s_cache.TryGetValue(key, out e) && now - e.CheckedTick < RecheckMs)
                    return e.Lut;
                if (e == null) s_cache[key] = e = new Entry();
                e.CheckedTick = now;
            }

            string? resolved = AssetPathRemap.FindExisting(path);
            if (resolved == null)
            {
                lock (s_cache) { e.Resolved = null; e.Lut = null; }
                return null;
            }

            DateTime stamp;
            try { stamp = File.GetLastWriteTimeUtc(resolved); }
            catch { return null; }

            lock (s_cache)
            {
                if (string.Equals(e.Resolved, resolved, StringComparison.OrdinalIgnoreCase) && e.Stamp == stamp)
                    return e.Lut;
            }

            CubeLut? lut = null;
            try
            {
                lut = CubeLut.Parse(File.ReadAllText(resolved));
            }
            catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
            {
                Log.Warning($"[ColorGrading] Cannot load LUT '{path}': {ex.Message}");
            }

            lock (s_cache)
            {
                e.Resolved = resolved;
                e.Stamp = stamp;
                e.Lut = lut;
            }
            return lut;
        }

        public static void Clear()
        {
            lock (s_cache) s_cache.Clear();
        }
    }
}
