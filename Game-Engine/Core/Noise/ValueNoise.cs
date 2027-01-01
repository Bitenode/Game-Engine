using System.Runtime.CompilerServices;

namespace Game_Engine.Core.Noise;

/// <summary>
/// Seeded 2D/3D value noise. Lattice points are hashed, then blended with a
/// quintic fade. Returns approximately [-1, 1]. Cheaper and blockier than
/// <see cref="SimplexNoise"/>; useful for masks, clouds, and cheap variation.
/// </summary>
public sealed class ValueNoise
{
    public int Seed { get; }

    public ValueNoise(int seed = 0) => Seed = seed;

    public float Noise2D(float x, float y)
    {
        int x0 = FastFloor(x);
        int y0 = FastFloor(y);
        float fx = x - x0;
        float fy = y - y0;
        float u = Fade(fx);
        float v = Fade(fy);

        float n00 = NoiseHash.ToSignedFloat(NoiseHash.Hash2(x0, y0, Seed));
        float n10 = NoiseHash.ToSignedFloat(NoiseHash.Hash2(x0 + 1, y0, Seed));
        float n01 = NoiseHash.ToSignedFloat(NoiseHash.Hash2(x0, y0 + 1, Seed));
        float n11 = NoiseHash.ToSignedFloat(NoiseHash.Hash2(x0 + 1, y0 + 1, Seed));

        float nx0 = Lerp(n00, n10, u);
        float nx1 = Lerp(n01, n11, u);
        return Lerp(nx0, nx1, v);
    }

    public float Noise3D(float x, float y, float z)
    {
        int x0 = FastFloor(x);
        int y0 = FastFloor(y);
        int z0 = FastFloor(z);
        float u = Fade(x - x0);
        float v = Fade(y - y0);
        float w = Fade(z - z0);

        float n000 = NoiseHash.ToSignedFloat(NoiseHash.Hash3(x0, y0, z0, Seed));
        float n100 = NoiseHash.ToSignedFloat(NoiseHash.Hash3(x0 + 1, y0, z0, Seed));
        float n010 = NoiseHash.ToSignedFloat(NoiseHash.Hash3(x0, y0 + 1, z0, Seed));
        float n110 = NoiseHash.ToSignedFloat(NoiseHash.Hash3(x0 + 1, y0 + 1, z0, Seed));
        float n001 = NoiseHash.ToSignedFloat(NoiseHash.Hash3(x0, y0, z0 + 1, Seed));
        float n101 = NoiseHash.ToSignedFloat(NoiseHash.Hash3(x0 + 1, y0, z0 + 1, Seed));
        float n011 = NoiseHash.ToSignedFloat(NoiseHash.Hash3(x0, y0 + 1, z0 + 1, Seed));
        float n111 = NoiseHash.ToSignedFloat(NoiseHash.Hash3(x0 + 1, y0 + 1, z0 + 1, Seed));

        float nx00 = Lerp(n000, n100, u);
        float nx10 = Lerp(n010, n110, u);
        float nx01 = Lerp(n001, n101, u);
        float nx11 = Lerp(n011, n111, u);
        float nxy0 = Lerp(nx00, nx10, v);
        float nxy1 = Lerp(nx01, nx11, v);
        return Lerp(nxy0, nxy1, w);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Lerp(float a, float b, float t) => a + (b - a) * t;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int FastFloor(float x)
    {
        int xi = (int)x;
        return x < xi ? xi - 1 : xi;
    }
}
