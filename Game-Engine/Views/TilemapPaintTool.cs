#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;

namespace Game_Engine.Views;

public enum TilePaintMode { Off, Brush, Eraser, Box, Picker }

/// <summary>
/// Editor state for Scene View tile painting (shared by the Tilemap inspector, the Scene toolbar
/// and <see cref="SceneView"/>). Painting is active while a Tilemap is selected and Mode ≠ Off.
/// </summary>
public static class TilemapPaintTool
{
    static TilePaintMode s_mode = TilePaintMode.Off;
    static int s_tileId;
    static bool s_collision;
    static bool s_boxErase;

    /// <summary>Raised whenever mode, tile id or collision flag changes.</summary>
    public static event Action? Changed;

    public static TilePaintMode Mode
    {
        get => s_mode;
        set { if (s_mode == value) return; s_mode = value; Raise(); }
    }

    public static int SelectedTileId
    {
        get => s_tileId;
        set { value = Math.Max(0, value); if (s_tileId == value) return; s_tileId = value; Raise(); }
    }

    /// <summary>Collision flag written into painted tiles.</summary>
    public static bool PaintCollision
    {
        get => s_collision;
        set { if (s_collision == value) return; s_collision = value; Raise(); }
    }

    /// <summary>When true the Box tool erases the rectangle instead of filling it.</summary>
    public static bool BoxErase
    {
        get => s_boxErase;
        set { if (s_boxErase == value) return; s_boxErase = value; Raise(); }
    }

    static void Raise()
    {
        Changed?.Invoke();
        SceneService.RequestFrame();
    }

    /// <summary>The Tilemap on <paramref name="go"/> when painting is enabled for it.</summary>
    public static bool TryGetActive(GameObject? go, out Tilemap tilemap)
    {
        tilemap = null!;
        if (s_mode == TilePaintMode.Off || go == null) return false;
        var tm = go.Behaviors.OfType<Tilemap>().FirstOrDefault();
        if (tm == null) return false;
        tilemap = tm;
        return true;
    }

    public static TileData MakeTile(int tileId, bool collision)
        => new() { TileId = tileId, Color = Avalonia.Media.Colors.White, HasCollision = collision };
}

/// <summary>
/// One undoable paint gesture. Records the original contents of every touched cell the first time
/// it changes; <see cref="Commit"/> pushes a single undo step that restores/reapplies them.
/// </summary>
public sealed class TilemapStroke
{
    readonly Tilemap _map;
    readonly string _label;
    readonly Dictionary<(int x, int y), TileData?> _before = new();
    bool _committed;

    public TilemapStroke(Tilemap map, string label)
    {
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _label = string.IsNullOrWhiteSpace(label) ? "Paint Tiles" : label;
    }

    public Tilemap Map => _map;
    public int TouchedCellCount => _before.Count;

    public void Paint(int x, int y, int tileId, bool collision)
    {
        if (!_map.InBounds(x, y) || tileId < 0) return;
        var tile = TilemapPaintTool.MakeTile(tileId, collision);
        if (_map.TryGetTile(x, y, out var cur) && SameTile(cur, tile)) return;
        Remember(x, y);
        _map.ApplyTiles(new (int, int, TileData?)[] { (x, y, tile) });
    }

    public void Erase(int x, int y)
    {
        if (!_map.TryGetTile(x, y, out _)) return;
        Remember(x, y);
        _map.ApplyTiles(new (int, int, TileData?)[] { (x, y, null) });
    }

    /// <summary>Paint (or erase when <paramref name="tileId"/> &lt; 0) every cell on the segment between two cells.</summary>
    public void Line(int x0, int y0, int x1, int y1, int tileId, bool collision)
    {
        foreach (var (x, y) in TilemapEditOps.LineCells(x0, y0, x1, y1))
        {
            if (tileId < 0) Erase(x, y);
            else Paint(x, y, tileId, collision);
        }
    }

    /// <summary>Fill (or erase when <paramref name="tileId"/> &lt; 0) the rectangle between two corner cells, clamped to the map.</summary>
    public void Rect(int ax, int ay, int bx, int by, int tileId, bool collision)
    {
        if (!TilemapEditOps.ClampRect(_map, ax, ay, bx, by, out int minX, out int minY, out int maxX, out int maxY))
            return;
        var changes = new List<(int, int, TileData?)>();
        TileData? tile = tileId >= 0 ? TilemapPaintTool.MakeTile(tileId, collision) : null;
        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                bool has = _map.TryGetTile(x, y, out var cur);
                if (tile is { } t ? has && SameTile(cur, t) : !has) continue;
                Remember(x, y);
                changes.Add((x, y, tile));
            }
        }
        if (changes.Count > 0) _map.ApplyTiles(changes);
    }

    /// <summary>Push one undo step for everything this stroke changed. Returns false when nothing changed.</summary>
    public bool Commit()
    {
        if (_committed) return false;
        _committed = true;
        if (_before.Count == 0) return false;

        var before = _before.Select(kv => (kv.Key.x, kv.Key.y, kv.Value)).ToArray();
        var after = _before.Keys.Select(k => (k.x, k.y, _map.TryGetTile(k.x, k.y, out var t) ? t : (TileData?)null)).ToArray();
        var map = _map;
        TilemapEditOps.RecordApplied(_label, map, before, after);
        return true;
    }

    void Remember(int x, int y)
    {
        if (_before.ContainsKey((x, y))) return;
        _before[(x, y)] = _map.TryGetTile(x, y, out var t) ? t : null;
    }

    internal static bool SameTile(in TileData a, in TileData b)
        => a.TileId == b.TileId && a.HasCollision == b.HasCollision && a.Color == b.Color
           && a.Flip == b.Flip && a.Rotation == b.Rotation;
}

/// <summary>Undoable whole-map edits plus small grid helpers (no UI/GL dependencies).</summary>
public static class TilemapEditOps
{
    /// <summary>Apply edits, rebuild the tile mesh so the editor shows them immediately.</summary>
    public static void Apply(Tilemap map, IEnumerable<(int x, int y, TileData? tile)> changes)
    {
        map.ApplyTiles(changes);
        map.RebuildMesh();
    }

    /// <summary>Record an already-applied change set (before → after) as one undo step.</summary>
    internal static void RecordApplied(string label, Tilemap map,
        (int x, int y, TileData? tile)[] before, (int x, int y, TileData? tile)[] after)
    {
        map.RebuildMesh();
        if (UndoService.IsExecuting)
        {
            SceneService.NotifyChanged();
            return;
        }
        UndoService.RecordAction(label, () => Apply(map, before), () => Apply(map, after));
    }

    /// <summary>Clear every tile (undoable).</summary>
    public static bool ClearAll(Tilemap map)
    {
        var before = map.GetAllTiles().Where(t => t.tile.TileId >= 0)
            .Select(t => (t.x, t.y, (TileData?)t.tile)).ToArray();
        if (before.Length == 0) return false;
        var after = before.Select(b => (b.x, b.y, (TileData?)null)).ToArray();
        map.ApplyTiles(after);
        RecordApplied("Clear Tiles", map, before, after);
        return true;
    }

    /// <summary>Fill the whole Width × Height grid with one tile (undoable).</summary>
    public static bool FillAll(Tilemap map, int tileId, bool collision)
    {
        if (map.Width <= 0 || map.Height <= 0 || tileId < 0) return false;
        var stroke = new TilemapStroke(map, "Fill All Tiles");
        stroke.Rect(0, 0, map.Width - 1, map.Height - 1, tileId, collision);
        return stroke.Commit();
    }

    /// <summary>Change grid size; tiles that fall outside the new bounds are removed. Undo restores size and tiles.</summary>
    public static bool Resize(Tilemap map, int width, int height)
    {
        width = Math.Clamp(width, 1, 4096);
        height = Math.Clamp(height, 1, 4096);
        int oldW = map.Width, oldH = map.Height;
        if (oldW == width && oldH == height) return false;

        var dropped = map.GetAllTiles()
            .Where(t => t.tile.TileId >= 0 && (t.x < 0 || t.y < 0 || t.x >= width || t.y >= height))
            .Select(t => (t.x, t.y, (TileData?)t.tile)).ToArray();
        var cleared = dropped.Select(d => (d.x, d.y, (TileData?)null)).ToArray();

        void ToNew()
        {
            map.Width = width; map.Height = height;
            Apply(map, cleared);
        }
        void ToOld()
        {
            map.Width = oldW; map.Height = oldH;
            Apply(map, dropped);
        }

        if (UndoService.IsExecuting) { ToNew(); SceneService.NotifyChanged(); return true; }
        UndoService.RecordAction("Resize Tilemap", ToOld, ToNew, executeNow: true);
        return true;
    }

    /// <summary>Normalize two corner cells and clamp to the map. False when the rectangle misses the grid.</summary>
    public static bool ClampRect(Tilemap map, int ax, int ay, int bx, int by,
        out int minX, out int minY, out int maxX, out int maxY)
    {
        minX = Math.Max(0, Math.Min(ax, bx));
        minY = Math.Max(0, Math.Min(ay, by));
        maxX = Math.Min(map.Width - 1, Math.Max(ax, bx));
        maxY = Math.Min(map.Height - 1, Math.Max(ay, by));
        return minX <= maxX && minY <= maxY;
    }

    /// <summary>Bresenham cells from (x0,y0) to (x1,y1) inclusive, so fast drags leave no gaps.</summary>
    public static IEnumerable<(int x, int y)> LineCells(int x0, int y0, int x1, int y1)
    {
        int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
        int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
        int err = dx + dy;
        while (true)
        {
            yield return (x0, y0);
            if (x0 == x1 && y0 == y1) yield break;
            int e2 = 2 * err;
            if (e2 >= dy) { err += dy; x0 += sx; }
            if (e2 <= dx) { err += dx; y0 += sy; }
        }
    }
}
