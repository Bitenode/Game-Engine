using System;
using System.IO;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Xunit;

namespace Engine.Player.Tests;

[CollectionDefinition("PlayerStaticState", DisableParallelization = true)]
public sealed class PlayerStaticStateCollection { }

/// <summary>Exercises the shared Core sources as compiled into Engine.Player (PLAYER define).</summary>
[Collection("PlayerStaticState")]
public sealed class PlayerBuildTests : IDisposable
{
    private readonly string _tempDir;

    public PlayerBuildTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EnginePlayerTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SceneService.Clear();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void CoreTypes_ComeFromPlayerAssembly_WithEditorOnlyCodeExcluded()
    {
        var asm = typeof(SceneSerialization).Assembly;
        Assert.Equal("Engine.Player", asm.GetName().Name);
        // CommandRegistry is wrapped in #if !PLAYER; Extensibility is excluded from the player compile.
        Assert.Null(asm.GetType("Game_Engine.Core.CommandRegistry"));
        Assert.Null(asm.GetType("Game_Engine.Core.Extensibility.ExtensionService"));
    }

    [Fact]
    public void SceneSerialization_GameObjectJson_RoundTripsInPlayerBuild()
    {
        var root = new GameObject("PlayerRoot") { Tag = "Player", Layer = 2 };
        root.Transform.Position = new Vector3(1.25, -2, 7.5);
        root.AddBehavior(new BoxCollider { Size = new Vector3(2, 3, 4) });
        root.AddChild(new GameObject("Child"));

        var json = SceneSerialization.SerializeGameObjectToJson(root, includeAll: true);
        Assert.Contains("PlayerRoot", json);

        var back = SceneSerialization.DeserializeGameObjectFromJson(json);
        Assert.NotNull(back);
        Assert.Equal("PlayerRoot", back!.Name);
        Assert.Equal("Player", back.Tag);
        Assert.Equal(2, back.Layer);
        Assert.Equal(1.25, back.Transform.Position.X, 4);
        Assert.Equal(-2, back.Transform.Position.Y, 4);
        Assert.Equal(7.5, back.Transform.Position.Z, 4);
        Assert.Equal("Child", Assert.Single(back.Children).Name);
        var box = back.Behaviors.OfType<BoxCollider>().Single();
        Assert.Equal(3, box.Size.Y, 4);

        Assert.Null(SceneSerialization.DeserializeGameObjectFromJson("{ not json"));
    }

    [Fact]
    public void PlayerBootstrap_ReadConfig_ParsesBuildJson()
    {
        var path = Path.Combine(_tempDir, "build.json");
        File.WriteAllText(path, """
            {
              "product": "Smoke Game",
              "resolution": { "width": 1920, "height": 1080, "fullscreen": true },
              "startupScene": "Main.scene"
            }
            """);

        var cfg = PlayerBootstrap.ReadConfig(path);
        Assert.Equal("Smoke Game", cfg.ProductName);
        Assert.Equal(1920, cfg.Width);
        Assert.Equal(1080, cfg.Height);
        Assert.True(cfg.Fullscreen);
        Assert.Equal("Main.scene", cfg.StartupScene);
        Assert.Equal(Path.GetFullPath(_tempDir), cfg.DataDir);
    }

    [Fact]
    public void PlayerBootstrap_ReadConfig_DefaultsAndMissingFile()
    {
        var path = Path.Combine(_tempDir, "build.json");
        File.WriteAllText(path, "{}");
        var cfg = PlayerBootstrap.ReadConfig(path);
        Assert.Equal("Game", cfg.ProductName);
        Assert.Equal(1280, cfg.Width);
        Assert.Equal(720, cfg.Height);
        Assert.False(cfg.Fullscreen);
        Assert.Null(cfg.StartupScene);

        Assert.Throws<FileNotFoundException>(() => PlayerBootstrap.ReadConfig(Path.Combine(_tempDir, "missing.json")));
    }
}
