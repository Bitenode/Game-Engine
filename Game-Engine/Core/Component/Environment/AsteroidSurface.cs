using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>Procedural asteroid mesh, ore masks, and base-plus-ore texture composite.</summary>
public static class AsteroidSurface
{
    public const int TextureSize = 256;

    public static Mesh CreateMesh(float radius, int seed, int lon = 0, int lat = 0)
    {
        radius = MathF.Max(0.05f, radius);
        if (lon <= 0) lon = radius < 1.2f ? 16 : radius < 5f ? 24 : 32;
        if (lat <= 0) lat = radius < 1.2f ? 10 : radius < 5f ? 16 : 22;
        lon = Math.Clamp(lon, 8, 64);
        lat = Math.Clamp(lat, 6, 40);

        int vertsPerRing = lon + 1;
        int rings = lat - 1;
        int vertCount = 2 + rings * vertsPerRing;
        var verts = new SN.Vector3[vertCount];
        var uvs = new SN.Vector2[vertCount];
        int vi = 0;

        verts[vi] = Displace(new SN.Vector3(0f, 1f, 0f), radius, seed);
        uvs[vi] = new SN.Vector2(0.5f, 0f);
        vi++;

        for (int y = 1; y < lat; y++)
        {
            float v = y / (float)lat;
            float phi = v * MathF.PI;
            float sy = MathF.Cos(phi);
            float r = MathF.Sin(phi);
            for (int x = 0; x <= lon; x++)
            {
                float u = x / (float)lon;
                float th = u * MathF.Tau;
                var dir = new SN.Vector3(r * MathF.Cos(th), sy, r * MathF.Sin(th));
                verts[vi] = Displace(dir, radius, seed);
                uvs[vi] = new SN.Vector2(u, v);
                vi++;
            }
        }

        int bottom = vi;
        verts[vi] = Displace(new SN.Vector3(0f, -1f, 0f), radius, seed);
        uvs[vi] = new SN.Vector2(0.5f, 1f);

        var tris = new List<int>(lon * lat * 6);
        for (int x = 0; x < lon; x++)
        {
            tris.Add(0);
            tris.Add(1 + x + 1);
            tris.Add(1 + x);
        }

        for (int y = 0; y < rings - 1; y++)
        {
            int r0 = 1 + y * vertsPerRing;
            int r1 = r0 + vertsPerRing;
            for (int x = 0; x < lon; x++)
            {
                int a = r0 + x;
                int b = r0 + x + 1;
                int c = r1 + x;
                int d = r1 + x + 1;
                tris.Add(a); tris.Add(b); tris.Add(d);
                tris.Add(a); tris.Add(d); tris.Add(c);
            }
        }

        int lastRing = 1 + (rings - 1) * vertsPerRing;
        for (int x = 0; x < lon; x++)
        {
            tris.Add(lastRing + x);
            tris.Add(lastRing + x + 1);
            tris.Add(bottom);
        }

        if (Family(seed) == 5)
            ClipBrokenFace(verts, radius, seed);

        var mesh = new Mesh(verts, Array.Empty<int>(), tris.ToArray())
        {
            Normals = null,
            UVs = uvs,
        };
        // Angular families read as broken rock. Smooth families stay rounded.
        if (Family(seed) is 2 or 3 or 5)
            mesh = MakeFlatShaded(mesh);
        else
            mesh.RecalculateNormalsSmooth();
        mesh.EnsureLineIndices();
        return mesh;
    }

    /// <summary>0 potato, 1 long shard, 2 flat slab, 3 blocky chunk, 4 joined lobes, 5 broken face.</summary>
    public static int Family(int seed) => (int)(Hash01(seed, 90) * 6f) % 6;

    /// <summary>How strongly ore <paramref name="oreIndex"/> covers this UV, 0 to 1.</summary>
    public static float OreMask(float u, float v, int seed, int oreIndex, float coverage)
    {
        coverage = Math.Clamp(coverage, 0f, 1f);
        if (coverage <= 0f) return 0f;
        float n = Noise(u * 4.2f + oreIndex * 17.1f, v * 4.2f - oreIndex * 9.7f, seed + oreIndex * 31);
        float threshold = 1f - coverage;
        if (n <= threshold) return 0f;
        return Math.Clamp((n - threshold) / MathF.Max(0.001f, coverage), 0f, 1f);
    }

    public static void DirectionToUv(SN.Vector3 localDirection, out float u, out float v)
    {
        var d = localDirection.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(localDirection) : SN.Vector3.UnitY;
        v = MathF.Acos(Math.Clamp(d.Y, -1f, 1f)) / MathF.PI;
        u = MathF.Atan2(d.Z, d.X) / MathF.Tau;
        if (u < 0f) u += 1f;
    }

    public static Texture2D Composite(Texture2D? baseTexture, IReadOnlyList<AsteroidOre> ores, IReadOnlyList<Texture2D?> oreTextures, int seed)
    {
        int size = TextureSize;
        var rgba = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            float v = (y + 0.5f) / size;
            for (int x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size;
                WarpUv(u, v, seed, out float su, out float sv);
                Sample(baseTexture, su, sv, out float br, out float bg, out float bb);
                if (baseTexture == null)
                {
                    float rock = 0.34f + 0.16f * Noise(su * 8f, sv * 8f, seed);
                    br = bg = bb = rock;
                }
                TintRock(seed, su, sv, ref br, ref bg, ref bb);

                for (int i = 0; i < ores.Count; i++)
                {
                    var ore = ores[i];
                    if (ore == null || ore.Amount <= 0) continue;
                    float fill = ore.MaxAmount > 0 ? Math.Clamp(ore.Amount / (float)ore.MaxAmount, 0f, 1f) : 1f;
                    float mask = OreMask(u, v, seed, i, ore.Coverage * fill);
                    if (mask <= 0.02f) continue;

                    Texture2D? oreTex = i < oreTextures.Count ? oreTextures[i] : null;
                    float or, og, ob;
                    if (oreTex != null)
                        Sample(oreTex, u * 2f, v * 2f, out or, out og, out ob);
                    else
                        OreFallbackColor(ore.OreId, out or, out og, out ob);

                    float w = Math.Clamp(mask * 0.92f, 0f, 1f);
                    br = br + (or - br) * w;
                    bg = bg + (og - bg) * w;
                    bb = bb + (ob - bb) * w;
                }

                int o = (y * size + x) * 4;
                rgba[o] = ToByte(br);
                rgba[o + 1] = ToByte(bg);
                rgba[o + 2] = ToByte(bb);
                rgba[o + 3] = 255;
            }
        }
        return new Texture2D(size, size, rgba);
    }

    static SN.Vector3 Displace(SN.Vector3 dir, float radius, int seed)
    {
        int family = Family(seed);
        float freq = 0.7f + Hash01(seed, 1) * 2.4f;
        float broad = Fbm(dir * freq, seed);
        float detail = Fbm(dir * (freq * 2.6f), seed + 19);
        float ridge = 1f - MathF.Abs(Fbm(dir * (freq * 1.7f), seed + 41) * 2f - 1f);

        float bump = family switch
        {
            1 => 0.72f + 0.22f * broad + 0.10f * detail,
            2 => 0.78f + 0.16f * broad + 0.08f * ridge,
            3 => 0.50f + 0.28f * broad + 0.34f * ridge + 0.12f * detail,
            4 => 0.62f + 0.30f * broad + 0.14f * detail,
            5 => 0.55f + 0.32f * broad + 0.22f * ridge,
            _ => 0.64f + 0.30f * broad + 0.16f * detail + 0.10f * ridge,
        };
        bump -= CraterDent(dir, seed) * (family == 2 ? 0.45f : 1f);
        if (family == 4)
            bump = MathF.Max(bump, LobeBump(dir, seed));
        bump = Math.Clamp(bump, 0.28f, 1.55f);
        if (family == 3)
        {
            float steps = 4f + Hash01(seed, 8) * 3f;
            bump = MathF.Round(bump * steps) / steps;
        }

        var p = dir * (radius * bump);
        AxisScale(family, seed, out float sx, out float sy, out float sz);
        return new SN.Vector3(p.X * sx, p.Y * sy, p.Z * sz);
    }

    static void AxisScale(int family, int seed, out float sx, out float sy, out float sz)
    {
        sx = 0.78f + Hash01(seed, 3) * 0.4f;
        sy = 0.78f + Hash01(seed, 7) * 0.4f;
        sz = 0.78f + Hash01(seed, 11) * 0.4f;
        int axis = (int)(Hash01(seed, 5) * 3f) % 3;
        if (family == 1)
        {
            float along = 1.7f + Hash01(seed, 12) * 1.3f;
            float across = 0.38f + Hash01(seed, 13) * 0.22f;
            SetAxis(axis, along, across, ref sx, ref sy, ref sz);
        }
        else if (family == 2)
        {
            float thin = 0.22f + Hash01(seed, 12) * 0.16f;
            float wide = 1.05f + Hash01(seed, 13) * 0.35f;
            SetAxis(axis, thin, wide, ref sx, ref sy, ref sz);
        }
        else if (family == 5)
        {
            sx *= 0.7f + Hash01(seed, 14) * 0.7f;
            sy *= 0.65f + Hash01(seed, 15) * 0.8f;
            sz *= 0.7f + Hash01(seed, 16) * 0.7f;
        }
    }

    static void SetAxis(int axis, float along, float across, ref float sx, ref float sy, ref float sz)
    {
        if (axis == 0) { sx *= along; sy *= across; sz *= across; }
        else if (axis == 1) { sy *= along; sx *= across; sz *= across; }
        else { sz *= along; sx *= across; sy *= across; }
    }

    static float LobeBump(SN.Vector3 dir, int seed)
    {
        int lobes = 2 + (int)(Hash01(seed, 30) * 2f);
        float best = 0f;
        for (int i = 0; i < lobes; i++)
        {
            var lobe = RandomDirection(seed, 50 + i * 4);
            float align = MathF.Max(0f, SN.Vector3.Dot(dir, lobe));
            float size = 0.85f + Hash01(seed, 51 + i * 4) * 0.7f;
            best = MathF.Max(best, size * MathF.Pow(align, 1.4f));
        }
        return best;
    }

    static void ClipBrokenFace(SN.Vector3[] verts, float radius, int seed)
    {
        var normal = RandomDirection(seed, 70);
        float cut = radius * (0.15f + Hash01(seed, 71) * 0.35f);
        for (int i = 0; i < verts.Length; i++)
        {
            float d = SN.Vector3.Dot(verts[i], normal);
            if (d <= cut) continue;
            verts[i] -= normal * (d - cut);
        }
    }

    static Mesh MakeFlatShaded(Mesh src)
    {
        var tris = src.TriIndices;
        var srcVerts = src.Vertices;
        var srcUv = src.UVs;
        var verts = new SN.Vector3[tris.Length];
        var uvs = new SN.Vector2[tris.Length];
        var norms = new SN.Vector3[tris.Length];
        var indices = new int[tris.Length];
        for (int i = 0; i < tris.Length; i += 3)
        {
            var a = srcVerts[tris[i]];
            var b = srcVerts[tris[i + 1]];
            var c = srcVerts[tris[i + 2]];
            var n = SN.Vector3.Cross(b - a, c - a);
            n = n.LengthSquared() > 1e-10f ? SN.Vector3.Normalize(n) : SN.Vector3.UnitY;
            for (int k = 0; k < 3; k++)
            {
                int dst = i + k;
                int srcIndex = tris[dst];
                verts[dst] = srcVerts[srcIndex];
                uvs[dst] = srcUv != null && srcIndex < srcUv.Length ? srcUv[srcIndex] : SN.Vector2.Zero;
                norms[dst] = n;
                indices[dst] = dst;
            }
        }
        return new Mesh(verts, Array.Empty<int>(), indices)
        {
            Normals = norms,
            UVs = uvs,
        };
    }

    static void WarpUv(float u, float v, int seed, out float su, out float sv)
    {
        float ang = Hash01(seed, 60) * MathF.Tau;
        float scale = 0.55f + Hash01(seed, 61) * 2.4f;
        float c = MathF.Cos(ang);
        float s = MathF.Sin(ang);
        float x = (u - 0.5f) * scale;
        float y = (v - 0.5f) * scale;
        su = x * c - y * s + Hash01(seed, 62);
        sv = x * s + y * c + Hash01(seed, 63);
    }

    static void TintRock(int seed, float u, float v, ref float r, ref float g, ref float b)
    {
        int palette = (int)(Hash01(seed, 80) * 5f) % 5;
        float pr, pg, pb;
        switch (palette)
        {
            case 1: pr = 0.55f; pg = 0.52f; pb = 0.48f; break; // grey stone
            case 2: pr = 0.72f; pg = 0.38f; pb = 0.22f; break; // rust
            case 3: pr = 0.78f; pg = 0.64f; pb = 0.38f; break; // ochre
            case 4: pr = 0.62f; pg = 0.70f; pb = 0.76f; break; // cold pale
            default: pr = 0.28f; pg = 0.26f; pb = 0.25f; break; // dark basalt
        }
        float lum = r * 0.3f + g * 0.59f + b * 0.11f;
        float mix = 0.42f + Hash01(seed, 81) * 0.38f;
        float grain = 0.86f + 0.22f * Noise(u * 14f, v * 14f, seed + 5);
        float bright = (0.72f + Hash01(seed, 82) * 0.55f) * grain;
        r = (r * (1f - mix) + pr * lum * mix) * bright;
        g = (g * (1f - mix) + pg * lum * mix) * bright;
        b = (b * (1f - mix) + pb * lum * mix) * bright;
    }

    static SN.Vector3 RandomDirection(int seed, int salt)
    {
        float yaw = Hash01(seed, salt) * MathF.Tau;
        float pitch = (Hash01(seed, salt + 1) - 0.5f) * MathF.PI;
        var dir = new SN.Vector3(
            MathF.Cos(yaw) * MathF.Cos(pitch),
            MathF.Sin(pitch),
            MathF.Sin(yaw) * MathF.Cos(pitch));
        return dir.LengthSquared() > 1e-6f ? SN.Vector3.Normalize(dir) : SN.Vector3.UnitY;
    }

    static float Fbm(SN.Vector3 p, int seed)
    {
        float sum = 0f;
        float amp = 0.55f;
        float freq = 1f;
        for (int i = 0; i < 4; i++)
        {
            sum += amp * Noise3(p.X * freq, p.Y * freq, p.Z * freq, seed + i * 17);
            freq *= 2.03f;
            amp *= 0.5f;
        }
        return sum;
    }

    static float CraterDent(SN.Vector3 dir, int seed)
    {
        int count = 3 + (Math.Abs(seed) % 4);
        float dent = 0f;
        for (int i = 0; i < count; i++)
        {
            float yaw = Hash01(seed, 20 + i * 3) * MathF.Tau;
            float pitch = (Hash01(seed, 21 + i * 3) - 0.5f) * MathF.PI;
            var crater = new SN.Vector3(
                MathF.Cos(yaw) * MathF.Cos(pitch),
                MathF.Sin(pitch),
                MathF.Sin(yaw) * MathF.Cos(pitch));
            float ang = MathF.Acos(Math.Clamp(SN.Vector3.Dot(dir, crater), -1f, 1f));
            float bowl = 0.22f + Hash01(seed, 22 + i * 3) * 0.38f;
            if (ang >= bowl) continue;
            float t = 1f - ang / bowl;
            dent += t * t * (0.10f + Hash01(seed, 40 + i) * 0.12f);
        }
        return dent;
    }

    static float Noise3(float x, float y, float z, int seed)
    {
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        int z0 = (int)MathF.Floor(z);
        float tx = Fade(x - x0);
        float ty = Fade(y - y0);
        float tz = Fade(z - z0);
        float c000 = Hash3(x0, y0, z0, seed);
        float c100 = Hash3(x0 + 1, y0, z0, seed);
        float c010 = Hash3(x0, y0 + 1, z0, seed);
        float c110 = Hash3(x0 + 1, y0 + 1, z0, seed);
        float c001 = Hash3(x0, y0, z0 + 1, seed);
        float c101 = Hash3(x0 + 1, y0, z0 + 1, seed);
        float c011 = Hash3(x0, y0 + 1, z0 + 1, seed);
        float c111 = Hash3(x0 + 1, y0 + 1, z0 + 1, seed);
        float x00 = Lerp(c000, c100, tx);
        float x10 = Lerp(c010, c110, tx);
        float x01 = Lerp(c001, c101, tx);
        float x11 = Lerp(c011, c111, tx);
        return Lerp(Lerp(x00, x10, ty), Lerp(x01, x11, ty), tz);
    }

    static float Hash3(int x, int y, int z, int seed)
    {
        unchecked
        {
            int h = seed;
            h = h * 374761393 + x * 668265263;
            h = (h ^ (h >> 13)) * 1274126177;
            h ^= y * 1597334677;
            h ^= z * unchecked((int)3812015801);
            h ^= h >> 16;
            return (h & 0x7fffffff) / (float)int.MaxValue;
        }
    }

    static float Hash01(int seed, int salt)
    {
        unchecked
        {
            int h = seed * 374761393 + salt * 668265263;
            h = (h ^ (h >> 13)) * 1274126177;
            h ^= h >> 16;
            return (h & 0x7fffffff) / (float)int.MaxValue;
        }
    }

    static float Fade(float t) => t * t * (3f - 2f * t);

    static float Noise(float x, float y, int seed)
    {
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        float tx = x - x0;
        float ty = y - y0;
        tx = tx * tx * (3f - 2f * tx);
        ty = ty * ty * (3f - 2f * ty);
        float a = Hash(x0, y0, seed);
        float b = Hash(x0 + 1, y0, seed);
        float c = Hash(x0, y0 + 1, seed);
        float d = Hash(x0 + 1, y0 + 1, seed);
        return Lerp(Lerp(a, b, tx), Lerp(c, d, tx), ty);
    }

    static float Hash(int x, int y, int seed)
    {
        unchecked
        {
            int h = seed;
            h = h * 374761393 + x * 668265263;
            h = (h ^ (h >> 13)) * 1274126177;
            h ^= y * 1597334677;
            h ^= h >> 16;
            return (h & 0x7fffffff) / (float)int.MaxValue;
        }
    }

    static void Sample(Texture2D? tex, float u, float v, out float r, out float g, out float b)
    {
        if (tex == null || tex.Width <= 0 || tex.Height <= 0 || tex.Rgba == null || tex.Rgba.Length < 4)
        {
            r = g = b = 0.45f;
            return;
        }
        u -= MathF.Floor(u);
        v -= MathF.Floor(v);
        int x = Math.Clamp((int)(u * tex.Width), 0, tex.Width - 1);
        int y = Math.Clamp((int)(v * tex.Height), 0, tex.Height - 1);
        int i = (y * tex.Width + x) * 4;
        if (i + 2 >= tex.Rgba.Length)
        {
            r = g = b = 0.45f;
            return;
        }
        r = tex.Rgba[i] / 255f;
        g = tex.Rgba[i + 1] / 255f;
        b = tex.Rgba[i + 2] / 255f;
    }

    static void OreFallbackColor(string? oreId, out float r, out float g, out float b)
    {
        int h = 23;
        if (!string.IsNullOrEmpty(oreId))
        {
            foreach (char c in oreId)
                h = h * 31 + c;
        }
        r = 0.35f + ((h >> 0) & 255) / 255f * 0.55f;
        g = 0.28f + ((h >> 8) & 255) / 255f * 0.5f;
        b = 0.22f + ((h >> 16) & 255) / 255f * 0.45f;
    }

    static byte ToByte(float v) => (byte)Math.Clamp((int)(v * 255f + 0.5f), 0, 255);

    static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
