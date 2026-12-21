#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Game_Engine.Core;
using Game_Engine.Core.Component;

namespace Game_Engine.Views.Inspector;

/// <summary>Tile paint tools, palette and grid utilities for <see cref="Tilemap"/>.</summary>
sealed class TilemapInspector : ComponentInspector<Tilemap>
{
    const int MaxPaletteTiles = 1024;
    const double PaletteCell = 34;

    static readonly HashSet<string> Hidden = new(StringComparer.Ordinal) { "TilesData", "Width", "Height" };
    protected override IReadOnlyCollection<string> HiddenProperties => Hidden;

    static readonly (TilePaintMode Mode, string Label, string Tip)[] Tools =
    {
        (TilePaintMode.Off, "Off", "Stop painting (normal selection / gizmos)"),
        (TilePaintMode.Brush, "Brush", "Left-drag paints the selected tile (Shift = erase)"),
        (TilePaintMode.Eraser, "Eraser", "Left-drag erases tiles"),
        (TilePaintMode.Box, "Box", "Left-drag a rectangle to fill it (Shift = erase rectangle)"),
        (TilePaintMode.Picker, "Picker", "Click a painted cell to pick its tile id"),
    };

    protected override IEnumerable<Control> BuildChrome(IInspectorHost host, GameObject owner, Tilemap target)
    {
        var root = new StackPanel { Spacing = 6, Margin = new Thickness(0, 2, 0, 6) };

        // ── Tool buttons ──
        var toolButtons = new List<(TilePaintMode, ToggleButton)>();
        var toolRow = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (mode, label, tip) in Tools)
        {
            var tb = new ToggleButton { Content = label, Padding = new Thickness(8, 2), Margin = new Thickness(0, 0, 4, 4) };
            ToolTip.SetTip(tb, tip);
            var m = mode;
            tb.Click += (_, _) =>
            {
                TilemapPaintTool.Mode = m;
                tb.IsChecked = TilemapPaintTool.Mode == m;
            };
            toolButtons.Add((mode, tb));
            toolRow.Children.Add(tb);
        }

        var collision = new CheckBox { Content = "Collision on painted tiles" };
        collision.IsCheckedChanged += (_, _) => TilemapPaintTool.PaintCollision = collision.IsChecked == true;

        var tileId = new NumericUpDown { Minimum = 0, Maximum = 65535, Increment = 1, Width = 110, FormatString = "0" };
        tileId.ValueChanged += (_, e) =>
        {
            if (e.NewValue is decimal d) TilemapPaintTool.SelectedTileId = (int)d;
        };

        var palette = new WrapPanel { Orientation = Orientation.Horizontal };
        var paletteButtons = new List<Button>();
        BuildPalette(target, palette, paletteButtons);

        void Sync()
        {
            foreach (var (mode, tb) in toolButtons)
                tb.IsChecked = TilemapPaintTool.Mode == mode;
            collision.IsChecked = TilemapPaintTool.PaintCollision;
            if ((int)(tileId.Value ?? -1) != TilemapPaintTool.SelectedTileId)
                tileId.Value = TilemapPaintTool.SelectedTileId;
            for (int i = 0; i < paletteButtons.Count; i++)
            {
                bool sel = i == TilemapPaintTool.SelectedTileId;
                paletteButtons[i].BorderBrush = sel ? Brushes.Orange : Brushes.Transparent;
            }
        }
        Sync();
        TilemapPaintTool.Changed += Sync;
        root.DetachedFromVisualTree += (_, _) => TilemapPaintTool.Changed -= Sync;

        root.Children.Add(new TextBlock { Text = "Tile painting (Scene View)", FontWeight = FontWeight.SemiBold });
        root.Children.Add(toolRow);
        root.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Tile id", VerticalAlignment = VerticalAlignment.Center }, tileId, collision
            }
        });
        root.Children.Add(new TextBlock
        {
            Text = "Left-drag in the Scene View to paint (Shift = erase). Right/middle-drag pans. Ctrl+Z undoes a whole stroke.",
            FontSize = 11,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(new ScrollViewer
        {
            MaxHeight = 240,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = palette
        });

        // ── Whole-map utilities ──
        var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8, FontSize = 11 };
        void UpdateCount() => count.Text = $"{target.TileCount} tiles";
        UpdateCount();

        var clear = new Button { Content = "Clear", Padding = new Thickness(8, 2) };
        clear.Click += (_, _) => { TilemapEditOps.ClearAll(target); UpdateCount(); };
        var fillAll = new Button { Content = "Fill All", Padding = new Thickness(8, 2) };
        ToolTip.SetTip(fillAll, "Fill every cell with the selected tile id (and collision flag)");
        fillAll.Click += (_, _) =>
        {
            TilemapEditOps.FillAll(target, TilemapPaintTool.SelectedTileId, TilemapPaintTool.PaintCollision);
            UpdateCount();
        };
        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { clear, fillAll, count } });

        var w = new NumericUpDown { Minimum = 1, Maximum = 4096, Value = target.Width, Width = 100, FormatString = "0" };
        var h = new NumericUpDown { Minimum = 1, Maximum = 4096, Value = target.Height, Width = 100, FormatString = "0" };
        var resize = new Button { Content = "Resize", Padding = new Thickness(8, 2) };
        ToolTip.SetTip(resize, "Change the grid size in cells. Painting is clamped to these bounds; tiles outside are removed (undoable).");
        resize.Click += (_, _) =>
        {
            TilemapEditOps.Resize(target, (int)(w.Value ?? target.Width), (int)(h.Value ?? target.Height));
            w.Value = target.Width;
            h.Value = target.Height;
            UpdateCount();
        };
        root.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "Grid W", VerticalAlignment = VerticalAlignment.Center }, w,
                new TextBlock { Text = "H", VerticalAlignment = VerticalAlignment.Center }, h,
                resize
            }
        });

        yield return root;
    }

    static void BuildPalette(Tilemap target, WrapPanel palette, List<Button> buttons)
    {
        int cols = Math.Max(1, target.Tileset?.Columns ?? target.TilesetColumns);
        int rows = Math.Max(1, target.Tileset?.Rows ?? target.TilesetRows);
        int total = Math.Min(MaxPaletteTiles, cols * rows);

        Bitmap? sheet = TryLoadBitmap(target.TilesetPath);
        int tileW = 0, tileH = 0, spacing = 0, margin = 0;
        if (sheet != null)
        {
            if (target.Tileset != null)
            {
                tileW = target.Tileset.TileWidth;
                tileH = target.Tileset.TileHeight;
                spacing = target.Tileset.Spacing;
                margin = target.Tileset.Margin;
            }
            else
            {
                tileW = sheet.PixelSize.Width / cols;
                tileH = sheet.PixelSize.Height / rows;
            }
            if (tileW <= 0 || tileH <= 0) sheet = null;
        }

        for (int id = 0; id < total; id++)
        {
            int tile = id;
            Control content;
            var crop = sheet != null ? TryCrop(sheet, tile, cols, tileW, tileH, spacing, margin) : null;
            if (crop != null)
            {
                var img = new Image { Source = crop, Stretch = Stretch.Uniform, Width = PaletteCell - 8, Height = PaletteCell - 8 };
                RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.None);
                content = img;
            }
            else
            {
                content = new TextBlock { Text = tile.ToString(), FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            }

            var b = new Button
            {
                Content = content,
                Width = PaletteCell,
                Height = PaletteCell,
                Padding = new Thickness(2),
                Margin = new Thickness(0, 0, 2, 2),
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(b, $"Tile {tile}");
            b.Click += (_, _) =>
            {
                TilemapPaintTool.SelectedTileId = tile;
                if (TilemapPaintTool.Mode is TilePaintMode.Off or TilePaintMode.Eraser or TilePaintMode.Picker)
                    TilemapPaintTool.Mode = TilePaintMode.Brush;
            };
            buttons.Add(b);
            palette.Children.Add(b);
        }
    }

    static CroppedBitmap? TryCrop(Bitmap sheet, int id, int cols, int tileW, int tileH, int spacing, int margin)
    {
        int col = id % cols, row = id / cols;
        int x = margin + col * (tileW + spacing);
        int y = margin + row * (tileH + spacing);
        if (x + tileW > sheet.PixelSize.Width || y + tileH > sheet.PixelSize.Height) return null;
        return new CroppedBitmap(sheet, new PixelRect(x, y, tileW, tileH));
    }

    static Bitmap? TryLoadBitmap(string? path)
    {
        var full = ResolveAssetPath(path);
        if (full == null) return null;
        try { return new Bitmap(full); }
        catch { return null; }
    }

    static string? ResolveAssetPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (Path.IsPathRooted(path)) return File.Exists(path) ? path : null;
            var proj = ProjectService.Current;
            if (proj == null) return File.Exists(path) ? Path.GetFullPath(path) : null;
            var underRoot = Path.GetFullPath(Path.Combine(proj.RootPath, path));
            if (File.Exists(underRoot)) return underRoot;
            if (!string.IsNullOrWhiteSpace(proj.AssetsPath))
            {
                var underAssets = Path.GetFullPath(Path.Combine(proj.AssetsPath, path));
                if (File.Exists(underAssets)) return underAssets;
            }
        }
        catch { /* bad path */ }
        return null;
    }
}
