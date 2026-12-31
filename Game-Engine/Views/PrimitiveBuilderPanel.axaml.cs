#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Game_Engine.Core;
using Game_Engine.Core.Building;
using Game_Engine.Core.Component;
using Grid = Avalonia.Controls.Grid;
using Path = System.IO.Path;
using SN = System.Numerics;

namespace Game_Engine.Views;

/// <summary>
/// Project-wide Primitive Block Studio &amp; 3D Structure Builder panel.
/// Mode 1: Create named primitives, paint individual faces or all sides from the project-wide
/// texture palette, configure automatic colliders, and spawn or save single blocks as prefabs.
/// Mode 2: Build houses &amp; 3D structures on a grid using project primitives (Place, Box Fill,
/// Paint, Erase, Rotate, Multi-Floor, Undo/Redo) and export them directly into reusable .prefab files.
/// </summary>
public partial class PrimitiveBuilderPanel : UserControl
{
    PrimitiveLibrary _library = new();
    PrimitiveDefinition? _selectedPrimitive;
    StructureBlueprint _structure = new() { Name = "MyHouse", GridSize = 1f, MergeByMaterial = true };

    BuilderViewportMode _mode = BuilderViewportMode.PaintPrimitive;
    StructureBuildTool _buildTool = StructureBuildTool.Place;
    int _activeYawSteps;
    int _buildLayerY;

    // Active painter brush state
    string _activePaintTexture = "";
    string _activePaintTintHex = "#FFFFFFFF";
    float _activePaintTileU = 1f;
    float _activePaintTileV = 1f;
    float _activePaintRoughness = 0.72f;
    float _activePaintMetallic = 0f;
    bool _activePaintTransparent;
    string _activePaintNormalPath = "";
    string _activePaintRoughnessPath = "";
    string _activePaintEmissivePath = "";
    string _activePaintEmissiveHex = "#000000";
    float _activePaintEmissiveIntensity = 0f;
    float _activePaintUvRotationDeg = 0f;
    float _activePaintOffsetU = 0f;
    float _activePaintOffsetV = 0f;

    // Undo / Redo for 3D structure building
    readonly Stack<StructureBlueprint> _undo = new();
    readonly Stack<StructureBlueprint> _redo = new();

    public PrimitiveBuilderPanel()
    {
        InitializeComponent();

        BtnModePaint.Click += (_, _) => SwitchMode(BuilderViewportMode.PaintPrimitive);
        BtnModeBuild.Click += (_, _) => SwitchMode(BuilderViewportMode.BuildStructure);
        BtnNewPrimitive.Click += (_, _) => OnCreateNewPrimitive();
        BtnSaveLibrary.Click += (_, _) =>
        {
            _library.SaveForProject();
            UpdateStatus($"Saved {_library.Primitives.Count} primitives & {_library.TexturePaths.Count} textures to project library (rev {_library.Revision}).");
        };
        BtnPlaceInScene.Click += (_, _) => OnPlaceActiveInScene();
        BtnSyncToScene.Click += (_, _) => OnSyncLibraryToScene();
        BtnResetCam.Click += (_, _) => Viewport.ResetCameraForMode();
        TxtSearchPrimitives.TextChanged += (_, _) => RebuildPrimitiveList();

        Viewport.PaintFaceClicked += OnPaintFaceClicked;
        Viewport.PlaceBlockRequested += OnPlaceBlock;
        Viewport.BoxFillRequested += OnBoxFill;
        Viewport.EraseBlockRequested += OnEraseBlock;
        Viewport.RepaintBlockRequested += OnRepaintBlock;
        Viewport.EyedropperPicked += id =>
        {
            var found = _library.FindById(id);
            if (found != null)
            {
                _selectedPrimitive = found;
                RebuildPrimitiveList();
                SyncViewport();
                UpdateStatus($"Picked '{found.Name}' as active brush.");
            }
        };

        KeyDown += OnPanelKeyDown;

        AttachedToVisualTree += (_, _) =>
        {
            LoadLibrary();
        };
    }

    void LoadLibrary()
    {
        _library = PrimitiveLibrary.LoadForProject();
        _selectedPrimitive = _library.FindById(_selectedPrimitive?.Id) ?? _library.Primitives.FirstOrDefault();
        if (_selectedPrimitive != null)
            SyncBrushFromFace(_selectedPrimitive.GetFace(PrimitiveFace.Top));
        RefreshAll();
    }

    void SwitchMode(BuilderViewportMode mode)
    {
        _mode = mode;
        Viewport.SetMode(mode);
        BtnModePaint.Classes.Set("pb-accent", mode == BuilderViewportMode.PaintPrimitive);
        BtnModePaint.Classes.Set("pb-btn", mode != BuilderViewportMode.PaintPrimitive);
        BtnModeBuild.Classes.Set("pb-accent", mode == BuilderViewportMode.BuildStructure);
        BtnModeBuild.Classes.Set("pb-btn", mode != BuilderViewportMode.BuildStructure);
        RebuildRightDrawer();
        SyncViewport();
    }

    void OnPanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox)
            return;

        if (_mode != BuilderViewportMode.BuildStructure) return;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Key == Key.Z) { DoUndo(); e.Handled = true; return; }
            if (e.Key == Key.Y) { DoRedo(); e.Handled = true; return; }
        }

        switch (e.Key)
        {
            case Key.R:
                _activeYawSteps = (_activeYawSteps + 1) & 3;
                SyncViewport();
                UpdateStatus($"Rotated active block to {_activeYawSteps * 90}°.");
                e.Handled = true;
                break;
            case Key.E:
                _buildLayerY = Math.Min(32, _buildLayerY + 1);
                SyncViewport();
                RebuildRightDrawer();
                e.Handled = true;
                break;
            case Key.Q:
                _buildLayerY = Math.Max(0, _buildLayerY - 1);
                SyncViewport();
                RebuildRightDrawer();
                e.Handled = true;
                break;
            case Key.D1: SelectTool(StructureBuildTool.Place); e.Handled = true; break;
            case Key.D2: SelectTool(StructureBuildTool.BoxFill); e.Handled = true; break;
            case Key.D3: SelectTool(StructureBuildTool.Paint); e.Handled = true; break;
            case Key.D4: SelectTool(StructureBuildTool.Erase); e.Handled = true; break;
        }
    }

    void SelectTool(StructureBuildTool tool)
    {
        _buildTool = tool;
        Viewport.SetTool(tool);
        RebuildRightDrawer();
    }

    void UpdateStatus(string msg) => TxtStatus.Text = msg;

    void RefreshAll()
    {
        TxtLibrarySummary.Text = $"{_library.Primitives.Count} Primitives · {_library.TexturePaths.Count} Textures · {_structure.Blocks.Count} Built Blocks";
        RebuildPrimitiveList();
        RebuildRightDrawer();
        SyncViewport();
    }

    void SyncViewport()
    {
        Viewport.SetData(_library, _selectedPrimitive, _structure, _selectedPrimitive?.Id ?? "", _activeYawSteps, _buildLayerY);
    }

    void SyncBrushFromFace(FacePaint fp)
    {
        _activePaintTexture = fp.TexturePath ?? "";
        _activePaintTintHex = string.IsNullOrWhiteSpace(fp.TintHex) ? "#FFFFFFFF" : fp.TintHex;
        _activePaintTileU = fp.TileU;
        _activePaintTileV = fp.TileV;
        _activePaintRoughness = fp.Roughness;
        _activePaintMetallic = fp.Metallic;
        _activePaintTransparent = fp.Transparent;
        _activePaintNormalPath = fp.NormalPath ?? "";
        _activePaintRoughnessPath = fp.RoughnessPath ?? "";
        _activePaintEmissivePath = fp.EmissivePath ?? "";
        _activePaintEmissiveHex = string.IsNullOrWhiteSpace(fp.EmissiveHex) ? "#000000" : fp.EmissiveHex;
        _activePaintEmissiveIntensity = fp.EmissiveIntensity;
        _activePaintUvRotationDeg = fp.UvRotationDeg;
        _activePaintOffsetU = fp.OffsetU;
        _activePaintOffsetV = fp.OffsetV;
    }

    // ───────────────────────────── Primitive CRUD & Painting ─────────────────────────────

    void OnCreateNewPrimitive()
    {
        var def = new PrimitiveDefinition
        {
            Name = $"Block {_library.Primitives.Count + 1}",
            Category = "Custom",
            Shape = PrimitiveShape.Cube,
            Collider = PrimitiveColliderKind.Box,
            AllSidesSame = true,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#C8D2E2", _activePaintTexture)
        };
        _library.Primitives.Add(def);
        _selectedPrimitive = def;
        _library.SaveForProject();
        RefreshAll();
        UpdateStatus($"Created new primitive '{def.Name}'.");
    }

    void OnPaintFaceClicked(PrimitiveFace face)
    {
        if (_selectedPrimitive == null) return;
        _selectedPrimitive.EnsureSixFaces();
        var paint = new FacePaint
        {
            TexturePath = _activePaintTexture,
            TintHex = _activePaintTintHex,
            TileU = MathF.Max(0.05f, _activePaintTileU),
            TileV = MathF.Max(0.05f, _activePaintTileV),
            Roughness = _activePaintRoughness,
            Metallic = _activePaintMetallic,
            Transparent = _activePaintTransparent,
            NormalPath = _activePaintNormalPath,
            RoughnessPath = _activePaintRoughnessPath,
            EmissivePath = _activePaintEmissivePath,
            EmissiveHex = _activePaintEmissiveHex,
            EmissiveIntensity = MathF.Max(0f, _activePaintEmissiveIntensity),
            UvRotationDeg = _activePaintUvRotationDeg,
            OffsetU = _activePaintOffsetU,
            OffsetV = _activePaintOffsetV
        };

        if (_selectedPrimitive.AllSidesSame)
        {
            for (int i = 0; i < 6; i++)
                _selectedPrimitive.Faces[i] = paint.Clone();
            UpdateStatus($"Painted ALL sides of '{_selectedPrimitive.Name}'.");
        }
        else
        {
            _selectedPrimitive.Faces[(int)face] = paint;
            UpdateStatus($"Painted {face} face of '{_selectedPrimitive.Name}'.");
        }

        _library.SaveForProject();
        RebuildPrimitiveList();
        SyncViewport();
    }

    // ───────────────────────────── 3D Structure Building Actions ─────────────────────────────

    void PushUndo()
    {
        _undo.Push(_structure.Clone());
        _redo.Clear();
    }

    void DoUndo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(_structure.Clone());
        _structure = _undo.Pop();
        RefreshAll();
        UpdateStatus($"Undo ({_structure.Blocks.Count} blocks).");
    }

    void DoRedo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(_structure.Clone());
        _structure = _redo.Pop();
        RefreshAll();
        UpdateStatus($"Redo ({_structure.Blocks.Count} blocks).");
    }

    void OnPlaceBlock(int x, int y, int z, int yawSteps)
    {
        if (_selectedPrimitive == null) return;
        PushUndo();
        _structure.Blocks.RemoveAll(b => b.X == x && b.Y == y && b.Z == z);
        _structure.Blocks.Add(new PlacedBlock
        {
            PrimitiveId = _selectedPrimitive.Id,
            X = x, Y = y, Z = z,
            YawSteps = yawSteps & 3
        });
        RefreshAll();
        UpdateStatus($"Placed '{_selectedPrimitive.Name}' at ({x}, {y}, {z}).");
    }

    void OnBoxFill(int x0, int y0, int z0, int x1, int y1, int z1, int yawSteps)
    {
        if (_selectedPrimitive == null) return;
        PushUndo();
        int ax0 = Math.Min(x0, x1), ax1 = Math.Max(x0, x1);
        int ay0 = Math.Min(y0, y1), ay1 = Math.Max(y0, y1);
        int az0 = Math.Min(z0, z1), az1 = Math.Max(z0, z1);
        int placed = 0;
        for (int y = ay0; y <= ay1 && placed < 512; y++)
            for (int z = az0; z <= az1 && placed < 512; z++)
                for (int x = ax0; x <= ax1 && placed < 512; x++)
                {
                    _structure.Blocks.RemoveAll(b => b.X == x && b.Y == y && b.Z == z);
                    _structure.Blocks.Add(new PlacedBlock
                    {
                        PrimitiveId = _selectedPrimitive.Id,
                        X = x, Y = y, Z = z,
                        YawSteps = yawSteps & 3
                    });
                    placed++;
                }
        RefreshAll();
        UpdateStatus($"Box-filled {placed} '{_selectedPrimitive.Name}' blocks.");
    }

    void OnEraseBlock(int index)
    {
        if (index < 0 || index >= _structure.Blocks.Count) return;
        PushUndo();
        var b = _structure.Blocks[index];
        _structure.Blocks.RemoveAt(index);
        RefreshAll();
        UpdateStatus($"Erased block at ({b.X}, {b.Y}, {b.Z}).");
    }

    void OnRepaintBlock(int index)
    {
        if (_selectedPrimitive == null || index < 0 || index >= _structure.Blocks.Count) return;
        PushUndo();
        _structure.Blocks[index].PrimitiveId = _selectedPrimitive.Id;
        _structure.Blocks[index].YawSteps = _activeYawSteps;
        RefreshAll();
        UpdateStatus($"Repainted block to '{_selectedPrimitive.Name}'.");
    }

    // ───────────────────────────── Left Primitive List ─────────────────────────────

    void RebuildPrimitiveList()
    {
        PrimitiveListPanel.Children.Clear();
        string filter = (TxtSearchPrimitives.Text ?? "").Trim();

        foreach (var def in _library.Primitives)
        {
            if (filter.Length > 0
                && !def.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !def.Category.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !def.Shape.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            bool sel = ReferenceEquals(def, _selectedPrimitive);
            var topPaint = def.GetFace(PrimitiveFace.Top);
            var bmp = PrimitiveBuilderViewport.TryLoadThumbnail(topPaint.TexturePath);
            Color tint = Color.TryParse(topPaint.TintHex, out var c) ? c : Color.Parse("#C8D2E2");

            var swatch = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(4),
                BorderBrush = new SolidColorBrush(sel ? Color.Parse("#5AB2FF") : Color.Parse("#344B73")),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 8, 0),
                Background = bmp != null ? new ImageBrush(bmp) { Stretch = Stretch.UniformToFill } : new SolidColorBrush(tint)
            };

            var textCol = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            textCol.Children.Add(new TextBlock
            {
                Text = def.Name,
                FontSize = 11.5,
                FontWeight = sel ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = new SolidColorBrush(sel ? Colors.White : Color.Parse("#DCE8FA")),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            textCol.Children.Add(new TextBlock
            {
                Text = $"{def.Shape} · {def.Collider}" + (def.AllSidesSame ? "" : " · Multi-Face"),
                FontSize = 9.5,
                Foreground = new SolidColorBrush(sel ? Color.Parse("#92CCFF") : Color.Parse("#7F97BD"))
            });

            var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*") };
            row.Children.Add(swatch);
            Grid.SetColumn(textCol, 1);
            row.Children.Add(textCol);

            var btn = new Button
            {
                Classes = { "pb-list-item" },
                Content = row,
                Background = sel ? new SolidColorBrush(Color.Parse("#1F345C")) : Brushes.Transparent,
                BorderBrush = sel ? new SolidColorBrush(Color.Parse("#4D90FF")) : Brushes.Transparent
            };
            btn.Click += (_, _) =>
            {
                _selectedPrimitive = def;
                SyncBrushFromFace(def.GetFace(PrimitiveFace.Top));
                RebuildPrimitiveList();
                RebuildRightDrawer();
                SyncViewport();
            };
            PrimitiveListPanel.Children.Add(btn);
        }
    }

    // ───────────────────────────── Right Drawer ─────────────────────────────

    void RebuildRightDrawer()
    {
        RightDrawer.Children.Clear();
        if (_mode == BuilderViewportMode.PaintPrimitive)
            BuildPaintModeDrawer();
        else
            BuildStructureModeDrawer();
    }

    void BuildPaintModeDrawer()
    {
        var def = _selectedPrimitive;
        if (def == null)
        {
            RightDrawer.Children.Add(new TextBlock { Text = "Select or create a primitive on the left.", Classes = { "pb-label" } });
            return;
        }
        def.EnsureSixFaces();

        // 1. Primitive Properties Card
        var propCard = MakeCard(false, "Primitive Definition");
        AddTextRow(propCard, "Name", def.Name, v => { def.Name = string.IsNullOrWhiteSpace(v) ? "Block" : v.Trim(); SaveAndSync(list: true); });
        AddTextRow(propCard, "Category", def.Category, v => { def.Category = v.Trim(); SaveAndSync(list: true); });
        AddComboRow(propCard, "Shape", Enum.GetNames<PrimitiveShape>(), def.Shape.ToString(), v =>
        {
            if (Enum.TryParse<PrimitiveShape>(v, out var s))
            {
                def.Shape = s;
                // Auto-pick best collider & sensible default proportions for the shape
                def.Collider = s is PrimitiveShape.Slope or PrimitiveShape.Stairs or PrimitiveShape.Archway or PrimitiveShape.Cylinder or PrimitiveShape.Cone or PrimitiveShape.Sphere
                    ? PrimitiveColliderKind.Mesh
                    : PrimitiveColliderKind.Box;
                if (s == PrimitiveShape.Slab) { def.SizeX = 1f; def.SizeY = 0.5f; def.SizeZ = 1f; }
                else if (s == PrimitiveShape.Wall) { def.SizeX = 1f; def.SizeY = 1f; def.SizeZ = 0.2f; }
                else if (s == PrimitiveShape.Pillar) { def.SizeX = 0.36f; def.SizeY = 1f; def.SizeZ = 0.36f; }
                else if (s == PrimitiveShape.Cube) { def.SizeX = 1f; def.SizeY = 1f; def.SizeZ = 1f; }
                SaveAndSync(list: true, drawer: true);
            }
        });
        AddFloatRow(propCard, "Size X", def.SizeX, v => { def.SizeX = Math.Clamp(v, 0.05f, 16f); SaveAndSync(); });
        AddFloatRow(propCard, "Size Y", def.SizeY, v => { def.SizeY = Math.Clamp(v, 0.05f, 16f); SaveAndSync(); });
        AddFloatRow(propCard, "Size Z", def.SizeZ, v => { def.SizeZ = Math.Clamp(v, 0.05f, 16f); SaveAndSync(); });
        AddComboRow(propCard, "Auto Collider", Enum.GetNames<PrimitiveColliderKind>(), def.Collider.ToString(), v =>
        {
            if (Enum.TryParse<PrimitiveColliderKind>(v, out var ck)) { def.Collider = ck; SaveAndSync(list: true); }
        });
        AddCheckRow(propCard, "Pass-Through (Door / Walk-Through)", def.IsPassThrough, v => { def.IsPassThrough = v; SaveAndSync(); });

        var actionWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        actionWrap.Children.Add(MakeBtn("Duplicate", () =>
        {
            var copy = def.Clone();
            _library.Primitives.Add(copy);
            _selectedPrimitive = copy;
            SaveAndSync(list: true, drawer: true);
        }));
        actionWrap.Children.Add(MakeBtn("Spawn in Scene", () =>
        {
            PlaceObjectInScene(PrimitiveMeshBuilder.BuildPrimitiveGameObject(def), isStructure: false);
        }));
        actionWrap.Children.Add(MakeBtn("Save as .prefab", () =>
        {
            var (_, rel, _) = PrimitiveMeshBuilder.ExportPrimitiveToPrefab(def);
            UpdateStatus($"Exported primitive prefab → {rel}");
        }));
        var delBtn = new Button { Classes = { "pb-danger" }, Content = "Delete", Margin = new Thickness(0, 0, 4, 4) };
        delBtn.Click += (_, _) =>
        {
            _library.Primitives.Remove(def);
            _selectedPrimitive = _library.Primitives.FirstOrDefault();
            SaveAndSync(list: true, drawer: true);
        };
        actionWrap.Children.Add(delBtn);
        propCard.Children.Add(actionWrap);

        // 2. Face Painter Brush Card
        var brushCard = MakeCard(true, "Paint Brush & Face Mapping");
        AddCheckRow(brushCard, "Paint All 6 Sides Together", def.AllSidesSame, v =>
        {
            def.AllSidesSame = v;
            if (v)
            {
                var src = def.Faces[0].Clone();
                for (int i = 1; i < 6; i++) def.Faces[i] = src.Clone();
            }
            SaveAndSync(list: true, drawer: true);
        });
        AddTextRow(brushCard, "Tint Color Hex", _activePaintTintHex, v => { _activePaintTintHex = v; });

        // Quick color swatches
        var swatches = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var hex in new[] { "#FFFFFFFF", "#9AA4B2", "#A97B50", "#A65346", "#5A9B47", "#7E493B", "#6B7B8C", "#D8C39E", "#9AD8FF", "#3A4252" })
        {
            var sw = new Button
            {
                Width = 24, Height = 22, Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 4),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.Parse(hex)),
                BorderBrush = new SolidColorBrush(string.Equals(hex, _activePaintTintHex, StringComparison.OrdinalIgnoreCase) ? Colors.White : Color.Parse("#31476E")),
                BorderThickness = new Thickness(1.5)
            };
            sw.Click += (_, _) => { _activePaintTintHex = hex; RebuildRightDrawer(); };
            swatches.Children.Add(sw);
        }
        brushCard.Children.Add(swatches);

        AddFloatRow(brushCard, "Tile U", _activePaintTileU, v => _activePaintTileU = Math.Clamp(v, 0.05f, 32f));
        AddFloatRow(brushCard, "Tile V", _activePaintTileV, v => _activePaintTileV = Math.Clamp(v, 0.05f, 32f));
        AddSliderRow(brushCard, "Roughness", _activePaintRoughness, 0.04f, 1f, v => _activePaintRoughness = v);
        AddSliderRow(brushCard, "Metallic", _activePaintMetallic, 0f, 1f, v => _activePaintMetallic = v);
        AddCheckRow(brushCard, "Transparent (Glass)", _activePaintTransparent, v => _activePaintTransparent = v);

        // Extended PBR / UV edits go straight onto the block when all sides share one paint;
        // in multi-face mode they stay on the brush until a face is painted.
        void Edit(Action<FacePaint> apply, bool save = true)
        {
            if (!def.AllSidesSame) return;
            def.EnsureSixFaces();
            foreach (var f in def.Faces) apply(f);
            if (save) SaveAndSync();
        }
        void MapRow(string label, string current, Action<string> setBrush, Action<FacePaint, string> setFace)
        {
            void Set(string v)
            {
                if (string.Equals(v, current, StringComparison.Ordinal)) return;
                current = v;
                setBrush(v);
                Edit(f => setFace(f, v));
            }
            AddMapPathRow(brushCard, label, current, Set, async () =>
            {
                var p = await BrowseMapTextureAsync($"Select {label}");
                if (p == null) return;
                Set(p);
                RebuildRightDrawer();
            });
        }
        void SetUvRotation(float v)
        {
            v = ((v % 360f) + 360f) % 360f;
            if (MathF.Abs(v - _activePaintUvRotationDeg) < 1e-3f) return;
            _activePaintUvRotationDeg = v;
            Edit(f => f.UvRotationDeg = v);
        }

        brushCard.Children.Add(new TextBlock { Text = "PBR Maps & UV Transform", Classes = { "pb-title" }, Margin = new Thickness(0, 6, 0, 4) });
        MapRow("Normal Map", _activePaintNormalPath, v => _activePaintNormalPath = v, (f, v) => f.NormalPath = v);
        MapRow("Roughness Map", _activePaintRoughnessPath, v => _activePaintRoughnessPath = v, (f, v) => f.RoughnessPath = v);
        MapRow("Emissive Map", _activePaintEmissivePath, v => _activePaintEmissivePath = v, (f, v) => f.EmissivePath = v);
        AddTextRow(brushCard, "Emissive Hex", _activePaintEmissiveHex, v =>
        {
            v = string.IsNullOrWhiteSpace(v) ? "#000000" : v.Trim();
            if (v == _activePaintEmissiveHex || !Color.TryParse(v, out _)) return;
            _activePaintEmissiveHex = v;
            Edit(f => f.EmissiveHex = v);
        });
        var glow = AddSliderRow(brushCard, "Emissive Intensity", _activePaintEmissiveIntensity, 0f, 8f, v =>
        {
            _activePaintEmissiveIntensity = v;
            Edit(f => f.EmissiveIntensity = v, save: false);
        });
        // Persist once the drag ends instead of on every tick.
        void CommitGlow() { if (def.AllSidesSame && glow.Tag is true) { glow.Tag = null; SaveAndSync(); } }
        glow.ValueChanged += (_, _) => glow.Tag = true;
        glow.AddHandler(PointerReleasedEvent, (_, _) => CommitGlow(), Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        glow.LostFocus += (_, _) => CommitGlow();
        glow.PointerExited += (_, _) => CommitGlow();

        AddFloatRow(brushCard, "UV Rotation (°)", _activePaintUvRotationDeg, SetUvRotation);
        var rotWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(112, 0, 0, 5) };
        foreach (float deg in new[] { 0f, 90f, 180f, 270f })
        {
            float d = deg;
            var rb = new Button { Classes = { MathF.Abs(_activePaintUvRotationDeg - d) < 0.1f ? "pb-accent" : "pb-pill" }, Height = 23, Content = $"{(int)d}°", Margin = new Thickness(0, 0, 4, 2) };
            rb.Click += (_, _) => { SetUvRotation(d); RebuildRightDrawer(); };
            rotWrap.Children.Add(rb);
        }
        brushCard.Children.Add(rotWrap);
        AddFloatRow(brushCard, "Offset U", _activePaintOffsetU, v =>
        {
            if (MathF.Abs(v - _activePaintOffsetU) < 1e-4f) return;
            _activePaintOffsetU = v;
            Edit(f => f.OffsetU = v);
        });
        AddFloatRow(brushCard, "Offset V", _activePaintOffsetV, v =>
        {
            if (MathF.Abs(v - _activePaintOffsetV) < 1e-4f) return;
            _activePaintOffsetV = v;
            Edit(f => f.OffsetV = v);
        });

        var applyAllBtn = new Button { Classes = { "pb-accent" }, Content = "Apply Brush to ALL 6 Sides", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 4, 0, 6) };
        applyAllBtn.Click += (_, _) =>
        {
            bool prevAll = def.AllSidesSame;
            def.AllSidesSame = true;
            OnPaintFaceClicked(PrimitiveFace.Top);
            def.AllSidesSame = prevAll;
            SaveAndSync(list: true);
        };
        brushCard.Children.Add(applyAllBtn);

        var faceBtns = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (PrimitiveFace f in Enum.GetValues<PrimitiveFace>())
        {
            var fb = new Button { Classes = { "pb-pill" }, Content = f.ToString(), Margin = new Thickness(0, 0, 4, 4) };
            fb.Click += (_, _) =>
            {
                def.AllSidesSame = false;
                OnPaintFaceClicked(f);
                RebuildRightDrawer();
            };
            faceBtns.Children.Add(fb);
        }
        brushCard.Children.Add(faceBtns);

        // 3. Project-Wide Texture Palette Card
        var texCard = MakeCard(false, $"Project Texture Palette ({_library.TexturePaths.Count})");
        var texBtns = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        var addTexBtn = new Button { Classes = { "pb-accent" }, Content = "+ Add Texture…", Margin = new Thickness(0, 0, 5, 4) };
        addTexBtn.Click += async (_, _) => await OnAddProjectTexturesAsync();
        var scanTexBtn = new Button { Classes = { "pb-btn" }, Content = "Scan Assets/", Margin = new Thickness(0, 0, 5, 4) };
        scanTexBtn.Click += (_, _) =>
        {
            int added = _library.ScanProjectTextures();
            _library.SaveForProject();
            RefreshAll();
            UpdateStatus($"Scanned Assets/ — added {added} texture(s) to project palette.");
        };
        var clearTexBtn = new Button { Classes = { "pb-btn" }, Content = "No Texture (Color)", Margin = new Thickness(0, 0, 5, 4) };
        clearTexBtn.Click += (_, _) => { _activePaintTexture = ""; RebuildRightDrawer(); UpdateStatus("Paint brush set to solid color (no texture)."); };
        texBtns.Children.Add(addTexBtn);
        texBtns.Children.Add(scanTexBtn);
        texBtns.Children.Add(clearTexBtn);
        texCard.Children.Add(texBtns);

        var texGrid = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var texPath in _library.TexturePaths)
        {
            bool active = string.Equals(texPath, _activePaintTexture, StringComparison.OrdinalIgnoreCase);
            var bmp = PrimitiveBuilderViewport.TryLoadThumbnail(texPath);
            var tileContent = new StackPanel { Spacing = 2, Width = 66 };
            tileContent.Children.Add(new Border
            {
                Width = 60, Height = 46, CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = bmp != null ? new ImageBrush(bmp) { Stretch = Stretch.UniformToFill } : new SolidColorBrush(Color.Parse("#243352")),
                BorderBrush = new SolidColorBrush(active ? Color.Parse("#59C8FF") : Color.Parse("#2E4266")),
                BorderThickness = new Thickness(active ? 2 : 1)
            });
            tileContent.Children.Add(new TextBlock
            {
                Text = Path.GetFileNameWithoutExtension(texPath),
                FontSize = 9,
                Foreground = new SolidColorBrush(active ? Colors.White : Color.Parse("#9FB4D6")),
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxWidth = 64
            });

            var tileBtn = new Button
            {
                Padding = new Thickness(3),
                Margin = new Thickness(0, 0, 5, 5),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(active ? Color.Parse("#1F3864") : Color.Parse("#172236")),
                BorderBrush = new SolidColorBrush(active ? Color.Parse("#59C8FF") : Color.Parse("#293B5C")),
                BorderThickness = new Thickness(1),
                Content = tileContent
            };
            ToolTip.SetTip(tileBtn, texPath);
            tileBtn.Click += (_, _) =>
            {
                _activePaintTexture = texPath;
                RebuildRightDrawer();
                UpdateStatus($"Selected texture '{Path.GetFileName(texPath)}' — click any face on the 3D block to paint.");
            };
            texGrid.Children.Add(tileBtn);
        }
        if (_library.TexturePaths.Count == 0)
            texCard.Children.Add(new TextBlock { Text = "No textures added yet. Click + Add Texture… or Scan Assets/.", Classes = { "pb-label" }, TextWrapping = TextWrapping.Wrap });
        else
            texCard.Children.Add(texGrid);
    }

    void BuildStructureModeDrawer()
    {
        // 1. Active Build Tools Card
        var toolCard = MakeCard(true, "3D Structure Builder Tools");
        var toolWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var (t, lbl) in new[]
        {
            (StructureBuildTool.Place, "Place (1)"),
            (StructureBuildTool.BoxFill, "Box Fill (2)"),
            (StructureBuildTool.Paint, "Paint (3)"),
            (StructureBuildTool.Erase, "Erase (4)")
        })
        {
            var b = new Button
            {
                Classes = { _buildTool == t ? "pb-accent" : "pb-btn" },
                Content = lbl,
                Margin = new Thickness(0, 0, 5, 4)
            };
            b.Click += (_, _) => SelectTool(t);
            toolWrap.Children.Add(b);
        }
        toolCard.Children.Add(toolWrap);

        var navWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        navWrap.Children.Add(MakeBtn($"Rotate 90° ({_activeYawSteps * 90}°)", () =>
        {
            _activeYawSteps = (_activeYawSteps + 1) & 3;
            SyncViewport();
            RebuildRightDrawer();
        }));
        navWrap.Children.Add(MakeBtn($"Floor Y- ({_buildLayerY})", () => { _buildLayerY = Math.Max(0, _buildLayerY - 1); SyncViewport(); RebuildRightDrawer(); }));
        navWrap.Children.Add(MakeBtn($"Floor Y+ ({_buildLayerY})", () => { _buildLayerY = Math.Min(32, _buildLayerY + 1); SyncViewport(); RebuildRightDrawer(); }));
        navWrap.Children.Add(MakeBtn("Undo", DoUndo));
        navWrap.Children.Add(MakeBtn("Redo", DoRedo));
        toolCard.Children.Add(navWrap);

        // 2. Structure Settings & Templates Card
        var structCard = MakeCard(false, $"Structure Settings ({_structure.Blocks.Count} blocks)");
        AddTextRow(structCard, "Structure Name", _structure.Name, v => _structure.Name = string.IsNullOrWhiteSpace(v) ? "Structure" : v.Trim());
        AddFloatRow(structCard, "Block Size (m)", _structure.GridSize, v => _structure.GridSize = Math.Clamp(v, 0.25f, 8f));
        AddCheckRow(structCard, "Merge Meshes by Material (Fast Prefab)", _structure.MergeByMaterial, v => _structure.MergeByMaterial = v);

        var tplWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        tplWrap.Children.Add(MakeBtn("Starter Room", () => BuildRoomTemplate(withRoof: false)));
        tplWrap.Children.Add(MakeBtn("Starter Cabin", () => BuildRoomTemplate(withRoof: true)));
        var clearBtn = new Button { Classes = { "pb-danger" }, Content = "Clear All", Margin = new Thickness(0, 0, 4, 4) };
        clearBtn.Click += (_, _) => { PushUndo(); _structure.Blocks.Clear(); RefreshAll(); UpdateStatus("Cleared structure."); };
        tplWrap.Children.Add(clearBtn);
        structCard.Children.Add(tplWrap);

        // 3. Export to Prefab & Scene Card
        var expCard = MakeCard(true, "Turn Into Prefab & Place in Scene");
        expCard.Children.Add(new TextBlock
        {
            Text = "Exports all blocks with their painted textures & automatic colliders into a reusable .prefab (ready for scenes or Planet Landmark POIs!).",
            Classes = { "pb-label" },
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var exportPrefabBtn = new Button
        {
            Classes = { "pb-accent" },
            Content = "Export Structure as .prefab",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 30,
            Margin = new Thickness(0, 0, 0, 6)
        };
        exportPrefabBtn.Click += (_, _) => OnExportStructurePrefab();
        expCard.Children.Add(exportPrefabBtn);

        var spawnSceneBtn = new Button
        {
            Classes = { "pb-btn" },
            Content = "Place Built Structure in Open Scene",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 0, 6)
        };
        spawnSceneBtn.Click += (_, _) => OnSpawnStructureInScene();
        expCard.Children.Add(spawnSceneBtn);

        var fileWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        fileWrap.Children.Add(MakeBtn("Save .structure.json", OnSaveStructureBlueprint));
        fileWrap.Children.Add(MakeBtn("Load Structure…", () => _ = OnLoadStructureBlueprintAsync()));
        expCard.Children.Add(fileWrap);
    }

    void BuildRoomTemplate(bool withRoof)
    {
        PushUndo();
        _structure.Blocks.Clear();
        string floorId = _library.FindById("wood_plank")?.Id ?? _library.Primitives[0].Id;
        string wallId = _library.FindById("stone_wall")?.Id ?? floorId;
        string windowId = _library.FindById("glass_pane")?.Id ?? wallId;
        string archId = _library.FindById("door_arch")?.Id ?? wallId;
        string roofId = _library.FindById("roof_slope")?.Id ?? wallId;

        for (int z = -2; z <= 2; z++)
            for (int x = -2; x <= 2; x++)
                _structure.Blocks.Add(new PlacedBlock { PrimitiveId = floorId, X = x, Y = 0, Z = z });

        for (int y = 1; y <= 3; y++)
        {
            for (int x = -2; x <= 2; x++)
            {
                bool isDoor = x == 0 && y <= 2;
                bool isWin = (x == -1 || x == 1) && y == 2;
                if (!isDoor)
                    _structure.Blocks.Add(new PlacedBlock { PrimitiveId = isWin ? windowId : wallId, X = x, Y = y, Z = -2 });
                else if (y == 2)
                    _structure.Blocks.Add(new PlacedBlock { PrimitiveId = archId, X = x, Y = y, Z = -2 });

                _structure.Blocks.Add(new PlacedBlock { PrimitiveId = isWin ? windowId : wallId, X = x, Y = y, Z = 2 });
            }
            for (int z = -1; z <= 1; z++)
            {
                bool isWin = z == 0 && y == 2;
                _structure.Blocks.Add(new PlacedBlock { PrimitiveId = isWin ? windowId : wallId, X = -2, Y = y, Z = z, YawSteps = 1 });
                _structure.Blocks.Add(new PlacedBlock { PrimitiveId = isWin ? windowId : wallId, X = 2, Y = y, Z = z, YawSteps = 1 });
            }
        }

        if (withRoof)
        {
            for (int x = -2; x <= 2; x++)
            {
                _structure.Blocks.Add(new PlacedBlock { PrimitiveId = roofId, X = x, Y = 4, Z = -2, YawSteps = 0 });
                _structure.Blocks.Add(new PlacedBlock { PrimitiveId = roofId, X = x, Y = 4, Z = 2, YawSteps = 2 });
                _structure.Blocks.Add(new PlacedBlock { PrimitiveId = roofId, X = x, Y = 5, Z = -1, YawSteps = 0 });
                _structure.Blocks.Add(new PlacedBlock { PrimitiveId = roofId, X = x, Y = 5, Z = 1, YawSteps = 2 });
                _structure.Blocks.Add(new PlacedBlock { PrimitiveId = floorId, X = x, Y = 5, Z = 0 });
            }
        }

        RefreshAll();
        UpdateStatus($"Built starter {(withRoof ? "cabin" : "room")} ({_structure.Blocks.Count} blocks).");
    }

    void OnExportStructurePrefab()
    {
        if (_structure.Blocks.Count == 0)
        {
            UpdateStatus("Place at least one block before exporting a prefab.");
            return;
        }
        try
        {
            var (_, rel, _) = PrimitiveMeshBuilder.ExportStructureToPrefab(_structure, _library);
            UpdateStatus($"Exported '{_structure.Name}' prefab → {rel} (ready for Scene or Planet POI!).");
        }
        catch (Exception ex)
        {
            UpdateStatus($"Prefab export failed: {ex.Message}");
        }
    }

    void OnSpawnStructureInScene()
    {
        if (_structure.Blocks.Count == 0)
        {
            UpdateStatus("Place at least one block first.");
            return;
        }
        PlaceObjectInScene(PrimitiveMeshBuilder.BuildStructureGameObject(_structure, _library), isStructure: true);
    }

    void OnSaveStructureBlueprint()
    {
        string root = ProjectService.Current?.RootPath ?? Directory.GetCurrentDirectory();
        string dir = Path.Combine(root, "Assets", "Structures");
        Directory.CreateDirectory(dir);
        string safe = string.IsNullOrWhiteSpace(_structure.Name) ? "Structure" : _structure.Name.Trim();
        foreach (char c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
        string abs = Path.Combine(dir, $"{safe}.structure.json");
        _structure.SaveToFile(abs);
        UpdateStatus($"Saved structure blueprint → Assets/Structures/{safe}.structure.json");
    }

    async Task OnLoadStructureBlueprintAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load Structure Blueprint",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("Structure Blueprint") { Patterns = new[] { "*.structure.json", "*.json" } } }
        });
        var abs = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(abs) || !File.Exists(abs)) return;
        try
        {
            PushUndo();
            _structure = StructureBlueprint.LoadFromFile(abs);
            RefreshAll();
            UpdateStatus($"Loaded structure '{_structure.Name}' ({_structure.Blocks.Count} blocks).");
        }
        catch (Exception ex)
        {
            UpdateStatus($"Failed to load structure: {ex.Message}");
        }
    }

    async Task OnAddProjectTexturesAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null) return;

        IStorageFolder? startFolder = null;
        string? root = ProjectService.Current?.RootPath;
        if (!string.IsNullOrWhiteSpace(root))
        {
            string assets = Path.Combine(root, "Assets");
            string dir = Directory.Exists(assets) ? assets : root;
            try { startFolder = await top.StorageProvider.TryGetFolderFromPathAsync(dir); }
            catch { }
        }

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add Textures to Project Primitive Palette",
            AllowMultiple = true,
            SuggestedStartLocation = startFolder,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Image Textures")
                {
                    Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.tga", "*.bmp", "*.webp", "*.psd" }
                }
            }
        });

        int added = 0;
        string? lastAdded = null;
        foreach (var f in files)
        {
            string? abs = f.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(abs)) continue;
            if (_library.AddTexture(abs)) added++;
            lastAdded = PrimitiveLibrary.NormalizeToProjectRelative(abs);
        }

        if (lastAdded != null) _activePaintTexture = lastAdded;
        _library.SaveForProject();
        RefreshAll();
        UpdateStatus(added > 0
            ? $"Added {added} texture(s) to the project-wide palette."
            : "Selected texture is already in the project palette.");
    }

    void OnPlaceActiveInScene()
    {
        bool isStructure = _mode == BuilderViewportMode.BuildStructure && _structure.Blocks.Count > 0;
        if (!isStructure && _selectedPrimitive == null)
        {
            UpdateStatus("Select a primitive or place blocks in 3D Builder first.");
            return;
        }
        var go = isStructure
            ? PrimitiveMeshBuilder.BuildStructureGameObject(_structure, _library)
            : PrimitiveMeshBuilder.BuildPrimitiveGameObject(_selectedPrimitive!);
        PlaceObjectInScene(go, isStructure);
    }

    /// <summary>Adds <paramref name="go"/> to the scene, seated on the nearest planet surface or at the origin.</summary>
    void PlaceObjectInScene(GameObject go, bool isStructure)
    {
        var selected = SelectionService.Current;
        var anchor = selected != null && selected.IsInScene ? selected.Transform.WorldPosition : SN.Vector3.Zero;
        var planet = Game_Engine.Core.Planet.PlanetManipulationApi.FindNearestPlanet(anchor);
        if (planet != null)
        {
            var center = planet.GetWorldCenter();
            var up = SN.Vector3.UnitY;
            var offset = anchor - center;
            if (offset.Length() > planet.Radius * planet.GetWorldRadiusScale() * 0.25f)
                up = SN.Vector3.Normalize(offset);
            else if (PlanetPlayerSpawner.TryGetPlayLodSeedPosition(out var seed)
                     && ReferenceEquals(Game_Engine.Core.Planet.PlanetManipulationApi.FindNearestPlanet(seed), planet))
                up = PlanetSurfaceFrame.NormalizeOr(seed - center, SN.Vector3.UnitY);

            float standR = planet.SampleStandWorldRadius(up);
            if (standR <= 0.1f) standR = planet.Radius * planet.GetWorldRadiusScale();
            // Structures have their base at local y = 0; single blocks at y = -0.5.
            go.Transform.LocalPosition = center + up * (standR + (isStructure ? 0f : 0.5f));
            var rot = TransformUtil.LookRotation(PlanetSurfaceFrame.Transport(-SN.Vector3.UnitZ, up), up);
            go.Transform.LocalRotation = rot; // Euler so the orientation survives scene save/load
        }
        else
        {
            go.Transform.LocalPosition = SN.Vector3.Zero;
        }

        SceneService.Add(go);
        SelectionService.Set(go);
        SelectionService.RequestFrame(go);
        string what = isStructure ? $"'{go.Name}' ({_structure.Blocks.Count} blocks)" : $"'{go.Name}'";
        UpdateStatus(planet != null
            ? $"Placed {what} on the surface of '{planet.gameObject?.Name ?? "Planet"}'."
            : $"Placed {what} in the open scene at (0, 0, 0).");
    }

    void OnSyncLibraryToScene()
    {
        _library.SaveForProject();
        int updated = PrimitiveMeshBuilder.SyncLibraryToScene(_library);
        UpdateStatus(updated > 0
            ? $"Synced library — {updated} placed block(s)/structure(s) updated live in the scene."
            : "No placed Block Studio blocks found in the open scene (0 updated).");
    }

    async Task<string?> BrowseMapTextureAsync(string title)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null) return null;

        IStorageFolder? startFolder = null;
        string? root = ProjectService.Current?.RootPath;
        if (!string.IsNullOrWhiteSpace(root))
        {
            string assets = Path.Combine(root, "Assets");
            string dir = Directory.Exists(assets) ? assets : root;
            try { startFolder = await top.StorageProvider.TryGetFolderFromPathAsync(dir); }
            catch { }
        }

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = startFolder,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Image Textures")
                {
                    Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.tga", "*.bmp", "*.webp", "*.psd" }
                }
            }
        });

        string? abs = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(abs)) return null;
        return PrimitiveLibrary.NormalizeToProjectRelative(abs);
    }

    static void AddMapPathRow(StackPanel parent, string label, string current, Action<string> onChanged, Func<Task> onBrowse)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("112,*,Auto"), Margin = new Thickness(0, 0, 0, 5) };
        row.Children.Add(new TextBlock { Text = label, Classes = { "pb-label" } });
        var tb = new TextBox { Text = current ?? "", PlaceholderText = "(none)" };
        void Commit() => onChanged((tb.Text ?? "").Trim());
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        Grid.SetColumn(tb, 1);
        row.Children.Add(tb);

        var browse = new Button { Classes = { "pb-btn" }, Content = "Browse", Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(7, 0) };
        ToolTip.SetTip(browse, $"Browse {label}");
        browse.Click += async (_, _) => await onBrowse();
        Grid.SetColumn(browse, 2);
        row.Children.Add(browse);

        parent.Children.Add(row);
    }

    void SaveAndSync(bool list = false, bool drawer = false)
    {
        _library.SaveForProject();
        if (list) RebuildPrimitiveList();
        if (drawer) RebuildRightDrawer();
        SyncViewport();
    }

    // ───────────────────────────── UI Helpers ─────────────────────────────

    StackPanel MakeCard(bool accent, string title)
    {
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(new TextBlock { Text = title, Classes = { "pb-title" } });
        RightDrawer.Children.Add(new Border
        {
            Classes = { accent ? "pb-card-accent" : "pb-card" },
            Child = stack
        });
        return stack;
    }

    static Button MakeBtn(string text, Action onClick)
    {
        var b = new Button { Classes = { "pb-btn" }, Content = text, Margin = new Thickness(0, 0, 5, 4) };
        b.Click += (_, _) => onClick();
        return b;
    }

    static void AddCheckRow(StackPanel parent, string label, bool current, Action<bool> onChanged)
    {
        var cb = new CheckBox { Content = label, IsChecked = current, Margin = new Thickness(0, 1, 0, 3) };
        cb.IsCheckedChanged += (_, _) => onChanged(cb.IsChecked == true);
        parent.Children.Add(cb);
    }

    static void AddTextRow(StackPanel parent, string label, string current, Action<string> onChanged)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("112,*"), Margin = new Thickness(0, 0, 0, 5) };
        row.Children.Add(new TextBlock { Text = label, Classes = { "pb-label" } });
        var tb = new TextBox { Text = current ?? "" };
        void Commit() => onChanged(tb.Text ?? "");
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        Grid.SetColumn(tb, 1);
        row.Children.Add(tb);
        parent.Children.Add(row);
    }

    static void AddFloatRow(StackPanel parent, string label, float current, Action<float> onChanged)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("112,*"), Margin = new Thickness(0, 0, 0, 5) };
        row.Children.Add(new TextBlock { Text = label, Classes = { "pb-label" } });
        var tb = new TextBox { Text = current.ToString("0.###", CultureInfo.InvariantCulture) };
        void Commit()
        {
            if (float.TryParse(tb.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v))
                onChanged(v);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        Grid.SetColumn(tb, 1);
        row.Children.Add(tb);
        parent.Children.Add(row);
    }

    static Slider AddSliderRow(StackPanel parent, string label, float current, float min, float max, Action<float> onChanged)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("112,*,42"), Margin = new Thickness(0, 0, 0, 4) };
        row.Children.Add(new TextBlock { Text = label, Classes = { "pb-label" } });
        var txt = new TextBlock { Text = current.ToString("0.##", CultureInfo.InvariantCulture), FontSize = 10.5, Foreground = new SolidColorBrush(Color.Parse("#B5CAEC")), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var sl = new Slider { Minimum = min, Maximum = max, Value = Math.Clamp(current, min, max), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        sl.ValueChanged += (_, e) => { float v = (float)e.NewValue; txt.Text = v.ToString("0.##", CultureInfo.InvariantCulture); onChanged(v); };
        Grid.SetColumn(sl, 1);
        Grid.SetColumn(txt, 2);
        row.Children.Add(sl);
        row.Children.Add(txt);
        parent.Children.Add(row);
        return sl;
    }

    static void AddComboRow(StackPanel parent, string label, string[] options, string current, Action<string> onChanged)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("112,*"), Margin = new Thickness(0, 0, 0, 5) };
        row.Children.Add(new TextBlock { Text = label, Classes = { "pb-label" } });
        var cmb = new ComboBox { ItemsSource = options, HorizontalAlignment = HorizontalAlignment.Stretch };
        int idx = Array.FindIndex(options, o => string.Equals(o, current, StringComparison.OrdinalIgnoreCase));
        cmb.SelectedIndex = idx >= 0 ? idx : 0;
        cmb.SelectionChanged += (_, _) => { if (cmb.SelectedItem is string s) onChanged(s); };
        Grid.SetColumn(cmb, 1);
        row.Children.Add(cmb);
        parent.Children.Add(row);
    }
}
