#nullable enable
using System;
using System.Runtime.CompilerServices;

namespace Game_Engine.Core.Noise;

public enum CellularDistanceMode
{
    Euclidean = 0,
    Manhattan = 1,
    Chebyshev = 2,
}

/// <summary>
/// Thread-safe, allocation-free 3D Worley/Voronoi cellular noise.
/// Immutable after construction; safe to call concurrently from chunk-meshing worker threads.
/// </summary>
public sealed class CellularNoise
{
    readonly uint _seed;

    public int Seed => unchecked((int)_seed);

    public CellularNoise(int seed = 0)
    {
        _seed = unchecked((uint)seed * 0x9E3779B9u ^ 0x85EBCA6Bu);
    }

    /// <summary>
    /// Evaluate 3D cellular noise at (x, y, z).
    /// Returns nearest feature distance (F1), second-nearest distance (F2), and deterministic cell hash of the nearest cell.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public (float F1, float F2, int CellHash) Sample3D(
        float x,
        float y,
        float z,
        float jitter = 0.85f,
        CellularDistanceMode mode = CellularDistanceMode.Euclidean)
    {
        int cx = FastFloor(x);
        int cy = FastFloor(y);
        int cz = FastFloor(z);

        float fx = x - cx;
        float fy = y - cy;
        float fz = z - cz;

        float j = Math.Clamp(jitter, 0f, 1f);
        float best1 = float.MaxValue;
        float best2 = float.MaxValue;
        uint bestHash = 0u;

        for (int dz = -1; dz <= 1; dz++)
        {
            int nz = cz + dz;
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = cy + dy;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = cx + dx;
                    uint h = Hash3(nx, ny, nz, _seed);

                    // Derive 3 independent [0, 1] offsets from one 32-bit hash cascade.
                    float ox = ((h & 0x3FFu) * (1f / 1023f) - 0.5f) * j + 0.5f;
                    float oy = (((h >> 10) & 0x3FFu) * (1f / 1023f) - 0.5f) * j + 0.5f;
                    float oz = (((h >> 20) & 0x3FFu) * (1f / 1023f) - 0.5f) * j + 0.5f;

                    float vx = dx + ox - fx;
                    float vy = dy + oy - fy;
                    float vz = dz + oz - fz;

                    float d = mode switch
                    {
                        CellularDistanceMode.Manhattan => MathF.Abs(vx) + MathF.Abs(vy) + MathF.Abs(vz),
                        CellularDistanceMode.Chebyshev => MathF.Max(MathF.Abs(vx), MathF.Max(MathF.Abs(vy), MathF.Abs(vz))),
                        _ => vx * vx + vy * vy + vz * vz,
                    };

                    if (d < best1)
                    {
                        best2 = best1;
                        best1 = d;
                        bestHash = h;
                    }
                    else if (d < best2)
                    {
                        best2 = d;
                    }
                }
            }
        }

        if (mode == CellularDistanceMode.Euclidean)
        {
            best1 = MathF.Sqrt(best1);
            best2 = MathF.Sqrt(best2);
        }

        return (best1, best2, unchecked((int)bestHash));
    }

    /// <summary>Map an integer cell hash deterministically to [0, 1].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float HashToUnitFloat(int cellHash) =>
        (unchecked((uint)cellHash) & 0x00FFFFFFu) * (1f / 16777215f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int FastFloor(float x)
    {
        int xi = (int)x;
        return x < xi ? xi - 1 : xi;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Hash3(int x, int y, int z, uint seed)
    {
        uint h = seed;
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
}
