using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Game_Engine.Core.Rendering.Temporal;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

public sealed class TemporalMathTests
{
    [Fact]
    public void Halton_MatchesRadicalInverse()
    {
        Assert.Equal(0.5f, TemporalMath.Halton(1, 2), 6);
        Assert.Equal(0.25f, TemporalMath.Halton(2, 2), 6);
        Assert.Equal(0.75f, TemporalMath.Halton(3, 2), 6);
        Assert.Equal(1f / 3f, TemporalMath.Halton(1, 3), 6);
        Assert.Equal(2f / 3f, TemporalMath.Halton(2, 3), 6);
        Assert.Equal(1f / 9f, TemporalMath.Halton(3, 3), 6);
        Assert.Equal(0f, TemporalMath.Halton(0, 2));
    }

    [Fact]
    public void Jitter_StaysWithinOnePixel_AndAveragesNearZero()
    {
        const int w = 1280, h = 720;
        var sum = SN.Vector2.Zero;
        for (int f = 0; f < TemporalMath.JitterPhases; f++)
        {
            var j = TemporalMath.JitterNdc(f, w, h);
            Assert.InRange(MathF.Abs(j.X), 0f, 1f / w + 1e-6f);
            Assert.InRange(MathF.Abs(j.Y), 0f, 1f / h + 1e-6f);
            sum += j;
        }
        var mean = sum / TemporalMath.JitterPhases;
        Assert.InRange(MathF.Abs(mean.X) * w, 0f, 0.1f);
        Assert.InRange(MathF.Abs(mean.Y) * h, 0f, 0.1f);
        Assert.Equal(TemporalMath.JitterNdc(3, w, h), TemporalMath.JitterNdc(3 + TemporalMath.JitterPhases, w, h));
        Assert.NotEqual(TemporalMath.JitterNdc(0, w, h), TemporalMath.JitterNdc(1, w, h));
    }

    static (SN.Matrix4x4 View, SN.Matrix4x4 Proj) Camera(SN.Vector3 eye)
    {
        var view = SN.Matrix4x4.CreateLookAt(eye, eye + new SN.Vector3(0, 0, -1), SN.Vector3.UnitY);
        var proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 500f);
        return (view, proj);
    }

    [Fact]
    public void Velocity_ZeroForStaticScene_SignedForMotion_InvalidBehindCamera()
    {
        var (view, proj) = Camera(SN.Vector3.Zero);
        var vp = view * proj;
        var p = new SN.Vector3(1f, 0.5f, -10f);

        Assert.Equal(SN.Vector2.Zero, TemporalMath.Velocity(p, p, vp, vp));

        // Object moved +X since last frame: positive x velocity (current minus previous, in UV units).
        var v = TemporalMath.Velocity(p, p - new SN.Vector3(0.5f, 0, 0), vp, vp);
        Assert.True(v.X > 0f);
        Assert.Equal(0f, v.Y, 5);
        Assert.True(TemporalMath.IsValidVelocity(v));
        Assert.False(TemporalMath.IsReactiveVelocity(v));
        Assert.True(TemporalMath.IsReactiveVelocity(new SN.Vector2(TemporalMath.ReactiveVelocity, 0f)));
        Assert.False(TemporalMath.IsValidVelocity(new SN.Vector2(TemporalMath.ReactiveVelocity, 0f)));

        // Camera moved +X: a static point drifts left on screen.
        var (prevView, _) = Camera(new SN.Vector3(-0.5f, 0, 0));
        var cam = TemporalMath.Velocity(p, p, vp, prevView * proj);
        Assert.True(cam.X < 0f);

        var behind = TemporalMath.Velocity(new SN.Vector3(0, 0, 5f), new SN.Vector3(0, 0, 5f), vp, vp);
        Assert.False(TemporalMath.IsValidVelocity(behind));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.25f)]
    [InlineData(0.5f)]
    [InlineData(0.9f)]
    public void CatmullRomWeights_SumToOne_AndInterpolateEndpoints(float t)
    {
        var w = TemporalMath.CatmullRomWeights(t);
        Assert.Equal(1f, w.X + w.Y + w.Z + w.W, 5);
        if (t == 0f)
        {
            Assert.Equal(1f, w.Y, 6);
            Assert.Equal(0f, w.X, 6);
            Assert.Equal(0f, w.Z, 6);
        }
    }

    [Fact]
    public void CatmullRomSample_ReproducesLinearSignals()
    {
        ReadOnlySpan<float> ramp = stackalloc float[] { 0f, 2f, 4f, 6f, 8f, 10f };
        foreach (float x in new[] { 1f, 1.3f, 2.5f, 3.75f })
            Assert.Equal(2f * x, TemporalMath.CatmullRomSample(ramp, x), 4);
    }

    [Fact]
    public void YCoCg_RoundTrips()
    {
        var c = new SN.Vector3(0.8f, 0.3f, 0.1f);
        var back = TemporalMath.YCoCgToRgb(TemporalMath.RgbToYCoCg(c));
        Assert.Equal(c.X, back.X, 5);
        Assert.Equal(c.Y, back.Y, 5);
        Assert.Equal(c.Z, back.Z, 5);
        Assert.Equal(0.5f, TemporalMath.RgbToYCoCg(new SN.Vector3(0.5f)).X, 6);
    }

    [Fact]
    public void ClipToAabb_KeepsInside_ClipsOutsideTowardCenter()
    {
        var mn = SN.Vector3.Zero;
        var mx = SN.Vector3.One;
        var inside = new SN.Vector3(0.2f, 0.7f, 0.5f);
        Assert.Equal(inside, TemporalMath.ClipToAabb(inside, mn, mx));

        var clipped = TemporalMath.ClipToAabb(new SN.Vector3(2.5f, 0.5f, 0.5f), mn, mx);
        Assert.Equal(1f, clipped.X, 5);
        Assert.Equal(0.5f, clipped.Y, 5);
        Assert.Equal(0.5f, clipped.Z, 5);
    }

    [Fact]
    public void VarianceBox_IsInsideMinMax_AndShrinksWithGamma()
    {
        var samples = new[]
        {
            new SN.Vector3(0.1f), new SN.Vector3(0.2f), new SN.Vector3(0.15f),
            new SN.Vector3(0.9f), new SN.Vector3(0.12f), new SN.Vector3(0.18f),
        };
        TemporalMath.VarianceBox(samples, 1f, out var mn1, out var mx1);
        TemporalMath.VarianceBox(samples, 0.5f, out var mn05, out var mx05);
        Assert.True(mn1.X >= 0.1f - 1e-6f && mx1.X <= 0.9f + 1e-6f);
        Assert.True(mx05.X - mn05.X < mx1.X - mn1.X);
    }

    [Fact]
    public void LumaWeightedBlend_DownweightsBrightOutliers()
    {
        var dark = new SN.Vector3(0.1f);
        var bright = new SN.Vector3(50f);
        var plain = dark * 0.5f + bright * 0.5f;
        var weighted = TemporalMath.LumaWeightedBlend(bright, dark, 0.5f);
        Assert.True(weighted.X < plain.X);
        var same = TemporalMath.LumaWeightedBlend(dark, dark, 0.3f);
        Assert.Equal(dark.X, same.X, 5);
    }

    [Fact]
    public void BlendFactor_RisesWithMotionDisocclusionAndReactive()
    {
        float still = TemporalMath.BlendFactor(0.1f, 0f, 0f, 0f);
        Assert.True(TemporalMath.BlendFactor(0.1f, 4f, 0f, 0f) > still);
        Assert.Equal(1f, TemporalMath.BlendFactor(0.1f, 0f, 1f, 0f), 5);
        Assert.Equal(1f, TemporalMath.BlendFactor(0.1f, 0f, 0f, 1f), 5);
        Assert.Equal(0f, TemporalMath.ReactiveFromAlpha(1f));
        Assert.Equal(1f, TemporalMath.ReactiveFromAlpha(0f));
    }

    [Fact]
    public void FoliageWindTime_MatchesSceneRendererScale()
    {
        Assert.Equal(1.0f * 0.55f * 0.45f, TemporalMath.FoliageWindTime(1.0f, 0.55f), 5);
        Assert.Equal(TemporalMath.FoliageWindTime(2f, 0.55f), TemporalMath.GpuTreeWindTime(2f), 5);
        Assert.Equal(0.25f * 0.45f, TemporalMath.FoliageWindTime(1f, 0.1f), 5);
        Assert.Equal(1.05f * 0.45f, TemporalMath.FoliageWindTime(1f, 4f), 5);
        Assert.True(TemporalMath.FoliageWindTime(1.2f, 0.55f) > TemporalMath.FoliageWindTime(1.0f, 0.55f));
    }

    [Fact]
    public void PreviousCloudWorldPos_RewindsLongitudeDrift()
    {
        var center = new SN.Vector3(100f, 0f, -50f);
        var curr = center + new SN.Vector3(10f, 2f, 0f);
        float speed = 1.2f;
        float currTime = 4f, prevTime = 3.5f;
        var prev = TemporalMath.PreviousCloudWorldPos(curr, center, currTime, prevTime, speed);

        Assert.Equal(curr.Y, prev.Y, 5);
        float delta = TemporalMath.CloudWindAngle(currTime, speed) - TemporalMath.CloudWindAngle(prevTime, speed);
        var expected = center + TemporalMath.RotateAroundY(curr - center, delta);
        Assert.Equal(expected.X, prev.X, 4);
        Assert.Equal(expected.Z, prev.Z, 4);

        var still = TemporalMath.PreviousCloudWorldPos(curr, center, currTime, currTime, speed);
        Assert.True((still - curr).Length() < 1e-5f);

        // Zero speed: only camera motion remains (previous world position equals current).
        var frozen = TemporalMath.PreviousCloudWorldPos(curr, center, 9f, 1f, 0f);
        Assert.True((frozen - curr).Length() < 1e-5f);
    }
}

public sealed class MotionVectorStoreTests
{
    [Fact]
    public void PreviousModel_UsesLastFrame_ElseCurrent()
    {
        var store = new MotionVectorStore();
        var key = new object();
        var a = SN.Matrix4x4.CreateTranslation(1, 0, 0);
        var b = SN.Matrix4x4.CreateTranslation(2, 0, 0);

        store.BeginFrame(0f);
        Assert.Equal(a, store.PreviousModel(key, a));
        Assert.False(store.Moved(key, a));
        store.EndFrame();

        store.BeginFrame(0.1f);
        Assert.True(store.Moved(key, b));
        Assert.Equal(a, store.PreviousModel(key, b));
        Assert.Equal(a, store.PreviousModel(key, b));
        Assert.Equal(0f, store.PreviousWindTime);
        store.EndFrame();

        // Skipped a frame: no usable history, falls back to the current transform.
        store.BeginFrame(0.2f);
        store.EndFrame();
        store.BeginFrame(0.3f);
        Assert.Equal(a, store.PreviousModel(key, a));
    }

    [Fact]
    public void PreviousBones_CopiesLastPalette()
    {
        var store = new MotionVectorStore();
        var key = new object();
        var bones = new[] { SN.Matrix4x4.Identity, SN.Matrix4x4.CreateTranslation(0, 1, 0) };
        store.BeginFrame(0f);
        Assert.Equal(bones[1], store.PreviousBones(key, bones)[1]);
        store.EndFrame();

        var original = bones[1];
        bones[1] = SN.Matrix4x4.CreateTranslation(0, 2, 0);
        store.BeginFrame(0f);
        Assert.Equal(original, store.PreviousBones(key, bones)[1]);
    }

    [Fact]
    public void PreviousWindAndCloudTime_TrackTheLastBeginFrame()
    {
        var store = new MotionVectorStore();
        store.BeginFrame(1.0f, 10f);
        Assert.Equal(1.0f, store.PreviousWindTime);
        Assert.Equal(10f, store.PreviousCloudTime);
        store.EndFrame();

        store.BeginFrame(1.25f, 10.5f);
        Assert.Equal(1.0f, store.PreviousWindTime);
        Assert.Equal(10f, store.PreviousCloudTime);
        store.EndFrame();
    }

    [Fact]
    public void PreviousScalar_UsesLastFrameClock()
    {
        var store = new MotionVectorStore();
        var water = new object();
        store.BeginFrame(0f);
        Assert.Equal(0.4f, store.PreviousScalar(water, 0.4f));
        store.EndFrame();

        store.BeginFrame(0.1f);
        Assert.Equal(0.4f, store.PreviousScalar(water, 0.55f));
        Assert.Equal(0.4f, store.PreviousScalar(water, 0.55f));
        store.EndFrame();
    }
}

public sealed class ShadowCasterTrackerTests
{
    static void Scan(ShadowCasterTracker t, params (object Key, SN.Vector3 Pos, object Mesh, bool Skinned)[] casters)
    {
        t.BeginScan();
        foreach (var c in casters)
            t.Observe(c.Key, SN.Matrix4x4.CreateTranslation(c.Pos), new SN.Vector4(c.Pos, 1f), c.Mesh, c.Skinned);
        t.EndScan();
    }

    [Fact]
    public void StaticCasters_StopReportingAfterTheFirstScan()
    {
        var t = new ShadowCasterTracker();
        object a = new(), mesh = new();
        Scan(t, (a, new SN.Vector3(0, 0, 0), mesh, false));
        Assert.True(t.AnyMovedNear(SN.Vector3.Zero, 2f));
        Scan(t, (a, new SN.Vector3(0, 0, 0), mesh, false));
        Assert.Equal(0, t.MovedCount);
        Assert.False(t.AnyMovedNear(SN.Vector3.Zero, 2f));
    }

    [Fact]
    public void MovedCaster_ReportsOldAndNewBounds()
    {
        var t = new ShadowCasterTracker();
        object a = new(), mesh = new();
        Scan(t, (a, new SN.Vector3(0, 0, 0), mesh, false));
        Scan(t, (a, new SN.Vector3(50, 0, 0), mesh, false));
        Assert.True(t.AnyMovedNear(new SN.Vector3(0, 0, 0), 0.5f));
        Assert.True(t.AnyMovedNear(new SN.Vector3(50, 0, 0), 0.5f));
        Assert.False(t.AnyMovedNear(new SN.Vector3(25, 0, 0), 0.5f));
    }

    [Fact]
    public void MeshSwapsSkinningAndRemoval_CountAsMoved()
    {
        var t = new ShadowCasterTracker();
        object a = new(), b = new(), meshA = new(), meshB = new();
        var pa = new SN.Vector3(0, 0, 0);
        var pb = new SN.Vector3(100, 0, 0);
        Scan(t, (a, pa, meshA, false), (b, pb, meshA, true));
        Scan(t, (a, pa, meshB, false), (b, pb, meshA, true));
        Assert.True(t.AnyMovedNear(pa, 0.5f));
        Assert.True(t.AnyMovedNear(pb, 0.5f));

        Scan(t, (b, pb, meshA, true));
        Assert.True(t.AnyMovedNear(pa, 0.5f));
        Assert.Equal(1, t.TrackedCount);
    }

    [Fact]
    public void TooManyReports_IsConservative()
    {
        var t = new ShadowCasterTracker();
        t.BeginScan();
        for (int i = 0; i <= ShadowCasterTracker.MaxReports; i++)
            t.Observe(new object(), SN.Matrix4x4.Identity, new SN.Vector4(1000f, 0, 0, 0.1f), null, false);
        t.EndScan();
        Assert.True(t.Overflow);
        Assert.True(t.AnyMovedNear(new SN.Vector3(-1000f, 0, 0), 0.1f));
    }
}

public sealed class ClusterGridTests
{
    static (SN.Matrix4x4 View, SN.Matrix4x4 Proj) Camera()
    {
        var view = SN.Matrix4x4.CreateLookAt(SN.Vector3.Zero, new SN.Vector3(0, 0, -1), SN.Vector3.UnitY);
        var proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 500f);
        return (view, proj);
    }

    [Fact]
    public void Slices_AreExponentialMonotonicAndInvertible()
    {
        var g = new ClusterGrid(16, 9, 24, 0.1f, 500f);
        Assert.Equal(16 * 9 * 24, g.Count);
        Assert.Equal(0, g.Slice(0.05f));
        Assert.Equal(23, g.Slice(10000f));
        int prev = 0;
        for (float d = 0.1f; d < 500f; d *= 1.1f)
        {
            int s = g.Slice(d);
            Assert.True(s >= prev);
            prev = s;
        }
        for (int s = 1; s < 24; s++)
            Assert.Equal(s, g.Slice(g.SliceNear(s) * 1.001f));
    }

    [Fact]
    public void FarPlane_IsCappedForPlanetScaleProjections()
    {
        var g = new ClusterGrid(16, 9, 24, 0.1f, 1e7f);
        Assert.Equal(ClusterGrid.MaxClusterDepth, g.Far);
    }

    [Fact]
    public void SphereRange_CoversThePixelsAndSlicesOfTheLight()
    {
        var (view, proj) = Camera();
        var g = new ClusterGrid(16, 9, 24, 0.1f, 500f);
        var center = new SN.Vector3(0f, 0f, -20f);

        Assert.True(g.SphereRange(center, 2f, view, proj, out int x0, out int y0, out int z0, out int x1, out int y1, out int z1));
        int cluster = g.ClusterOf(0.5f, 0.5f, 20f);
        int cz = g.Slice(20f);
        Assert.InRange(cz, z0, z1);
        Assert.InRange(7, x0, x1);
        Assert.InRange(8, x0, x1);
        Assert.InRange(4, y0, y1);
        Assert.Equal(g.Index(8, 4, cz), cluster);
        Assert.True(x0 > 0 && x1 < 15, "a small sphere should not cover the whole screen");

        Assert.False(g.SphereRange(new SN.Vector3(0, 0, 20f), 2f, view, proj, out _, out _, out _, out _, out _, out _));
        Assert.False(g.SphereRange(new SN.Vector3(200f, 0, -20f), 2f, view, proj, out _, out _, out _, out _, out _, out _));

        // Camera inside the light: every on-screen cluster in range.
        Assert.True(g.SphereRange(SN.Vector3.Zero, 5f, view, proj, out x0, out y0, out z0, out x1, out y1, out _));
        Assert.Equal((0, 0, 15, 8), (x0, y0, x1, y1));
        Assert.Equal(0, z0);
    }
}

public sealed class GtaoMathTests
{
    [Fact]
    public void SliceVisibility_UnoccludedIsOne_FullyOccludedIsZero()
    {
        const float HalfPi = MathF.PI * 0.5f;
        Assert.Equal(1f, GtaoMath.SliceVisibility(0f, -HalfPi, HalfPi), 5);
        Assert.Equal(0f, GtaoMath.SliceVisibility(0f, 0f, 0f), 5);
        Assert.Equal(0.5f, GtaoMath.SliceVisibility(0f, -HalfPi, 0f), 5);
        Assert.Equal(0.5f, GtaoMath.SliceVisibility(0f, -HalfPi, HalfPi, 0.5f), 5);
        // Horizons beyond the normal hemisphere are clamped.
        Assert.Equal(1f, GtaoMath.SliceVisibility(0f, -3f, 3f), 5);
    }

    [Fact]
    public void SliceVisibility_DecreasesAsTheHorizonRises()
    {
        float prev = 2f;
        for (float h = MathF.PI * 0.5f; h >= 0f; h -= 0.1f)
        {
            float v = GtaoMath.SliceVisibility(0.2f, -MathF.PI * 0.5f, h);
            Assert.True(v <= prev + 1e-6f);
            prev = v;
        }
    }

    [Theory]
    [InlineData(4, false, 1, 3)]
    [InlineData(16, false, 2, 4)]
    [InlineData(32, false, 4, 8)]
    [InlineData(32, true, 2, 4)]
    public void QualityFor_MapsSampleBudget(int samples, bool lowEnd, int slices, int steps)
    {
        Assert.Equal((slices, steps), GtaoMath.QualityFor(samples, lowEnd));
    }

    [Fact]
    public void ProjScale_IsHalfHeightTimesFocalLength()
    {
        var proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2f, 1f, 0.1f, 100f);
        Assert.Equal(540f, GtaoMath.ProjScale(proj, 1080), 2);
    }
}

public sealed class UpscaleAndResolutionTests
{
    [Fact]
    public void HiZ_MipCountAndSizesFollowTheGlChain()
    {
        Assert.Equal(11, SsrHiZPass.MipCount(1920, 1080, 32));
        Assert.Equal(SsrHiZPass.MaxHiZLevels, SsrHiZPass.MipCount(1920, 1080));
        Assert.Equal(1, SsrHiZPass.MipCount(1, 1));
        Assert.Equal(2, SsrHiZPass.MipCount(2, 1));
        Assert.Equal((240, 135), SsrHiZPass.MipSize(1920, 1080, 3));
        Assert.Equal((1, 1), SsrHiZPass.MipSize(5, 3, 2));
        Assert.Equal((480, 270), SsrHiZPass.MipSize(960, 540, 1));
    }

    [Fact]
    public void FsrEasuConstants_MatchReference()
    {
        var c = FsrConstants.Easu(960, 540, 960, 540, 1920, 1080);
        Assert.Equal(new SN.Vector4(0.5f, 0.5f, -0.25f, -0.25f), c.Con0);
        Assert.Equal(new SN.Vector4(1f / 960f, 1f / 540f, 1f / 960f, -1f / 540f), c.Con1);
        Assert.Equal(new SN.Vector4(-1f / 960f, 2f / 540f, 1f / 960f, 2f / 540f), c.Con2);
        Assert.Equal(new SN.Vector4(0f, 4f / 540f, 0f, 0f), c.Con3);

        var sub = FsrConstants.Easu(1280, 720, 1920, 1080, 1920, 1080);
        Assert.Equal(1280f / 1920f, sub.Con0.X, 6);
        Assert.Equal(1f / 1920f, sub.Con1.X, 6);
    }

    [Fact]
    public void RcasSharpness_MapsAmountToStops()
    {
        Assert.Equal(0f, FsrConstants.RcasSharpness(0f));
        Assert.Equal(0f, FsrConstants.RcasSharpness(float.NaN));
        Assert.Equal(1f, FsrConstants.RcasSharpness(1f), 6);
        Assert.Equal(0.5f, FsrConstants.RcasSharpness(0.5f), 6);
        Assert.Equal(0.25f, FsrConstants.RcasSharpness(1e-6f), 3);
        Assert.Equal(1f, FsrConstants.RcasSharpness(5f), 6);
    }

    [Fact]
    public void DynamicResolution_ScalesDownWhenOverBudget_ThenRecovers()
    {
        var d = new DynamicResolution();
        float s = d.Update(20f, 10f, 0.5f, 1f, enabled: true);
        Assert.Equal(0.70f, s, 3);

        // Cooldown holds the scale even when far under budget.
        for (int i = 0; i < 10; i++) Assert.Equal(0.70f, d.Update(2f, 10f, 0.5f, 1f, true), 3);
        Assert.Equal(0.75f, d.Update(2f, 10f, 0.5f, 1f, true), 3);

        // Large overshoots never go below the minimum.
        var e = new DynamicResolution();
        Assert.Equal(0.6f, e.Update(1000f, 10f, 0.6f, 1f, true), 3);

        // Inside the hysteresis band nothing changes.
        var f = new DynamicResolution();
        for (int i = 0; i < 50; i++) Assert.Equal(1f, f.Update(9.5f, 10f, 0.5f, 1f, true));
    }

    [Fact]
    public void DynamicResolution_SmallOvershootStepsDownOnce_AndDisableResets()
    {
        var d = new DynamicResolution();
        Assert.Equal(0.95f, d.Update(10.6f, 10f, 0.5f, 1f, true), 3);
        Assert.Equal(1f, d.Update(10.6f, 10f, 0.5f, 1f, enabled: false));
        Assert.Equal(1f, d.Update(0f, 10f, 0.5f, 1f, true));
        Assert.Equal(1f, d.Update(float.NaN, 10f, 0.5f, 1f, true));
        Assert.Equal(0.85f, DynamicResolution.Quantize(0.849f), 4);
    }

    [Theory]
    [InlineData(0, 8, 1)]
    [InlineData(1, 8, 1)]
    [InlineData(3, 8, 2)]
    [InlineData(4, 8, 4)]
    [InlineData(16, 8, 8)]
    [InlineData(8, 4, 4)]
    [InlineData(4, 2, 2)]
    [InlineData(8, 1, 1)]
    public void ForwardMsaa_ClampSamples(int requested, int max, int expected)
    {
        Assert.Equal(expected, ForwardMsaaTarget.ClampSamples(requested, max));
    }
}

public sealed class ModernShaderSourceTests
{
    [Theory]
    [InlineData(ShaderSources.Paths.TaaResolveMVFrag)]
    [InlineData(ShaderSources.Paths.GtaoFrag)]
    [InlineData(ShaderSources.Paths.GtaoTemporalFrag)]
    [InlineData(ShaderSources.Paths.HiZFrag)]
    [InlineData(ShaderSources.Paths.SSRHiZFrag)]
    [InlineData(ShaderSources.Paths.SSRResolveFrag)]
    [InlineData(ShaderSources.Paths.FsrEasuFrag)]
    [InlineData(ShaderSources.Paths.FsrRcasFrag)]
    [InlineData(ShaderSources.Paths.DecalGBufferFrag)]
    [InlineData(ShaderSources.Paths.ForwardVelocityFrag)]
    [InlineData(ShaderSources.Paths.OverlayVelocityFrag)]
    [InlineData(ShaderSources.Paths.ReactiveVelocityFrag)]
    [InlineData(ShaderSources.Paths.PlanetCloudsVelocityFrag)]
    public void NewShaders_AreEmbeddedAndPreprocess(string path)
    {
        Assert.Contains(path, ShaderPreprocessor.GetEmbeddedShaderPaths());
        Assert.Contains("void main", ShaderPreprocessor.PreprocessBuiltin(path, ShaderCompileOptions.Desktop).Source);
        Assert.Contains("void main", ShaderPreprocessor.PreprocessBuiltin(path, ShaderCompileOptions.OpenGLES).Source);
    }

    [Fact]
    public void ForwardStandard_HasClusteredPath()
    {
        var src = ShaderPreprocessor.PreprocessBuiltin("Core/Standard.frag.glsl", ShaderCompileOptions.OpenGLES).Source;
        Assert.Contains("uFwdLightMode == 2", src);
        Assert.Contains("ClusterLookup(", src);
    }

    [Fact]
    public void FsrEasu_AvoidsTextureGatherForEs30()
    {
        var src = ShaderPreprocessor.PreprocessBuiltin(ShaderSources.Paths.FsrEasuFrag, ShaderCompileOptions.OpenGLES).Source;
        Assert.DoesNotContain("textureGather(", src);
        Assert.Contains("texelFetch(", src);
    }
}

[Collection("EngineStaticState")]
public sealed class ModernRenderingSettingsTests : IDisposable
{
    readonly string _tempDir;
    readonly Project _project;

    public ModernRenderingSettingsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "QualitySettings_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _project = new Project { Id = Guid.NewGuid(), Name = "QualitySettingsTest", RootPath = _tempDir };
        ProjectService.SetRuntime(_project);
        ProjectQualitySettings.SetPreviewPlatform(QualityPlatform.Desktop);
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
    }

    public void Dispose()
    {
        ProjectQualitySettings.SetPreviewPlatform(QualityPlatform.Desktop);
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
        ProjectRenderingSettings.Load(null);
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    string RenderingJson => Path.Combine(_tempDir, "ProjectSettings", "rendering.json");

    [Fact]
    public void Defaults_KeepLegacyBehaviour()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        Assert.Equal(TaaMode.Legacy, s.TemporalAA);
        Assert.False(s.TaaForwardPath);
        Assert.False(s.TaaOnPlanets);
        Assert.False(s.MotionVectorOverlays);
        Assert.Equal(AmbientOcclusionMethod.Ssao, s.AoMethod);
        Assert.Equal(SsrMode.Legacy, s.SsrMode);
        Assert.Equal(UpscaleFilter.Bilinear, s.Upscaler);
        Assert.Equal(0.8f, s.FsrSharpness);
        Assert.False(s.DynamicResolution);
        Assert.Equal(0.6f, s.DynamicResolutionMinScale);
        Assert.Equal(1f, s.DynamicResolutionMaxScale);
        Assert.Equal(0f, s.DynamicResolutionTargetMs);
        Assert.False(s.ClusteredLighting);
        Assert.Equal(512, s.MaxVisibleLights);
        Assert.Equal(32, s.MaxLightsPerCluster);
        Assert.False(s.DynamicShadowResolution);
        Assert.False(s.CacheStaticShadows);
        Assert.False(s.GBufferDecals);
    }

    [Fact]
    public void LegacyJson_WithoutNewQualityKeys_LoadsLegacyValues()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RenderingJson)!);
        File.WriteAllText(RenderingJson, """
            { "useDeferredRendering": true, "quality": { "level": "High", "taa": true } }
            """);
        ProjectRenderingSettings.Load(_project);
        var a = ProjectQualitySettings.Authored;
        Assert.Equal(TaaMode.Legacy, a.TemporalAA);
        Assert.Equal(AmbientOcclusionMethod.Ssao, a.AoMethod);
        Assert.Equal(SsrMode.Legacy, a.SsrMode);
        Assert.Equal(UpscaleFilter.Bilinear, a.Upscaler);
        Assert.False(a.ClusteredLighting || a.GBufferDecals || a.DynamicResolution);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsEveryModernQualityKey()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        s.TemporalAA = TaaMode.MotionVectors;
        s.TaaForwardPath = true;
        s.TaaOnPlanets = true;
        s.MotionVectorOverlays = true;
        s.AoMethod = AmbientOcclusionMethod.Gtao;
        s.SsrMode = SsrMode.HiZ;
        s.Upscaler = UpscaleFilter.Fsr1;
        s.FsrSharpness = 0.35f;
        s.DynamicResolution = true;
        s.DynamicResolutionMinScale = 0.55f;
        s.DynamicResolutionMaxScale = 0.9f;
        s.DynamicResolutionTargetMs = 12.5f;
        s.ClusteredLighting = true;
        s.MaxVisibleLights = 300;
        s.MaxLightsPerCluster = 20;
        s.DynamicShadowResolution = true;
        s.CacheStaticShadows = true;
        s.GBufferDecals = true;
        s.AllowMotionBlur = false;
        s.AllowSunShafts = false;
        s.DefaultPostEffects = true;

        Assert.True(ProjectRenderingSettings.SaveQuality(_project, s));
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Low));
        ProjectRenderingSettings.Load(_project);

        var a = ProjectQualitySettings.Authored;
        Assert.Equal(TaaMode.MotionVectors, a.TemporalAA);
        Assert.True(a.TaaForwardPath && a.TaaOnPlanets && a.MotionVectorOverlays);
        Assert.False(a.AllowMotionBlur || a.AllowSunShafts);
        Assert.True(a.DefaultPostEffects);
        Assert.Equal(AmbientOcclusionMethod.Gtao, a.AoMethod);
        Assert.Equal(SsrMode.HiZ, a.SsrMode);
        Assert.Equal(UpscaleFilter.Fsr1, a.Upscaler);
        Assert.Equal(0.35f, a.FsrSharpness, 3);
        Assert.True(a.DynamicResolution);
        Assert.Equal(0.55f, a.DynamicResolutionMinScale, 3);
        Assert.Equal(0.9f, a.DynamicResolutionMaxScale, 3);
        Assert.Equal(12.5f, a.DynamicResolutionTargetMs, 3);
        Assert.True(a.ClusteredLighting);
        Assert.Equal(300, a.MaxVisibleLights);
        Assert.Equal(20, a.MaxLightsPerCluster);
        Assert.True(a.DynamicShadowResolution && a.CacheStaticShadows && a.GBufferDecals);

        using var doc = JsonDocument.Parse(File.ReadAllText(RenderingJson));
        var q = doc.RootElement.GetProperty("quality");
        Assert.Equal("MotionVectors", q.GetProperty("taaMode").GetString());
        Assert.Equal("Gtao", q.GetProperty("aoMethod").GetString());
        Assert.Equal("HiZ", q.GetProperty("ssrMode").GetString());
        Assert.Equal("Fsr1", q.GetProperty("upscaler").GetString());
        Assert.True(q.GetProperty("gbufferDecals").GetBoolean());
    }

    [Fact]
    public void Normalize_ClampsHandEditedModernQualityValues()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RenderingJson)!);
        File.WriteAllText(RenderingJson, """
            { "quality": { "taaMode": "Bogus", "fsrSharpness": 7, "dynResMinScale": 0.01, "dynResMaxScale": 3,
                           "dynResTargetMs": -4, "maxVisibleLights": 100000, "maxLightsPerCluster": 0 } }
            """);
        ProjectRenderingSettings.Load(_project);
        var a = ProjectQualitySettings.Authored;
        Assert.Equal(TaaMode.Legacy, a.TemporalAA);
        Assert.Equal(1f, a.FsrSharpness);
        Assert.Equal(ProjectQualitySettings.MinDynamicScale, a.DynamicResolutionMinScale);
        Assert.Equal(1f, a.DynamicResolutionMaxScale);
        Assert.Equal(0f, a.DynamicResolutionTargetMs);
        Assert.Equal(ProjectQualitySettings.MaxVisibleLightsCap, a.MaxVisibleLights);
        Assert.Equal(1, a.MaxLightsPerCluster);
    }

    [Fact]
    public void NewProjects_GetModernDefaults_WithLighterPlatformTiers()
    {
        Assert.True(ProjectRenderingSettings.WriteNewProjectDefaults(_project));
        ProjectRenderingSettings.Load(_project);
        var a = ProjectQualitySettings.Authored;
        Assert.Equal(TaaMode.MotionVectors, a.TemporalAA);
        Assert.Equal(AmbientOcclusionMethod.Gtao, a.AoMethod);
        Assert.Equal(SsrMode.HiZ, a.SsrMode);
        Assert.Equal(UpscaleFilter.Fsr1, a.Upscaler);
        Assert.True(a.ClusteredLighting && a.GBufferDecals && a.TaaForwardPath);

        var android = a.ResolveFor(QualityPlatform.Android);
        var xbox = a.ResolveFor(QualityPlatform.Xbox);
        Assert.True(android.MaxVisibleLights < a.MaxVisibleLights);
        Assert.True(xbox.MaxVisibleLights < a.MaxVisibleLights);
        Assert.True(xbox.TaaForwardPath && xbox.TaaOnPlanets && xbox.MotionVectorOverlays);
        Assert.Equal(UpscaleFilter.Fsr1, xbox.Upscaler);
        Assert.True(xbox.DynamicResolution);
    }

    [Fact]
    public void Decal_NewChannels_DefaultToAlbedoOnly()
    {
        var d = new Decal();
        Assert.Equal(0f, d.RoughnessBlend);
        Assert.Equal(0f, d.BumpStrength);
        Assert.False(d.ModifiesNormalOrRoughness);
        d.BumpStrength = 1f;
        Assert.True(d.ModifiesNormalOrRoughness);
    }
}
