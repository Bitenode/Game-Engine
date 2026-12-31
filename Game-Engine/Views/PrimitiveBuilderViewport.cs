#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Game_Engine.Core.Building;
using SN = System.Numerics;

namespace Game_Engine.Views;

public enum BuilderViewportMode { PaintPrimitive, BuildStructure }
public enum StructureBuildTool { Place, BoxFill, Paint, Erase }

/// <summary>
/// Interactive 3D perspective viewport for both the Primitive Painter (click any of the 6 faces
/// on a 3D block to paint it) and the 3D Structure Builder (place, box-fill, rotate, paint,
/// and erase primitives on a 3D grid to build houses &amp; export prefabs).
/// </summary>
public sealed class PrimitiveBuilderViewport : Control
{
    BuilderViewportMode _mode = BuilderViewportMode.PaintPrimitive;
    StructureBuildTool _tool = StructureBuildTool.Place;

    PrimitiveLibrary _library = new();
    PrimitiveDefinition? _paintTarget;
    StructureBlueprint _structure = new();
    string _activePrimitiveId = "";
    int _activeYawSteps;
    int _buildLayerY;

    // 3D Orbit Camera
    SN.Vector3 _target = new(0, 0.5f, 0);
    double _yawDeg = -38.0;
    double _pitchDeg = 28.0;
    double _distance = 3.6;
    const double FovDeg = 46.0;

    // Hover & Drag state
    bool _orbiting;
    bool _panning;
    Point _lastPointer;
    Point _pressStart;
    bool _rightDragged;

    PrimitiveFace? _hoveredPaintFace;
    (int X, int Y, int Z)? _hoveredPlaceCell;
    int _hoveredBlockIndex = -1;
    (int X, int Y, int Z)? _boxFillStart;

    // Cached small UI preview bitmaps keyed by resolved absolute texture path
    static readonly Dictionary<string, Bitmap?> s_texThumbCache = new(StringComparer.OrdinalIgnoreCase);

    public event Action<PrimitiveFace>? PaintFaceClicked;
    public event Action<int, int, int, int>? PlaceBlockRequested;
    public event Action<int, int, int, int, int, int, int>? BoxFillRequested;
    public event Action<int>? EraseBlockRequested;
    public event Action<int>? RepaintBlockRequested;
    public event Action<string>? EyedropperPicked;

    public PrimitiveBuilderViewport()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    public void SetMode(BuilderViewportMode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        _boxFillStart = null;
        _hoveredPaintFace = null;
        _hoveredPlaceCell = null;
        _hoveredBlockIndex = -1;
        ResetCameraForMode();
        InvalidateVisual();
    }

    public void ResetCameraForMode()
    {
        if (_mode == BuilderViewportMode.PaintPrimitive)
        {
            _target = SN.Vector3.Zero;
            _yawDeg = -38.0;
            _pitchDeg = 26.0;
            _distance = 3.1;
        }
        else
        {
            _target = new SN.Vector3(0, Math.Max(1.0f, _buildLayerY), 0);
            _yawDeg = -38.0;
            _pitchDeg = 32.0;
            _distance = 13.5;
        }
        InvalidateVisual();
    }

    public void SetTool(StructureBuildTool tool)
    {
        _tool = tool;
        _boxFillStart = null;
        InvalidateVisual();
    }

    public void SetData(
        PrimitiveLibrary library,
        PrimitiveDefinition? paintTarget,
        StructureBlueprint structure,
        string activePrimitiveId,
        int yawSteps,
        int buildLayerY)
    {
        _library = library;
        _paintTarget = paintTarget;
        _structure = structure;
        _activePrimitiveId = activePrimitiveId;
        _activeYawSteps = yawSteps & 3;
        _buildLayerY = buildLayerY;
        InvalidateVisual();
    }

    public static Bitmap? TryLoadThumbnail(string? storedTexPath)
    {
        if (string.IsNullOrWhiteSpace(storedTexPath)) return null;
        string abs = PrimitiveLibrary.ResolveAbsolutePath(storedTexPath);
        if (string.IsNullOrWhiteSpace(abs)) return null;
        if (s_texThumbCache.TryGetValue(abs, out var cached)) return cached;

        Bitmap? bmp = null;
        try
        {
            if (System.IO.File.Exists(abs)
                && new System.IO.FileInfo(abs).Length > 0)
            {
                string ext = System.IO.Path.GetExtension(abs).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif")
                {
                    // Probe with SKCodec first: Avalonia.Skia's Bitmap.DecodeToWidth throws a
                    // NullReferenceException when SKCodec.Create returns null on an unsupported/corrupt file.
                    using var codec = SkiaSharp.SKCodec.Create(abs);
                    if (codec != null && codec.Info.Width > 0 && codec.Info.Height > 0)
                    {
                        using var fs = System.IO.File.OpenRead(abs);
                        bmp = Bitmap.DecodeToWidth(fs, 96);
                    }
                }
                else if (ext is ".tga" or ".targa" or ".psd" or ".psb")
                {
                    var tex = Game_Engine.Core.Texture2D.FromFile(abs);
                    if (tex != null && tex.Width > 0 && tex.Height > 0 && tex.Rgba != null && tex.Rgba.Length >= tex.Width * tex.Height * 4)
                    {
                        int tw = Math.Min(96, tex.Width);
                        int th = Math.Max(1, (int)Math.Round(tex.Height * (tw / (double)tex.Width)));
                        var wb = new WriteableBitmap(
                            new Avalonia.PixelSize(tw, th),
                            new Avalonia.Vector(96, 96),
                            Avalonia.Platform.PixelFormat.Rgba8888,
                            Avalonia.Platform.AlphaFormat.Unpremul);
                        using var fb = wb.Lock();
                        unsafe
                        {
                            byte* dst = (byte*)fb.Address;
                            int stride = fb.RowBytes;
                            for (int y = 0; y < th; y++)
                            {
                                int sy = Math.Min(tex.Height - 1, (int)((y + 0.5) * tex.Height / th));
                                byte* row = dst + y * stride;
                                for (int x = 0; x < tw; x++)
                                {
                                    int sx = Math.Min(tex.Width - 1, (int)((x + 0.5) * tex.Width / tw));
                                    int si = (sy * tex.Width + sx) * 4;
                                    int di = x * 4;
                                    row[di + 0] = tex.Rgba[si + 0];
                                    row[di + 1] = tex.Rgba[si + 1];
                                    row[di + 2] = tex.Rgba[si + 2];
                                    row[di + 3] = tex.Rgba[si + 3];
                                }
                            }
                        }
                        bmp = wb;
                    }
                }
            }
        }
        catch { bmp = null; }
        s_texThumbCache[abs] = bmp;
        return bmp;
    }

    // ───────────────────────────── 3D Camera ─────────────────────────────

    readonly struct Cam
    {
        public readonly SN.Vector3 Pos, Fwd, Right, Up;
        public readonly double Focal, Cx, Cy;
        public Cam(SN.Vector3 pos, SN.Vector3 fwd, SN.Vector3 right, SN.Vector3 up, double focal, double cx, double cy)
        { Pos = pos; Fwd = fwd; Right = right; Up = up; Focal = focal; Cx = cx; Cy = cy; }

        public bool Project(SN.Vector3 w, out Point s, out float depth)
        {
            var r = w - Pos;
            depth = SN.Vector3.Dot(r, Fwd);
            if (depth <= 0.05f) { s = default; return false; }
            double inv = Focal / depth;
            s = new Point(Cx + SN.Vector3.Dot(r, Right) * inv, Cy - SN.Vector3.Dot(r, Up) * inv);
            return true;
        }

        public SN.Vector3 Ray(Point pt)
        {
            double nx = (pt.X - Cx) / Focal;
            double ny = -(pt.Y - Cy) / Focal;
            return SN.Vector3.Normalize(Fwd + Right * (float)nx + Up * (float)ny);
        }
    }

    Cam BuildCamera()
    {
        double w = Math.Max(200, Bounds.Width);
        double h = Math.Max(200, Bounds.Height);
        double yaw = _yawDeg * (Math.PI / 180.0);
        double pitch = Math.Clamp(_pitchDeg, -88.0, 88.0) * (Math.PI / 180.0);
        var off = new SN.Vector3(
            (float)(Math.Cos(pitch) * Math.Sin(yaw) * _distance),
            (float)(Math.Sin(pitch) * _distance),
            (float)(Math.Cos(pitch) * Math.Cos(yaw) * _distance));
        var pos = _target + off;
        var fwd = SN.Vector3.Normalize(_target - pos);
        var worldUp = MathF.Abs(fwd.Y) > 0.995f ? SN.Vector3.UnitZ : SN.Vector3.UnitY;
        var right = SN.Vector3.Normalize(SN.Vector3.Cross(fwd, worldUp));
        var up = SN.Vector3.Normalize(SN.Vector3.Cross(right, fwd));
        double focal = (Math.Min(w, h) * 0.5) / Math.Tan((FovDeg * 0.5) * (Math.PI / 180.0));
        return new Cam(pos, fwd, right, up, focal, w * 0.5, h * 0.5);
    }

    // ───────────────────────────── Ray Picking ─────────────────────────────

    static bool RayAabb(SN.Vector3 ro, SN.Vector3 rd, SN.Vector3 bmin, SN.Vector3 bmax, out float tHit, out PrimitiveFace hitFace)
    {
        tHit = 0f;
        hitFace = PrimitiveFace.Top;
        float tmin = 0.001f, tmax = 1e6f;
        PrimitiveFace enterFace = PrimitiveFace.Top;

        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? ro.X : (axis == 1 ? ro.Y : ro.Z);
            float d = axis == 0 ? rd.X : (axis == 1 ? rd.Y : rd.Z);
            float mn = axis == 0 ? bmin.X : (axis == 1 ? bmin.Y : bmin.Z);
            float mx = axis == 0 ? bmax.X : (axis == 1 ? bmax.Y : bmax.Z);
            if (MathF.Abs(d) < 1e-6f)
            {
                if (o < mn || o > mx) return false;
            }
            else
            {
                float inv = 1f / d;
                float t1 = (mn - o) * inv;
                float t2 = (mx - o) * inv;
                PrimitiveFace f1 = axis == 0 ? PrimitiveFace.Left : (axis == 1 ? PrimitiveFace.Bottom : PrimitiveFace.Front);
                PrimitiveFace f2 = axis == 0 ? PrimitiveFace.Right : (axis == 1 ? PrimitiveFace.Top : PrimitiveFace.Back);
                if (t1 > t2) { (t1, t2) = (t2, t1); (f1, f2) = (f2, f1); }
                if (t1 > tmin) { tmin = t1; enterFace = f1; }
                if (t2 < tmax) tmax = t2;
                if (tmin > tmax) return false;
            }
        }
        tHit = tmin;
        hitFace = enterFace;
        return true;
    }

    static (int dx, int dy, int dz) FaceOffset(PrimitiveFace f) => f switch
    {
        PrimitiveFace.Top => (0, 1, 0),
        PrimitiveFace.Bottom => (0, -1, 0),
        PrimitiveFace.Front => (0, 0, -1),
        PrimitiveFace.Back => (0, 0, 1),
        PrimitiveFace.Left => (-1, 0, 0),
        PrimitiveFace.Right => (1, 0, 0),
        _ => (0, 1, 0)
    };

    void UpdateHover(Point pt)
    {
        var cam = BuildCamera();
        var rd = cam.Ray(pt);

        if (_mode == BuilderViewportMode.PaintPrimitive)
        {
            _hoveredPaintFace = null;
            if (_paintTarget != null)
            {
                float hx = MathF.Max(0.1f, _paintTarget.SizeX) * 0.5f;
                float hy = MathF.Max(0.1f, _paintTarget.SizeY) * 0.5f;
                float hz = MathF.Max(0.1f, _paintTarget.SizeZ) * 0.5f;
                if (RayAabb(cam.Pos, rd, new(-hx, -hy, -hz), new(hx, hy, hz), out _, out var f))
                    _hoveredPaintFace = f;
            }
            return;
        }

        // Build Structure mode: raycast against all placed blocks first, then build layer floor plane
        int bestIdx = -1;
        float bestT = float.PositiveInfinity;
        PrimitiveFace bestFace = PrimitiveFace.Top;

        var blocks = _structure.Blocks;
        for (int i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            var bmin = new SN.Vector3(b.X - 0.5f, b.Y, b.Z - 0.5f);
            var bmax = new SN.Vector3(b.X + 0.5f, b.Y + 1f, b.Z + 0.5f);
            if (RayAabb(cam.Pos, rd, bmin, bmax, out float t, out var face) && t < bestT)
            {
                bestT = t;
                bestIdx = i;
                bestFace = face;
            }
        }

        _hoveredBlockIndex = bestIdx;
        if (bestIdx >= 0)
        {
            var hb = blocks[bestIdx];
            var (dx, dy, dz) = FaceOffset(bestFace);
            _hoveredPlaceCell = (hb.X + dx, Math.Max(0, hb.Y + dy), hb.Z + dz);
        }
        else if (MathF.Abs(rd.Y) > 1e-4f)
        {
            float planeY = _buildLayerY;
            float tPlane = (planeY - cam.Pos.Y) / rd.Y;
            if (tPlane > 0.1f && tPlane < 180f)
            {
                var hit = cam.Pos + rd * tPlane;
                int gx = (int)MathF.Round(hit.X);
                int gz = (int)MathF.Round(hit.Z);
                if (Math.Abs(gx) <= 24 && Math.Abs(gz) <= 24)
                    _hoveredPlaceCell = (gx, _buildLayerY, gz);
                else
                    _hoveredPlaceCell = null;
            }
            else
                _hoveredPlaceCell = null;
        }
        else
        {
            _hoveredPlaceCell = null;
        }
    }

    // ───────────────────────────── Pointer Events ─────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var pt = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        var mods = e.KeyModifiers;
        _lastPointer = pt;
        _pressStart = pt;
        _rightDragged = false;

        if (props.IsRightButtonPressed)
        {
            _orbiting = true;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (props.IsMiddleButtonPressed)
        {
            UpdateHover(pt);
            if (_mode == BuilderViewportMode.BuildStructure && _hoveredBlockIndex >= 0 && !mods.HasFlag(KeyModifiers.Shift))
            {
                EyedropperPicked?.Invoke(_structure.Blocks[_hoveredBlockIndex].PrimitiveId);
                e.Handled = true;
                return;
            }
            _panning = true;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (props.IsLeftButtonPressed)
        {
            if (mods.HasFlag(KeyModifiers.Alt))
            {
                _orbiting = true;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            UpdateHover(pt);
            if (_mode == BuilderViewportMode.PaintPrimitive)
            {
                if (_hoveredPaintFace.HasValue)
                    PaintFaceClicked?.Invoke(_hoveredPaintFace.Value);
                e.Handled = true;
                return;
            }

            // Build Structure Mode
            switch (_tool)
            {
                case StructureBuildTool.Place:
                    if (_hoveredPlaceCell is { } cell)
                        PlaceBlockRequested?.Invoke(cell.X, cell.Y, cell.Z, _activeYawSteps);
                    break;
                case StructureBuildTool.BoxFill:
                    if (_hoveredPlaceCell is { } startCell)
                    {
                        if (_boxFillStart == null)
                            _boxFillStart = startCell;
                        else
                        {
                            var a = _boxFillStart.Value;
                            _boxFillStart = null;
                            BoxFillRequested?.Invoke(a.X, a.Y, a.Z, startCell.X, startCell.Y, startCell.Z, _activeYawSteps);
                        }
                    }
                    break;
                case StructureBuildTool.Paint:
                    if (_hoveredBlockIndex >= 0)
                        RepaintBlockRequested?.Invoke(_hoveredBlockIndex);
                    break;
                case StructureBuildTool.Erase:
                    if (_hoveredBlockIndex >= 0)
                        EraseBlockRequested?.Invoke(_hoveredBlockIndex);
                    break;
            }
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pt = e.GetPosition(this);
        double dx = pt.X - _lastPointer.X;
        double dy = pt.Y - _lastPointer.Y;
        _lastPointer = pt;

        if (_orbiting)
        {
            if (double.Hypot(pt.X - _pressStart.X, pt.Y - _pressStart.Y) > 4.0)
                _rightDragged = true;
            _yawDeg -= dx * 0.5;
            _pitchDeg = Math.Clamp(_pitchDeg + dy * 0.5, -88.0, 88.0);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_panning)
        {
            var cam = BuildCamera();
            float panScale = (float)(_distance / Math.Max(200.0, cam.Focal));
            _target -= cam.Right * (float)(dx * panScale);
            _target += cam.Up * (float)(dy * panScale);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        UpdateHover(pt);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_orbiting)
        {
            _orbiting = false;
            e.Pointer.Capture(null);
            // Quick right-click (without drag) in Build mode erases hovered block!
            if (!_rightDragged && _mode == BuilderViewportMode.BuildStructure)
            {
                UpdateHover(e.GetPosition(this));
                if (_hoveredBlockIndex >= 0)
                    EraseBlockRequested?.Invoke(_hoveredBlockIndex);
            }
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_panning)
        {
            _panning = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        double factor = e.Delta.Y > 0 ? 0.86 : 1.16;
        double minD = _mode == BuilderViewportMode.PaintPrimitive ? 1.4 : 2.5;
        double maxD = _mode == BuilderViewportMode.PaintPrimitive ? 12.0 : 80.0;
        _distance = Math.Clamp(_distance * factor, minD, maxD);
        InvalidateVisual();
        e.Handled = true;
    }

    // ───────────────────────────── 3D Rendering ─────────────────────────────

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        double w = Bounds.Width, h = Bounds.Height;
        if (w <= 2 || h <= 2) return;

        // Clean studio backdrop
        var bg = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse("#131B2E"), 0.0),
                new GradientStop(Color.Parse("#0B101C"), 1.0)
            }
        };
        ctx.FillRectangle(bg, new Rect(0, 0, w, h));

        var cam = BuildCamera();

        if (_mode == BuilderViewportMode.PaintPrimitive)
            RenderPaintMode(ctx, in cam, w, h);
        else
            RenderBuildMode(ctx, in cam, w, h);
    }

    void RenderPaintMode(DrawingContext ctx, in Cam cam, double w, double h)
    {
        // Floor reference grid under the preview primitive
        DrawFloorGrid(ctx, in cam, gridY: -0.55f, halfExtent: 3);

        if (_paintTarget != null)
        {
            float sx = MathF.Max(0.1f, _paintTarget.SizeX);
            float sy = MathF.Max(0.1f, _paintTarget.SizeY);
            float sz = MathF.Max(0.1f, _paintTarget.SizeZ);
            Draw3DBlock(ctx, in cam, _paintTarget, SN.Vector3.Zero, 0, new SN.Vector3(sx, sy, sz),
                centeredOnOrigin: true, hoveredFace: _hoveredPaintFace, ghost: false, selectedHighlight: false);
        }

        string faceLabel = _hoveredPaintFace.HasValue ? $"Hovered Face: {_hoveredPaintFace.Value}" : "Hover any face and Left-Click to paint";
        DrawHudBanner(ctx, w, h,
            $"Primitive Painter · {faceLabel}",
            "Left-click face: Paint with active texture/color   ·   Right-drag: Orbit all 6 sides   ·   Scroll: Zoom");
    }

    void RenderBuildMode(DrawingContext ctx, in Cam cam, double w, double h)
    {
        DrawFloorGrid(ctx, in cam, gridY: _buildLayerY, halfExtent: 12);

        // Sort all placed blocks back-to-front by camera distance
        var blocks = _structure.Blocks;
        var sorted = new List<(float DistSq, int Index)>(blocks.Count);
        for (int i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            var c = new SN.Vector3(b.X, b.Y + 0.5f, b.Z);
            sorted.Add((SN.Vector3.DistanceSquared(c, cam.Pos), i));
        }
        sorted.Sort((a, b) => b.DistSq.CompareTo(a.DistSq));

        for (int i = 0; i < sorted.Count; i++)
        {
            int idx = sorted[i].Index;
            var b = blocks[idx];
            var def = _library.FindById(b.PrimitiveId);
            if (def == null) continue;
            bool isHov = idx == _hoveredBlockIndex && (_tool == StructureBuildTool.Erase || _tool == StructureBuildTool.Paint);
            Draw3DBlock(ctx, in cam, def, new SN.Vector3(b.X, b.Y, b.Z), b.YawSteps,
                new SN.Vector3(def.SizeX, def.SizeY, def.SizeZ),
                centeredOnOrigin: false, hoveredFace: null, ghost: false, selectedHighlight: isHov);
        }

        // Ghost preview for Place / BoxFill
        var activeDef = _library.FindById(_activePrimitiveId);
        if (activeDef != null && _hoveredPlaceCell is { } cell)
        {
            if (_tool == StructureBuildTool.Place)
            {
                Draw3DBlock(ctx, in cam, activeDef, new SN.Vector3(cell.X, cell.Y, cell.Z), _activeYawSteps,
                    new SN.Vector3(activeDef.SizeX, activeDef.SizeY, activeDef.SizeZ),
                    centeredOnOrigin: false, hoveredFace: null, ghost: true, selectedHighlight: false);
            }
            else if (_tool == StructureBuildTool.BoxFill)
            {
                var a = _boxFillStart ?? cell;
                int x0 = Math.Min(a.X, cell.X), x1 = Math.Max(a.X, cell.X);
                int y0 = Math.Min(a.Y, cell.Y), y1 = Math.Max(a.Y, cell.Y);
                int z0 = Math.Min(a.Z, cell.Z), z1 = Math.Max(a.Z, cell.Z);
                int drawn = 0;
                for (int y = y0; y <= y1 && drawn < 120; y++)
                    for (int z = z0; z <= z1 && drawn < 120; z++)
                        for (int x = x0; x <= x1 && drawn < 120; x++)
                        {
                            Draw3DBlock(ctx, in cam, activeDef, new SN.Vector3(x, y, z), _activeYawSteps,
                                new SN.Vector3(activeDef.SizeX, activeDef.SizeY, activeDef.SizeZ),
                                centeredOnOrigin: false, hoveredFace: null, ghost: true, selectedHighlight: false);
                            drawn++;
                        }
            }
        }

        string boxNote = _tool == StructureBuildTool.BoxFill
            ? (_boxFillStart.HasValue ? $"Box Fill: click end corner (from {_boxFillStart.Value.X},{_boxFillStart.Value.Y},{_boxFillStart.Value.Z})" : "Box Fill: click start corner")
            : $"Tool: {_tool} · Layer Y={_buildLayerY} · Yaw={_activeYawSteps * 90}°";
        DrawHudBanner(ctx, w, h,
            $"3D Structure Builder · {boxNote} · {blocks.Count} block{(blocks.Count == 1 ? "" : "s")}",
            "Left-click: Place/Apply   ·   Right-click: Erase   ·   Right-drag: Orbit   ·   Middle-click: Pick Block   ·   R: Rotate   ·   Q/E: Layer Y");
    }

    static void DrawFloorGrid(DrawingContext ctx, in Cam cam, float gridY, int halfExtent)
    {
        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(42, 130, 170, 225)), 1);
        var xPen = new Pen(new SolidColorBrush(Color.FromArgb(120, 235, 95, 95)), 1.4);
        var zPen = new Pen(new SolidColorBrush(Color.FromArgb(120, 95, 165, 245)), 1.4);

        for (int i = -halfExtent; i <= halfExtent; i++)
        {
            var penX = i == 0 ? zPen : gridPen;
            var penZ = i == 0 ? xPen : gridPen;
            if (cam.Project(new(i - 0.5f, gridY, -halfExtent - 0.5f), out var a0, out _)
                && cam.Project(new(i - 0.5f, gridY, halfExtent + 0.5f), out var a1, out _))
                ctx.DrawLine(penX, a0, a1);
            if (cam.Project(new(-halfExtent - 0.5f, gridY, i - 0.5f), out var b0, out _)
                && cam.Project(new(halfExtent + 0.5f, gridY, i - 0.5f), out var b1, out _))
                ctx.DrawLine(penZ, b0, b1);
        }
    }

    static void Draw3DBlock(
        DrawingContext ctx,
        in Cam cam,
        PrimitiveDefinition def,
        SN.Vector3 cellPos,
        int yawSteps,
        SN.Vector3 size,
        bool centeredOnOrigin,
        PrimitiveFace? hoveredFace,
        bool ghost,
        bool selectedHighlight)
    {
        def.EnsureSixFaces();
        float hx = MathF.Max(0.05f, size.X) * 0.5f;
        float sy = MathF.Max(0.05f, size.Y);
        float hz = MathF.Max(0.05f, size.Z) * 0.5f;
        float y0 = centeredOnOrigin ? -sy * 0.5f : 0f;
        float y1 = centeredOnOrigin ? sy * 0.5f : sy;
        float yawRad = (yawSteps & 3) * (MathF.PI * 0.5f);
        var xform = SN.Matrix4x4.CreateRotationY(yawRad) * SN.Matrix4x4.CreateTranslation(cellPos);

        // Build oriented 3D quads for the shape so painter-sorted faces draw accurately!
        var quads = new List<(SN.Vector3[] Pts, SN.Vector3 Normal, PrimitiveFace Face)>(12);
        void AddBoxQuads(float ax0, float ax1, float ay0, float ay1, float az0, float az1)
        {
            quads.Add((new[] { new SN.Vector3(ax0, ay1, az0), new SN.Vector3(ax1, ay1, az0), new SN.Vector3(ax1, ay1, az1), new SN.Vector3(ax0, ay1, az1) }, SN.Vector3.UnitY, PrimitiveFace.Top));
            quads.Add((new[] { new SN.Vector3(ax0, ay0, az1), new SN.Vector3(ax1, ay0, az1), new SN.Vector3(ax1, ay0, az0), new SN.Vector3(ax0, ay0, az0) }, -SN.Vector3.UnitY, PrimitiveFace.Bottom));
            quads.Add((new[] { new SN.Vector3(ax1, ay0, az0), new SN.Vector3(ax0, ay0, az0), new SN.Vector3(ax0, ay1, az0), new SN.Vector3(ax1, ay1, az0) }, -SN.Vector3.UnitZ, PrimitiveFace.Front));
            quads.Add((new[] { new SN.Vector3(ax0, ay0, az1), new SN.Vector3(ax1, ay0, az1), new SN.Vector3(ax1, ay1, az1), new SN.Vector3(ax0, ay1, az1) }, SN.Vector3.UnitZ, PrimitiveFace.Back));
            quads.Add((new[] { new SN.Vector3(ax0, ay0, az0), new SN.Vector3(ax0, ay0, az1), new SN.Vector3(ax0, ay1, az1), new SN.Vector3(ax0, ay1, az0) }, -SN.Vector3.UnitX, PrimitiveFace.Left));
            quads.Add((new[] { new SN.Vector3(ax1, ay0, az1), new SN.Vector3(ax1, ay0, az0), new SN.Vector3(ax1, ay1, az0), new SN.Vector3(ax1, ay1, az1) }, SN.Vector3.UnitX, PrimitiveFace.Right));
        }

        switch (def.Shape)
        {
            case PrimitiveShape.Slope:
                quads.Add((new[] { new SN.Vector3(-hx, y0, -hz), new SN.Vector3(hx, y0, -hz), new SN.Vector3(hx, y1, hz), new SN.Vector3(-hx, y1, hz) }, SN.Vector3.Normalize(new(0, 1, -1)), PrimitiveFace.Top));
                quads.Add((new[] { new SN.Vector3(-hx, y0, hz), new SN.Vector3(hx, y0, hz), new SN.Vector3(hx, y1, hz), new SN.Vector3(-hx, y1, hz) }, SN.Vector3.UnitZ, PrimitiveFace.Back));
                quads.Add((new[] { new SN.Vector3(-hx, y0, hz), new SN.Vector3(hx, y0, hz), new SN.Vector3(hx, y0, -hz), new SN.Vector3(-hx, y0, -hz) }, -SN.Vector3.UnitY, PrimitiveFace.Bottom));
                quads.Add((new[] { new SN.Vector3(-hx, y0, -hz), new SN.Vector3(-hx, y0, hz), new SN.Vector3(-hx, y1, hz) }, -SN.Vector3.UnitX, PrimitiveFace.Left));
                quads.Add((new[] { new SN.Vector3(hx, y0, hz), new SN.Vector3(hx, y0, -hz), new SN.Vector3(hx, y1, hz) }, SN.Vector3.UnitX, PrimitiveFace.Right));
                break;
            case PrimitiveShape.Stairs:
            {
                const int steps = 4;
                float sh = (y1 - y0) / steps;
                float sd = (hz * 2f) / steps;
                for (int s = 0; s < steps; s++)
                    AddBoxQuads(-hx, hx, y0, y0 + sh * (s + 1), -hz + sd * s, -hz + sd * (s + 1));
                break;
            }
            case PrimitiveShape.Archway:
            {
                float pw = hx * 0.44f;
                float lh = (y1 - y0) * 0.22f;
                AddBoxQuads(-hx, -hx + pw, y0, y1 - lh, -hz, hz);
                AddBoxQuads(hx - pw, hx, y0, y1 - lh, -hz, hz);
                AddBoxQuads(-hx, hx, y1 - lh, y1, -hz, hz);
                break;
            }
            default:
                AddBoxQuads(-hx, hx, y0, y1, -hz, hz);
                break;
        }

        // Transform, backface-cull, and sort faces back-to-front
        var lightDir = SN.Vector3.Normalize(new SN.Vector3(0.45f, 0.82f, 0.35f));
        var visible = new List<(float Depth, SN.Vector3[] WorldPts, Point[] Screen, Color LitColor, float Shade, Bitmap? Tex, PrimitiveFace Face)>(quads.Count);
        foreach (var q in quads)
        {
            var wn = SN.Vector3.Normalize(SN.Vector3.TransformNormal(q.Normal, xform));
            var center = SN.Vector3.Zero;
            var worldPts = new SN.Vector3[q.Pts.Length];
            for (int i = 0; i < q.Pts.Length; i++)
            {
                worldPts[i] = SN.Vector3.Transform(q.Pts[i], xform);
                center += worldPts[i];
            }
            center /= q.Pts.Length;
            if (SN.Vector3.Dot(wn, cam.Pos - center) <= 0f) continue;

            var spts = new Point[worldPts.Length];
            float sumDepth = 0f;
            bool ok = true;
            for (int i = 0; i < worldPts.Length; i++)
            {
                if (!cam.Project(worldPts[i], out spts[i], out float d)) { ok = false; break; }
                sumDepth += d;
            }
            if (!ok) continue;

            var paint = def.GetFace(q.Face);
            Color baseCol = Color.TryParse(paint.TintHex, out var pc) ? pc : Color.Parse("#C8D2E2");
            float ndl = 0.55f + 0.45f * Math.Clamp(SN.Vector3.Dot(wn, lightDir) * 0.5f + 0.5f, 0f, 1f);
            byte alpha = ghost ? (byte)115 : (paint.Transparent ? (byte)145 : (byte)255);
            var lit = Color.FromArgb(alpha,
                (byte)Math.Clamp((int)(baseCol.R * ndl), 0, 255),
                (byte)Math.Clamp((int)(baseCol.G * ndl), 0, 255),
                (byte)Math.Clamp((int)(baseCol.B * ndl), 0, 255));
            var texBmp = string.IsNullOrWhiteSpace(paint.TexturePath) ? null : TryLoadThumbnail(paint.TexturePath);
            visible.Add((sumDepth / worldPts.Length, worldPts, spts, lit, ndl, texBmp, q.Face));
        }

        visible.Sort((a, b) => b.Depth.CompareTo(a.Depth));

        int subdiv = centeredOnOrigin ? 3 : 1;

        foreach (var f in visible)
        {
            var geo = BuildPolyGeometry(f.Screen);

            bool isHovFace = hoveredFace.HasValue && hoveredFace.Value == f.Face;
            var stroke = isHovFace
                ? new Pen(new SolidColorBrush(Color.Parse("#59C8FF")), 2.2)
                : (selectedHighlight
                    ? new Pen(new SolidColorBrush(Color.Parse("#FF6B7B")), 2.0)
                    : (ghost
                        ? new Pen(new SolidColorBrush(Color.FromArgb(190, 110, 200, 255)), 1.4, new DashStyle(new[] { 3.0, 2.0 }, 0))
                        : new Pen(new SolidColorBrush(Color.FromArgb(110, 16, 22, 34)), 1.0)));

            if (f.Tex != null && !ghost)
            {
                // Base solid fill underneath so sub-pixel edges never bleed background
                ctx.DrawGeometry(new SolidColorBrush(f.LitColor), null, geo);
                DrawPerspectiveTexturedFace(ctx, in cam, f.WorldPts, f.Tex, subdiv, f.LitColor.A / 255.0);

                // Directional lighting shadow overlay so 3D faces keep crisp depth
                byte darkAlpha = (byte)Math.Clamp((int)((1f - f.Shade) * 165f), 0, 165);
                if (darkAlpha > 2)
                    ctx.DrawGeometry(new SolidColorBrush(Color.FromArgb(darkAlpha, 6, 10, 20)), null, geo);

                // Subtle tint multiply feel when user picked a non-white tint color
                if (f.LitColor.R < 245 || f.LitColor.G < 245 || f.LitColor.B < 245)
                    ctx.DrawGeometry(new SolidColorBrush(Color.FromArgb(42, f.LitColor.R, f.LitColor.G, f.LitColor.B)), null, geo);

                ctx.DrawGeometry(null, stroke, geo);
            }
            else
            {
                ctx.DrawGeometry(new SolidColorBrush(f.LitColor), stroke, geo);
            }

            if (isHovFace)
                ctx.DrawGeometry(new SolidColorBrush(Color.FromArgb(48, 89, 200, 255)), null, geo);
        }
    }

    static StreamGeometry BuildPolyGeometry(Point[] pts)
    {
        var geo = new StreamGeometry();
        using (var gc = geo.Open())
        {
            gc.BeginFigure(pts[0], isFilled: true);
            for (int i = 1; i < pts.Length; i++)
                gc.LineTo(pts[i]);
            gc.EndFigure(isClosed: true);
        }
        return geo;
    }

    /// <summary>
    /// Project a 2D texture bitmap cleanly onto an arbitrary 3D perspective quad or triangle
    /// by subdividing in 3D space and drawing exact affine-mapped clipped triangles.
    /// </summary>
    static void DrawPerspectiveTexturedFace(
        DrawingContext ctx,
        in Cam cam,
        SN.Vector3[] worldPts,
        Bitmap tex,
        int subdiv,
        double opacity)
    {
        double tw = tex.PixelSize.Width;
        double th = tex.PixelSize.Height;
        if (tw < 1 || th < 1) return;
        var srcRect = new Rect(0, 0, tw, th);

        if (worldPts.Length == 3)
        {
            if (cam.Project(worldPts[0], out var s0, out _)
                && cam.Project(worldPts[1], out var s1, out _)
                && cam.Project(worldPts[2], out var s2, out _))
            {
                DrawAffineTriangle(ctx, tex, srcRect, s0, s1, s2, 0, th, tw, th, tw, 0, opacity);
            }
            return;
        }

        if (worldPts.Length < 4) return;
        int n = Math.Max(1, subdiv);
        // Bilinearly subdivide the 3D quad (p0=BL/TL, p1, p2, p3) and project each corner
        var grid = new Point[n + 1, n + 1];
        for (int j = 0; j <= n; j++)
        {
            float v = j / (float)n;
            var left = SN.Vector3.Lerp(worldPts[0], worldPts[3], v);
            var right = SN.Vector3.Lerp(worldPts[1], worldPts[2], v);
            for (int i = 0; i <= n; i++)
            {
                float u = i / (float)n;
                var wp = SN.Vector3.Lerp(left, right, u);
                if (!cam.Project(wp, out grid[i, j], out _))
                    return;
            }
        }

        for (int j = 0; j < n; j++)
        {
            double y0 = (j / (double)n) * th;
            double y1 = ((j + 1) / (double)n) * th;
            for (int i = 0; i < n; i++)
            {
                double x0 = (i / (double)n) * tw;
                double x1 = ((i + 1) / (double)n) * tw;
                var s00 = grid[i, j];
                var s10 = grid[i + 1, j];
                var s11 = grid[i + 1, j + 1];
                var s01 = grid[i, j + 1];

                DrawAffineTriangle(ctx, tex, srcRect, s00, s10, s11, x0, y0, x1, y0, x1, y1, opacity);
                DrawAffineTriangle(ctx, tex, srcRect, s00, s11, s01, x0, y0, x1, y1, x0, y1, opacity);
            }
        }
    }

    static void DrawAffineTriangle(
        DrawingContext ctx,
        Bitmap tex,
        Rect texRect,
        Point s0, Point s1, Point s2,
        double u0, double v0,
        double u1, double v1,
        double u2, double v2,
        double opacity)
    {
        double det = (u1 - u0) * (v2 - v0) - (u2 - u0) * (v1 - v0);
        if (Math.Abs(det) < 1e-6) return;
        double invDet = 1.0 / det;

        // Solve affine map (u, v) -> (sx, sy)
        double m11 = ((s1.X - s0.X) * (v2 - v0) - (s2.X - s0.X) * (v1 - v0)) * invDet;
        double m21 = ((s2.X - s0.X) * (u1 - u0) - (s1.X - s0.X) * (u2 - u0)) * invDet;
        double m31 = s0.X - m11 * u0 - m21 * v0;

        double m12 = ((s1.Y - s0.Y) * (v2 - v0) - (s2.Y - s0.Y) * (v1 - v0)) * invDet;
        double m22 = ((s2.Y - s0.Y) * (u1 - u0) - (s1.Y - s0.Y) * (u2 - u0)) * invDet;
        double m32 = s0.Y - m12 * u0 - m22 * v0;

        // Slightly expand clip triangle by 0.4 px around its centroid to eliminate anti-alias cracks
        double cx = (s0.X + s1.X + s2.X) / 3.0;
        double cy = (s0.Y + s1.Y + s2.Y) / 3.0;
        static Point Pad(Point p, double ox, double oy)
        {
            double dx = p.X - ox, dy = p.Y - oy;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-4) return p;
            double k = (len + 0.45) / len;
            return new Point(ox + dx * k, oy + dy * k);
        }

        var clip = BuildPolyGeometry(new[] { Pad(s0, cx, cy), Pad(s1, cx, cy), Pad(s2, cx, cy) });
        var mat = new Matrix(m11, m12, m21, m22, m31, m32);
        using (ctx.PushGeometryClip(clip))
        using (ctx.PushOpacity(opacity))
        using (ctx.PushTransform(mat))
        {
            ctx.DrawImage(tex, texRect);
        }
    }

    static void DrawHudBanner(DrawingContext ctx, double w, double h, string topText, string bottomText)
    {
        var topFt = new FormattedText(topText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold), 11, Brushes.White);
        var bg = new SolidColorBrush(Color.FromArgb(185, 14, 22, 38));
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(120, 72, 110, 175)), 1);
        var rect = new Rect(10, 10, topFt.Width + 18, topFt.Height + 10);
        ctx.DrawRectangle(bg, pen, new RoundedRect(rect, 5));
        ctx.DrawText(topFt, new Point(rect.X + 9, rect.Y + 5));

        var botFt = new FormattedText(bottomText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default), 10, new SolidColorBrush(Color.FromArgb(165, 185, 208, 240)));
        ctx.DrawText(botFt, new Point(12, h - 22));
    }
}
