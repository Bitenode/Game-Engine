#nullable enable
using System;
using Avalonia;
using Avalonia.Media;
using SN = System.Numerics;

namespace Game_Engine.Core;

public static class OverlayPrimitives
{
    public static void DrawLine3D(
        DrawingContext ctx, SN.Matrix4x4 vp, Size size,
        SN.Vector3 a, SN.Vector3 b, Color c, double th = 1)
    {
        if (!Projection.TryProjectSegment(a, b, vp, size, out var s0, out var s1)) return;
        ctx.DrawLine(new Pen(new SolidColorBrush(c), th), s0, s1);
    }

    public static bool TryProject(
        SN.Vector3 world, in SN.Matrix4x4 vp, Size size, out Point screen)
        => Projection.ProjectToScreenVP(world, in vp, size, out screen);

    /// <summary>World-space ray with a screen-space arrowhead so direction stays readable.</summary>
    public static void DrawDirectionArrow(
        DrawingContext ctx, SN.Matrix4x4 vp, Size size,
        SN.Vector3 origin, SN.Vector3 dir, float length, Color color, double thickness = 1.75)
    {
        if (dir.LengthSquared() < 1e-10f) return;
        dir = SN.Vector3.Normalize(dir);
        var tip = origin + dir * length;
        if (!Projection.TryProjectSegment(origin, tip, vp, size, out var s0, out var s1)) return;

        var brush = new SolidColorBrush(color);
        var pen = new Pen(brush, thickness);
        ctx.DrawLine(pen, s0, s1);

        double dx = s1.X - s0.X;
        double dy = s1.Y - s0.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 4) return;

        double ux = dx / len;
        double uy = dy / len;
        double px = -uy;
        double py = ux;
        const double head = 7.0;
        var left = new Point(s1.X - ux * head + px * head * 0.45, s1.Y - uy * head + py * head * 0.45);
        var right = new Point(s1.X - ux * head - px * head * 0.45, s1.Y - uy * head - py * head * 0.45);
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(s1, true);
            g.LineTo(left);
            g.LineTo(right);
            g.EndFigure(true);
        }
        ctx.DrawGeometry(brush, null, geo);
    }

    public static void DrawCameraIcon(DrawingContext ctx, Point center, Color color, double pixelSize = 16)
    {
        double s = pixelSize;
        // Body (film box) + lens wedge, matching the hierarchy camera glyph.
        double bx0 = center.X - s * 0.42;
        double by0 = center.Y - s * 0.28;
        double bw = s * 0.55;
        double bh = s * 0.56;
        var body = new Rect(bx0, by0, bw, bh);
        var lens = new StreamGeometry();
        using (var g = lens.Open())
        {
            g.BeginFigure(new Point(bx0 + bw, by0 + bh * 0.22), true);
            g.LineTo(new Point(center.X + s * 0.48, by0));
            g.LineTo(new Point(center.X + s * 0.48, by0 + bh));
            g.LineTo(new Point(bx0 + bw, by0 + bh * 0.78));
            g.EndFigure(true);
        }

        var fill = new SolidColorBrush(color);
        var outline = new Pen(new SolidColorBrush(Color.FromArgb(220, 20, 20, 20)), 1.2);
        ctx.DrawRectangle(fill, outline, body, 2, 2);
        ctx.DrawGeometry(fill, outline, lens);
    }

    public static void DrawLightIcon(
        DrawingContext ctx, Point center, Color color, LightIconKind kind, double pixelSize = 16)
    {
        var fill = new SolidColorBrush(color);
        var outline = new Pen(new SolidColorBrush(Color.FromArgb(220, 20, 20, 20)), 1.15);
        double r = pixelSize * 0.28;

        if (kind == LightIconKind.Point)
        {
            // Bulb body + base.
            ctx.DrawEllipse(fill, outline, center, r, r);
            var baseRect = new Rect(center.X - r * 0.45, center.Y + r * 0.55, r * 0.9, r * 0.55);
            ctx.DrawRectangle(fill, outline, baseRect, 1, 1);
            return;
        }

        // Shared sun disk for directional / spot.
        ctx.DrawEllipse(fill, outline, center, r, r);
        var rayPen = new Pen(fill, 1.4);
        if (kind == LightIconKind.Directional)
        {
            for (int i = 0; i < 8; i++)
            {
                double a = i * (Math.PI / 4.0);
                double c = Math.Cos(a);
                double s = Math.Sin(a);
                var inner = new Point(center.X + c * r * 1.25, center.Y + s * r * 1.25);
                var outer = new Point(center.X + c * r * 2.05, center.Y + s * r * 2.05);
                ctx.DrawLine(rayPen, inner, outer);
            }
        }
        else
        {
            // Spot: short cone wedge beneath the disk.
            var cone = new StreamGeometry();
            using (var g = cone.Open())
            {
                g.BeginFigure(new Point(center.X, center.Y + r * 0.2), true);
                g.LineTo(new Point(center.X - r * 1.35, center.Y + r * 2.1));
                g.LineTo(new Point(center.X + r * 1.35, center.Y + r * 2.1));
                g.EndFigure(true);
            }
            ctx.DrawGeometry(new SolidColorBrush(Color.FromArgb(140, color.R, color.G, color.B)), outline, cone);
        }
    }
}

public enum LightIconKind
{
    Directional,
    Point,
    Spot
}
