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
/// Interactive 2D top-down cosmic orrery canvas for the Solar System Creator.
/// Renders stars, planets (with atmosphere halos, rings, auroras, and terminator shading),
/// moons, orbital tracks, and asteroid belts; supports click-select, drag-to-reposition,
/// pan, zoom, and double-click to frame in Scene View.
/// </summary>
public sealed class SolarSystemMapCanvas : Control
{
    SolarSystemBuilder.SolarSystemSnapshot _snap = new();
    GameObject? _selected;
    GameObject? _hovered;

    // View transform: world XZ (meters) -> screen pixels
    double _panX;
    double _panZ;
    double _pixelsPerMeter = 0.035;

    // Interaction state
    bool _panning;
    bool _draggingBody;
    GameObject? _dragTarget;
    Point _lastPointer;
    Point _dragStartScreen;
    DateTime _lastClickTime;
    GameObject? _lastClickedBody;

    // Deterministic background stars (normalized [0,1] coords + size/alpha)
    static readonly (double X, double Y, double R, byte A)[] s_bgStars = BuildStarfield(140);

    public event Action<GameObject?>? BodySelected;
    public event Action<GameObject>? BodyMoved;
    public event Action<GameObject>? BodyDoubleClicked;

    public SolarSystemMapCanvas()
    {
        ClipToBounds = true;
    }

    public void SetData(SolarSystemBuilder.SolarSystemSnapshot snapshot, GameObject? selected)
    {
        _snap = snapshot;
        _selected = selected;
        InvalidateVisual();
    }

    public void FitAll()
    {
        double w = Math.Max(200, Bounds.Width);
        double h = Math.Max(200, Bounds.Height);

        double minX = 0, maxX = 0, minZ = 0, maxZ = 0;
        bool any = false;
        void Expand(SN.Vector3 pos, float r)
        {
            if (!any)
            {
                minX = pos.X - r; maxX = pos.X + r;
                minZ = pos.Z - r; maxZ = pos.Z + r;
                any = true;
            }
            else
            {
                minX = Math.Min(minX, pos.X - r);
                maxX = Math.Max(maxX, pos.X + r);
                minZ = Math.Min(minZ, pos.Z - r);
                maxZ = Math.Max(maxZ, pos.Z + r);
            }
        }

        foreach (var p in _snap.Planets)
        {
            var pt = p.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
            Expand(SceneGraphUtil.AccumulateWorld(p).Translation, (pt?.Radius ?? 1000f) * 1.4f);
        }
        foreach (var b in _snap.AsteroidBelts)
        {
            var af = b.Behaviors.OfType<AsteroidField>().FirstOrDefault();
            Expand(SceneGraphUtil.AccumulateWorld(b).Translation, af?.FieldRadius ?? 300f);
        }
        foreach (var s in _snap.Stars)
        {
            var pos = SceneGraphUtil.AccumulateWorld(s).Translation;
            if (pos.LengthSquared() < 1e10f)
                Expand(pos, 500f);
        }

        if (!any)
        {
            _panX = 0;
            _panZ = 0;
            _pixelsPerMeter = 0.04;
        }
        else
        {
            _panX = (minX + maxX) * 0.5;
            _panZ = (minZ + maxZ) * 0.5;
            double spanX = Math.Max(2400.0, maxX - minX);
            double spanZ = Math.Max(2400.0, maxZ - minZ);
            double pad = 0.78;
            _pixelsPerMeter = Math.Clamp(Math.Min((w * pad) / spanX, (h * pad) / spanZ), 0.0012, 0.45);
        }

        InvalidateVisual();
    }

    Point WorldToScreen(double wx, double wz)
    {
        double cx = Bounds.Width * 0.5;
        double cy = Bounds.Height * 0.5;
        return new Point(cx + (wx - _panX) * _pixelsPerMeter, cy + (wz - _panZ) * _pixelsPerMeter);
    }

    (double X, double Z) ScreenToWorld(Point pt)
    {
        double cx = Bounds.Width * 0.5;
        double cy = Bounds.Height * 0.5;
        return (_panX + (pt.X - cx) / _pixelsPerMeter, _panZ + (pt.Y - cy) / _pixelsPerMeter);
    }

    double PlanetVisualRadiusPx(float worldRadius)
        => Math.Clamp(Math.Max(12.0, worldRadius * _pixelsPerMeter), 11.0, 62.0);

    GameObject? HitTestBody(Point screenPt)
    {
        // Check planets/moons first (smallest visual radius wins when overlapping)
        GameObject? best = null;
        double bestDist = double.MaxValue;
        foreach (var p in _snap.Planets)
        {
            var pt = p.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
            var wp = SceneGraphUtil.AccumulateWorld(p).Translation;
            var sp = WorldToScreen(wp.X, wp.Z);
            double r = PlanetVisualRadiusPx(pt?.Radius ?? 1000f) + 6.0;
            double d = double.Hypot(screenPt.X - sp.X, screenPt.Y - sp.Y);
            if (d <= r && d < bestDist) { bestDist = d; best = p; }
        }
        if (best != null) return best;

        foreach (var s in _snap.Stars)
        {
            var wp = SceneGraphUtil.AccumulateWorld(s).Translation;
            var sp = WorldToScreen(wp.X, wp.Z);
            double d = double.Hypot(screenPt.X - sp.X, screenPt.Y - sp.Y);
            if (d <= 24.0 && d < bestDist) { bestDist = d; best = s; }
        }
        if (best != null) return best;

        foreach (var b in _snap.AsteroidBelts)
        {
            var af = b.Behaviors.OfType<AsteroidField>().FirstOrDefault();
            var wp = SceneGraphUtil.AccumulateWorld(b).Translation;
            var sp = WorldToScreen(wp.X, wp.Z);
            double r = Math.Clamp((af?.FieldRadius ?? 300f) * _pixelsPerMeter, 16.0, 72.0);
            double d = double.Hypot(screenPt.X - sp.X, screenPt.Y - sp.Y);
            if (d <= r + 8.0 && d < bestDist) { bestDist = d; best = b; }
        }
        return best;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        _lastPointer = pt;

        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            _panning = true;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (props.IsLeftButtonPressed)
        {
            var hit = HitTestBody(pt);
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
                    _dragTarget = hit;
                    _dragStartScreen = pt;
                    e.Pointer.Capture(this);
                }
                InvalidateVisual();
                e.Handled = true;
            }
            else
            {
                // Left-drag on empty space also pans smoothly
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

        if (_panning)
        {
            _panX -= dx / _pixelsPerMeter;
            _panZ -= dy / _pixelsPerMeter;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_draggingBody && _dragTarget != null)
        {
            if (double.Hypot(pt.X - _dragStartScreen.X, pt.Y - _dragStartScreen.Y) >= 3.0)
            {
                var (wx, wz) = ScreenToWorld(pt);
                var curW = SceneGraphUtil.AccumulateWorld(_dragTarget).Translation;
                var newWorld = new SN.Vector3((float)wx, curW.Y, (float)wz);
                SceneGraphUtil.SetPositionWorld(_dragTarget, newWorld);
                BodyMoved?.Invoke(_dragTarget);
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        var over = HitTestBody(pt);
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
        if (_panning || _draggingBody)
        {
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
        var pt = e.GetPosition(this);
        var before = ScreenToWorld(pt);
        double factor = e.Delta.Y > 0 ? 1.18 : (1.0 / 1.18);
        _pixelsPerMeter = Math.Clamp(_pixelsPerMeter * factor, 0.0005, 0.65);
        var after = ScreenToWorld(pt);
        _panX += before.X - after.X;
        _panZ += before.Z - after.Z;
        InvalidateVisual();
        e.Handled = true;
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 2 || h <= 2) return;

        // 1. Deep-space radial gradient background
        var bgBrush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.48, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.48, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.85, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.85, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse("#0E152B"), 0.0),
                new GradientStop(Color.Parse("#070B17"), 0.55),
                new GradientStop(Color.Parse("#03050B"), 1.0),
            }
        };
        ctx.FillRectangle(bgBrush, new Rect(0, 0, w, h));

        // Subtle violet/cyan nebula accents
        var neb1 = new RadialGradientBrush
        {
            Center = new RelativePoint(0.22, 0.25, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.22, 0.25, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.45, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.45, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(26, 98, 70, 210), 0.0),
                new GradientStop(Color.FromArgb(0, 98, 70, 210), 1.0),
            }
        };
        ctx.FillRectangle(neb1, new Rect(0, 0, w, h));

        var neb2 = new RadialGradientBrush
        {
            Center = new RelativePoint(0.80, 0.76, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.80, 0.76, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.42, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.42, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(22, 36, 148, 212), 0.0),
                new GradientStop(Color.FromArgb(0, 36, 148, 212), 1.0),
            }
        };
        ctx.FillRectangle(neb2, new Rect(0, 0, w, h));

        // 2. Crisp starfield dots
        for (int i = 0; i < s_bgStars.Length; i++)
        {
            var st = s_bgStars[i];
            var sb = new SolidColorBrush(Color.FromArgb(st.A, 216, 232, 255));
            ctx.DrawEllipse(sb, null, new Point(st.X * w, st.Y * h), st.R, st.R);
        }

        // 3. Polar grid & origin axes
        var origin = WorldToScreen(0, 0);
        var axisPen = new Pen(new SolidColorBrush(Color.FromArgb(26, 125, 165, 220)), 1);
        ctx.DrawLine(axisPen, new Point(0, origin.Y), new Point(w, origin.Y));
        ctx.DrawLine(axisPen, new Point(origin.X, 0), new Point(origin.X, h));

        double stepMeters = ChooseGridStepMeters(120.0 / _pixelsPerMeter);
        var ringPen = new Pen(new SolidColorBrush(Color.FromArgb(24, 125, 165, 220)), 1);
        var gridTextBrush = new SolidColorBrush(Color.FromArgb(110, 155, 185, 225));
        for (int k = 1; k <= 8; k++)
        {
            double distM = stepMeters * k;
            double rPx = distM * _pixelsPerMeter;
            if (rPx > Math.Max(w, h) * 1.4) break;
            ctx.DrawEllipse(null, ringPen, origin, rPx, rPx);
            var lbl = FormatMeters(distM);
            var ft = MakeText(lbl, 9.5, gridTextBrush);
            ctx.DrawText(ft, new Point(origin.X + rPx + 4, origin.Y - 12));
        }

        // Resolve primary star position (for lighting crescent & orbit center)
        SN.Vector3 primaryStarW = SN.Vector3.Zero;
        bool hasPrimaryStar = _snap.Stars.Count > 0;
        if (hasPrimaryStar)
            primaryStarW = SceneGraphUtil.AccumulateWorld(_snap.Stars[0]).Translation;

        // 4. Orbital tracks for planets & moons
        var orbitPen = new Pen(new SolidColorBrush(Color.FromArgb(52, 130, 185, 255)), 1,
            dashStyle: new DashStyle(new[] { 4.0, 5.0 }, 0));
        var moonOrbitPen = new Pen(new SolidColorBrush(Color.FromArgb(65, 190, 210, 255)), 1,
            dashStyle: new DashStyle(new[] { 2.5, 3.5 }, 0));

        foreach (var p in _snap.Planets)
        {
            var wp = SceneGraphUtil.AccumulateWorld(p).Translation;
            bool isMoon = p.Parent != null && p.Parent.Behaviors.Any(b => b is PlanetTerrain);
            SN.Vector3 pivotW = isMoon
                ? SceneGraphUtil.AccumulateWorld(p.Parent!).Translation
                : SN.Vector3.Zero;
            double rM = double.Hypot(wp.X - pivotW.X, wp.Z - pivotW.Z);
            if (rM > 20.0)
            {
                var pivotSp = WorldToScreen(pivotW.X, pivotW.Z);
                double rPx = rM * _pixelsPerMeter;
                ctx.DrawEllipse(null, isMoon ? moonOrbitPen : orbitPen, pivotSp, rPx, rPx);
            }
        }

        // 5. Asteroid belts
        foreach (var belt in _snap.AsteroidBelts)
        {
            var af = belt.Behaviors.OfType<AsteroidField>().FirstOrDefault();
            var wp = SceneGraphUtil.AccumulateWorld(belt).Translation;
            var sp = WorldToScreen(wp.X, wp.Z);
            double rPx = Math.Clamp((af?.FieldRadius ?? 300f) * _pixelsPerMeter, 18.0, 86.0);
            bool sel = ReferenceEquals(belt, _selected);
            bool hov = ReferenceEquals(belt, _hovered);

            var beltBrush = new SolidColorBrush(Color.FromArgb(24, 178, 162, 138));
            var beltPen = new Pen(new SolidColorBrush(sel ? Color.Parse("#F5C35B") : Color.FromArgb(140, 186, 172, 152)),
                sel ? 2.0 : 1.2, new DashStyle(new[] { 2.0, 4.0 }, 0));
            ctx.DrawEllipse(beltBrush, beltPen, sp, rPx, rPx);

            // Scatter deterministic rock dots inside the belt circle
            int rockDots = Math.Clamp((af?.Count ?? 48) / 3, 10, 36);
            int seed = af?.Seed ?? 1;
            var rockBrush = new SolidColorBrush(Color.FromArgb(195, 204, 190, 170));
            for (int r = 0; r < rockDots; r++)
            {
                double a = (r * 2.3999632 + seed * 0.37) % (Math.PI * 2.0);
                double frac = 0.25 + 0.68 * (((r * 17 + seed * 31) & 255) / 255.0);
                double px = sp.X + Math.Cos(a) * rPx * frac;
                double py = sp.Y + Math.Sin(a) * rPx * frac;
                double sz = 1.4 + ((r + seed) % 3) * 0.6;
                ctx.DrawEllipse(rockBrush, null, new Point(px, py), sz, sz);
            }

            if (sel || hov) DrawSelectionReticle(ctx, sp, rPx + 6, sel);
            DrawBodyLabel(ctx, sp, rPx + 8, belt.Name, $"{af?.Count ?? 0} rocks", sel);
        }

        // 6. Stars
        foreach (var star in _snap.Stars)
        {
            var light = star.Behaviors.OfType<Light>().FirstOrDefault();
            var wp = SceneGraphUtil.AccumulateWorld(star).Translation;
            var sp = WorldToScreen(wp.X, wp.Z);
            Color starCol = light != null
                ? (light.UseColorTemperature ? SolarSystemBuilder.KelvinToPreviewColor(light.ColorTemperature) : light.Color)
                : Color.Parse("#FFE08A");
            bool sel = ReferenceEquals(star, _selected);
            bool hov = ReferenceEquals(star, _hovered);

            double coreR = 12.0;
            double haloR = 34.0;
            var corona = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Colors.White, 0.0),
                    new GradientStop(starCol, 0.32),
                    new GradientStop(Color.FromArgb(95, starCol.R, starCol.G, starCol.B), 0.60),
                    new GradientStop(Color.FromArgb(0, starCol.R, starCol.G, starCol.B), 1.0),
                }
            };
            ctx.DrawEllipse(corona, null, sp, haloR, haloR);
            ctx.DrawEllipse(new SolidColorBrush(Colors.White), null, sp, coreR * 0.55, coreR * 0.55);

            if (sel || hov) DrawSelectionReticle(ctx, sp, 22, sel);
            string sub = light != null ? $"{light.Type} · {light.Intensity:0.##}" : "Star";
            DrawBodyLabel(ctx, sp, 20, star.Name, sub, sel);
        }

        // 7. Planets & Moons
        foreach (var p in _snap.Planets)
        {
            var pt = p.Behaviors.OfType<PlanetTerrain>().FirstOrDefault();
            var atmo = p.Behaviors.OfType<PlanetAtmosphere>().FirstOrDefault();
            bool hasSpawner = p.Behaviors.Any(b => b is PlanetPlayerSpawner);
            var wp = SceneGraphUtil.AccumulateWorld(p).Translation;
            var sp = WorldToScreen(wp.X, wp.Z);
            float worldR = pt?.Radius ?? 1000f;
            double rPx = PlanetVisualRadiusPx(worldR);
            Color baseCol = SolarSystemBuilder.ResolvePlanetPreviewColor(p);
            bool sel = ReferenceEquals(p, _selected);
            bool hov = ReferenceEquals(p, _hovered);

            // Atmosphere outer halo
            if (atmo != null && atmo.Enabled)
            {
                double haloR = rPx * 1.48;
                var atmoBrush = new RadialGradientBrush
                {
                    Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                    GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                    RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
                    RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(120, baseCol.R, baseCol.G, baseCol.B), 0.58),
                        new GradientStop(Color.FromArgb(0, baseCol.R, baseCol.G, baseCol.B), 1.0),
                    }
                };
                ctx.DrawEllipse(atmoBrush, null, sp, haloR, haloR);
            }

            // Planetary rings (back/full tilted ellipse)
            if (atmo != null && atmo.EnableRings)
            {
                byte rr = (byte)Math.Clamp((int)(atmo.RingColorR * 255f), 80, 255);
                byte rg = (byte)Math.Clamp((int)(atmo.RingColorG * 255f), 80, 255);
                byte rb = (byte)Math.Clamp((int)(atmo.RingColorB * 255f), 80, 255);
                byte ra = (byte)Math.Clamp((int)(atmo.RingOpacity * 210f), 70, 220);
                double ringOuter = rPx * Math.Clamp(atmo.RingOuterRadiusMul, 1.5f, 2.6f);
                double ringThick = Math.Max(3.0, rPx * 0.28);
                var ringPen2 = new Pen(new SolidColorBrush(Color.FromArgb(ra, rr, rg, rb)), ringThick);
                using (ctx.PushTransform(Matrix.CreateTranslation(-sp.X, -sp.Y)
                    * Matrix.CreateRotation(-0.32)
                    * Matrix.CreateTranslation(sp.X, sp.Y)))
                {
                    ctx.DrawEllipse(null, ringPen2, sp, ringOuter, ringOuter * 0.32);
                }
            }

            // Shaded planet disc (lit toward primary star)
            double lx = 0.32, ly = 0.30;
            if (hasPrimaryStar)
            {
                double vx = primaryStarW.X - wp.X;
                double vz = primaryStarW.Z - wp.Z;
                double len = double.Hypot(vx, vz);
                if (len > 1.0)
                {
                    lx = 0.5 + (vx / len) * 0.28;
                    ly = 0.5 + (vz / len) * 0.28;
                }
            }
            var litCol = Color.FromRgb(
                (byte)Math.Min(255, baseCol.R + 55),
                (byte)Math.Min(255, baseCol.G + 55),
                (byte)Math.Min(255, baseCol.B + 55));
            var darkCol = Color.FromRgb(
                (byte)(baseCol.R * 0.22),
                (byte)(baseCol.G * 0.22),
                (byte)(baseCol.B * 0.26));
            var discBrush = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(lx, ly, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.55, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.55, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(litCol, 0.0),
                    new GradientStop(baseCol, 0.52),
                    new GradientStop(darkCol, 1.0),
                }
            };
            var rimPen = new Pen(new SolidColorBrush(Color.FromArgb(140, litCol.R, litCol.G, litCol.B)), 1.1);
            ctx.DrawEllipse(discBrush, rimPen, sp, rPx, rPx);

            // Polar aurora shimmer arc
            if (atmo != null && atmo.EnableAurora)
            {
                var auroraPen = new Pen(new SolidColorBrush(Color.FromArgb(170, 72, 245, 168)), 1.8);
                ctx.DrawEllipse(null, auroraPen, new Point(sp.X, sp.Y - rPx * 0.62), rPx * 0.42, rPx * 0.14);
            }

            // Spawn-world indicator pip
            if (hasSpawner)
            {
                var pipPt = new Point(sp.X + rPx * 0.78, sp.Y - rPx * 0.78);
                ctx.DrawEllipse(new SolidColorBrush(Color.Parse("#4CE08A")),
                    new Pen(new SolidColorBrush(Color.Parse("#08121E")), 1.5), pipPt, 4.5, 4.5);
            }

            if (sel || hov) DrawSelectionReticle(ctx, sp, rPx + 6, sel);
            string sub = $"R {FormatMeters(worldR)}" + (hasSpawner ? " · Spawn" : "");
            DrawBodyLabel(ctx, sp, rPx + 7, p.Name, sub, sel);
        }

        // 8. Bottom-left subtle HUD hint
        var hint = MakeText("Click: Select   ·   Drag body: Move orbit   ·   Double-click: Frame in Scene   ·   Scroll: Zoom   ·   Right-drag: Pan",
            10, new SolidColorBrush(Color.FromArgb(140, 178, 200, 232)));
        ctx.DrawText(hint, new Point(12, h - 22));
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

    static void DrawBodyLabel(DrawingContext ctx, Point sp, double offsetY, string title, string subtitle, bool selected)
    {
        var titleFt = MakeText(title, 11, new SolidColorBrush(selected ? Colors.White : Color.Parse("#DCE8FA")),
            selected ? FontWeight.SemiBold : FontWeight.Medium);
        var subFt = MakeText(subtitle, 9.5, new SolidColorBrush(selected ? Color.Parse("#8FD0FF") : Color.Parse("#8DA2C2")));

        double maxW = Math.Max(titleFt.Width, subFt.Width);
        double pillW = maxW + 12;
        double pillH = titleFt.Height + subFt.Height + 6;
        var pillRect = new Rect(sp.X - pillW * 0.5, sp.Y + offsetY, pillW, pillH);

        var pillBg = new SolidColorBrush(selected ? Color.FromArgb(205, 18, 42, 74) : Color.FromArgb(155, 8, 13, 25));
        var pillBorder = new Pen(new SolidColorBrush(selected ? Color.FromArgb(200, 88, 184, 255) : Color.FromArgb(65, 130, 165, 215)), 1);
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
    {
        if (m >= 1000.0) return $"{m / 1000.0:0.#} km";
        return $"{m:0} m";
    }

    static (double X, double Y, double R, byte A)[] BuildStarfield(int count)
    {
        var list = new (double, double, double, byte)[count];
        uint s = 0x5EED1234u;
        double Next()
        {
            s ^= s << 13; s ^= s >> 17; s ^= s << 5;
            return (s & 0xFFFFFFu) / (double)0x1000000u;
        }
        for (int i = 0; i < count; i++)
        {
            double x = Next();
            double y = Next();
            double r = 0.6 + Next() * 1.3;
            byte a = (byte)(65 + (int)(Next() * 165));
            list[i] = (x, y, r, a);
        }
        return list;
    }
}
