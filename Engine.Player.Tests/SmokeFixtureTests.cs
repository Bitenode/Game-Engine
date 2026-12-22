using System;
using System.IO;
using System.Runtime.CompilerServices;
using Game_Engine.Core;
using Xunit;

namespace Engine.Player.Tests;

[Collection("PlayerStaticState")]
public sealed class SmokeFixtureTests : IDisposable
{
    public void Dispose() => SceneService.Clear();

    // Tests may run from an output folder outside the repository, so start from this source file too.
    static string? FindFixture([CallerFilePath] string sourceFile = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(sourceFile), AppContext.BaseDirectory })
        {
            if (string.IsNullOrEmpty(start)) continue;
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "Engine.Tests", "Fixtures", "SmokeBuild", "Data", "build.json");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    [Fact]
    public void SmokeFixture_LoadsStartupSceneAndRunsFrames()
    {
        var buildJson = FindFixture();
        Assert.NotNull(buildJson);

        var output = new StringWriter();
        var result = PlayerSmokeRunner.Run(new PlayerSmokeRunner.Options { BuildJsonPath = buildJson!, Frames = 10, Output = output });

        Assert.True(result.ExitCode == 0, output.ToString());
        Assert.Equal(10, result.FramesRun);
        Assert.Equal("Smoke.scene", result.Scene);
        Assert.True(result.RootObjects >= 3, output.ToString());
    }
}
