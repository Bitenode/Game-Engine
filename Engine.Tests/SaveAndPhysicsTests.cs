using System;
using System.Collections.Generic;
using System.IO;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using Game_Engine.Core.SaveSystem;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class SaveAndPhysicsTests : IDisposable
{
    private readonly string _tempDir;

    public SaveAndPhysicsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EngineSavePhys_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "SavePhysTest",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        SceneService.Clear();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class TestSaveableBehavior : Behavior, ISaveable
    {
        public string SaveId => "player-stats";
        public int Health { get; set; } = 100;
        public string PlayerName { get; set; } = "Default";

        public void OnSave(Dictionary<string, object> data)
        {
            data["health"] = Health;
            data["name"] = PlayerName;
        }

        public void OnLoad(Dictionary<string, object> data)
        {
            if (data.TryGetValue("health", out var h))
                Health = Convert.ToInt32(h);
            if (data.TryGetValue("name", out var n))
                PlayerName = n?.ToString() ?? "";
        }
    }

    [Fact]
    public void SaveManager_SaveAndLoadIntoCurrentScene_RoundTripsAndUsesBackupFallback()
    {
        var go = new GameObject("Player");
        var comp = new TestSaveableBehavior { Health = 73, PlayerName = "Ada" };
        go.AddBehavior(comp);
        SceneService.Add(go);

        Assert.True(SaveManager.Save(1, "Checkpoint 1"));
        // Save a second time so .bak is created
        Assert.True(SaveManager.Save(1, "Checkpoint 1b"));

        comp.Health = 10;
        comp.PlayerName = "Changed";

        Assert.True(SaveManager.LoadIntoCurrentScene(1));
        Assert.Equal(73, comp.Health);
        Assert.Equal("Ada", comp.PlayerName);

        // Truncate primary slot file to 0 bytes; LoadIntoCurrentScene should recover via .bak
        var slotPath = Path.Combine(_tempDir, "Saves", "slot_1.json");
        Assert.True(File.Exists(slotPath + ".bak"));
        File.WriteAllText(slotPath, "");

        comp.Health = 1;
        comp.PlayerName = "Corrupted";
        Assert.True(SaveManager.LoadIntoCurrentScene(1));
        Assert.Equal(73, comp.Health);
        Assert.Equal("Ada", comp.PlayerName);
    }

    [Fact]
    public void Physics_RaycastAndOverlapSphere_HitAndMissBoxCollider()
    {
        var go = new GameObject("TargetBox");
        go.Transform.Position = new Vector3(0, 0, 10);
        var box = new BoxCollider { Size = new Vector3(2, 2, 2) };
        go.AddBehavior(box);
        SceneService.Add(go);

        bool hit = Physics.Raycast(
            new SN.Vector3(0, 0, 0),
            new SN.Vector3(0, 0, 1),
            out var hitInfo,
            maxDistance: 50f);

        Assert.True(hit);
        Assert.Same(box, hitInfo.Collider);
        Assert.InRange(hitInfo.Distance, 8.9f, 9.1f);

        bool miss = Physics.Raycast(
            new SN.Vector3(0, 0, 0),
            new SN.Vector3(0, 0, -1),
            maxDistance: 50f);
        Assert.False(miss);

        var near = Physics.OverlapSphere(new SN.Vector3(0, 0, 9.5f), 2f);
        Assert.Contains(box, near);

        var far = Physics.OverlapSphere(new SN.Vector3(100, 100, 100), 2f);
        Assert.DoesNotContain(box, far);
    }

    [Fact]
    public void PhysicsLayers_MatrixAndNames_RoundTripIgnoreAndMask()
    {
        PhysicsLayers.ResetToDefaults();
        Assert.Equal("Player", PhysicsLayers.GetName(3));
        Assert.Equal(3, PhysicsLayers.NameToLayer("Player"));
        Assert.True(PhysicsLayers.GetCollide(0, 3));

        PhysicsLayers.IgnoreLayerCollision(3, 8, ignore: true);
        Assert.False(PhysicsLayers.GetCollide(3, 8));
        Assert.False(PhysicsLayers.GetCollide(8, 3));

        PhysicsLayers.SetCollide(3, 8, collide: true);
        Assert.True(PhysicsLayers.GetCollide(3, 8));

        int mask = PhysicsLayers.GetMask("Player", "Enemy");
        Assert.True(PhysicsLayerMask.Includes(mask, 3));
        Assert.True(PhysicsLayerMask.Includes(mask, 8));
        Assert.False(PhysicsLayerMask.Includes(mask, 0));

        Assert.False(PhysicsLayerMask.PassesCollision(-1, 2, 0)); // Ignore Raycast vs Default
        Assert.True(PhysicsLayerMask.PassesCollision(-1, 0, 3));
    }
}
