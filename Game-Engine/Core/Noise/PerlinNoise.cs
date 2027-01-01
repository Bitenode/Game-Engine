using System;
using System.Runtime.CompilerServices;

namespace Game_Engine.Core.Noise;

/// <summary>
/// Seeded 2D/3D improved Perlin gradient noise. Returns approximately [-1, 1].
/// Axis-aligned features are stronger than <see cref="SimplexNoise"/>, which
/// can be useful for authored patterns and classic terrain looks.
/// </summary>
public sealed class PerlinNoise
{
    readonly byte[] _perm = new byte[512];

    public int Seed { get; }

    public PerlinNoise(int seed = 0)
    {
        Seed = seed;
        var p = new byte[256];
        for (int i = 0; i < 256; i++) p[i] = (byte)i;

        var rng = new Random(seed);
        for (int i = 255; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (p[i], p[j]) = (p[j], p[i]);
        }

        for (int i = 0; i < 512; i++)
            _perm[i] = p[i & 255];
    }

    public float Noise2D(float x, float y)
    {
        int xi = FastFloor(x);
        int yi = FastFloor(y);
        float xf = x - xi;
        float yf = y - yi;
        float u = Fade(xf);
        float v = Fade(yf);

        int X = xi & 255;
        int Y = yi & 255;
        int aa = _perm[X + _perm[Y]];
        int ab = _perm[X + _perm[Y + 1]];
        int ba = _perm[X + 1 + _perm[Y]];
        int bb = _perm[X + 1 + _perm[Y + 1]];

        float x1 = Lerp(Grad2(aa, xf, yf), Grad2(ba, xf - 1f, yf), u);
        float x2 = Lerp(Grad2(ab, xf, yf - 1f), Grad2(bb, xf - 1f, yf - 1f), u);
        // Unscaled 2D improved Perlin peaks near ±0.707; scale toward [-1, 1].
        return Lerp(x1, x2, v) * 1.41421356f;
    }

    public float Noise3D(float x, float y, float z)
    {
        int xi = FastFloor(x);
        int yi = FastFloor(y);
        int zi = FastFloor(z);
        float xf = x - xi;
        float yf = y - yi;
        float zf = z - zi;
        float u = Fade(xf);
        float v = Fade(yf);
        float w = Fade(zf);

        int X = xi & 255;
        int Y = yi & 255;
        int Z = zi & 255;

        int aaa = _perm[X + _perm[Y + _perm[Z]]];
        int aba = _perm[X + _perm[Y + 1 + _perm[Z]]];
        int aab = _perm[X + _perm[Y + _perm[Z + 1]]];
        int abb = _perm[X + _perm[Y + 1 + _perm[Z + 1]]];
        int baa = _perm[X + 1 + _perm[Y + _perm[Z]]];
        int bba = _perm[X + 1 + _perm[Y + 1 + _perm[Z]]];
        int bab = _perm[X + 1 + _perm[Y + _perm[Z + 1]]];
        int bbb = _perm[X + 1 + _perm[Y + 1 + _perm[Z + 1]]];

        float x1 = Lerp(Grad3(aaa, xf, yf, zf), Grad3(baa, xf - 1f, yf, zf), u);
        float x2 = Lerp(Grad3(aba, xf, yf - 1f, zf), Grad3(bba, xf - 1f, yf - 1f, zf), u);
        float y1 = Lerp(x1, x2, v);

        float x3 = Lerp(Grad3(aab, xf, yf, zf - 1f), Grad3(bab, xf - 1f, yf, zf - 1f), u);
        float x4 = Lerp(Grad3(abb, xf, yf - 1f, zf - 1f), Grad3(bbb, xf - 1f, yf - 1f, zf - 1f), u);
        float y2 = Lerp(x3, x4, v);

        return Lerp(y1, y2, w) * 1.1547005f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Lerp(float a, float b, float t) => a + (b - a) * t;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Grad2(int hash, float x, float y)
    {
        int h = hash & 7;
        float u = h < 4 ? x : y;
        float v = h < 4 ? y : x;
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Grad3(int hash, float x, float y, float z)
    {
        int h = hash & 15;
        float u = h < 8 ? x : y;
        float v = h < 4 ? y : (h == 12 || h == 14 ? x : z);
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int FastFloor(float x)
    {
        int xi = (int)x;
        return x < xi ? xi - 1 : xi;
    }
}
