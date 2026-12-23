using System.Collections.Generic;
using Game_Engine.Core.Input;
using Game_Engine.NativeHost;
using Xunit;

namespace Engine.Player.Tests;

/// <summary>Platform-independent parts of the opt-in native window host (option parsing, pacing stats, key map).</summary>
public sealed class NativeHostTests
{
    static NativeWindowOptions Parse(string[] args, Dictionary<string, string>? env = null)
        => NativeWindowOptions.Parse(args, name => env != null && env.TryGetValue(name, out var v) ? v : null);

    [Fact]
    public void Disabled_ByDefault()
    {
        var o = Parse(new[] { "Data/build.json", "--fps" });
        Assert.False(o.Enabled);
        Assert.Equal(NativeVSyncMode.Project, o.VSync);
        Assert.Equal(NativeFullscreenMode.Build, o.Fullscreen);
        Assert.False(o.TestPattern);
        Assert.Equal(0, o.ExitAfterFrames);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("ON", true)]
    [InlineData("0", false)]
    [InlineData("", false)]
    public void EnvVar_Enables(string value, bool expected)
    {
        var o = Parse(new string[0], new Dictionary<string, string> { [NativeWindowOptions.EnableEnv] = value });
        Assert.Equal(expected, o.Enabled);
    }

    [Fact]
    public void CommandLine_OverridesEnvironment()
    {
        var env = new Dictionary<string, string>
        {
            [NativeWindowOptions.EnableEnv] = "1",
            [NativeWindowOptions.VSyncEnv] = "off",
            [NativeWindowOptions.FullscreenEnv] = "exclusive",
        };
        var o = Parse(new[] { "--native-window=0", "--native-vsync=adaptive", "--native-fullscreen=windowed" }, env);
        Assert.False(o.Enabled);
        Assert.Equal(NativeVSyncMode.Adaptive, o.VSync);
        Assert.Equal(NativeFullscreenMode.Windowed, o.Fullscreen);

        var fromEnv = Parse(new string[0], env);
        Assert.True(fromEnv.Enabled);
        Assert.Equal(NativeVSyncMode.Off, fromEnv.VSync);
        Assert.Equal(NativeFullscreenMode.Exclusive, fromEnv.Fullscreen);
    }

    [Fact]
    public void Parses_AllSwitches()
    {
        var o = Parse(new[]
        {
            "build.json", "--native-window", "--native-test-pattern", "--native-exit-after=600",
            "--native-gl-finish", "--native-report=2.5", "--NATIVE-VSYNC=on", "--native-fullscreen",
        });
        Assert.True(o.Enabled);
        Assert.True(o.TestPattern);
        Assert.Equal(600, o.ExitAfterFrames);
        Assert.True(o.GlFinish);
        Assert.Equal(2.5, o.ReportIntervalSeconds);
        Assert.Equal(NativeVSyncMode.On, o.VSync);
        Assert.Equal(NativeFullscreenMode.Borderless, o.Fullscreen);
    }

    [Fact]
    public void InvalidValues_KeepDefaults()
    {
        var o = Parse(new[] { "--native-vsync=sometimes", "--native-fullscreen=huge", "--native-exit-after=abc", "--native-report=-4" });
        Assert.Equal(NativeVSyncMode.Project, o.VSync);
        Assert.Equal(NativeFullscreenMode.Build, o.Fullscreen);
        Assert.Equal(0, o.ExitAfterFrames);
        Assert.Equal(0, o.ReportIntervalSeconds);
    }

    [Theory]
    [InlineData(NativeVSyncMode.Off, true, true, 0)]
    [InlineData(NativeVSyncMode.On, false, false, 1)]
    [InlineData(NativeVSyncMode.Adaptive, false, true, -1)]
    [InlineData(NativeVSyncMode.Adaptive, false, false, 1)]
    [InlineData(NativeVSyncMode.Project, true, false, 1)]
    [InlineData(NativeVSyncMode.Project, false, true, 0)]
    public void SwapInterval(NativeVSyncMode mode, bool projectVSync, bool tear, int expected)
        => Assert.Equal(expected, NativeWindowOptions.SwapIntervalFor(mode, projectVSync, tear));

    [Theory]
    [InlineData(NativeFullscreenMode.Build, true, NativeFullscreenMode.Borderless)]
    [InlineData(NativeFullscreenMode.Build, false, NativeFullscreenMode.Windowed)]
    [InlineData(NativeFullscreenMode.Exclusive, false, NativeFullscreenMode.Exclusive)]
    [InlineData(NativeFullscreenMode.Windowed, true, NativeFullscreenMode.Windowed)]
    public void ResolveFullscreen(NativeFullscreenMode mode, bool buildFullscreen, NativeFullscreenMode expected)
        => Assert.Equal(expected, NativeWindowOptions.Resolve(mode, buildFullscreen));

    [Fact]
    public void PacingStats_Empty()
    {
        var s = new FramePacingStats().Snapshot(16.67);
        Assert.Equal(0, s.Count);
        Assert.Equal(0, s.Fps);
    }

    [Fact]
    public void PacingStats_PercentilesAndHitches()
    {
        var stats = new FramePacingStats(capacity: 200);
        for (int i = 0; i < 98; i++) stats.Add(16.0);
        stats.Add(40.0);
        stats.Add(33.0);
        stats.Add(double.NaN);
        stats.Add(-1);

        var s = stats.Snapshot(targetMs: 16.0);
        Assert.Equal(100, s.Count);
        Assert.Equal(16.0, s.MinMs);
        Assert.Equal(16.0, s.P50Ms);
        Assert.Equal(16.0, s.P95Ms);
        Assert.Equal(33.0, s.P99Ms);
        Assert.Equal(40.0, s.MaxMs);
        Assert.Equal(2, s.Hitches);
        Assert.Equal((98 * 16.0 + 73.0) / 100.0, s.MeanMs, 9);
        Assert.Equal(1000.0 / s.MeanMs, s.Fps, 9);
        Assert.Contains("hitch", s.ToString());
    }

    [Fact]
    public void PacingStats_RingBufferKeepsMostRecent()
    {
        var stats = new FramePacingStats(capacity: 8);
        for (int i = 0; i < 8; i++) stats.Add(100.0);
        for (int i = 0; i < 8; i++) stats.Add(10.0);
        var s = stats.Snapshot();
        Assert.Equal(8, s.Count);
        Assert.Equal(10.0, s.MaxMs);
        Assert.Equal(0, s.Hitches);

        stats.Clear();
        Assert.Equal(0, stats.Count);
    }

    [Theory]
    [InlineData(65, KeyCode.A)]
    [InlineData(90, KeyCode.Z)]
    [InlineData(48, KeyCode.D0)]
    [InlineData(32, KeyCode.Space)]
    [InlineData(256, KeyCode.Escape)]
    [InlineData(257, KeyCode.Enter)]
    [InlineData(262, KeyCode.RightArrow)]
    [InlineData(299, KeyCode.F10)]
    [InlineData(57, KeyCode.D9)]
    [InlineData(329, KeyCode.NumPad9)]
    [InlineData(290, KeyCode.F1)]
    [InlineData(340, KeyCode.LeftShift)]
    [InlineData(345, KeyCode.RightCtrl)]
    [InlineData(-1, KeyCode.None)]
    [InlineData(9999, KeyCode.None)]
    public void GlfwKeys_MapToEngineKeys(int glfwKey, KeyCode expected)
        => Assert.Equal(expected, GlfwKeyMap.FromGlfw(glfwKey));
}
