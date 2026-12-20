using System;
using System.Collections.Generic;
using System.IO;
using Game_Engine.Core;
using Game_Engine.Core.Audio;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using Game_Engine.Core.SaveSystem;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class EngineUpgradeTests : IDisposable
{
    readonly string _tempDir;

    public EngineUpgradeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EngineUpgrade_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        NavMesh.Clear();
        Time.Reset();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "UpgradeTest",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        SceneService.Clear();
        NavMesh.Clear();
        Time.Reset();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void NavMesh_Bake_OnWalkableQuad_ProducesTriangles()
    {
        var go = new GameObject("Floor");
        go.AddBehavior(new MeshFilter { Mesh = Mesh.CreateQuad(4f, 4f) });
        SceneService.Add(go);

        NavMesh.Bake(2f, 0.5f, 45f);
        Assert.True(NavMesh.IsBaked);
        Assert.NotNull(NavMesh.Vertices);
        Assert.NotNull(NavMesh.Triangles);
        Assert.True(NavMesh.Triangles!.Length >= 6);
    }

    [Fact]
    public void NavMesh_Bake_SkipsSpriteRendererQuads()
    {
        var go = new GameObject("Sprite");
        go.AddBehavior(new MeshFilter { Mesh = Mesh.CreateQuad(4f, 4f) });
        go.AddBehavior(new SpriteRenderer());
        SceneService.Add(go);

        NavMesh.Bake();
        Assert.False(NavMesh.IsBaked);
    }

    [Fact]
    public void AudioMixer_SaveLoad_RoundTripsVolumeAndMute()
    {
        AudioMixer.ResetToDefaults();
        var music = AudioMixer.FindGroup("Music");
        Assert.NotNull(music);
        music!.Volume = 0.33f;
        music.Muted = true;
        Assert.True(AudioMixer.TrySaveToProject());

        AudioMixer.ResetToDefaults();
        Assert.True(AudioMixer.TryLoadFromProject());
        var loaded = AudioMixer.FindGroup("Music");
        Assert.NotNull(loaded);
        Assert.Equal(0.33f, loaded!.Volume, 3);
        Assert.True(loaded.Muted);
        AudioMixer.ResetToDefaults();
    }

    [Fact]
    public void Physics2D_TilemapCollision_BlocksOverlapAndStep()
    {
        var mapGo = new GameObject("Map");
        var map = new Tilemap { Width = 4, Height = 4, CellSize = 1f };
        mapGo.AddBehavior(map);
        SceneService.Add(mapGo);
        map.SetTile(1, 0, 1, collision: true);
        Assert.True(map.CheckCollision(1.1f, 0.1f, 1.9f, 0.9f));
        Assert.True(Physics2D.OverlapAabb(1.1f, 0.1f, 1.9f, 0.9f));

        var player = new GameObject("P");
        player.Transform.Position = new Vector3(1.5f, 1.4f, 0);
        player.AddBehavior(new BoxCollider2D { SizeX = 0.8f, SizeY = 0.8f });
        var rb = new Rigidbody2D { UseGravity = true, GravityScale = 1f };
        player.AddBehavior(rb);
        SceneService.Add(player);

        for (int i = 0; i < 40; i++)
            Physics2D.Step(1f / 60f);

        Assert.True(player.Transform.Position.Y > 0.7f, "player should rest on the collision tile, not fall through");
    }

    [Fact]
    public void SpriteAnimator_ClipsJson_PersistsNamedClips()
    {
        var go = new GameObject("Hero");
        go.AddBehavior(new SpriteRenderer());
        var anim = new SpriteAnimator();
        go.AddBehavior(anim);
        anim.AddClip("run", 0, 4, 10f, true);
        SceneService.Add(go);

        var path = Path.Combine(_tempDir, "anim.scene");
        SceneService.SaveToFile(path);
        SceneService.Clear();
        SceneService.LoadFromFile(path);

        SpriteAnimator? loaded = null;
        foreach (var root in SceneService.Root)
        {
            foreach (var b in root.Behaviors)
                if (b is SpriteAnimator a) loaded = a;
        }
        Assert.NotNull(loaded);
        var clips = loaded!.GetClips();
        Assert.Contains(clips, c => c.Name == "run" && c.FrameCount == 4);
    }

    [Fact]
    public void NetworkIdentity_StatePayloadFormatVersion_DefaultsToThree()
    {
        Assert.Equal(3, NetworkIdentity.StatePayloadFormatVersion);
        NetworkIdentity.StatePayloadFormatVersion = 3;
    }

    [Fact]
    public void SaveManager_GetSavesDirectory_UsesProjectSavesInEditor()
    {
        var dir = SaveManager.GetSavesDirectoryForTests();
        Assert.Equal(Path.Combine(_tempDir, "Saves"), dir);
    }

    [Fact]
    public void SaveManager_PersistsISaveableTransform()
    {
        var go = new GameObject("Player");
        go.Transform.Position = new Vector3(4, 5, 6);
        go.AddBehavior(new HealthSaveable());
        SceneService.Add(go);

        Assert.True(SaveManager.Save(2, "xform"));
        go.Transform.Position = new Vector3(0, 0, 0);
        Assert.True(SaveManager.LoadIntoCurrentScene(2));
        Assert.Equal(4, go.Transform.Position.X, 3);
        Assert.Equal(5, go.Transform.Position.Y, 3);
        Assert.Equal(6, go.Transform.Position.Z, 3);
    }

    [Fact]
    public void SceneManager_AdditiveFlags_TrackLoadedNames()
    {
        Assert.False(SceneManager.IsSceneLoaded("Nope"));
        SceneManager.RegisterAdditiveRootsForTests("Overlay", new List<GameObject>());
        Assert.True(SceneManager.IsSceneLoaded("Overlay"));
        Assert.Contains("Overlay", SceneManager.LoadedAdditiveScenes);
        SceneManager.ClearAdditiveTrackingForTests();
        Assert.False(SceneManager.IsSceneLoaded("Overlay"));
    }

    sealed class HealthSaveable : Behavior, ISaveable
    {
        public string SaveId => "hero";
        public void OnSave(Dictionary<string, object> data) { data["ok"] = true; }
        public void OnLoad(Dictionary<string, object> data) { }
    }
}
