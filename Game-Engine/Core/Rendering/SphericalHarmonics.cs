#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Real L2 (9-coefficient) spherical harmonics with RGB coefficients. Directions are world space, +Y up.
/// The basis order and constants match <c>Common/AmbientSH.glsl</c>.
/// </summary>
public struct SH9
{
    public const int Count = 9;

    public SN.Vector3 C0, C1, C2, C3, C4, C5, C6, C7, C8;

    public SN.Vector3 this[int i]
    {
        readonly get => i switch
        {
            0 => C0, 1 => C1, 2 => C2, 3 => C3, 4 => C4, 5 => C5, 6 => C6, 7 => C7, 8 => C8,
            _ => throw new ArgumentOutOfRangeException(nameof(i)),
        };
        set
        {
            switch (i)
            {
                case 0: C0 = value; break;
                case 1: C1 = value; break;
                case 2: C2 = value; break;
                case 3: C3 = value; break;
                case 4: C4 = value; break;
                case 5: C5 = value; break;
                case 6: C6 = value; break;
                case 7: C7 = value; break;
                case 8: C8 = value; break;
                default: throw new ArgumentOutOfRangeException(nameof(i));
            }
        }
    }

    /// <summary>Real SH basis Y_i(d) for a unit direction (order: Y00, Y1-1, Y10, Y11, Y2-2, Y2-1, Y20, Y21, Y22).</summary>
    public static void Basis(SN.Vector3 d, Span<float> y)
    {
        y[0] = 0.282095f;
        y[1] = 0.488603f * d.Y;
        y[2] = 0.488603f * d.Z;
        y[3] = 0.488603f * d.X;
        y[4] = 1.092548f * d.X * d.Y;
        y[5] = 1.092548f * d.Y * d.Z;
        y[6] = 0.315392f * (3f * d.Z * d.Z - 1f);
        y[7] = 1.092548f * d.X * d.Z;
        y[8] = 0.546274f * (d.X * d.X - d.Y * d.Y);
    }

    /// <summary>Accumulate <paramref name="radiance"/> arriving from <paramref name="dir"/> with solid-angle <paramref name="weight"/>.</summary>
    public void AddSample(SN.Vector3 dir, SN.Vector3 radiance, float weight)
    {
        Span<float> y = stackalloc float[Count];
        Basis(dir, y);
        for (int i = 0; i < Count; i++)
            this[i] += radiance * (y[i] * weight);
    }

    /// <summary>Reconstruct the projected function in direction <paramref name="d"/>.</summary>
    public readonly SN.Vector3 Evaluate(SN.Vector3 d)
    {
        Span<float> y = stackalloc float[Count];
        Basis(d, y);
        var r = SN.Vector3.Zero;
        for (int i = 0; i < Count; i++)
            r += this[i] * y[i];
        return r;
    }

    /// <summary>
    /// Convolve radiance SH with the clamped cosine lobe and divide by π, so <see cref="Evaluate"/> returns
    /// irradiance / π: the outgoing radiance of a white Lambertian surface (diffuse = albedo * value).
    /// </summary>
    public readonly SH9 ToIrradianceOverPi()
    {
        const float a0 = 1f, a1 = 2f / 3f, a2 = 0.25f;
        var r = this;
        r.C0 *= a0;
        r.C1 *= a1; r.C2 *= a1; r.C3 *= a1;
        r.C4 *= a2; r.C5 *= a2; r.C6 *= a2; r.C7 *= a2; r.C8 *= a2;
        return r;
    }

    public readonly SH9 Scaled(float s)
    {
        var r = this;
        for (int i = 0; i < Count; i++) r[i] *= s;
        return r;
    }

    public static SH9 Lerp(in SH9 a, in SH9 b, float t)
    {
        var r = new SH9();
        for (int i = 0; i < Count; i++) r[i] = SN.Vector3.Lerp(a[i], b[i], t);
        return r;
    }

    /// <summary>Radiance SH of a function sampled over the sphere (stratified, deterministic).</summary>
    public static SH9 ProjectFunction(Func<SN.Vector3, SN.Vector3> radiance, int thetaSteps = 32, int phiSteps = 64)
    {
        var sh = new SH9();
        float dTheta = MathF.PI / thetaSteps, dPhi = 2f * MathF.PI / phiSteps;
        for (int t = 0; t < thetaSteps; t++)
        {
            float theta = (t + 0.5f) * dTheta;
            float st = MathF.Sin(theta), ct = MathF.Cos(theta);
            float w = st * dTheta * dPhi;
            for (int p = 0; p < phiSteps; p++)
            {
                float phi = (p + 0.5f) * dPhi;
                var d = new SN.Vector3(st * MathF.Cos(phi), ct, st * MathF.Sin(phi));
                sh.AddSample(d, radiance(d), w);
            }
        }
        return sh;
    }

    /// <summary>
    /// Radiance SH of an equirectangular (latitude-longitude) RGB image, row 0 = +Y (zenith).
    /// Longitude follows <see cref="EquirectDirection"/>.
    /// </summary>
    public static SH9 ProjectEquirect(ReadOnlySpan<float> rgb, int width, int height)
    {
        var sh = new SH9();
        if (width <= 0 || height <= 0 || rgb.Length < width * height * 3) return sh;
        float dTheta = MathF.PI / height, dPhi = 2f * MathF.PI / width;
        for (int y = 0; y < height; y++)
        {
            float v = (y + 0.5f) / height;
            float w = MathF.Sin(v * MathF.PI) * dTheta * dPhi;
            for (int x = 0; x < width; x++)
            {
                float u = (x + 0.5f) / width;
                int i = (y * width + x) * 3;
                sh.AddSample(EquirectDirection(u, v), new SN.Vector3(rgb[i], rgb[i + 1], rgb[i + 2]), w);
            }
        }
        return sh;
    }

    /// <summary>World direction of equirect coordinates (u: longitude 0..1, v: 0 = zenith .. 1 = nadir). Matches <c>IblFilter.frag</c>.</summary>
    public static SN.Vector3 EquirectDirection(float u, float v)
    {
        float phi = (u - 0.5f) * 2f * MathF.PI;
        float theta = v * MathF.PI;
        float st = MathF.Sin(theta);
        return new SN.Vector3(st * MathF.Sin(phi), MathF.Cos(theta), -st * MathF.Cos(phi));
    }

    /// <summary>Pack into 9 vec4 (rgb, w = 0) for <c>uAmbientSH</c>.</summary>
    public readonly void CopyTo(Span<SN.Vector4> dst)
    {
        for (int i = 0; i < Count && i < dst.Length; i++) dst[i] = new SN.Vector4(this[i], 0f);
    }

    public readonly bool IsFinite()
    {
        for (int i = 0; i < Count; i++)
        {
            var c = this[i];
            if (!float.IsFinite(c.X) || !float.IsFinite(c.Y) || !float.IsFinite(c.Z)) return false;
        }
        return true;
    }
}
