using System.Runtime.CompilerServices;

namespace Game_Engine.Core.Noise;

/// <summary>
/// Deterministic integer hashes shared by the later noise sources.
/// Immutable and allocation-free; safe to call from worker threads.
/// </summary>
public static class NoiseHash
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Hash2(int x, int y, int seed)
    {
        uint h = unchecked((uint)seed * 0x9E3779B9u ^ 0x85EBCA6Bu);
        h ^= unchecked((uint)x) * 374761393u;
        h = (h << 13) | (h >> 19);
        h *= 1274126177u;
        h ^= unchecked((uint)y) * 668265263u;
        h ^= h >> 16;
        h *= 0x7FEB352Du;
        h ^= h >> 15;
        h *= 0x846CA68Bu;
        h ^= h >> 16;
        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Hash3(int x, int y, int z, int seed)
    {
        uint h = unchecked((uint)seed * 0x9E3779B9u ^ 0x85EBCA6Bu);
        h ^= unchecked((uint)x) * 374761393u;
        h = (h << 13) | (h >> 19);
        h *= 1274126177u;
        h ^= unchecked((uint)y) * 668265263u;
        h = (h << 15) | (h >> 17);
        h *= 2246822519u;
        h ^= unchecked((uint)z) * 3266489917u;
        h ^= h >> 16;
        h *= 0x7FEB352Du;
        h ^= h >> 15;
        h *= 0x846CA68Bu;
        h ^= h >> 16;
        return h;
    }

    /// <summary>Map a hash to [0, 1].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ToUnitFloat(uint hash) =>
        (hash & 0x00FFFFFFu) * (1f / 16777215f);

    /// <summary>Map a hash to [-1, 1].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ToSignedFloat(uint hash) =>
        ToUnitFloat(hash) * 2f - 1f;
}
