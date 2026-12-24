using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Planet;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Game_Engine.Core.Rendering.Temporal;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

/// <summary>Per-frame allocation helpers, planet culling, leaf budget and resolution control.</summary>
public sealed class PlayPerformanceTests
{
    [Fact]
    public void Each_VisitsEverything_ToleratesRemoval_AndDoesNotAllocate()
    {
        var items = new ObservableCollection<int> { 1, 2, 3, 4 };
        int sum = 0;
        foreach (int i in items.Each()) sum += i;
        Assert.Equal(10, sum);

        foreach (int i in items.Each())
            if (i == 2) items.Remove(4);
        Assert.Equal(3, items.Count);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int n = 0; n < 1000; n++)
            foreach (int i in items.Each()) sum += i;
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1000);
    }

    [Fact]
    public void UploadStaging_ReusesOneClearedArray_AndDropsHugeOnes()
    {
        var a = UploadStaging.Floats(5000);
        Array.Fill(a, 7f);
        var b = UploadStaging.Floats(4000);
        Assert.Same(a, b);
        Assert.All(b.Take(4000), v => Assert.Equal(0f, v));

        var huge = UploadStaging.Floats(UploadStaging.MaxKeptFloats + 1);
        Assert.NotSame(huge, UploadStaging.Floats(4000));
    }

    [Fact]
    public void UniformNames_AreBuiltOnce()
    {
        Assert.Equal("uTestDirs[2]", UniformNames.At("uTestDirs", 2));
        Assert.Equal("uTestDirs[40]", UniformNames.At("uTestDirs", 40));
        Assert.Same(UniformNames.At("uTestDirs", 2), UniformNames.At("uTestDirs", 2));
    }

    [Fact]
    public void BehindHorizon_HidesTheFarSideOnly()
    {
        const float r = 1000f, occluder = r * PlanetVisibility.OccluderScale;
        var ground = new SN.Vector3(0f, r + 2f, 0f);
        Assert.False(PlanetVisibility.BehindHorizon(ground, new SN.Vector3(50f, r, 0f), 40f, occluder));
        Assert.True(PlanetVisibility.BehindHorizon(ground, new SN.Vector3(0f, -r, 0f), 40f, occluder));

        var orbit = new SN.Vector3(0f, r * 4f, 0f);
        Assert.False(PlanetVisibility.BehindHorizon(orbit, new SN.Vector3(0f, r, 0f), 40f, occluder));
        Assert.False(PlanetVisibility.BehindHorizon(orbit, new SN.Vector3(r, 0f, 0f), 40f, occluder));
        Assert.True(PlanetVisibility.BehindHorizon(orbit, new SN.Vector3(0f, -r, 0f), 40f, occluder));

        // A camera down a cave sees everything.
        Assert.False(PlanetVisibility.BehindHorizon(new SN.Vector3(0f, 10f, 0f), new SN.Vector3(0f, -r, 0f), 40f, occluder));
    }

    /// <summary>Never culls a sphere some point of which can be seen past the occluder (checked by ray against sphere).</summary>
    [Fact]
    public void BehindHorizon_NeverHidesSomethingVisible()
    {
        var rng = new Random(5);
        const float occluder = 900f;
        SN.Vector3 Dir()
        {
            SN.Vector3 v;
            do v = new SN.Vector3(rng.NextSingle() - 0.5f, rng.NextSingle() - 0.5f, rng.NextSingle() - 0.5f);
            while (v.LengthSquared() < 1e-3f);
            return SN.Vector3.Normalize(v);
        }
        int hidden = 0;
        for (int i = 0; i < 3000; i++)
        {
            var cam = Dir() * (1000f + rng.NextSingle() * 3000f);
            var center = Dir() * (950f + rng.NextSingle() * 200f);
            float radius = 5f + rng.NextSingle() * 150f;
            if (!PlanetVisibility.BehindHorizon(cam, center, radius, occluder)) continue;
            hidden++;
            for (int s = 0; s < 40; s++)
            {
                var p = center + Dir() * radius;
                var d = p - cam;
                float t = Math.Clamp(-SN.Vector3.Dot(cam, d) / d.LengthSquared(), 0f, 1f);
                Assert.True((cam + d * t).Length() < occluder + 0.5f);
            }
        }
        Assert.True(hidden > 100);
    }

    [Fact]
    public void SortNearestFirst_Sorts()
    {
        var list = new List<(float Distance, int Index)> { (3f, 0), (1f, 1), (2f, 2), (1f, 3) };
        PlanetVisibility.SortNearestFirst(list);
        Assert.Equal(new[] { 1, 3, 2, 0 }, list.Select(e => e.Index));
    }

    [Fact]
    public void CloudNoise_TexelsMatchTheLattice()
    {
        var texels = CloudNoiseTexture.BuildTexels();
        const int n = CloudNoiseTexture.Size;
        Assert.Equal(n * n * n, texels.Length);
        int At(int x, int y, int z) => texels[(z & (n - 1)) * n * n + (y & (n - 1)) * n + (x & (n - 1))];
        foreach (var (x, y, z) in new[] { (0, 0, 0), (3, 5, 7), (-1, -2, 4), (-32, 31, -9) })
            Assert.Equal(CloudNoiseTexture.Lattice(x, y, z) * 255f, At(x, y, z), 0.51f);
        Assert.InRange(texels.Average(b => (double)b), 115, 140);
    }

    [Theory]
    [InlineData(16, QualityLevel.Low, 4)]
    [InlineData(16, QualityLevel.Medium, 6)]
    [InlineData(16, QualityLevel.High, 8)]
    [InlineData(16, QualityLevel.Ultra, 12)]
    [InlineData(5, QualityLevel.Ultra, 5)]
    [InlineData(0, QualityLevel.Low, 3)]
    public void AtmosphereSteps_AreLimitedByTier(int authored, QualityLevel level, int expected)
        => Assert.Equal(expected, SceneRenderer.AtmosphereSteps(authored, level));

    [Fact]
    public void Quadtree_ReservesLeavesWhenPrefetchStarts_AndDoesNotChurn()
    {
        var config = new PlanetConfig();
        float r = config.EffectiveWorldRadius;
        var tree = new FaceQuadtree(0);
        var cam = tree.Root.CentreDirection * r * 1.001f;

        int budget = 30;
        tree.Update(cam, config, 0f, ref budget);
        Assert.True(tree.Root.HasPrefetchChildren);
        for (int i = 0; i < 20; i++)
        {
            tree.Update(cam, config, 0f, ref budget);
            Assert.True(budget >= 0);
            Assert.Equal(30, budget + tree.CountCommittedLeaves() - 1);
        }

        // Nothing changes any more for a camera that stands still.
        int leaves = tree.CountCommittedLeaves();
        var children = tree.Root.Children;
        tree.Update(cam, config, 0f, ref budget);
        Assert.Equal(leaves, tree.CountCommittedLeaves());
        Assert.Same(children, tree.Root.Children);
    }

    [Fact]
    public void Quadtree_WithoutBudget_ReportsTheBlockedSplit()
    {
        var config = new PlanetConfig();
        var tree = new FaceQuadtree(0);
        var cam = tree.Root.CentreDirection * config.EffectiveWorldRadius * 1.001f;
        int budget = 0;
        tree.Update(cam, config, 0f, ref budget);
        Assert.False(tree.Root.HasPrefetchChildren);
        Assert.True(float.IsFinite(tree.BlockedSplitRatio));

        budget = 3;
        tree.Update(cam, config, 0f, ref budget);
        Assert.True(tree.Root.HasPrefetchChildren);
        Assert.Equal(0, budget);
    }

    [Fact]
    public void DynamicResolution_IgnoresOneSlowFrame()
    {
        var d = new DynamicResolution();
        for (int i = 0; i < 60; i++) d.Update(9f, 10f, 0.5f, 1f, true);
        Assert.Equal(1f, d.Update(200f, 10f, 0.5f, 1f, true));
        Assert.Equal(1f, d.Update(9f, 10f, 0.5f, 1f, true));
    }

    /// <summary>A load that fits at 0.80 but not at 0.85 must not resize the targets over and over.</summary>
    [Fact]
    public void DynamicResolution_StopsRetryingAScaleThatDoesNotFit()
    {
        var d = new DynamicResolution();
        int changes = 0;
        float last = 1f;
        for (int i = 0; i < 4000; i++)
        {
            float cost = d.Scale > 0.81f ? 12f : 7f;
            float s = d.Update(cost, 10f, 0.5f, 1f, true);
            if (s != last) changes++;
            last = s;
        }
        Assert.InRange(changes, 1, 16);
    }
}

/// <summary>Camera inputs of the final post pass.</summary>
public sealed class CameraPostEffectsTests
{
    static readonly SN.Matrix4x4 Proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.1f, 1000f);

    static SN.Matrix4x4 View(SN.Vector3 pos, SN.Vector3 forward) => SN.Matrix4x4.CreateLookAt(pos, pos + forward, SN.Vector3.UnitY);

    [Fact]
    public void MotionHistory_ReprojectsAWorldPoint_FarFromTheOrigin()
    {
        var history = new CameraMotionHistory();
        var p0 = new SN.Vector3(4096f, 128f, 2048f);
        var p1 = p0 + new SN.Vector3(0.5f, 0f, 0.25f);
        var v0 = View(p0, -SN.Vector3.UnitZ);
        var v1 = View(p1, SN.Vector3.Normalize(new SN.Vector3(0.05f, 0f, -1f)));
        Assert.False(history.Advance(in v0, in Proj, p0, out _));
        Assert.True(history.Advance(in v1, in Proj, p1, out var toPrevious));

        var rel = new SN.Vector3(1f, 0.5f, -10f);
        SN.Vector2 Ndc(SN.Vector3 fromCamera, SN.Matrix4x4 view)
        {
            view.M41 = view.M42 = view.M43 = 0f;
            var c = SN.Vector4.Transform(new SN.Vector4(fromCamera, 1f), view * Proj);
            return new SN.Vector2(c.X, c.Y) / c.W;
        }
        var rotation = v1;
        rotation.M41 = rotation.M42 = rotation.M43 = 0f;
        var now = SN.Vector4.Transform(new SN.Vector4(rel, 1f), rotation * Proj);
        var was = SN.Vector4.Transform(now, toPrevious);
        var expected = Ndc(rel + p1 - p0, v0);
        Assert.Equal(expected.X, was.X / was.W, 3);
        Assert.Equal(expected.Y, was.Y / was.W, 3);
    }

    [Fact]
    public void MotionHistory_SkipsCutsAndReset()
    {
        var history = new CameraMotionHistory();
        var v = View(SN.Vector3.Zero, -SN.Vector3.UnitZ);
        history.Advance(in v, in Proj, SN.Vector3.Zero, out _);
        var far = new SN.Vector3(100f, 0f, 0f);
        var vFar = View(far, -SN.Vector3.UnitZ);
        Assert.False(history.Advance(in vFar, in Proj, far, out _));
        var turned = View(far, SN.Vector3.UnitZ);
        Assert.False(history.Advance(in turned, in Proj, far, out _));
        Assert.True(history.Advance(in turned, in Proj, far, out _));
        history.Reset();
        Assert.False(history.Advance(in turned, in Proj, far, out _));
    }

    [Fact]
    public void Sun_ProjectsAhead_NotBehind()
    {
        var v = View(new SN.Vector3(5f, 6f, 7f), -SN.Vector3.UnitZ);
        Assert.True(CameraPostEffects.TryProjectDirection(-SN.Vector3.UnitZ, in v, in Proj, out var uv));
        Assert.Equal(0.5f, uv.X, 4);
        Assert.Equal(0.5f, uv.Y, 4);
        Assert.False(CameraPostEffects.TryProjectDirection(SN.Vector3.UnitZ, in v, in Proj, out _));
        Assert.False(CameraPostEffects.TryProjectDirection(SN.Vector3.UnitX, in v, in Proj, out _));
    }
}

/// <summary>Which post effects a play view asks for and which the tier lets through.</summary>
[Collection("EngineStaticState")]
public sealed class PostEffectRequestTests : IDisposable
{
    public PostEffectRequestTests() => PostProcessVolume.ClearAll();
    public void Dispose() => PostProcessVolume.ClearAll();

    static PostProcessVolume Volume(bool engineDefault = false)
    {
        var volume = new GameObject("volume").AddBehavior<PostProcessVolume>();
        volume.IsGlobal = true;
        volume.IsEngineDefault = engineDefault;
        volume.OnEnable();
        return volume;
    }

    [Fact]
    public void NewEffects_AreOffByDefault()
    {
        const PostEffect added = PostEffect.MotionBlur | PostEffect.SunShafts | PostEffect.Sharpen
            | PostEffect.ChromaticAberration | PostEffect.FilmGrain;
        Assert.Equal(PostEffect.None, PostEffectsStatus.EffectsOf(PostProcessSettings.FromVolume(new PostProcessVolume())) & added);
        Assert.False(new ProjectQualitySettings().DefaultPostEffects);
    }

    [Fact]
    public void ResolvePost_WithoutAVolume_RunsNothingUnlessDefaultsAreOn()
    {
        var q = ProjectQualitySettings.CreatePreset(QualityLevel.Ultra);
        Assert.Null(q.ResolvePost(SN.Vector3.Zero));
        Assert.Equal(PostEffect.None, PostEffectsStatus.Running);
        Assert.Contains("no Post Process Volume", PostEffectsStatus.Describe());

        q.DefaultPostEffects = true;
        var post = q.ResolvePost(SN.Vector3.Zero);
        Assert.True(post!.BloomEnabled && post.SSAOEnabled && post.TAAEnabled);
    }

    [Fact]
    public void ResolvePost_DefaultsAddToTheEngineVolume_NotToAnAuthoredOne()
    {
        var q = ProjectQualitySettings.CreatePreset(QualityLevel.Ultra);
        q.DefaultPostEffects = true;
        var volume = Volume(engineDefault: true);
        volume.SSAOEnabled = volume.TAAEnabled = false;
        Assert.True(q.ResolvePost(SN.Vector3.Zero)!.TAAEnabled);

        volume.IsEngineDefault = false;
        var post = q.ResolvePost(SN.Vector3.Zero)!;
        Assert.False(post.TAAEnabled || post.SSAOEnabled);
    }

    [Fact]
    public void TierLimits_BlockTheNewEffects_AndTheStatusSaysSo()
    {
        var volume = Volume();
        volume.MotionBlurEnabled = volume.SunShaftsEnabled = volume.SharpenEnabled = true;
        var q = ProjectQualitySettings.CreatePreset(QualityLevel.Ultra);
        q.AllowMotionBlur = q.AllowSunShafts = false;
        var post = q.ResolvePost(SN.Vector3.Zero)!;
        Assert.False(post.MotionBlurEnabled || post.SunShaftsEnabled);
        Assert.True(post.SharpenEnabled);
        Assert.Equal(PostEffect.MotionBlur | PostEffect.SunShafts, PostEffectsStatus.Blocked);
        Assert.Contains("turned off by the quality settings", PostEffectsStatus.Describe());

        q.AllowPostProcessing = false;
        Assert.False(q.ResolvePost(SN.Vector3.Zero)!.SharpenEnabled);
    }

    [Fact]
    public void BlendWith_FadesAnEffectOnlyOneSideHas()
    {
        var s = PostProcessSettings.FromVolume(new PostProcessVolume());
        var v = new PostProcessVolume { FilmGrainEnabled = true, FilmGrainIntensity = 0.4f };
        s.BlendWith(v, 0.5f);
        Assert.True(s.FilmGrainEnabled);
        Assert.Equal(0.2f, s.FilmGrainIntensity, 4);
        Assert.False(s.SharpenEnabled);
    }

    [Fact]
    public void EditorCover_SplitsAndKeepsTheFarSide_WhilePlayStillUsesDistance()
    {
        Assert.Equal(6, PlanetConfig.LeafCountAtUniformDepth(0));
        Assert.Equal(96, PlanetConfig.LeafCountAtUniformDepth(2));

        var far = new SN.Vector3(0f, 0f, 1_000_000f);
        var root = new QuadNode(0, 0, 0f, 0f, 1f, 1f);
        Assert.False(root.ShouldSplit(far, 1000f, 1f, 4));
        Assert.True(root.ShouldSplit(far, 1000f, 1f, 4, minDepth: 2));
        Assert.False(root.ShouldMerge(far, 1000f, 1f, minDepth: 2));

        var config = new PlanetConfig
        {
            Radius = 1000f,
            MaxLodDepth = 4,
            EditorCoverWholePlanet = true,
            EditorMinLodDepth = 2,
            LodDistanceMultiplier = 1f,
            SplitDistanceScale = 1f,
        };
        var tree = new FaceQuadtree(0);
        int budget = 64;
        tree.Update(far, config, 0f, ref budget);
        Assert.True(tree.Root.HasPrefetchChildren);

        config.EditorCoverWholePlanet = false;
        var playTree = new FaceQuadtree(0);
        int playBudget = 64;
        playTree.Update(far, config, 0f, ref playBudget);
        Assert.False(playTree.Root.HasPrefetchChildren);
    }

    [Fact]
    public void PlayerSpawner_KeepsAnAuthoredCameraVolume()
    {
        var ensure = typeof(PlanetPlayerSpawner).GetMethod("EnsurePostProcessVolume", BindingFlags.NonPublic | BindingFlags.Static)!;

        var authored = new GameObject("player");
        authored.AddBehavior<Camera>();
        var own = authored.AddBehavior<PostProcessVolume>();
        own.SSREnabled = true;
        own.Priority = 3;
        ensure.Invoke(null, new object[] { authored });
        Assert.True(own.SSREnabled);
        Assert.Equal(3, own.Priority);
        Assert.False(own.IsEngineDefault);

        var bare = new GameObject("player");
        bare.AddBehavior<Camera>();
        ensure.Invoke(null, new object[] { bare });
        Assert.True(bare.Behaviors.OfType<PostProcessVolume>().Single().IsEngineDefault);
    }
}
