using System.Runtime.CompilerServices;

namespace Game_Engine.Core.Noise;

/// <summary>
/// Seeded discontinuous hash noise. Each integer cell returns one constant
/// value. Use for scatter IDs, dither, and uncorrelated variation.
/// </summary>
public sealed class WhiteNoise
{
    public int Seed { get; }

    public WhiteNoise(int seed = 0) => Seed = seed;

    /// <summary>Cell value in [0, 1].</summary>
    public float Sample01_2D(float x, float y) =>
        NoiseHash.ToUnitFloat(NoiseHash.Hash2(FastFloor(x), FastFloor(y), Seed));

    /// <summary>Cell value in [-1, 1].</summary>
    public float Sample2D(float x, float y) =>
        NoiseHash.ToSignedFloat(NoiseHash.Hash2(FastFloor(x), FastFloor(y), Seed));

    /// <summary>Cell value in [0, 1].</summary>
    public float Sample01_3D(float x, float y, float z) =>
        NoiseHash.ToUnitFloat(NoiseHash.Hash3(FastFloor(x), FastFloor(y), FastFloor(z), Seed));

    /// <summary>Cell value in [-1, 1].</summary>
    public float Sample3D(float x, float y, float z) =>
        NoiseHash.ToSignedFloat(NoiseHash.Hash3(FastFloor(x), FastFloor(y), FastFloor(z), Seed));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int FastFloor(float x)
    {
        int xi = (int)x;
        return x < xi ? xi - 1 : xi;
    }
}
