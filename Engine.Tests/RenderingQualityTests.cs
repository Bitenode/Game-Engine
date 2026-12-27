using System;
using System.IO;
using System.Text.Json;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class RenderingQualityTests : IDisposable
{
    readonly string _tempDir;
    readonly Project _project;

    public RenderingQualityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "RenderingQuality_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _project = new Project
        {
            Id = Guid.NewGuid(),
            Name = "RenderingQualityTest",
            RootPath = _tempDir
        };
        ProjectService.SetRuntime(_project);
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
        GpuMemoryStats.Reset();
    }

    public void Dispose()
    {
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
        ProjectRenderingSettings.Load(null);
        GpuMemoryStats.Reset();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ── Persistence ──

    [Fact]
    public void SaveQuality_ThenLoad_RoundTripsEveryField()
    {
        var s = new ProjectQualitySettings
        {
            Level = QualityLevel.Custom,
            ShadowsEnabled = false,
            ShadowResolutionCap = 2048,
            MaxCascades = 3,
            RenderScale = 1.5f,
            VSync = false,
            TargetFrameRate = 144
        };

        Assert.True(ProjectRenderingSettings.SaveQuality(_project, s));
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Ultra));

        ProjectRenderingSettings.Load(_project);
        var loaded = ProjectQualitySettings.Current;

        Assert.Equal(QualityLevel.Custom, loaded.Level);
        Assert.False(loaded.ShadowsEnabled);
        Assert.Equal(2048, loaded.ShadowResolutionCap);
        Assert.Equal(3, loaded.MaxCascades);
        Assert.Equal(1.5f, loaded.RenderScale, 3);
        Assert.False(loaded.VSync);
        Assert.Equal(144, loaded.TargetFrameRate);
    }

    [Fact]
    public void SaveQuality_PreservesDeferredFlag_AndSaveDeferredPreservesQuality()
    {
        ProjectRenderingSettings.Save(_project, useDeferred: false);
        ProjectRenderingSettings.SaveQuality(_project, ProjectQualitySettings.CreatePreset(QualityLevel.High));

        ProjectRenderingSettings.Load(_project);
        Assert.False(ProjectRenderingSettings.UseDeferredRendering);
        Assert.Equal(QualityLevel.High, ProjectQualitySettings.Current.Level);

        ProjectRenderingSettings.Save(_project, useDeferred: true);
        ProjectRenderingSettings.Load(_project);
        Assert.True(ProjectRenderingSettings.UseDeferredRendering);
        Assert.Equal(QualityLevel.High, ProjectQualitySettings.Current.Level);
        Assert.Equal(2048, ProjectQualitySettings.Current.ShadowResolutionCap);
    }

    [Fact]
    public void Load_MissingFileOrBlock_FallsBackToMedium()
    {
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Low));
        ProjectRenderingSettings.Load(_project);
        Assert.True(ProjectQualitySettings.Current.MatchesPreset(QualityLevel.Medium));

        var path = ProjectRenderingSettings.PathFor(_project)!;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ \"useDeferredRendering\": false }");
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Ultra));
        ProjectRenderingSettings.Load(_project);
        Assert.False(ProjectRenderingSettings.UseDeferredRendering);
        Assert.Equal(QualityLevel.Medium, ProjectQualitySettings.Current.Level);
    }

    [Fact]
    public void Load_OutOfRangeValues_AreClamped()
    {
        var path = ProjectRenderingSettings.PathFor(_project)!;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            "{ \"quality\": { \"level\": \"Custom\", \"shadowResolutionCap\": 99999, \"maxCascades\": 9, " +
            "\"renderScale\": 7.5, \"targetFrameRate\": -20 } }");

        ProjectRenderingSettings.Load(_project);
        var q = ProjectQualitySettings.Current;
        Assert.Equal(ProjectQualitySettings.MaxShadowResolution, q.ShadowResolutionCap);
        Assert.Equal(4, q.MaxCascades);
        Assert.Equal(ProjectQualitySettings.MaxRenderScale, q.RenderScale);
        Assert.Equal(0, q.TargetFrameRate);
    }

    [Fact]
    public void SaveQuality_WritesQualityBlockKeys()
    {
        ProjectRenderingSettings.SaveQuality(_project, ProjectQualitySettings.CreatePreset(QualityLevel.Low));
        using var doc = JsonDocument.Parse(File.ReadAllText(ProjectRenderingSettings.PathFor(_project)!));
        var q = doc.RootElement.GetProperty("quality");
        Assert.Equal("Low", q.GetProperty("level").GetString());
        Assert.Equal(512, q.GetProperty("shadowResolutionCap").GetInt32());
        Assert.Equal(2, q.GetProperty("maxCascades").GetInt32());
        Assert.True(doc.RootElement.TryGetProperty("useDeferredRendering", out _));
    }

    // ── Presets ──

    [Theory]
    [InlineData(QualityLevel.Low, 512, 2, 0.75f)]
    [InlineData(QualityLevel.Medium, 1024, 4, 1f)]
    [InlineData(QualityLevel.High, 2048, 4, 1f)]
    [InlineData(QualityLevel.Ultra, 4096, 4, 1f)]
    public void CreatePreset_HasExpectedValues(QualityLevel level, int cap, int cascades, float scale)
    {
        var p = ProjectQualitySettings.CreatePreset(level);
        Assert.Equal(level, p.Level);
        Assert.True(p.ShadowsEnabled);
        Assert.Equal(cap, p.ShadowResolutionCap);
        Assert.Equal(cascades, p.MaxCascades);
        Assert.Equal(scale, p.RenderScale, 3);
        Assert.True(p.VSync);
        Assert.Equal(0, p.TargetFrameRate);
        Assert.True(p.MatchesPreset(level));
    }

    [Fact]
    public void EditingAField_RefreshLevel_BecomesCustom_AndBackToPreset()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        s.MaxCascades = 2;
        s.RefreshLevelFromValues();
        Assert.Equal(QualityLevel.Custom, s.Level);

        s.MaxCascades = 4;
        s.RefreshLevelFromValues();
        Assert.Equal(QualityLevel.High, s.Level);

        s.ApplyPreset(QualityLevel.Low);
        Assert.Equal(512, s.ShadowResolutionCap);
        s.ApplyPreset(QualityLevel.Custom);
        Assert.Equal(QualityLevel.Custom, s.Level);
        Assert.Equal(512, s.ShadowResolutionCap);
        Assert.False(s.MatchesPreset(QualityLevel.Custom));
    }

    [Fact]
    public void SetCurrent_ClonesAndRaisesChanged()
    {
        int raised = 0;
        void OnChanged() => raised++;
        ProjectQualitySettings.Changed += OnChanged;
        try
        {
            var s = ProjectQualitySettings.CreatePreset(QualityLevel.Ultra);
            ProjectQualitySettings.SetCurrent(s);
            s.ShadowResolutionCap = 256;
            Assert.Equal(4096, ProjectQualitySettings.Current.ShadowResolutionCap);
            Assert.Equal(1, raised);
        }
        finally
        {
            ProjectQualitySettings.Changed -= OnChanged;
        }
    }

    // ── Clamp helpers ──

    [Theory]
    [InlineData(2048, 1024, 1024)]
    [InlineData(512, 1024, 512)]
    [InlineData(64, 1024, 256)]
    [InlineData(0, 2048, 2048)]
    [InlineData(-1, 512, 512)]
    [InlineData(8192, 99999, 4096)]
    [InlineData(1024, 10, 256)]
    public void ClampShadowResolution_RespectsCapAndBounds(int requested, int cap, int expected)
    {
        Assert.Equal(expected, ProjectQualitySettings.ClampShadowResolution(requested, cap));
    }

    [Fact]
    public void EffectiveShadowSettings_UseProjectCaps()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.Low);
        Assert.Equal(512, s.EffectiveShadowResolution(2048));
        Assert.Equal(2, s.EffectiveCascadeCount(4));
        Assert.Equal(1, s.EffectiveCascadeCount(0));
        Assert.Equal(1, s.EffectiveCascadeCount(1));

        s.ApplyPreset(QualityLevel.Ultra);
        Assert.Equal(2048, s.EffectiveShadowResolution(2048));
        Assert.Equal(4, s.EffectiveCascadeCount(7));
    }

    [Fact]
    public void ClampSplitLambda_ClampsAndRejectsNaN()
    {
        Assert.Equal(0f, ProjectQualitySettings.ClampSplitLambda(-1f));
        Assert.Equal(1f, ProjectQualitySettings.ClampSplitLambda(3f));
        Assert.Equal(0.4f, ProjectQualitySettings.ClampSplitLambda(0.4f));
        Assert.Equal(0.75f, ProjectQualitySettings.ClampSplitLambda(float.NaN));
    }

    [Fact]
    public void ShouldRenderShadows_HonorsProjectSwitchAndLightCastShadows()
    {
        var s = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        var light = new Light();
        Assert.True(s.ShouldRenderShadows(light));
        Assert.True(s.ShouldRenderShadows(null));

        light.CastShadows = false;
        Assert.False(s.ShouldRenderShadows(light));

        light.CastShadows = true;
        s.ShadowsEnabled = false;
        Assert.False(s.ShouldRenderShadows(light));
        Assert.False(s.ShouldRenderShadows(null));
    }

    [Theory]
    [InlineData(1920, 1f, 1920)]
    [InlineData(1920, 0.5f, 960)]
    [InlineData(1001, 0.75f, 751)]
    [InlineData(800, 2f, 1600)]
    [InlineData(800, 5f, 1600)]
    [InlineData(800, 0.1f, 400)]
    [InlineData(1, 0.5f, 1)]
    [InlineData(0, 1f, 1)]
    public void ScaledDimension_ClampsScaleAndNeverReturnsZero(int px, float scale, int expected)
    {
        Assert.Equal(expected, ProjectQualitySettings.ScaledDimension(px, scale));
    }

    [Fact]
    public void FrameIntervalMs_VSyncAndCap()
    {
        Assert.Equal(1000.0 / 60.0, ProjectQualitySettings.FrameIntervalMs(true, 0), 3);
        Assert.Equal(1000.0 / 30.0, ProjectQualitySettings.FrameIntervalMs(true, 30), 3);
        Assert.Equal(1000.0 / 60.0, ProjectQualitySettings.FrameIntervalMs(true, 240), 3);
        Assert.Equal(1000.0 / 144.0, ProjectQualitySettings.FrameIntervalMs(false, 144), 3);
        Assert.Equal(4.0, ProjectQualitySettings.FrameIntervalMs(false, 0, minIntervalMs: 4.0), 3);
        Assert.Equal(4.0, ProjectQualitySettings.FrameIntervalMs(false, 500, minIntervalMs: 4.0), 3);
    }

    // ── GPU memory accounting ──

    [Fact]
    public void GpuMemoryStats_SetReplaceRelease()
    {
        var a = new object();
        var b = new object();

        GpuMemoryStats.SetTexture(a, 1000);
        GpuMemoryStats.SetTexture(b, 500);
        Assert.Equal(1500, GpuMemoryStats.TextureBytes);
        Assert.Equal(2, GpuMemoryStats.TextureCount);

        GpuMemoryStats.SetTexture(a, 4000);
        Assert.Equal(4500, GpuMemoryStats.TextureBytes);
        Assert.Equal(2, GpuMemoryStats.TextureCount);

        GpuMemoryStats.ReleaseTexture(b);
        GpuMemoryStats.ReleaseTexture(b);
        Assert.Equal(4000, GpuMemoryStats.TextureBytes);
        Assert.Equal(1, GpuMemoryStats.TextureCount);

        GpuMemoryStats.SetTexture(a, 0);
        Assert.Equal(0, GpuMemoryStats.TextureBytes);
        Assert.Equal(0, GpuMemoryStats.TextureCount);
    }

    [Fact]
    public void GpuMemoryStats_MeshesTrackedSeparately_AndResetClearsAll()
    {
        var tex = new object();
        var mesh = new object();
        GpuMemoryStats.SetTexture(tex, 256);
        GpuMemoryStats.SetMesh(mesh, 1024);
        Assert.Equal(256, GpuMemoryStats.TextureBytes);
        Assert.Equal(1024, GpuMemoryStats.MeshBytes);
        Assert.Equal(1, GpuMemoryStats.MeshCount);

        GpuMemoryStats.ReleaseMesh(mesh);
        Assert.Equal(0, GpuMemoryStats.MeshBytes);
        Assert.Equal(256, GpuMemoryStats.TextureBytes);

        GpuMemoryStats.SetMesh(mesh, 64);
        GpuMemoryStats.Reset();
        Assert.Equal(0, GpuMemoryStats.TextureBytes);
        Assert.Equal(0, GpuMemoryStats.MeshBytes);
        Assert.Equal(0, GpuMemoryStats.TextureCount);
        Assert.Equal(0, GpuMemoryStats.MeshCount);
    }

    [Fact]
    public void EstimateTextureBytes_MipsLayersAndInvalidInput()
    {
        Assert.Equal(256L * 256 * 4, GpuMemoryStats.EstimateTextureBytes(256, 256, 4, mipmapped: false));
        Assert.Equal(256L * 256 * 4 * 4 / 3, GpuMemoryStats.EstimateTextureBytes(256, 256, 4, mipmapped: true));
        Assert.Equal(64L * 64 * 4 * 6, GpuMemoryStats.EstimateTextureBytes(64, 64, 4, mipmapped: false, layers: 6));
        Assert.Equal(0, GpuMemoryStats.EstimateTextureBytes(0, 64, 4, false));
        Assert.Equal(0, GpuMemoryStats.EstimateTextureBytes(64, 64, 0, false));
        Assert.Equal(8192L * 8192 * 16, GpuMemoryStats.EstimateTextureBytes(8192, 8192, 16, false));
    }

    // ── GPU timer ring ──

    struct FakeReader : IGpuQueryReader
    {
        public bool[] Available;
        public double[] Ms;
        public int Reads;

        public bool IsAvailable(int slot) => Available[slot];
        public double ReadMs(int slot) { Reads++; return Ms[slot]; }
    }

    [Fact]
    public void GpuPassTimers_UntimedPassReadsZeroInsteadOfThrowing()
    {
        // No GL context: the getters must still answer, because the play view logs them every 10 s.
        // Asking for GpuPass.Count (what Enum.GetValues returns last) crashed the editor on Play.
        var timers = (GpuPassTimers)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GpuPassTimers));
        var arrays = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        foreach (string field in new[] { "_latestMs", "_windowSum", "_windowMax" })
            typeof(GpuPassTimers).GetField(field, arrays)!.SetValue(timers, new double[(int)GpuPass.Count]);
        foreach (var pass in Enum.GetValues<GpuPass>())
        {
            Assert.Equal(0, timers.GetMs(pass));
            Assert.Equal(0, timers.GetAverageMs(pass));
            Assert.Equal(0, timers.GetMaxMs(pass));
        }
        Assert.Equal(0, timers.GetMaxMs((GpuPass)(-1)));
    }

    [Fact]
    public void GpuTimerRing_AcquireUntilFull_ThenRefusesWithoutStalling()
    {
        var ring = new GpuTimerRing(3);
        Assert.Equal(0, ring.TryAcquire());
        Assert.Equal(1, ring.TryAcquire());
        Assert.Equal(2, ring.TryAcquire());
        Assert.Equal(-1, ring.TryAcquire());
        Assert.Equal(3, ring.PendingCount);
    }

    [Fact]
    public void GpuTimerRing_HarvestReadsOldestFirst_StopsAtFirstUnavailable()
    {
        var ring = new GpuTimerRing(3);
        ring.TryAcquire(); ring.TryAcquire(); ring.TryAcquire();

        var reader = new FakeReader
        {
            Available = new[] { true, false, true },
            Ms = new[] { 1.5, 2.5, 3.5 }
        };
        int read = ring.Harvest(ref reader, out double latest);
        Assert.Equal(1, read);
        Assert.Equal(1.5, latest);
        Assert.Equal(1, reader.Reads);
        Assert.Equal(2, ring.PendingCount);

        Assert.Equal(0, ring.TryAcquire());
        Assert.Equal(-1, ring.TryAcquire());

        reader.Available = new[] { true, true, true };
        reader.Ms = new[] { 9.0, 2.5, 3.5 };
        read = ring.Harvest(ref reader, out latest);
        Assert.Equal(3, read);
        Assert.Equal(9.0, latest);
        Assert.Equal(0, ring.PendingCount);
    }

    [Fact]
    public void GpuTimerRing_HarvestWithNothingReady_ReturnsMinusOne()
    {
        var ring = new GpuTimerRing(2);
        var reader = new FakeReader { Available = new[] { false, false }, Ms = new[] { 0.0, 0.0 } };

        Assert.Equal(0, ring.Harvest(ref reader, out double latest));
        Assert.Equal(-1, latest);

        ring.TryAcquire();
        Assert.Equal(0, ring.Harvest(ref reader, out latest));
        Assert.Equal(-1, latest);
        Assert.Equal(1, ring.PendingCount);
    }

    [Fact]
    public void GpuTimerRing_ReleaseAndReleaseAll_FreeSlots()
    {
        var ring = new GpuTimerRing(2);
        int s0 = ring.TryAcquire();
        ring.TryAcquire();
        ring.Release(s0);
        ring.Release(99);
        Assert.Equal(1, ring.PendingCount);

        ring.ReleaseAll();
        Assert.Equal(0, ring.PendingCount);
        Assert.NotEqual(-1, ring.TryAcquire());
    }
}
