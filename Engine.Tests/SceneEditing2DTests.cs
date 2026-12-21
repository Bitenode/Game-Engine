using System;
using System.IO;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Editor;
using Game_Engine.Views;
using Game_Engine.Views.Inspector;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class SceneEditing2DTests : IDisposable
{
    readonly string _tempDir;

    public SceneEditing2DTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SceneEdit2D_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        UndoService.Clear();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "SceneEdit2D",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        UndoService.Clear();
        SceneService.Clear();
        ProjectService.Close();
        TilemapPaintTool.Mode = TilePaintMode.Off;
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    static Tilemap NewMap(int w = 8, int h = 8)
    {
        var go = new GameObject("Map");
        var map = new Tilemap { Width = w, Height = h, CellSize = 1f };
        go.AddBehavior(map);
        SceneService.Add(go);
        return map;
    }

    // ── Tile painting ──

    [Fact]
    public void BrushStroke_IsOneUndoStep_AndRedoReapplies()
    {
        var map = NewMap();
        int undoBefore = UndoService.UndoCount;

        var stroke = new TilemapStroke(map, "Paint Tiles");
        stroke.Line(0, 0, 3, 0, tileId: 5, collision: true);
        Assert.True(stroke.Commit());

        Assert.Equal(4, map.TileCount);
        Assert.True(map.HasCollisionAt(2, 0));
        Assert.Equal(5, map.GetTile(3, 0).TileId);
        Assert.Equal(undoBefore + 1, UndoService.UndoCount);

        UndoService.Undo();
        Assert.Equal(0, map.TileCount);

        UndoService.Redo();
        Assert.Equal(4, map.TileCount);
        Assert.Equal(5, map.GetTile(0, 0).TileId);
    }

    [Fact]
    public void Stroke_OverwritesAndRestoresPreviousTiles()
    {
        var map = NewMap();
        map.SetTile(1, 1, 2, collision: false);
        UndoService.Clear();

        var stroke = new TilemapStroke(map, "Paint Tiles");
        stroke.Paint(1, 1, 9, collision: true);
        stroke.Paint(1, 1, 9, collision: true);   // same cell twice → still one remembered original
        stroke.Commit();
        Assert.Equal(9, map.GetTile(1, 1).TileId);

        UndoService.Undo();
        var t = map.GetTile(1, 1);
        Assert.Equal(2, t.TileId);
        Assert.False(t.HasCollision);
    }

    [Fact]
    public void Eraser_RemovesTiles_AndUndoRestores()
    {
        var map = NewMap();
        map.FillRect(0, 0, 3, 1, 4);
        UndoService.Clear();

        var stroke = new TilemapStroke(map, "Erase Tiles");
        stroke.Line(0, 0, 2, 0, tileId: -1, collision: false);
        stroke.Commit();
        Assert.Equal(0, map.TileCount);

        UndoService.Undo();
        Assert.Equal(3, map.TileCount);
        Assert.Equal(4, map.GetTile(2, 0).TileId);
    }

    [Fact]
    public void BoxFill_ClampsToBounds_AndIsUndoable()
    {
        var map = NewMap(4, 3);
        var stroke = new TilemapStroke(map, "Box Fill Tiles");
        stroke.Rect(5, 5, -2, 1, tileId: 7, collision: false);   // reversed corners, partly outside
        Assert.True(stroke.Commit());

        // x 0..3, y 1..2 → 8 cells; nothing outside the 4×3 grid.
        Assert.Equal(8, map.TileCount);
        Assert.All(map.GetAllTiles(), t => Assert.True(map.InBounds(t.x, t.y)));
        Assert.False(map.TryGetTile(0, 0, out _));

        UndoService.Undo();
        Assert.Equal(0, map.TileCount);
    }

    [Fact]
    public void Paint_OutsideBounds_IsIgnored_AndEmptyStrokeRecordsNothing()
    {
        var map = NewMap(2, 2);
        int before = UndoService.UndoCount;
        var stroke = new TilemapStroke(map, "Paint Tiles");
        stroke.Paint(-1, 0, 1, false);
        stroke.Paint(2, 2, 1, false);
        Assert.False(stroke.Commit());
        Assert.Equal(0, map.TileCount);
        Assert.Equal(before, UndoService.UndoCount);
    }

    [Fact]
    public void LineCells_HasNoGaps()
    {
        var cells = TilemapEditOps.LineCells(0, 0, 5, 2).ToList();
        Assert.Equal((0, 0), cells[0]);
        Assert.Equal((5, 2), cells[^1]);
        for (int i = 1; i < cells.Count; i++)
        {
            Assert.True(Math.Abs(cells[i].x - cells[i - 1].x) <= 1);
            Assert.True(Math.Abs(cells[i].y - cells[i - 1].y) <= 1);
        }
    }

    [Fact]
    public void FillAll_And_ClearAll_AreUndoable()
    {
        var map = NewMap(3, 2);
        Assert.True(TilemapEditOps.FillAll(map, 3, collision: true));
        Assert.Equal(6, map.TileCount);
        Assert.True(map.HasCollisionAt(2, 1));

        Assert.True(TilemapEditOps.ClearAll(map));
        Assert.Equal(0, map.TileCount);

        UndoService.Undo();
        Assert.Equal(6, map.TileCount);
        UndoService.Undo();
        Assert.Equal(0, map.TileCount);
    }

    [Fact]
    public void Resize_DropsOutsideTiles_AndUndoRestoresSizeAndTiles()
    {
        var map = NewMap(4, 4);
        map.SetTile(3, 3, 1);
        map.SetTile(0, 0, 2);
        UndoService.Clear();

        Assert.True(TilemapEditOps.Resize(map, 2, 2));
        Assert.Equal(2, map.Width);
        Assert.Equal(1, map.TileCount);

        UndoService.Undo();
        Assert.Equal(4, map.Width);
        Assert.Equal(4, map.Height);
        Assert.Equal(2, map.TileCount);
        Assert.Equal(1, map.GetTile(3, 3).TileId);
    }

    [Fact]
    public void PaintedTiles_MarkSceneDirty_AndPersistThroughSaveLoad()
    {
        var map = NewMap();
        var stroke = new TilemapStroke(map, "Paint Tiles");
        stroke.Paint(2, 3, 11, collision: true);
        stroke.Commit();
        Assert.True(SceneService.IsDirty);
        Assert.Contains("2,3,11,", map.TilesData);

        var path = Path.Combine(_tempDir, "tiles.scene");
        SceneService.SaveToFile(path);
        SceneService.Clear();
        SceneService.LoadFromFile(path);

        var loaded = SceneService.Root.SelectMany(r => r.Behaviors).OfType<Tilemap>().Single();
        Assert.Equal(11, loaded.GetTile(2, 3).TileId);
        Assert.True(loaded.HasCollisionAt(2, 3));
    }

    [Fact]
    public void PaintTool_IsActiveOnlyForTilemapSelection()
    {
        var map = NewMap();
        var other = new GameObject("Other");
        TilemapPaintTool.Mode = TilePaintMode.Off;
        Assert.False(TilemapPaintTool.TryGetActive(map.gameObject, out _));
        TilemapPaintTool.Mode = TilePaintMode.Brush;
        Assert.True(TilemapPaintTool.TryGetActive(map.gameObject, out var tm));
        Assert.Same(map, tm);
        Assert.False(TilemapPaintTool.TryGetActive(other, out _));
    }

    [Fact]
    public void WorldToGrid_MatchesPlaneHit_ForOffsetMap()
    {
        var map = NewMap();
        map.Transform.Position = new Vector3(-2, 1, 0);
        Assert.Equal((0, 0), map.WorldToGrid(-1.9f, 1.1f));
        Assert.Equal((-1, -1), map.WorldToGrid(-2.1f, 0.9f));
        Assert.Equal((3, 2), map.WorldToGrid(1.5f, 3.5f));
    }

    // ── Snapping ──

    [Theory]
    [InlineData(0.26f, 0.5f, 0.5f)]
    [InlineData(-0.74f, 0.5f, -0.5f)]
    [InlineData(1.3f, 0f, 1.3f)]
    public void Snap_RoundsToStep(float value, float step, float expected)
        => Assert.Equal(expected, SnapUtil.Snap(value, step), 4);

    [Fact]
    public void SnapAngle_Uses15DegreeSteps()
    {
        Assert.Equal(15f, SnapUtil.SnapAngle(9f, 15f), 4);
        Assert.Equal(-45f, SnapUtil.SnapAngle(-50f, 15f), 4);
        Assert.Equal(90f, SnapUtil.SnapAngle(97f, 15f), 4);
    }

    [Fact]
    public void SnapScaleFactor_UsesIncrements_AndNeverCollapses()
    {
        Assert.Equal(1.2f, SnapUtil.SnapScaleFactor(1.23f, 0.1f), 4);
        Assert.Equal(0.1f, SnapUtil.SnapScaleFactor(0.01f, 0.1f), 4);
        Assert.Equal(0.001f, SnapUtil.SnapScaleFactor(0.0001f, 0f), 4);
    }

    [Fact]
    public void SnapActive_CtrlInvertsToggle()
    {
        Assert.True(SnapUtil.IsActive(true, false));
        Assert.False(SnapUtil.IsActive(true, true));
        Assert.True(SnapUtil.IsActive(false, true));
        Assert.False(SnapUtil.IsActive(false, false));
    }

    [Fact]
    public void EditorSettings_SnapDefaults()
    {
        Assert.Equal(15f, EditorSettings.DefaultSceneSnapAngleDegrees);
        Assert.Equal(0.1f, EditorSettings.DefaultSceneSnapScaleIncrement);
        Assert.True(EditorSettings.SceneSnapAngleDegrees > 0f);
        Assert.True(EditorSettings.SceneSnapScaleIncrement > 0f);
    }

    // ── 2D ortho camera math ──

    [Fact]
    public void ZoomAt_KeepsCursorWorldPointFixed()
    {
        var center = new SN.Vector2(0, 0);
        float height = 10f;
        double vw = 800, vh = 600, mx = 700, my = 100;
        var anchor = SceneView2DMath.ScreenToWorld(center, height, mx, my, vw, vh);

        var (c2, h2) = SceneView2DMath.ZoomAt(center, height, anchor, 0.5f);
        Assert.Equal(5f, h2, 4);
        var after = SceneView2DMath.ScreenToWorld(c2, h2, mx, my, vw, vh);
        Assert.Equal(anchor.X, after.X, 3);
        Assert.Equal(anchor.Y, after.Y, 3);
    }

    [Fact]
    public void ZoomAt_ClampsHeight()
    {
        var (_, tiny) = SceneView2DMath.ZoomAt(SN.Vector2.Zero, 1f, SN.Vector2.Zero, 1e-6f);
        var (_, huge) = SceneView2DMath.ZoomAt(SN.Vector2.Zero, 1000f, SN.Vector2.Zero, 1e6f);
        Assert.Equal(SceneView2DMath.MinViewHeight, tiny, 5);
        Assert.Equal(SceneView2DMath.MaxViewHeight, huge, 2);
    }

    [Fact]
    public void PanByPixels_WorldFollowsCursor()
    {
        var center = new SN.Vector2(3, 4);
        // 600 px tall view of 6 units → 0.01 units / px. Dragging right/down moves the camera left/up.
        var moved = SceneView2DMath.PanByPixels(center, 6f, 100, 50, 600);
        Assert.Equal(2f, moved.X, 4);
        Assert.Equal(4.5f, moved.Y, 4);
    }

    [Fact]
    public void Frame_FitsWideAndTallBounds()
    {
        var (c, h) = SceneView2DMath.Frame(new SN.Vector3(-4, -1, 0), new SN.Vector3(4, 1, 0), aspect: 2f, padding: 1f);
        Assert.Equal(0f, c.X, 4);
        Assert.Equal(4f, h, 4);   // width 8 / aspect 2

        var (c2, h2) = SceneView2DMath.Frame(new SN.Vector3(10, 0, 0), new SN.Vector3(12, 6, 0), aspect: 2f, padding: 1f);
        Assert.Equal(11f, c2.X, 4);
        Assert.Equal(3f, c2.Y, 4);
        Assert.Equal(6f, h2, 4);
    }

    [Fact]
    public void GridStep_StaysWithinLineBudget()
    {
        foreach (var h in new[] { 0.1f, 1f, 12f, 250f, 4000f })
        {
            float step = SceneView2DMath.GridStep(h, 60);
            Assert.True(h / step <= 60.5f, $"height {h} step {step}");
        }
    }

    // ── 2D inspector undo ──

    [Fact]
    public void ApplyAtlasSlice_IsUndoable()
    {
        var go = new GameObject("Sprite");
        var sr = new SpriteRenderer();
        go.AddBehavior(sr);
        SceneService.Add(go);
        UndoService.Clear();

        Sprite2DEditOps.ApplyAtlasSlice(sr, 1, 2, 4, 4);
        Assert.Equal(0.25f, sr.UVX, 4);
        Assert.Equal(0.5f, sr.UVY, 4);
        Assert.Equal(0.25f, sr.UVWidth, 4);

        UndoService.Undo();
        Assert.Equal(0f, sr.UVX, 4);
        Assert.Equal(0f, sr.UVY, 4);
        Assert.Equal(1f, sr.UVWidth, 4);
        Assert.Equal(1f, sr.UVHeight, 4);

        UndoService.Redo();
        Assert.Equal(0.25f, sr.UVX, 4);
    }

    [Fact]
    public void AddAndRemoveClip_AreUndoable()
    {
        var go = new GameObject("Hero");
        go.AddBehavior(new SpriteRenderer());
        var anim = new SpriteAnimator();
        go.AddBehavior(anim);
        SceneService.Add(go);
        UndoService.Clear();

        Sprite2DEditOps.AddOrUpdateClip(anim, "run", 0, 4, 10f, true);
        Sprite2DEditOps.AddOrUpdateClip(anim, "idle", 4, 2, 6f, true);
        Assert.Equal(2, anim.GetClips().Count);

        Assert.True(Sprite2DEditOps.RemoveClip(anim, "run"));
        Assert.DoesNotContain(anim.GetClips(), c => c.Name == "run");
        Assert.Contains(anim.GetClips(), c => c.Name == "idle");

        UndoService.Undo();   // un-remove
        Assert.Contains(anim.GetClips(), c => c.Name == "run" && c.FrameCount == 4);

        UndoService.Undo();   // un-add idle
        Assert.DoesNotContain(anim.GetClips(), c => c.Name == "idle");
        Assert.Single(anim.GetClips());

        UndoService.Undo();   // un-add run
        Assert.Empty(anim.GetClips());

        UndoService.Redo();
        Assert.Single(anim.GetClips());
    }

    [Fact]
    public void AddClip_UpdateExisting_UndoRestoresOldValues()
    {
        var go = new GameObject("Hero");
        go.AddBehavior(new SpriteRenderer());
        var anim = new SpriteAnimator();
        go.AddBehavior(anim);
        SceneService.Add(go);
        anim.AddClip("run", 0, 4, 10f, true);
        UndoService.Clear();

        Sprite2DEditOps.AddOrUpdateClip(anim, "run", 8, 6, 12f, true);
        Assert.Equal(6, anim.GetClips().Single().FrameCount);

        UndoService.Undo();
        Assert.Equal(4, anim.GetClips().Single().FrameCount);
    }
}
