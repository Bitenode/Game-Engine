using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Events;
using Game_Engine.Core.Timeline;
using Game_Engine.Views;
using Xunit;

namespace Engine.Tests;

/// <summary>Editor workflow: prefab undo, scene edit ops, project file ops, console store, event target tracking, panel undo snapshots.</summary>
[Collection("EngineStaticState")]
public sealed class EditorUpgradeTests2 : IDisposable
{
    readonly string _tempDir;

    public EditorUpgradeTests2()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EditorUpgrade2_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        SelectionService.Clear();
        UndoService.Clear();
    }

    public void Dispose()
    {
        SceneService.Clear();
        SelectionService.Clear();
        UndoService.Clear();
        Prefab.ClearCache();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    (GameObject Root, Prefab Prefab, string Path) MakePrefabInstance()
    {
        var root = new GameObject("P");
        root.AddChild(new GameObject("C"));
        SceneService.Add(root);
        var path = Path.Combine(_tempDir, "P.prefab");
        var prefab = Prefab.CreateFrom(root, path);
        prefab.Save();
        return (root, prefab, path);
    }

    // ── Prefabs ──

    [Fact]
    public void Prefab_InstanceRoot_ResolvesFromMember()
    {
        var (root, prefab, _) = MakePrefabInstance();
        var child = root.Children[0];

        Assert.Same(root, Prefab.GetInstanceRoot(child));
        Assert.True(Prefab.IsPrefabInstanceRoot(root));
        Assert.False(Prefab.IsPrefabInstanceRoot(child));
        var found = Prefab.FindInstances(prefab.PrefabId);
        Assert.Contains(root, found);
        Assert.DoesNotContain(child, found);
    }

    [Fact]
    public void Prefab_ApplyFromChild_UpdatesAsset_AndUndoRestores()
    {
        var (root, _, path) = MakePrefabInstance();
        root.Children[0].Name = "Changed";

        Assert.True(Prefab.ApplyInstanceUndoable(root.Children[0]));
        Assert.Contains("Changed", Prefab.Load(path)!.SerializedData);

        UndoService.Undo();
        Assert.DoesNotContain("Changed", Prefab.Load(path)!.SerializedData);
        // The instance returns to its pre-Apply state, which still carries the local edit.
        Assert.Equal("Changed", root.Children[0].Name);
    }

    [Fact]
    public void Prefab_Revert_RestoresAssetState()
    {
        var (root, _, _) = MakePrefabInstance();
        root.Children[0].Name = "Edited";

        Assert.True(Prefab.RevertInstanceUndoable(root));
        Assert.Equal("C", root.Children[0].Name);

        UndoService.Undo();
        Assert.Equal("Edited", root.Children[0].Name);
    }

    [Fact]
    public void Prefab_UnpackUndo_RestoresLinks()
    {
        var (root, prefab, _) = MakePrefabInstance();
        var child = root.Children[0];

        Assert.True(Prefab.UnpackUndoable(child));
        Assert.False(Prefab.IsPrefabInstance(root));
        Assert.False(Prefab.IsPrefabInstance(child));

        UndoService.Undo();
        Assert.Equal(prefab.PrefabId, root.PrefabId);
        Assert.Equal(prefab.PrefabId, child.PrefabId);
    }

    // ── Scene edit ops ──

    [Fact]
    public void UniqueSiblingName_SkipsUsedNumbers()
    {
        SceneService.Add(new GameObject("Cube"));
        SceneService.Add(new GameObject("Cube (1)"));

        Assert.Equal("Cube (2)", SceneEditOps.UniqueSiblingName("Cube", null));
        Assert.Equal("Cube (2)", SceneEditOps.UniqueSiblingName("Cube (1)", null));
        Assert.Equal("Sphere", SceneEditOps.UniqueSiblingName("Sphere", null));
    }

    [Fact]
    public void Duplicate_AddsSibling_AndUndoRemovesIt()
    {
        var go = new GameObject("Cube");
        SceneService.Add(go);

        var copies = SceneEditOps.Duplicate(new[] { go });
        Assert.Single(copies);
        Assert.Equal("Cube (1)", copies[0].Name);
        Assert.Equal(2, SceneService.Root.Count);

        UndoService.Undo();
        Assert.Single(SceneService.Root);
        Assert.Same(go, SceneService.Root[0]);
    }

    [Fact]
    public void Delete_UndoRestoresAtSameIndex()
    {
        var a = new GameObject("A"); var b = new GameObject("B"); var c = new GameObject("C");
        SceneService.Add(a); SceneService.Add(b); SceneService.Add(c);

        SceneEditOps.Delete(new[] { b });
        Assert.DoesNotContain(b, SceneService.Root);

        UndoService.Undo();
        Assert.Equal(1, SceneService.Root.IndexOf(b));
    }

    [Fact]
    public void Reparent_InsertsAtIndex_AndUndoRestores()
    {
        var parent = new GameObject("Parent");
        parent.AddChild(new GameObject("First"));
        var mover = new GameObject("Mover");
        SceneService.Add(parent);
        SceneService.Add(mover);

        Assert.Equal(1, SceneEditOps.Reparent(new[] { mover }, parent, insertIndex: 0));
        Assert.Same(parent, mover.Parent);
        Assert.Same(mover, parent.Children[0]);

        UndoService.Undo();
        Assert.Null(mover.Parent);
        Assert.Contains(mover, SceneService.Root);
    }

    [Fact]
    public void SelectAll_SkipsHiddenObjects()
    {
        var root = new GameObject("Root");
        root.AddChild(new GameObject("Child"));
        SceneService.Add(root);
        SceneService.Add(new GameObject("Hidden") { HideInHierarchy = true });

        SceneEditOps.SelectAll();

        var names = SelectionService.Selected.Select(g => g.Name).ToList();
        Assert.Equal(2, names.Count);
        Assert.DoesNotContain("Hidden", names);
    }

    // ── Project files ──

    [Fact]
    public void ProjectFileOps_Duplicate_CopiesSidecars()
    {
        var file = Path.Combine(_tempDir, "tex.png");
        File.WriteAllText(file, "x");
        File.WriteAllText(file + ".import.json", "{}");

        var dup = ProjectFileOps.Duplicate(file);

        Assert.Equal(Path.Combine(_tempDir, "tex (1).png"), dup);
        Assert.True(File.Exists(dup));
        Assert.True(File.Exists(dup + ".import.json"));
    }

    [Fact]
    public void ProjectAssetChanges_Classify_SortsTexturesAndScripts()
    {
        var r = ProjectAssetChanges.Classify(new[]
        {
            @"C:\p\Assets\a.png",
            @"C:\p\Assets\a.png.import.json",
            @"C:\p\Assets\Player.cs",
            @"C:\p\Assets\level.scene",
        });

        Assert.Equal(new[] { @"C:\p\Assets\a.png" }, r.Textures);
        Assert.Equal(new[] { @"C:\p\Assets\Player.cs" }, r.Scripts);
    }

    // ── Console ──

    [Fact]
    public void ConsoleLogStore_CountsAndTrims()
    {
        ConsoleLogStore.Clear();
        int resets = 0;
        Action onReset = () => resets++;
        ConsoleLogStore.Reset += onReset;
        try
        {
            ConsoleLogStore.Append(new LogItem { Severity = LogSeverity.Warning, Message = "w" });
            Assert.Equal(1, ConsoleLogStore.Count(LogSeverity.Warning));

            for (int i = 0; i < ConsoleLogStore.MaxRetained; i++)
                ConsoleLogStore.Append(new LogItem { Severity = LogSeverity.Info, Message = "i" });

            Assert.True(ConsoleLogStore.Items.Count <= ConsoleLogStore.MaxRetained);
            Assert.Equal(0, ConsoleLogStore.Count(LogSeverity.Warning));
            Assert.Equal(ConsoleLogStore.Items.Count, ConsoleLogStore.Count(LogSeverity.Info));
            Assert.True(resets >= 1);
        }
        finally
        {
            ConsoleLogStore.Reset -= onReset;
            ConsoleLogStore.Clear();
        }
    }

    [Fact]
    public void ConsoleRow_CollapseKey_GroupsBySeverityAndMessage()
    {
        var a = new LogItem { Severity = LogSeverity.Error, Message = "boom" };
        var b = new LogItem { Severity = LogSeverity.Error, Message = "boom" };
        var c = new LogItem { Severity = LogSeverity.Warning, Message = "boom" };

        Assert.Equal(ConsoleRow.CollapseKey(a), ConsoleRow.CollapseKey(b));
        Assert.NotEqual(ConsoleRow.CollapseKey(a), ConsoleRow.CollapseKey(c));

        var row = new ConsoleRow(a) { Count = 1200 };
        Assert.True(row.HasCount);
        Assert.Equal("999+", row.CountText);
    }

    [Fact]
    public void Log_ContextOverload_CarriesGameObject()
    {
        var go = new GameObject("Ctx");
        LogItem? seen = null;
        EventHandler<LogItem> h = (_, item) => { if (item.Message.Contains("ctx-test")) seen = item; };
        Log.Logged += h;
        try { Log.Warning("ctx-test", go); }
        finally { Log.Logged -= h; }

        Assert.NotNull(seen);
        Assert.Same(go, seen!.Context);
    }

    // ── Events ──

    sealed class EventHost : Behavior
    {
        public EngineEvent OnUse { get; } = new();
    }

    [Fact]
    public void EngineEventTracker_RefreshesPathAfterRename()
    {
        var owner = new GameObject("Owner");
        var host = owner.AddComponent<EventHost>();
        var door = new GameObject("Door");
        SceneService.Add(owner);
        SceneService.Add(door);

        var listener = new EngineEventListener { Target = door, TargetPath = GameObjectPath.Get(door, owner) };
        host.OnUse.Listeners.Add(listener);
        var oldPath = listener.TargetPath;

        door.Name = "Gate";
        Assert.True(EngineEventTargetTracker.BindAll(SceneService.Root) >= 1);

        Assert.NotEqual(oldPath, listener.TargetPath);
        Assert.Same(door, GameObjectPath.Resolve(listener.TargetPath, owner));
    }

    // ── Panel undo snapshots ──

    [Fact]
    public void AnimationSnapshot_DetectsChanges_AndRestores()
    {
        var clip = new AnimationClip();
        clip.Tracks["Transform.Position.X"] = new List<AnimKeyframe> { new(0f, 1f) };

        var before = AnimationPanel.SnapshotTracks(clip);
        clip.Tracks["Transform.Position.X"].Add(new AnimKeyframe(1f, 2f));
        var after = AnimationPanel.SnapshotTracks(clip);

        Assert.False(AnimationPanel.TracksEqual(before, after));
        AnimationPanel.RestoreTracks(clip, before);
        Assert.Single(clip.Tracks["Transform.Position.X"]);
        Assert.True(AnimationPanel.TracksEqual(before, AnimationPanel.SnapshotTracks(clip)));
    }

    [Fact]
    public void TimelineSnapshot_RoundTripsTracksAndClips()
    {
        var tl = new TimelineAsset { Name = "Intro", Duration = 5f };
        var track = tl.AddTrack("Anim", TrackType.Animation);
        track.Clips.Add(new TimelineClip { StartTime = 1f, Duration = 2f, AssetPath = "a.boneanim" });

        var snap = TimelineSequencerPanel.SnapshotTimeline(tl);
        tl.Name = "Changed";
        tl.Tracks.Clear();

        TimelineSequencerPanel.RestoreTimeline(tl, snap);
        Assert.Equal("Intro", tl.Name);
        Assert.Single(tl.Tracks);
        Assert.Equal(2f, tl.Tracks[0].Clips[0].Duration);
        Assert.Equal("a.boneanim", tl.Tracks[0].Clips[0].AssetPath);
    }
}
