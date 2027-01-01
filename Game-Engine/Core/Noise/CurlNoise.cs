using System;
using System.Runtime.CompilerServices;

namespace Game_Engine.Core.Noise;

/// <summary>
/// Divergence-free curl of <see cref="SimplexNoise"/>. 2D returns a flow
/// vector in the XY plane; 3D returns a 3D flow field. Useful later for
/// wind, particles, rivers, and swirling clouds.
/// </summary>
public sealed class CurlNoise
{
    public SimplexNoise Source { get; }
    public float Epsilon { get; set; } = 0.001f;

    public CurlNoise(int seed = 0)
    {
        Source = new SimplexNoise(seed);
    }

    public CurlNoise(SimplexNoise source)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
    }

    /// <summary>2D curl of a scalar potential: (dN/dy, -dN/dx).</summary>
    public (float X, float Y) Sample2D(float x, float y)
    {
        float e = MathF.Max(1e-5f, Epsilon);
        float inv = 0.5f / e;
        float dx = (Source.Noise2D(x + e, y) - Source.Noise2D(x - e, y)) * inv;
        float dy = (Source.Noise2D(x, y + e) - Source.Noise2D(x, y - e)) * inv;
        return (dy, -dx);
    }

    /// <summary>
    /// 3D curl from three offset simplex potentials.
    /// </summary>
    public (float X, float Y, float Z) Sample3D(float x, float y, float z)
    {
        float e = MathF.Max(1e-5f, Epsilon);
        float inv = 0.5f / e;

        float n1x = Potential(1, x + e, y, z);
        float n1x0 = Potential(1, x - e, y, z);
        float n1y = Potential(1, x, y + e, z);
        float n1y0 = Potential(1, x, y - e, z);
        float n1z = Potential(1, x, y, z + e);
        float n1z0 = Potential(1, x, y, z - e);

        float n2x = Potential(2, x + e, y, z);
        float n2x0 = Potential(2, x - e, y, z);
        float n2y = Potential(2, x, y + e, z);
        float n2y0 = Potential(2, x, y - e, z);
        float n2z = Potential(2, x, y, z + e);
        float n2z0 = Potential(2, x, y, z - e);

        float n3y = Potential(3, x, y + e, z);
        float n3y0 = Potential(3, x, y - e, z);
        float n3z = Potential(3, x, y, z + e);
        float n3z0 = Potential(3, x, y, z - e);
        float n3x = Potential(3, x + e, y, z);
        float n3x0 = Potential(3, x - e, y, z);

        float dN3dy = (n3y - n3y0) * inv;
        float dN2dz = (n2z - n2z0) * inv;
        float dN1dz = (n1z - n1z0) * inv;
        float dN3dx = (n3x - n3x0) * inv;
        float dN2dx = (n2x - n2x0) * inv;
        float dN1dy = (n1y - n1y0) * inv;

        return (
            dN3dy - dN2dz,
            dN1dz - dN3dx,
            dN2dx - dN1dy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    float Potential(int which, float x, float y, float z) => which switch
    {
        1 => Source.Noise3D(x, y, z),
        2 => Source.Noise3D(x + 31.416f, y + 17.231f, z + 9.874f),
        _ => Source.Noise3D(x - 21.732f, y + 5.147f, z + 44.319f),
    };
}
