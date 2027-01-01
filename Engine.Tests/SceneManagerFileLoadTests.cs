using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Xunit;

namespace Engine.Tests;

/// <summary>Real on-disk .scene loads through SceneService and the deferred SceneManager queue.</summary>
[Collection("EngineStaticState")]
public sealed class SceneManagerFileLoadTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _scenesDir;
    private readonly List<string> _calls = new();

    public SceneManagerFileLoadTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EngineSceneLoad_" + Guid.NewGuid().ToString("N")[..8]);
        _scenesDir = Path.Combine(_tempDir, "Scenes");
        Directory.CreateDirectory(_scenesDir);
        SceneManager.Reset();
        SceneService.Clear();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "SceneLoadTest",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        LoadingScreen.Hide();
        SceneManager.Reset();
        SceneService.Clear();
        SceneService.EndEditorReveal();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private string WriteScene(string name, params (string Name, double X)[] roots)
    {
        var objs = new List<GameObject>();
        foreach (var (n, x) in roots)
        {
            var go = new GameObject(n);
            go.Transform.Position = new Vector3(x, 2, 3);
            go.AddChild(new GameObject(n + "_Child"));
            objs.Add(go);
        }
        var path = Path.Combine(_scenesDir, name + ".scene");
        SceneSerialization.SaveScene(path, objs);
        return path;
    }

    private bool Process() => SceneManager.ProcessPendingLoad(
        () => _calls.Add("destroy"),
        () => _calls.Add("clear"),
        () => _calls.Add("rebuild"),
        () => _calls.Add("awake"));

    private static GameObject? FindRoot(string name) => SceneService.Root.FirstOrDefault(g => g.Name == name);

    [Fact]
    public void SceneService_LoadFromFile_ReplacesRootWithSavedHierarchy()
    {
        var path = WriteScene("Level1", ("Alpha", 1.5), ("Beta", -4));
        SceneService.Add(new GameObject("Old"));

        SceneService.LoadFromFile(path);

        Assert.Null(FindRoot("Old"));
        var alpha = FindRoot("Alpha");
        Assert.NotNull(alpha);
        Assert.NotNull(FindRoot("Beta"));
        Assert.Equal(1.5, alpha!.Transform.Position.X, 4);
        Assert.Contains(alpha.Children, c => c.Name == "Alpha_Child");
        Assert.Equal(path, SceneService.CurrentScenePath);
    }

    [Fact]
    public void SceneManager_LoadSceneByName_ProcessPendingLoad_ActivatesScene()
    {
        WriteScene("Level1", ("Alpha", 0), ("Beta", 1));
        SceneService.Add(new GameObject("Old"));
        string? loadedEvent = null;
        Action<string> onLoaded = n => loadedEvent = n;
        SceneManager.SceneLoaded += onLoaded;
        try
        {
            Assert.False(SceneManager.HasPendingLoad);
            SceneManager.LoadScene("Level1");
            Assert.True(SceneManager.HasPendingLoad);

            Assert.True(Process());
        }
        finally
        {
            SceneManager.SceneLoaded -= onLoaded;
        }

        Assert.False(SceneManager.HasPendingLoad);
        Assert.Equal(new[] { "destroy", "clear", "rebuild", "awake" }, _calls);
        Assert.Equal("Level1", SceneManager.CurrentSceneName);
        Assert.Equal("Level1", loadedEvent);
        Assert.True(SceneManager.IsSceneLoaded("Level1"));
        Assert.Null(FindRoot("Old"));
        Assert.NotNull(FindRoot("Alpha"));
        Assert.NotNull(FindRoot("Beta"));

        Assert.False(Process());
    }

    [Fact]
    public void SceneManager_AdditiveLoadThenUnload_TracksOnlyAddedRoots()
    {
        WriteScene("Main", ("Ground", 0));
        WriteScene("Extra", ("Prop", 5));

        SceneManager.LoadScene("Main");
        Assert.True(Process());
        SceneManager.LoadScene("Extra", SceneLoadMode.Additive);
        Assert.True(Process());

        Assert.NotNull(FindRoot("Ground"));
        var prop = FindRoot("Prop");
        Assert.NotNull(prop);
        Assert.Equal("Extra", prop!.LoadedFromScene);
        Assert.Equal("Main", SceneManager.CurrentSceneName);
        Assert.Contains("Extra", SceneManager.LoadedAdditiveScenes);
        Assert.Contains(prop, SceneManager.GetAdditiveRootSet());

        SceneManager.UnloadScene("Extra");
        Assert.True(Process());

        Assert.DoesNotContain("Extra", SceneManager.LoadedAdditiveScenes);
        Assert.False(SceneManager.IsSceneLoaded("Extra"));
        Assert.NotNull(FindRoot("Ground"));
    }

    [Fact]
    public void SceneManager_LoadSceneAsync_ActivatesAfterBackgroundParse()
    {
        WriteScene("AsyncLevel", ("Gamma", 0));

        var op = SceneManager.LoadSceneAsync("AsyncLevel");
        Assert.False(op.IsFaulted, op.Error);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!SceneManager.HasPendingLoad && !op.IsDone && DateTime.UtcNow < deadline)
            Thread.Sleep(10);

        Assert.True(Process());
        Assert.True(op.IsDone);
        Assert.False(op.IsFaulted, op.Error);
        Assert.Equal(1f, op.Progress);
        Assert.Equal("AsyncLevel", SceneManager.CurrentSceneName);
        Assert.NotNull(FindRoot("Gamma"));
    }

    [Fact]
    public void SceneManager_LoadScene_MissingFile_QueuesNothing()
    {
        SceneManager.LoadScene("DoesNotExist");
        Assert.False(SceneManager.HasPendingLoad);
        Assert.False(Process());

        var op = SceneManager.LoadSceneAsync("DoesNotExist");
        Assert.True(op.IsDone);
        Assert.True(op.IsFaulted);
    }

    [Fact]
    public void EditorReveal_LeavesPlanetTerrainUninitializedUntilAsked()
    {
        var go = new GameObject("RevealPlanet");
        var terrain = new PlanetTerrain { Radius = 200f, EnableWater = false };
        go.AddBehaviorForDeserialization(terrain);

        SceneService.BeginEditorReveal();
        try
        {
            terrain.PostDeserialize();
            Assert.Null(terrain.ChunkManager);
            Assert.True(SceneService.EditorRevealPending);

            terrain.EnsureInitializedForEditor();
            Assert.NotNull(terrain.ChunkManager);
        }
        finally
        {
            SceneService.EndEditorReveal();
        }

        Assert.False(SceneService.EditorRevealPending);
        Assert.False(SceneService.DeferPlanetHeavyInit);
    }

    [Fact]
    public void SceneService_LoadFromFile_CorruptJson_ThrowsAndKeepsCurrentScene()
    {
        var path = Path.Combine(_scenesDir, "Broken.scene");
        File.WriteAllText(path, "{ \"Version\": 2, \"Root\": [ { \"Name\": ");
        SceneService.Add(new GameObject("Survivor"));

        Assert.ThrowsAny<Exception>(() => SceneService.LoadFromFile(path));
        Assert.NotNull(FindRoot("Survivor"));
    }

    [Fact]
    public void SceneManager_CorruptSceneFile_IsLoggedNotThrownAndSceneNotMarkedLoaded()
    {
        File.WriteAllText(Path.Combine(_scenesDir, "Broken.scene"), "this is not json");
        SceneService.Add(new GameObject("Survivor"));
        bool loadedRaised = false;
        Action<string> onLoaded = _ => loadedRaised = true;
        SceneManager.SceneLoaded += onLoaded;
        try
        {
            SceneManager.LoadScene("Broken");
            Assert.True(Process());
        }
        finally
        {
            SceneManager.SceneLoaded -= onLoaded;
        }

        Assert.False(loadedRaised);
        Assert.Null(SceneManager.CurrentSceneName);
        Assert.DoesNotContain("rebuild", _calls);
        Assert.NotNull(FindRoot("Survivor"));
    }

    [Fact]
    public void SceneManager_LoadSceneAsync_CorruptFile_FaultsOperation()
    {
        File.WriteAllText(Path.Combine(_scenesDir, "BrokenAsync.scene"), "[1,2,");

        var op = SceneManager.LoadSceneAsync("BrokenAsync");
        Assert.True(op.Task.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(op.IsFaulted);
        Assert.False(SceneManager.HasPendingLoad);
    }
}
