#nullable enable
using System;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core;

public static class TransformUtil
{
    public static float Deg2Rad(double d) => (float)(Math.PI / 180.0 * d);

    /// <summary>
    /// Recovers <see cref="Transform.Rotation"/> degrees (pitch=X, yaw=Y, roll=Z) from a pure 3×3 rotation
    /// (orthogonal, +1 determinant). <see cref="SN.Matrix4x4.CreateFromYawPitchRoll"/> uses the same composition
    /// as DirectX-style <c>Rz(roll) * Rx(pitch) * Ry(yaw)</c>, so there is no stable closed-form inverse for all
    /// orientations; this uses a short gradient solve (fine for spawn-time use).
    /// Multiple random restarts reduce bad local minima that showed up as ~±90° Euler spikes on steep alignments.
    /// </summary>
    public static Vector3 EulerDegreesFromRotationMatrix3x3(in SN.Matrix4x4 rotation)
    {
        ReadOnlySpan<(float y, float p, float r)> seeds =
        [
            (0f, 0f, 0f),
            (MathF.PI, 0f, 0f),
            (0f, MathF.PI * 0.5f, 0f),
            (0f, -MathF.PI * 0.5f, 0f),
            (0f, 0f, MathF.PI),
            (MathF.PI * 0.5f, MathF.PI * 0.25f, MathF.PI * 0.5f),
        ];

        float bestY = 0f, bestP = 0f, bestR = 0f;
        float bestCost = float.MaxValue;

        for (int s = 0; s < seeds.Length; s++)
        {
            float y = seeds[s].y, p = seeds[s].p, r = seeds[s].r;
            float lr = 0.65f;
            const float h = 1e-4f;
            const int iters = 100;
            for (int it = 0; it < iters; it++)
            {
                float c0 = YprMatrixCost(in rotation, y, p, r);
                if (c0 < 1e-12f)
                {
                    bestY = y; bestP = p; bestR = r; bestCost = c0;
                    goto picked;
                }

                float gy = (YprMatrixCost(in rotation, y + h, p, r) - YprMatrixCost(in rotation, y - h, p, r)) / (2f * h);
                float gp = (YprMatrixCost(in rotation, y, p + h, r) - YprMatrixCost(in rotation, y, p - h, r)) / (2f * h);
                float gr = (YprMatrixCost(in rotation, y, p, r + h) - YprMatrixCost(in rotation, y, p, r - h)) / (2f * h);
                y -= lr * gy;
                p -= lr * gp;
                r -= lr * gr;
                if (it % 40 == 39)
                    lr *= 0.65f;
            }

            float cf = YprMatrixCost(in rotation, y, p, r);
            if (cf < bestCost)
            {
                bestCost = cf;
                bestY = y; bestP = p; bestR = r;
            }
        }

    picked:
        const double r2d = 180.0 / Math.PI;
        return new Vector3(bestP * r2d, bestY * r2d, bestR * r2d);
    }

    static float YprMatrixCost(in SN.Matrix4x4 target, float yaw, float pitch, float roll)
    {
        var m = SN.Matrix4x4.CreateFromYawPitchRoll(yaw, pitch, roll);
        float dx, c = 0f;
        dx = m.M11 - target.M11; c += dx * dx;
        dx = m.M12 - target.M12; c += dx * dx;
        dx = m.M13 - target.M13; c += dx * dx;
        dx = m.M21 - target.M21; c += dx * dx;
        dx = m.M22 - target.M22; c += dx * dx;
        dx = m.M23 - target.M23; c += dx * dx;
        dx = m.M31 - target.M31; c += dx * dx;
        dx = m.M32 - target.M32; c += dx * dx;
        dx = m.M33 - target.M33; c += dx * dx;
        return c;
    }

    /// Local S * R * T (matches SceneView order). Cached on the transform.
    public static SN.Matrix4x4 WorldFromTransform(Transform t) => t.LocalMatrix;

    /// <summary>
    /// Closed-form inverse of <see cref="SN.Quaternion.CreateFromYawPitchRoll"/>: returns Euler degrees
    /// (pitch=X, yaw=Y, roll=Z) in the convention of <see cref="Transform.Rotation"/>.
    /// </summary>
    public static Vector3 EulerDegreesFromQuaternion(SN.Quaternion q)
    {
        var e = EulerRadiansFromQuaternion(q);
        const double r2d = 180.0 / Math.PI;
        return new Vector3(e.X * r2d, e.Y * r2d, e.Z * r2d);
    }

    /// <summary>Same as <see cref="EulerDegreesFromQuaternion"/> in radians (X=pitch, Y=yaw, Z=roll).</summary>
    public static SN.Vector3 EulerRadiansFromQuaternion(SN.Quaternion q)
    {
        if (q.LengthSquared() < 1e-12f) return SN.Vector3.Zero;
        var m = SN.Matrix4x4.CreateFromQuaternion(SN.Quaternion.Normalize(q));
        // Row-vector M = Rz(roll) * Rx(pitch) * Ry(yaw): M32 = -sin(pitch).
        float sp = Math.Clamp(-m.M32, -1f, 1f);
        float pitch = MathF.Asin(sp);
        float yaw, roll;
        if (MathF.Abs(sp) < 0.99999f)
        {
            yaw = MathF.Atan2(m.M31, m.M33);
            roll = MathF.Atan2(m.M12, m.M22);
        }
        else
        {
            yaw = MathF.Atan2(-m.M13, m.M11);
            roll = 0f;
        }
        return new SN.Vector3(pitch, yaw, roll);
    }

    /// <summary>Rotation whose -Z axis points along <paramref name="forward"/> with +Y as close to <paramref name="up"/> as possible.</summary>
    public static SN.Quaternion LookRotation(SN.Vector3 forward, SN.Vector3 up)
    {
        if (forward.LengthSquared() < 1e-12f) return SN.Quaternion.Identity;
        var f = SN.Vector3.Normalize(forward);
        if (up.LengthSquared() < 1e-12f) up = SN.Vector3.UnitY;
        var u = SN.Vector3.Normalize(up);
        if (MathF.Abs(SN.Vector3.Dot(f, u)) > 0.9999f)
            u = MathF.Abs(f.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitZ;
        var right = SN.Vector3.Normalize(SN.Vector3.Cross(f, u));
        var trueUp = SN.Vector3.Cross(right, f);
        var m = new SN.Matrix4x4(
            right.X, right.Y, right.Z, 0f,
            trueUp.X, trueUp.Y, trueUp.Z, 0f,
            -f.X, -f.Y, -f.Z, 0f,
            0f, 0f, 0f, 1f);
        return SN.Quaternion.Normalize(SN.Quaternion.CreateFromRotationMatrix(m));
    }

    /// <summary>
    /// Sets transform euler so local +Y matches <paramref name="worldUp"/> and local -Z
    /// matches the tangent of <paramref name="worldForwardHint"/>.
    /// </summary>
    public static void AlignLocalUp(Transform t, SN.Vector3 worldUp, SN.Vector3 worldForwardHint)
    {
        float upLen = worldUp.Length();
        var up = upLen > 1e-8f ? worldUp / upLen : SN.Vector3.UnitY;

        var fwd = worldForwardHint - up * SN.Vector3.Dot(worldForwardHint, up);
        if (fwd.LengthSquared() <= 1e-8f)
        {
            var seed = MathF.Abs(up.Y) < 0.95f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
            fwd = SN.Vector3.Cross(seed, up);
        }
        float fwdLen = fwd.Length();
        fwd = fwdLen > 1e-8f ? fwd / fwdLen : SN.Vector3.UnitZ;

        var right = SN.Vector3.Cross(fwd, up);
        float rightLen = right.Length();
        right = rightLen > 1e-8f ? right / rightLen : SN.Vector3.UnitX;
        fwd = SN.Vector3.Normalize(SN.Vector3.Cross(up, right));

        // Rows = images of local X,Y,Z. Local -Z is look forward.
        var m = new SN.Matrix4x4(
            right.X, right.Y, right.Z, 0f,
            up.X, up.Y, up.Z, 0f,
            -fwd.X, -fwd.Y, -fwd.Z, 0f,
            0f, 0f, 0f, 1f);

        t.SetExplicitRotationMatrix(m);
    }

    /// Forward (-Z) using the same rotation as the world matrix.
    public static SN.Vector3 ForwardFrom(Transform t)
    {
        var f = SN.Vector3.TransformNormal(new SN.Vector3(0, 0, -1), SN.Matrix4x4.CreateFromQuaternion(t.GetRotationQuaternion()));
        return SN.Vector3.Normalize(f);
    }
}
