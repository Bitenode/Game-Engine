#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Planet;
using SN = System.Numerics;

namespace Game_Engine.Views;

/// <summary>
/// Interactive 3D perspective space viewport for the Solar System Creator.
/// Renders stars, true-scale 3D planets (with star-lit shading, atmosphere halos,
/// depth-split 3D tilted rings, and auroras), moons, 3D orbital tracks, elevation stems,
/// volumetric 3D asteroid belts, and real 3D overlap warnings.
/// </summary>
public sealed class SolarSystemMapCanvas : Control
{
    SolarSystemBuilder.SolarSystemSnapshot _snap = new();
    HashSet<GameObject> _overlaps = new();
    GameObject? _selected;
    GameObject? _hovered;

    // 3D Orbit Camera state
    SN.Vector3 _target = SN.Vector3.Zero;
    double _yawDeg = -38.0;
    double _pitchDeg = 30.0;
    double _distance = 14000.0;
    const double FovDeg = 46.0;

    // Interaction state
    bool _orbiting;
    bool _panning;
    bool _draggingBody;
    bool _draggingVertical;
    GameObject? _dragTarget;
    float _dragPlaneY;
    float _dragStartY;
    Point _lastPointer;
    Point _dragStartScreen;
    DateTime _lastClickTime;
    GameObject? _lastClickedBody;

    // Deterministic 3D celestial sphere stars (unit direction, radius, alpha)
    static readonly (SN.Vector3 Dir, double R, byte A)[] s_skyStars = Build3DStarfield(220);

    public event Action<GameObject?>? BodySelected;
    public event Action<GameObject>? BodyMoved;
    public event Action<GameObject>? BodyDoubleClicked;

    public int OverlapCount => _overlaps.Count;

    public SolarSystemMapCanvas()
    {
        ClipToBounds = true;
    }

    public void SetData(SolarSystemBuilder.SolarSystemSnapshot snapshot, GameObject? selected)
    {
        _snap = snapshot;
        _selected = selected;
        _overlaps = SolarSystemBuilder.FindOverlappingBodies(_snap);
        InvalidateVisual();
    }

    public void SetViewIso() { _yawDeg = -38.0; _pitchDeg = 30.0; InvalidateVisual(); }
    public void SetViewTop() { _yawDeg = 0.0; _pitchDeg = 88.5; InvalidateVisual(); }
    public void SetViewSide() { _yawDeg = -22.0; _pitchDeg = 6.0; InvalidateVisual(); }

    public void FitAll()
    {
        var min = new SN.Vector3(float.PositiveInfinity);
        var max = new SN.Vector3(float.NegativeInfinity);
        bool any = false;

        void Expand(SN.Vector3 pos, float r)
        {
            var rr = new SN.Vector3(r);
            min = any ? SN.Vector3.Min(min, pos - rr) : pos - rr;
            max = any ? SN.Vector3.Max(max, pos + rr) : pos + rr;
            any = true;
        }

        foreach (var p in _snap.Planets)
            Expand(SceneGraphUtil.AccumulateWorld(p).Translation, SolarSystemBuilder.GetBodyEnvelopeRadius(p));
        foreach (var b in _snap.AsteroidBelts)
            Expand(SceneGraphUtil.AccumulateWorld(b).Translation, SolarSystemBuilder.GetBodyEnvelopeRadius(b));
        foreach (var s in _snap.Stars)
        {
            var pos = SceneGraphUtil.AccumulateWorld(s).Translation;
            if (pos.Length() < 120000f)
                Expand(pos, 500f);
        }

        if (!any)
        {
            _target = SN.Vector3.Zero;
            _distance = 8000.0;
        }
        else
        {
            _target = (min + max) * 0.5f;
            float radius = MathF.Max(1800f, (max - min).Length() * 0.55f);
            double halfFov = (FovDeg * 0.5) * (Math.PI / 180.0);
            _distance = Math.Clamp((radius / Math.Sin(halfFov)) * 1.15, 800.0, 250000.0);
        }
        InvalidateVisual();
    }

    // ───────────────────────────── 3D Camera Math ─────────────────────────────

    readonly struct CameraFrame
    {
        public readonly SN.Vector3 Pos;
        public readonly SN.Vector3 Forward;
        public readonly SN.Vector3 Right;
        public readonly SN.Vector3 Up;
        public readonly double FocalPx;
        public readonly double Cx;
        public readonly double Cy;

        public CameraFrame(SN.Vector3 pos, SN.Vector3 fwd, SN.Vector3 right, SN.Vector3 up, double focal, double cx, double cy)
        {
            Pos = pos; Forward = fwd; Right = right; Up = up;
            FocalPx = focal; Cx = cx; Cy = cy;
        }

        public bool TryProject(SN.Vector3 world, out Point screen, out float depth)
        {
            var rel = world - Pos;
            depth = SN.Vector3.Dot(rel, Forward);
            if (depth <= 1f)
            {
                screen = default;
                return false;
            }
            double x = SN.Vector3.Dot(rel, Right);
            double y = SN.Vector3.Dot(rel, Up);
            double invZ = FocalPx / depth;
            screen = new Point(Cx + x * invZ, Cy - y * invZ);
            return true;
        }

        public double ProjectRadius(float worldRadius, float depth)
            => depth > 1f ? (worldRadius / (double)depth) * FocalPx : 0.0;

        public SN.Vector3 ScreenToRayDir(Point pt)
        {
            double nx = (pt.X - Cx) / FocalPx;
            double ny = -(pt.Y - Cy) / FocalPx;
            return SN.Vector3.Normalize(Forward + Right * (float)nx + Up * (float)ny);
        }
    }

    CameraFrame BuildCamera()
    {
        double w = Math.Max(200.0, Bounds.Width);
        double h = Math.Max(200.0, Bounds.Height);
        double yaw = _yawDeg * (Math.PI / 180.0);
        double pitch = Math.Clamp(_pitchDeg, -88.5, 88.5) * (Math.PI / 180.0);

        var offset = new SN.Vector3(
            (float)(Math.Cos(pitch) * Math.Sin(yaw) * _distance),
            (float)(Math.Sin(pitch) * _distance),
            (float)(Math.Cos(pitch) * Math.Cos(yaw) * _distance));

        var pos = _target + offset;
        var fwd = SN.Vector3.Normalize(_target - pos);
        var worldUp = MathF.Abs(fwd.Y) > 0.995f ? SN.Vector3.UnitZ : SN.Vector3.UnitY;
        var right = SN.Vector3.Normalize(SN.Vector3.Cross(fwd, worldUp));
        var up = SN.Vector3.Normalize(SN.Vector3.Cross(right, fwd));
        double halfFov = (FovDeg * 0.5) * (Math.PI / 180.0);
        double focal = (Math.Min(w, h) * 0.5) / Math.Tan(halfFov);
        return new CameraFrame(pos, fwd, right, up, focal, w * 0.5, h * 0.5);
    }

    // ───────────────────────────── Hit Testing & Input ─────────────────────────────

    GameObject? HitTestBody(Point screenPt, CameraFrame cam)
    {
        GameObject? best = null;
        float bestDepth = float.PositiveInfinity;

        void Consider(GameObject go, float worldRadius, double minHitPx)
        {
            var wp = SceneGraphUtil.AccumulateWorld(go).Translation;
            if (!cam.TryProject(wp, out var sp, out float depth)) return;
            double rPx = Math.Max(minHitPx, cam.ProjectRadius(worldRadius, depth));
            double d = double.Hypot(screenPt.X - sp.X, screenPt.Y - sp.Y);
            if (d <= rPx + 6.0 && depth < bestDepth)
            {
                bestDepth = depth;
                best = go;
            }
        }

        foreach (var p in _snap.Planets)
        {
            var pt = p.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
            float r = (pt?.Radius ?? 1000f) * (pt?.GetWorldRadiusScale() ?? 1f);
            Consider(p, r, 10.0);
        }
        foreach (var s in _snap.Stars)
            Consider(s, 320f, 16.0);
        foreach (var b in _snap.AsteroidBelts)
        {
            var af = b.Behaviors.OfType<AsteroidField>().FirstOrDefault();
            Consider(b, af?.FieldRadius ?? 300f, 14.0);
        }
        return best;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        var mods = e.KeyModifiers;
        _lastPointer = pt;

        if (props.IsRightButtonPressed || (props.IsLeftButtonPressed && mods.HasFlag(KeyModifiers.Alt)))
        {
            _orbiting = true;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (props.IsMiddleButtonPressed)
        {
            _panning = true;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (props.IsLeftButtonPressed)
        {
            var cam = BuildCamera();
            var hit = HitTestBody(pt, cam);
            if (hit != null)
            {
                var now = DateTime.UtcNow;
                bool isDouble = ReferenceEquals(hit, _lastClickedBody)
                    && (now - _lastClickTime).TotalMilliseconds < 360;
                _lastClickTime = now;
                _lastClickedBody = hit;

                _selected = hit;
                BodySelected?.Invoke(hit);
                if (isDouble)
                {
                    BodyDoubleClicked?.Invoke(hit);
                }
                else
                {
                    _draggingBody = true;
                    _draggingVertical = mods.HasFlag(KeyModifiers.Shift);
                    _dragTarget = hit;
                    _dragStartScreen = pt;
                    var curW = SceneGraphUtil.AccumulateWorld(hit).Translation;
                    _dragPlaneY = curW.Y;
                    _dragStartY = curW.Y;
                    e.Pointer.Capture(this);
                }
                InvalidateVisual();
                e.Handled = true;
            }
            else
            {
                _panning = true;
                e.Pointer.Capture(this);
                e.Handled = true;
            }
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
            _yawDeg -= dx * 0.42;
            _pitchDeg = Math.Clamp(_pitchDeg + dy * 0.42, -88.5, 88.5);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_panning)
        {
            var cam = BuildCamera();
            float panScale = (float)(_distance / Math.Max(200.0, cam.FocalPx));
            _target -= cam.Right * (float)(dx * panScale);
            _target += cam.Up * (float)(dy * panScale);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_draggingBody && _dragTarget != null)
        {
            if (double.Hypot(pt.X - _dragStartScreen.X, pt.Y - _dragStartScreen.Y) >= 3.0)
            {
                var cam = BuildCamera();
                var curW = SceneGraphUtil.AccumulateWorld(_dragTarget).Translation;
                if (_draggingVertical || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                {
                    float depth = MathF.Max(100f, SN.Vector3.Dot(curW - cam.Pos, cam.Forward));
                    float metersPerPx = (float)(depth / cam.FocalPx);
                    float newY = _dragStartY - (float)((pt.Y - _dragStartScreen.Y) * metersPerPx);
                    SceneGraphUtil.SetPositionWorld(_dragTarget, new SN.Vector3(curW.X, newY, curW.Z));
                }
                else
                {
                    var rayDir = cam.ScreenToRayDir(pt);
                    if (MathF.Abs(rayDir.Y) > 1e-4f)
                    {
                        float t = (_dragPlaneY - cam.Pos.Y) / rayDir.Y;
                        if (t > 10f && t < 500000f)
                        {
                            var hitW = cam.Pos + rayDir * t;
                            SceneGraphUtil.SetPositionWorld(_dragTarget, new SN.Vector3(hitW.X, _dragPlaneY, hitW.Z));
                        }
                    }
                }
                _overlaps = SolarSystemBuilder.FindOverlappingBodies(_snap);
                BodyMoved?.Invoke(_dragTarget);
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        var over = HitTestBody(pt, BuildCamera());
        if (!ReferenceEquals(over, _hovered))
        {
            _hovered = over;
            Cursor = over != null ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_orbiting || _panning || _draggingBody)
        {
            _orbiting = false;
            _panning = false;
            _draggingBody = false;
            _dragTarget = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        double factor = e.Delta.Y > 0 ? 0.84 : 1.19;
        _distance = Math.Clamp(_distance * factor, 350.0, 400000.0);
        InvalidateVisual();
        e.Handled = true;
    }

    // ───────────────────────────── 3D Space Rendering ─────────────────────────────

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 2 || h <= 2) return;

        var cam = BuildCamera();

        // 1. Deep-space cosmic backdrop
        var bgBrush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.45, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.45, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.9, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.9, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse("#0E162E"), 0.0),
                new GradientStop(Color.Parse("#060A16"), 0.58),
                new GradientStop(Color.Parse("#02040A"), 1.0),
            }
        };
        ctx.FillRectangle(bgBrush, new Rect(0, 0, w, h));

        // 2. 3D Parallax Celestial Starfield (rotates with camera orientation!)
        for (int i = 0; i < s_skyStars.Length; i++)
        {
            var st = s_skyStars[i];
            float d = SN.Vector3.Dot(st.Dir, cam.Forward);
            if (d <= 0.1f) continue;
            double x = SN.Vector3.Dot(st.Dir, cam.Right) / d;
            double y = SN.Vector3.Dot(st.Dir, cam.Up) / d;
            double sx = cam.Cx + x * cam.FocalPx;
            double sy = cam.Cy - y * cam.FocalPx;
            if (sx < -4 || sx > w + 4 || sy < -4 || sy > h + 4) continue;
            var sb = new SolidColorBrush(Color.FromArgb(st.A, 218, 234, 255));
            ctx.DrawEllipse(sb, null, new Point(sx, sy), st.R, st.R);
        }

        // 3. 3D Ecliptic Polar Grid (Y = 0 plane) + RGB 3D origin axes
        Draw3DEclipticGrid(ctx, in cam);

        // 4. 3D Orbital Tracks & Elevation Drop Stems
        Draw3DOrbitsAndStems(ctx, in cam);

        // Resolve primary star world position for 3D directional lighting on planets
        SN.Vector3 primaryStarW = new SN.Vector3(-12000f, 5000f, -9000f);
        if (_snap.Stars.Count > 0)
            primaryStarW = SceneGraphUtil.AccumulateWorld(_snap.Stars[0]).Translation;

        // 5. Collect all 3D bodies and painter-sort back-to-front by camera depth
        var drawList = new List<(float Depth, int Kind, GameObject Go)>(_snap.Planets.Count + _snap.Stars.Count + _snap.AsteroidBelts.Count);
        foreach (var p in _snap.Planets)
        {
            var wp = SceneGraphUtil.AccumulateWorld(p).Translation;
            float depth = SN.Vector3.Dot(wp - cam.Pos, cam.Forward);
            if (depth > 1f) drawList.Add((depth, 0, p));
        }
        foreach (var s in _snap.Stars)
        {
            var wp = SceneGraphUtil.AccumulateWorld(s).Translation;
            float depth = SN.Vector3.Dot(wp - cam.Pos, cam.Forward);
            if (depth > 1f) drawList.Add((depth, 1, s));
        }
        foreach (var b in _snap.AsteroidBelts)
        {
            var wp = SceneGraphUtil.AccumulateWorld(b).Translation;
            float depth = SN.Vector3.Dot(wp - cam.Pos, cam.Forward);
            if (depth > 1f) drawList.Add((depth, 2, b));
        }
        drawList.Sort((a, b) => b.Depth.CompareTo(a.Depth)); // farthest first

        for (int i = 0; i < drawList.Count; i++)
        {
            var item = drawList[i];
            switch (item.Kind)
            {
                case 0: Draw3DPlanet(ctx, in cam, item.Go, primaryStarW); break;
                case 1: Draw3DStar(ctx, in cam, item.Go); break;
                case 2: Draw3DAsteroidBelt(ctx, in cam, item.Go); break;
            }
        }

        // 6. Subtle 3D HUD overlay (controls + overlap alert + camera pitch/distance)
        string hud = $"3D Space · True 1:1 Scale · Pitch {_pitchDeg:0}° · Dist {FormatMeters(_distance)}   |   Right-drag: Orbit 3D   ·   Left-drag body: Move XZ (Shift: Move Y)   ·   Double-click: Frame in Scene";
        ctx.DrawText(MakeText(hud, 10, new SolidColorBrush(Color.FromArgb(165, 185, 208, 240))), new Point(12, h - 22));

        if (_overlaps.Count > 0)
        {
            var warnBg = new SolidColorBrush(Color.FromArgb(215, 120, 22, 34));
            var warnPen = new Pen(new SolidColorBrush(Color.Parse("#FF5C6C")), 1.2);
            var warnTxt = MakeText($"⚠ {_overlaps.Count} bodies overlapping in 3D space — drag apart or click Fix Overlaps",
                11, Brushes.White, FontWeight.SemiBold);
            var rect = new Rect(12, 12, warnTxt.Width + 20, warnTxt.Height + 10);
            ctx.DrawRectangle(warnBg, warnPen, new RoundedRect(rect, 6));
            ctx.DrawText(warnTxt, new Point(rect.X + 10, rect.Y + 5));
        }
    }

    void Draw3DEclipticGrid(DrawingContext ctx, in CameraFrame cam)
    {
        double stepM = ChooseGridStepMeters(_distance * 0.22);
        var ringPen = new Pen(new SolidColorBrush(Color.FromArgb(30, 120, 165, 230)), 1);
        var lblBrush = new SolidColorBrush(Color.FromArgb(120, 150, 185, 230));

        for (int k = 1; k <= 7; k++)
        {
            float r = (float)(stepM * k);
            Draw3DCircle(ctx, in cam, SN.Vector3.Zero, r, SN.Vector3.UnitX, SN.Vector3.UnitZ, ringPen, 64);
            if (cam.TryProject(new SN.Vector3(r, 0, 0), out var lblPt, out _))
                ctx.DrawText(MakeText(FormatMeters(r), 9.5, lblBrush), new Point(lblPt.X + 4, lblPt.Y - 11));
        }

        // 3D origin axes (X red, Y green, Z blue)
        float axisLen = (float)(stepM * 4.5);
        Draw3DSegment(ctx, in cam, new SN.Vector3(-axisLen, 0, 0), new SN.Vector3(axisLen, 0, 0),
            new Pen(new SolidColorBrush(Color.FromArgb(55, 230, 95, 95)), 1));
        Draw3DSegment(ctx, in cam, new SN.Vector3(0, 0, -axisLen), new SN.Vector3(0, 0, axisLen),
            new Pen(new SolidColorBrush(Color.FromArgb(55, 95, 165, 245)), 1));
        Draw3DSegment(ctx, in cam, new SN.Vector3(0, -axisLen * 0.3f, 0), new SN.Vector3(0, axisLen * 0.3f, 0),
            new Pen(new SolidColorBrush(Color.FromArgb(45, 95, 220, 145)), 1, new DashStyle(new[] { 3.0, 3.0 }, 0)));
    }

    void Draw3DOrbitsAndStems(DrawingContext ctx, in CameraFrame cam)
    {
        var orbitPen = new Pen(new SolidColorBrush(Color.FromArgb(58, 130, 188, 255)), 1,
            new DashStyle(new[] { 4.0, 5.0 }, 0));
        var moonOrbitPen = new Pen(new SolidColorBrush(Color.FromArgb(75, 195, 218, 255)), 1,
            new DashStyle(new[] { 2.5, 3.5 }, 0));
        var stemPen = new Pen(new SolidColorBrush(Color.FromArgb(90, 130, 210, 255)), 1,
            new DashStyle(new[] { 2.0, 3.0 }, 0));
        var footBrush = new SolidColorBrush(Color.FromArgb(115, 130, 210, 255));

        foreach (var p in _snap.Planets)
        {
            var wp = SceneGraphUtil.AccumulateWorld(p).Translation;
            bool isMoon = p.Parent != null && p.Parent.Behaviors.Any(b => b is PlanetTerrain);
            SN.Vector3 pivotW = isMoon ? SceneGraphUtil.AccumulateWorld(p.Parent!).Translation : SN.Vector3.Zero;
            float rOrb = MathF.Sqrt((wp.X - pivotW.X) * (wp.X - pivotW.X) + (wp.Z - pivotW.Z) * (wp.Z - pivotW.Z));
            if (rOrb > 25f)
            {
                var orbitCenter = new SN.Vector3(pivotW.X, wp.Y, pivotW.Z);
                Draw3DCircle(ctx, in cam, orbitCenter, rOrb, SN.Vector3.UnitX, SN.Vector3.UnitZ,
                    isMoon ? moonOrbitPen : orbitPen, 64);
            }
            if (MathF.Abs(wp.Y) > 15f)
            {
                var foot = new SN.Vector3(wp.X, 0f, wp.Z);
                Draw3DSegment(ctx, in cam, wp, foot, stemPen);
                if (cam.TryProject(foot, out var fp, out _))
                    ctx.DrawEllipse(footBrush, null, fp, 3, 3);
            }
        }

        foreach (var s in _snap.Stars)
        {
            var wp = SceneGraphUtil.AccumulateWorld(s).Translation;
            if (MathF.Abs(wp.Y) > 20f)
            {
                var foot = new SN.Vector3(wp.X, 0f, wp.Z);
                Draw3DSegment(ctx, in cam, wp, foot, new Pen(new SolidColorBrush(Color.FromArgb(75, 255, 215, 120)), 1, new DashStyle(new[] { 2.0, 3.0 }, 0)));
                if (cam.TryProject(foot, out var fp, out _))
                    ctx.DrawEllipse(new SolidColorBrush(Color.FromArgb(110, 255, 215, 120)), null, fp, 3, 3);
            }
        }

        foreach (var b in _snap.AsteroidBelts)
        {
            var wp = SceneGraphUtil.AccumulateWorld(b).Translation;
            if (MathF.Abs(wp.Y) > 15f)
            {
                var foot = new SN.Vector3(wp.X, 0f, wp.Z);
                Draw3DSegment(ctx, in cam, wp, foot, stemPen);
                if (cam.TryProject(foot, out var fp, out _))
                    ctx.DrawEllipse(footBrush, null, fp, 2.5, 2.5);
            }
        }
    }

    void Draw3DPlanet(DrawingContext ctx, in CameraFrame cam, GameObject p, SN.Vector3 primaryStarW)
    {
        var pt = p.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
        var atmo = p.Behaviors.OfType<PlanetAtmosphere>().FirstOrDefault();
        bool hasSpawner = p.Behaviors.Any(b => b is PlanetPlayerSpawner);
        var wp = SceneGraphUtil.AccumulateWorld(p).Translation;
        if (!cam.TryProject(wp, out var sp, out float depth)) return;

        float scale = pt?.GetWorldRadiusScale() ?? 1f;
        float worldR = MathF.Max(10f, (pt?.Radius ?? 1000f) * scale);
        // True 1:1 perspective radius — never capped to 62px so overlaps match Scene View accurately!
        double rPx = Math.Max(5.0, cam.ProjectRadius(worldR, depth));
        Color baseCol = SolarSystemBuilder.ResolvePlanetPreviewColor(p);
        bool sel = ReferenceEquals(p, _selected);
        bool hov = ReferenceEquals(p, _hovered);
        bool overlapping = _overlaps.Contains(p);

        // Prepare 3D ring geometry if enabled (split into back half behind planet & front half in front)
        bool hasRings = atmo != null && atmo.EnableRings;
        List<(Point A, Point B, bool Front)>? ringSegs = null;
        Pen? ringPen = null;
        if (hasRings && atmo != null)
        {
            ringSegs = Build3DRingSegments(in cam, wp, depth, worldR, atmo, out ringPen);
            if (ringPen != null)
            {
                for (int i = 0; i < ringSegs.Count; i++)
                    if (!ringSegs[i].Front) ctx.DrawLine(ringPen, ringSegs[i].A, ringSegs[i].B);
            }
        }

        // True-scale atmosphere outer halo
        if (atmo != null && atmo.Enabled)
        {
            float atmoWorldR = worldR + MathF.Max(0f, atmo.AtmosphereHeight * scale);
            double haloR = Math.Max(rPx * 1.15, cam.ProjectRadius(atmoWorldR, depth));
            var atmoBrush = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(125, baseCol.R, baseCol.G, baseCol.B), Math.Clamp(rPx / haloR, 0.4, 0.88)),
                    new GradientStop(Color.FromArgb(0, baseCol.R, baseCol.G, baseCol.B), 1.0),
                }
            };
            ctx.DrawEllipse(atmoBrush, null, sp, haloR, haloR);
        }

        // 3D Star-lit sphere shading (lit crescent aims toward primaryStarW in camera space)
        var toStar = primaryStarW - wp;
        double lx = 0.34, ly = 0.30;
        if (toStar.LengthSquared() > 1f)
        {
            var dir = SN.Vector3.Normalize(toStar);
            lx = 0.5 + SN.Vector3.Dot(dir, cam.Right) * 0.32;
            ly = 0.5 - SN.Vector3.Dot(dir, cam.Up) * 0.32;
        }
        var litCol = Color.FromRgb(
            (byte)Math.Min(255, baseCol.R + 62),
            (byte)Math.Min(255, baseCol.G + 62),
            (byte)Math.Min(255, baseCol.B + 62));
        var darkCol = Color.FromRgb(
            (byte)(baseCol.R * 0.16),
            (byte)(baseCol.G * 0.16),
            (byte)(baseCol.B * 0.22));
        var discBrush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(lx, ly, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.56, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.56, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(litCol, 0.0),
                new GradientStop(baseCol, 0.52),
                new GradientStop(darkCol, 1.0),
            }
        };
        var rimPen = new Pen(new SolidColorBrush(Color.FromArgb(145, litCol.R, litCol.G, litCol.B)), 1.1);
        ctx.DrawEllipse(discBrush, rimPen, sp, rPx, rPx);

        // Polar aurora shimmer
        if (atmo != null && atmo.EnableAurora && rPx > 8.0)
        {
            var auroraPen = new Pen(new SolidColorBrush(Color.FromArgb(175, 72, 245, 168)), Math.Clamp(rPx * 0.06, 1.2, 3.0));
            ctx.DrawEllipse(null, auroraPen, new Point(sp.X, sp.Y - rPx * 0.62), rPx * 0.42, rPx * 0.14);
        }

        // Front half of 3D planetary rings (wraps cleanly IN FRONT of the planet sphere!)
        if (ringSegs != null && ringPen != null)
        {
            for (int i = 0; i < ringSegs.Count; i++)
                if (ringSegs[i].Front) ctx.DrawLine(ringPen, ringSegs[i].A, ringSegs[i].B);
        }

        // Spawn-world green indicator pip
        if (hasSpawner)
        {
            var pipPt = new Point(sp.X + rPx * 0.78, sp.Y - rPx * 0.78);
            ctx.DrawEllipse(new SolidColorBrush(Color.Parse("#4CE08A")),
                new Pen(new SolidColorBrush(Color.Parse("#08121E")), 1.5), pipPt, 4.5, 4.5);
        }

        if (overlapping)
        {
            double envPx = Math.Max(rPx + 4, cam.ProjectRadius(SolarSystemBuilder.GetBodyEnvelopeRadius(p), depth));
            var warnPen = new Pen(new SolidColorBrush(Color.FromArgb(220, 255, 78, 92)), 1.8, new DashStyle(new[] { 4.0, 3.0 }, 0));
            ctx.DrawEllipse(null, warnPen, sp, envPx, envPx);
        }

        if (sel || hov) DrawSelectionReticle(ctx, sp, rPx + 6, sel);
        string sub = $"R {FormatMeters(worldR)}" + (hasSpawner ? " · Spawn" : "") + (overlapping ? " · ⚠ OVERLAP" : "");
        DrawBodyLabel(ctx, sp, rPx + 7, p.Name, sub, sel, overlapping);
    }

    static List<(Point A, Point B, bool Front)> Build3DRingSegments(
        in CameraFrame cam, SN.Vector3 center, float planetDepth, float worldR, PlanetAtmosphere atmo, out Pen? pen)
    {
        float innerR = worldR * MathF.Max(1.05f, atmo.RingInnerRadiusMul);
        float outerR = worldR * MathF.Max(innerR / worldR + 0.1f, atmo.RingOuterRadiusMul);
        float midR = (innerR + outerR) * 0.5f;
        float tiltRad = atmo.RingTiltDeg * (MathF.PI / 180f);
        float rollRad = atmo.RingRollDeg * (MathF.PI / 180f);
        var rot = SN.Matrix4x4.CreateRotationZ(rollRad) * SN.Matrix4x4.CreateRotationX(tiltRad);
        var axU = SN.Vector3.TransformNormal(SN.Vector3.UnitX, rot);
        var axV = SN.Vector3.TransformNormal(SN.Vector3.UnitZ, rot);

        byte rr = (byte)Math.Clamp((int)(atmo.RingColorR * 255f), 80, 255);
        byte rg = (byte)Math.Clamp((int)(atmo.RingColorG * 255f), 80, 255);
        byte rb = (byte)Math.Clamp((int)(atmo.RingColorB * 255f), 80, 255);
        byte ra = (byte)Math.Clamp((int)(atmo.RingOpacity * 210f), 75, 225);
        double bandThickPx = Math.Clamp(cam.ProjectRadius(outerR - innerR, planetDepth) * 0.65, 2.0, 28.0);
        pen = new Pen(new SolidColorBrush(Color.FromArgb(ra, rr, rg, rb)), bandThickPx, lineCap: PenLineCap.Round);

        const int segs = 56;
        var list = new List<(Point, Point, bool)>(segs);
        for (int i = 0; i < segs; i++)
        {
            float a0 = (i / (float)segs) * MathF.Tau;
            float a1 = ((i + 1) / (float)segs) * MathF.Tau;
            var p0 = center + (axU * MathF.Cos(a0) + axV * MathF.Sin(a0)) * midR;
            var p1 = center + (axU * MathF.Cos(a1) + axV * MathF.Sin(a1)) * midR;
            if (cam.TryProject(p0, out var s0, out float d0) && cam.TryProject(p1, out var s1, out float d1))
            {
                bool front = (d0 + d1) * 0.5f < planetDepth;
                list.Add((s0, s1, front));
            }
        }
        return list;
    }

    void Draw3DStar(DrawingContext ctx, in CameraFrame cam, GameObject star)
    {
        var light = star.Behaviors.OfType<Light>().FirstOrDefault();
        var wp = SceneGraphUtil.AccumulateWorld(star).Translation;
        if (!cam.TryProject(wp, out var sp, out float depth)) return;

        Color starCol = light != null
            ? (light.UseColorTemperature ? SolarSystemBuilder.KelvinToPreviewColor(light.ColorTemperature) : light.Color)
            : Color.Parse("#FFE08A");
        bool sel = ReferenceEquals(star, _selected);
        bool hov = ReferenceEquals(star, _hovered);

        double coreR = Math.Clamp(cam.ProjectRadius(280f, depth), 9.0, 24.0);
        double haloR = coreR * 2.9;
        var corona = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Colors.White, 0.0),
                new GradientStop(starCol, 0.30),
                new GradientStop(Color.FromArgb(95, starCol.R, starCol.G, starCol.B), 0.58),
                new GradientStop(Color.FromArgb(0, starCol.R, starCol.G, starCol.B), 1.0),
            }
        };
        ctx.DrawEllipse(corona, null, sp, haloR, haloR);
        ctx.DrawEllipse(new SolidColorBrush(Colors.White), null, sp, coreR * 0.55, coreR * 0.55);

        if (sel || hov) DrawSelectionReticle(ctx, sp, coreR + 8, sel);
        string sub = light != null ? $"{light.Type} · {light.Intensity:0.##}" : "Star";
        DrawBodyLabel(ctx, sp, coreR + 10, star.Name, sub, sel, overlapping: false);
    }

    void Draw3DAsteroidBelt(DrawingContext ctx, in CameraFrame cam, GameObject belt)
    {
        var af = belt.Behaviors.OfType<AsteroidField>().FirstOrDefault();
        var wp = SceneGraphUtil.AccumulateWorld(belt).Translation;
        if (!cam.TryProject(wp, out var sp, out float depth)) return;

        float fieldR = MathF.Max(10f, af?.FieldRadius ?? 300f);
        double rPx = Math.Max(10.0, cam.ProjectRadius(fieldR, depth));
        bool sel = ReferenceEquals(belt, _selected);
        bool hov = ReferenceEquals(belt, _hovered);
        bool overlapping = _overlaps.Contains(belt);

        var beltPen = new Pen(new SolidColorBrush(overlapping ? Color.Parse("#FF5C6C") : (sel ? Color.Parse("#F5C35B") : Color.FromArgb(125, 190, 175, 155))),
            sel || overlapping ? 1.8 : 1.1, new DashStyle(new[] { 3.0, 4.0 }, 0));
        Draw3DCircle(ctx, in cam, wp, fieldR, SN.Vector3.UnitX, SN.Vector3.UnitZ, beltPen, 40);

        // True 3D volumetric rock points inside the belt sphere
        int rockDots = Math.Clamp((af?.Count ?? 48) / 2, 16, 48);
        int seed = af?.Seed ?? 1;
        var rockBrush = new SolidColorBrush(Color.FromArgb(205, 206, 192, 172));
        for (int r = 0; r < rockDots; r++)
        {
            float a = ((r * 2.3999632f + seed * 0.37f) % MathF.Tau);
            float radial = 0.22f + 0.76f * (((r * 17 + seed * 31) & 255) / 255f);
            float elev = ((((r * 53 + seed * 13) & 255) / 255f) * 2f - 1f) * 0.35f;
            var rockW = wp + new SN.Vector3(MathF.Cos(a) * fieldR * radial, elev * fieldR, MathF.Sin(a) * fieldR * radial);
            if (cam.TryProject(rockW, out var rp, out float rd))
            {
                double sz = Math.Clamp(cam.ProjectRadius(MathF.Max(8f, (af?.MaxRadius ?? 16f) * 1.4f), rd), 1.4, 4.5);
                ctx.DrawEllipse(rockBrush, null, rp, sz, sz);
            }
        }

        if (sel || hov) DrawSelectionReticle(ctx, sp, rPx + 6, sel);
        string sub = $"{af?.Count ?? 0} rocks · R {FormatMeters(fieldR)}" + (overlapping ? " · ⚠ OVERLAP" : "");
        DrawBodyLabel(ctx, sp, rPx + 8, belt.Name, sub, sel, overlapping);
    }

    // ───────────────────────────── 3D Drawing Primitives ─────────────────────────────

    static void Draw3DSegment(DrawingContext ctx, in CameraFrame cam, SN.Vector3 a, SN.Vector3 b, Pen pen)
    {
        if (cam.TryProject(a, out var sa, out _) && cam.TryProject(b, out var sb, out _))
            ctx.DrawLine(pen, sa, sb);
    }

    static void Draw3DCircle(DrawingContext ctx, in CameraFrame cam, SN.Vector3 center, float radius,
        SN.Vector3 axisU, SN.Vector3 axisV, Pen pen, int segments)
    {
        bool prevOk = false;
        Point prev = default;
        for (int i = 0; i <= segments; i++)
        {
            float a = (i / (float)segments) * MathF.Tau;
            var ptW = center + (axisU * MathF.Cos(a) + axisV * MathF.Sin(a)) * radius;
            bool ok = cam.TryProject(ptW, out var sp, out _);
            if (ok && prevOk)
                ctx.DrawLine(pen, prev, sp);
            prev = sp;
            prevOk = ok;
        }
    }

    static void DrawSelectionReticle(DrawingContext ctx, Point c, double r, bool selected)
    {
        var color = selected ? Color.Parse("#58B8FF") : Color.FromArgb(150, 200, 224, 255);
        var pen = new Pen(new SolidColorBrush(color), selected ? 1.8 : 1.1,
            selected ? null : new DashStyle(new[] { 3.0, 3.0 }, 0));
        ctx.DrawEllipse(null, pen, c, r, r);

        if (selected)
        {
            double tick = 5.0;
            var tp = new Pen(new SolidColorBrush(Color.Parse("#9CD6FF")), 1.8);
            ctx.DrawLine(tp, new Point(c.X - r - tick, c.Y), new Point(c.X - r + 2, c.Y));
            ctx.DrawLine(tp, new Point(c.X + r - 2, c.Y), new Point(c.X + r + tick, c.Y));
            ctx.DrawLine(tp, new Point(c.X, c.Y - r - tick), new Point(c.X, c.Y - r + 2));
            ctx.DrawLine(tp, new Point(c.X, c.Y + r - 2), new Point(c.X, c.Y + r + tick));
        }
    }

    static void DrawBodyLabel(DrawingContext ctx, Point sp, double offsetY, string title, string subtitle, bool selected, bool overlapping)
    {
        var titleFt = MakeText(title, 11, new SolidColorBrush(selected ? Colors.White : Color.Parse("#DCE8FA")),
            selected ? FontWeight.SemiBold : FontWeight.Medium);
        var subColor = overlapping ? Color.Parse("#FF8B97") : (selected ? Color.Parse("#8FD0FF") : Color.Parse("#8DA2C2"));
        var subFt = MakeText(subtitle, 9.5, new SolidColorBrush(subColor));

        double maxW = Math.Max(titleFt.Width, subFt.Width);
        double pillW = maxW + 12;
        double pillH = titleFt.Height + subFt.Height + 6;
        var pillRect = new Rect(sp.X - pillW * 0.5, sp.Y + offsetY, pillW, pillH);

        var pillBg = new SolidColorBrush(overlapping
            ? Color.FromArgb(205, 82, 18, 28)
            : (selected ? Color.FromArgb(205, 18, 42, 74) : Color.FromArgb(155, 8, 13, 25)));
        var pillBorder = new Pen(new SolidColorBrush(overlapping
            ? Color.Parse("#FF5C6C")
            : (selected ? Color.FromArgb(200, 88, 184, 255) : Color.FromArgb(65, 130, 165, 215))), 1);
        ctx.DrawRectangle(pillBg, pillBorder, new RoundedRect(pillRect, 4));
        ctx.DrawText(titleFt, new Point(sp.X - titleFt.Width * 0.5, pillRect.Y + 3));
        ctx.DrawText(subFt, new Point(sp.X - subFt.Width * 0.5, pillRect.Y + 3 + titleFt.Height));
    }

    static FormattedText MakeText(string text, double size, IBrush brush, FontWeight weight = FontWeight.Normal)
        => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, weight), size, brush);

    static double ChooseGridStepMeters(double rough)
    {
        double[] nice = { 100, 250, 500, 1000, 2000, 5000, 10000, 25000, 50000, 100000 };
        for (int i = 0; i < nice.Length; i++)
            if (nice[i] >= rough) return nice[i];
        return 100000;
    }

    static string FormatMeters(double m)
        => m >= 1000.0 ? $"{m / 1000.0:0.#} km" : $"{m:0} m";

    static (SN.Vector3 Dir, double R, byte A)[] Build3DStarfield(int count)
    {
        var list = new (SN.Vector3, double, byte)[count];
        uint s = 0x5EED1234u;
        double Next()
        {
            s ^= s << 13; s ^= s >> 17; s ^= s << 5;
            return (s & 0xFFFFFFu) / (double)0x1000000u;
        }
        for (int i = 0; i < count; i++)
        {
            double u = Next() * 2.0 - 1.0;
            double theta = Next() * Math.PI * 2.0;
            double rr = Math.Sqrt(Math.Max(0.0, 1.0 - u * u));
            var dir = new SN.Vector3((float)(rr * Math.Cos(theta)), (float)u, (float)(rr * Math.Sin(theta)));
            double r = 0.6 + Next() * 1.4;
            byte a = (byte)(60 + (int)(Next() * 175));
            list[i] = (dir, r, a);
        }
        return list;
    }
}
