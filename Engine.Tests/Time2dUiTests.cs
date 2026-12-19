using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class Time2dUiTests : IDisposable
{
    public Time2dUiTests()
    {
        SceneService.Clear();
        Time.Reset();
    }

    public void Dispose()
    {
        Time.Reset();
        SceneService.Clear();
    }

    [Fact]
    public void Time_TimeScaleAndPause_AffectsScaledDeltaOnly()
    {
        Time.Reset();
        Time.timeScale = 0.5f;
        Time.BeginUpdate(0.2);
        Assert.Equal(0.2f, Time.unscaledDeltaTime, 3);
        Assert.Equal(0.1f, Time.deltaTime, 3);
        Assert.Equal(0.1f, Time.time, 3);
        Assert.Equal(0.2f, Time.unscaledTime, 3);

        Time.paused = true;
        Time.BeginUpdate(0.2);
        Assert.Equal(0f, Time.deltaTime, 3);
        Assert.Equal(0.1f, Time.time, 3);
        Assert.Equal(0.4f, Time.unscaledTime, 3);
        Assert.True(Time.IsFrozen);
    }

    [Fact]
    public void SpriteRenderer_RebuildVisual_CreatesXyQuadWithUvs()
    {
        var go = new GameObject("Sprite");
        SceneService.Add(go);
        var sr = new SpriteRenderer { PixelsPerUnit = 100f, UVWidth = 1f, UVHeight = 1f };
        go.AddBehavior(sr);
        sr.RebuildVisual();

        var mf = go.Behaviors.OfType<MeshFilter>().FirstOrDefault();
        var mr = go.Behaviors.OfType<MeshRenderer>().FirstOrDefault();
        Assert.NotNull(mf);
        Assert.NotNull(mr);
        Assert.NotNull(mf!.Mesh);
        Assert.Equal(4, mf.Mesh!.Vertices.Length);
        Assert.NotNull(mf.Mesh.UVs);
        Assert.Equal(0f, mf.Mesh.Vertices[0].Z, 3);
        Assert.False(mr!.Material?.Transparent);
    }

    [Fact]
    public void Tilemap_TilesData_RoundTripsAndBuildsMesh()
    {
        var go = new GameObject("Map");
        SceneService.Add(go);
        var map = new Tilemap { Width = 4, Height = 4, CellSize = 1f };
        go.AddBehavior(map);
        map.SetTile(1, 2, 3, collision: true);
        Assert.Contains("1,2,3", map.TilesData);

        var go2 = new GameObject("Map2");
        SceneService.Add(go2);
        var map2 = new Tilemap { TilesData = map.TilesData };
        go2.AddBehavior(map2);
        map2.PostDeserialize();
        var tile = map2.GetTile(1, 2);
        Assert.Equal(3, tile.TileId);
        Assert.True(tile.HasCollision);
        Assert.NotNull(go2.Behaviors.OfType<MeshFilter>().FirstOrDefault()?.Mesh);
        Assert.True(go2.Behaviors.OfType<MeshFilter>().First()!.Mesh!.Vertices.Length >= 4);
    }

    [Fact]
    public void UILayoutGroup_Vertical_StacksChildren()
    {
        var root = new GameObject("Layout");
        SceneService.Add(root);
        root.AddBehavior(new RectTransform { SizeDeltaX = 200, SizeDeltaY = 300 });
        var layout = new UILayoutGroup { Axis = UILayoutAxis.Vertical, Spacing = 10, Padding = 5, ChildHeight = 40 };
        root.AddBehavior(layout);

        var a = new GameObject("A");
        var b = new GameObject("B");
        root.AddChild(a);
        root.AddChild(b);
        a.AddBehavior(new RectTransform());
        b.AddBehavior(new RectTransform());

        layout.ApplyLayout();
        var ra = a.Behaviors.OfType<RectTransform>().First();
        var rb = b.Behaviors.OfType<RectTransform>().First();
        Assert.Equal(-5f, ra.AnchoredPositionY, 3);
        Assert.Equal(-55f, rb.AnchoredPositionY, 3);
    }

    [Fact]
    public void Canvas_ScreenSpaceCamera_IsScreenSpace()
    {
        var c = new Canvas { RenderMode = CanvasRenderMode.ScreenSpaceCamera };
        Assert.True(c.IsScreenSpace);
        c.RenderMode = CanvasRenderMode.WorldSpace;
        Assert.False(c.IsScreenSpace);
    }
}
