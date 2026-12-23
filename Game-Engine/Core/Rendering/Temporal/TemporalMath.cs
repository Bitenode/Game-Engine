#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>
/// GL-free mirrors of the temporal shader math (velocity, jitter, Catmull-Rom history weights, YCoCg variance
/// clipping, luma-weighted blending) so the TAA resolve can be unit-tested. Shader: <c>PostProcess/TaaResolveMV.frag.glsl</c>.
/// </summary>
public static class TemporalMath
{
    /// <summary>Velocity buffer x at or above this marks "unknown motion" (depth reprojection is used instead).</summary>
    public const float InvalidVelocity = 4f;

    /// <summary>
    /// Velocity buffer x in <c>[ReactiveVelocity, InvalidVelocity)</c> marks a pixel whose surface cannot
    /// write reliable motion (atmosphere). TAA reprojects from depth and raises the current-frame weight.
    /// </summary>
    public const float ReactiveVelocity = 3f;

    /// <summary>Jitter sequence length (Halton 2,3).</summary>
    public const int JitterPhases = 16;

    /// <summary>Radical inverse of <paramref name="index"/> in <paramref name="b"/> (Halton low-discrepancy sequence).</summary>
    public static float Halton(int index, int b)
    {
        float f = 1f, r = 0f;
        int i = index;
        while (i > 0)
        {
            f /= b;
            r += f * (i % b);
            i /= b;
        }
        return r;
    }

    /// <summary>Sub-pixel jitter in NDC for <paramref name="frame"/> (Halton 2,3 over <see cref="JitterPhases"/> phases).</summary>
    public static SN.Vector2 JitterNdc(int frame, int width, int height)
    {
        int fi = (Math.Abs(frame) % JitterPhases) + 1;
        return new SN.Vector2(
            (Halton(fi, 2) - 0.5f) * 2f / Math.Max(1, width),
            (Halton(fi, 3) - 0.5f) * 2f / Math.Max(1, height));
    }

    /// <summary>UV-space velocity (current minus previous) of a point, both projected without jitter.</summary>
    public static SN.Vector2 Velocity(SN.Vector3 worldPos, SN.Vector3 prevWorldPos,
        in SN.Matrix4x4 viewProjNoJitter, in SN.Matrix4x4 prevViewProj)
    {
        var c = SN.Vector4.Transform(new SN.Vector4(worldPos, 1f), viewProjNoJitter);
        var p = SN.Vector4.Transform(new SN.Vector4(prevWorldPos, 1f), prevViewProj);
        if (c.W <= 1e-5f || p.W <= 1e-5f) return new SN.Vector2(InvalidVelocity, 0f);
        return new SN.Vector2(c.X / c.W - p.X / p.W, c.Y / c.W - p.Y / p.W) * 0.5f;
    }

    public static bool IsValidVelocity(SN.Vector2 v) => v.X < InvalidVelocity * 0.5f;

    /// <summary>True when the velocity buffer asked TAA to treat the pixel as reactive (no reliable object motion).</summary>
    public static bool IsReactiveVelocity(SN.Vector2 v) => v.X >= ReactiveVelocity && v.X < InvalidVelocity;

    /// <summary>World-space camera position of a (row-vector) view matrix.</summary>
    public static SN.Vector3 ViewOrigin(in SN.Matrix4x4 view)
        => SN.Matrix4x4.Invert(view, out var inv) ? inv.Translation : SN.Vector3.Zero;

    /// <summary>
    /// <paramref name="view"/> re-based so it takes positions relative to <paramref name="origin"/>:
    /// <c>(w - origin) * result == w * view</c>. The translation is folded in double precision, so far from the
    /// world origin (planets) the camera-relative matrix keeps full float precision near the camera.
    /// </summary>
    public static SN.Matrix4x4 CameraRelativeView(in SN.Matrix4x4 view, SN.Vector3 origin)
    {
        double ox = origin.X, oy = origin.Y, oz = origin.Z;
        var r = view;
        r.M41 = (float)(ox * view.M11 + oy * view.M21 + oz * view.M31 + view.M41);
        r.M42 = (float)(ox * view.M12 + oy * view.M22 + oz * view.M32 + view.M42);
        r.M43 = (float)(ox * view.M13 + oy * view.M23 + oz * view.M33 + view.M43);
        r.M44 = (float)(ox * view.M14 + oy * view.M24 + oz * view.M34 + view.M44);
        return r;
    }

    /// <summary>
    /// Re-bases a camera-relative view-projection recorded around <paramref name="fromOrigin"/> onto
    /// <paramref name="toOrigin"/> (previous frame's matrix expressed in this frame's camera-relative space).
    /// </summary>
    public static SN.Matrix4x4 RebaseViewProj(in SN.Matrix4x4 relViewProj, SN.Vector3 fromOrigin, SN.Vector3 toOrigin)
    {
        var d = new SN.Vector3(
            (float)((double)toOrigin.X - fromOrigin.X),
            (float)((double)toOrigin.Y - fromOrigin.Y),
            (float)((double)toOrigin.Z - fromOrigin.Z));
        return SN.Matrix4x4.CreateTranslation(d) * relViewProj;
    }

    /// <summary>
    /// <see cref="Velocity"/> with camera-relative matrices (what <c>Common/MotionVectors.glsl</c> evaluates):
    /// both positions are taken relative to <paramref name="origin"/> before projection.
    /// </summary>
    public static SN.Vector2 VelocityCameraRelative(SN.Vector3 worldPos, SN.Vector3 prevWorldPos, SN.Vector3 origin,
        in SN.Matrix4x4 relViewProjNoJitter, in SN.Matrix4x4 prevRelViewProj)
        => Velocity(worldPos - origin, prevWorldPos - origin, relViewProjNoJitter, prevRelViewProj);

    /// <summary>
    /// Catmull-Rom weights for the four taps around a sample at fractional offset <paramref name="t"/> (0..1) from tap 1.
    /// They sum to 1 and reproduce linear functions exactly.
    /// </summary>
    public static SN.Vector4 CatmullRomWeights(float t)
    {
        float t2 = t * t, t3 = t2 * t;
        return new SN.Vector4(
            -0.5f * t3 + t2 - 0.5f * t,
            1.5f * t3 - 2.5f * t2 + 1f,
            -1.5f * t3 + 2f * t2 + 0.5f * t,
            0.5f * t3 - 0.5f * t2);
    }

    /// <summary>Sample a 1D signal with Catmull-Rom (the separable kernel the history fetch uses).</summary>
    public static float CatmullRomSample(ReadOnlySpan<float> samples, float x)
    {
        int i = (int)MathF.Floor(x);
        float t = x - i;
        var w = CatmullRomWeights(t);
        int last = samples.Length - 1;
        return samples[Math.Clamp(i - 1, 0, last)] * w.X + samples[Math.Clamp(i, 0, last)] * w.Y
             + samples[Math.Clamp(i + 1, 0, last)] * w.Z + samples[Math.Clamp(i + 2, 0, last)] * w.W;
    }

    public static SN.Vector3 RgbToYCoCg(SN.Vector3 c) => new(
        0.25f * c.X + 0.5f * c.Y + 0.25f * c.Z,
        0.5f * c.X - 0.5f * c.Z,
        -0.25f * c.X + 0.5f * c.Y - 0.25f * c.Z);

    public static SN.Vector3 YCoCgToRgb(SN.Vector3 y)
    {
        float t = y.X - y.Z;
        return new SN.Vector3(t + y.Y, y.X + y.Z, t - y.Y);
    }

    /// <summary>
    /// Clip <paramref name="history"/> toward the box center along the line to it (Playdead/INSIDE clip-to-AABB).
    /// Points inside the box are returned unchanged.
    /// </summary>
    public static SN.Vector3 ClipToAabb(SN.Vector3 history, SN.Vector3 boxMin, SN.Vector3 boxMax)
    {
        var center = (boxMin + boxMax) * 0.5f;
        var extents = SN.Vector3.Max((boxMax - boxMin) * 0.5f, new SN.Vector3(1e-5f));
        var offset = history - center;
        var unit = SN.Vector3.Abs(offset / extents);
        float maxUnit = MathF.Max(unit.X, MathF.Max(unit.Y, unit.Z));
        return maxUnit > 1f ? center + offset / maxUnit : history;
    }

    /// <summary>
    /// Variance clip box of a neighbourhood in YCoCg: mean ± <paramref name="gamma"/>·σ, intersected with min/max.
    /// </summary>
    public static void VarianceBox(ReadOnlySpan<SN.Vector3> neighbourhoodYCoCg, float gamma, out SN.Vector3 boxMin, out SN.Vector3 boxMax)
    {
        var m1 = SN.Vector3.Zero;
        var m2 = SN.Vector3.Zero;
        var mn = new SN.Vector3(float.MaxValue);
        var mx = new SN.Vector3(float.MinValue);
        foreach (var s in neighbourhoodYCoCg)
        {
            m1 += s;
            m2 += s * s;
            mn = SN.Vector3.Min(mn, s);
            mx = SN.Vector3.Max(mx, s);
        }
        float n = Math.Max(1, neighbourhoodYCoCg.Length);
        var mean = m1 / n;
        var sigma = SN.Vector3.SquareRoot(SN.Vector3.Max(m2 / n - mean * mean, SN.Vector3.Zero));
        boxMin = SN.Vector3.Max(mean - sigma * gamma, mn);
        boxMax = SN.Vector3.Min(mean + sigma * gamma, mx);
    }

    /// <summary>Luma-weighted (Karis) blend of current and history: bright outliers get less weight.</summary>
    public static SN.Vector3 LumaWeightedBlend(SN.Vector3 current, SN.Vector3 history, float currentWeight)
    {
        float wc = currentWeight / (1f + Luma(current));
        float wh = (1f - currentWeight) / (1f + Luma(history));
        return (current * wc + history * wh) / MathF.Max(wc + wh, 1e-6f);
    }

    public static float Luma(SN.Vector3 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    /// <summary>
    /// Current-frame weight: the base feedback, raised by sub-pixel motion (less blur while moving), disocclusion
    /// and the reactive mask (transparents drawn after the G-buffer).
    /// </summary>
    public static float BlendFactor(float baseAlpha, float velocityPixels, float disocclusion, float reactive)
    {
        float a = Math.Clamp(baseAlpha, 0.02f, 1f);
        a = MathF.Max(a, Math.Clamp(velocityPixels * 0.05f, 0f, 0.35f) + a * 0.5f);
        a = MathF.Max(a, Math.Clamp(disocclusion, 0f, 1f));
        a = MathF.Max(a, Math.Clamp(reactive, 0f, 1f));
        return Math.Clamp(a, 0f, 1f);
    }

    /// <summary>Reactive amount from the scene alpha left by alpha-blended transparents (deferred lighting writes 1).</summary>
    public static float ReactiveFromAlpha(float sceneAlpha) => Math.Clamp((1f - sceneAlpha) * 4f, 0f, 1f);

    /// <summary>
    /// Wind clock used by <c>Standard.vert.glsl</c> foliage: <c>WindSystem.Time</c> scaled by the tree's
    /// <c>WindSpeed</c>. Matches <c>SceneRenderer</c> so previous-frame sway uses the same mapping.
    /// </summary>
    public static float FoliageWindTime(float windSystemTime, float treeSpeed)
        => windSystemTime * Math.Clamp(treeSpeed, 0.25f, 1.05f) * 0.45f;

    /// <summary>GPU tree instances (near-ring) scale wind time by a fixed 0.55 × 0.45.</summary>
    public static float GpuTreeWindTime(float windSystemTime)
        => FoliageWindTime(windSystemTime, 0.55f);

    /// <summary>Planet cloud longitude drift in radians (shader: <c>uTime * uCloudSpeed * 0.25</c>).</summary>
    public static float CloudWindAngle(float timeSec, float cloudSpeed)
        => timeSec * cloudSpeed * 0.25f;

    /// <summary>Rotate a planet-relative position around world Y (cloud wind axis).</summary>
    public static SN.Vector3 RotateAroundY(SN.Vector3 local, float angle)
    {
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        return new SN.Vector3(local.X * c - local.Z * s, local.Y, local.X * s + local.Z * c);
    }

    /// <summary>
    /// Previous-frame world position of a cloud sample. The density field is sampled at
    /// <c>Ry(+windAngle) * dir</c>, so a feature currently at <paramref name="worldPos"/> sat at
    /// <c>Ry(+deltaAngle)</c> last frame.
    /// </summary>
    public static SN.Vector3 PreviousCloudWorldPos(SN.Vector3 worldPos, SN.Vector3 planetCenter,
        float currTime, float prevTime, float cloudSpeed)
    {
        float delta = CloudWindAngle(currTime, cloudSpeed) - CloudWindAngle(prevTime, cloudSpeed);
        return planetCenter + RotateAroundY(worldPos - planetCenter, delta);
    }
}
