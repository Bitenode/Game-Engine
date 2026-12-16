#nullable enable
using System;
using Avalonia;
using Avalonia.Media;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core;

/// <summary>
/// Scene View–only light helpers: little icons at each light plus direction / range cues.
/// </summary>
public static class LightOverlay
{
    const double IconPixels = 16;
    const float DirectionalRayLength = 2.4f;

    public static void DrawLightIcons(
        DrawingContext ctx,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        Size sz)
    {
        var vp = view * proj;
        var lights = Light.AllLights;
        for (int i = 0; i < lights.Count; i++)
        {
            var light = lights[i];
            if (light == null || !light.IsActiveAndEnabled) continue;

            var pos = light.GetWorldPosition();
            var tint = IconColor(light);

            switch (light.Type)
            {
                case LightType.Directional:
                    DrawDirectional(ctx, vp, sz, light, pos, tint);
                    break;
                case LightType.Spot:
                    DrawSpot(ctx, vp, sz, light, pos, tint);
                    break;
                default:
                    DrawPoint(ctx, vp, sz, light, pos, tint);
                    break;
            }

            if (OverlayPrimitives.TryProject(pos, in vp, sz, out var screen))
            {
                var kind = light.Type switch
                {
                    LightType.Spot => LightIconKind.Spot,
                    LightType.Point => LightIconKind.Point,
                    _ => LightIconKind.Directional
                };
                OverlayPrimitives.DrawLightIcon(ctx, screen, tint, kind, IconPixels);
            }
        }
    }

    static Color IconColor(Light light)
    {
        // Keep icons readable even when the light is nearly black.
        byte r = (byte)Math.Clamp((int)(light.Color.R * Math.Clamp(light.Intensity, 0.35f, 2f)), 40, 255);
        byte g = (byte)Math.Clamp((int)(light.Color.G * Math.Clamp(light.Intensity, 0.35f, 2f)), 40, 255);
        byte b = (byte)Math.Clamp((int)(light.Color.B * Math.Clamp(light.Intensity, 0.35f, 2f)), 40, 255);
        return Color.FromRgb(r, g, b);
    }

    static void DrawDirectional(
        DrawingContext ctx, SN.Matrix4x4 vp, Size sz, Light light, SN.Vector3 pos, Color tint)
    {
        var dir = light.GetWorldDirection();
        OverlayPrimitives.DrawDirectionArrow(ctx, vp, sz, pos, dir, DirectionalRayLength, tint, 2);
    }

    static void DrawPoint(
        DrawingContext ctx, SN.Matrix4x4 vp, Size sz, Light light, SN.Vector3 pos, Color tint)
    {
        float range = Math.Clamp(light.Range, 0.25f, 200f);
        // Soft range ring in the XZ plane + a few radial spokes so falloff direction is obvious.
        const int segments = 32;
        SN.Vector3 prev = default;
        for (int i = 0; i <= segments; i++)
        {
            float a = (i / (float)segments) * MathF.PI * 2f;
            var p = pos + new SN.Vector3(MathF.Cos(a) * range, 0f, MathF.Sin(a) * range);
            if (i > 0)
                OverlayPrimitives.DrawLine3D(ctx, vp, sz, prev, p, Color.FromArgb(110, tint.R, tint.G, tint.B), 1);
            prev = p;
        }

        OverlayPrimitives.DrawLine3D(ctx, vp, sz, pos, pos + new SN.Vector3(range, 0, 0), tint, 1.25);
        OverlayPrimitives.DrawLine3D(ctx, vp, sz, pos, pos + new SN.Vector3(-range, 0, 0), tint, 1.25);
        OverlayPrimitives.DrawLine3D(ctx, vp, sz, pos, pos + new SN.Vector3(0, 0, range), tint, 1.25);
        OverlayPrimitives.DrawLine3D(ctx, vp, sz, pos, pos + new SN.Vector3(0, 0, -range), tint, 1.25);
        OverlayPrimitives.DrawLine3D(ctx, vp, sz, pos, pos + new SN.Vector3(0, range, 0), tint, 1.25);
        OverlayPrimitives.DrawLine3D(ctx, vp, sz, pos, pos + new SN.Vector3(0, -range, 0), tint, 1.25);
    }

    static void DrawSpot(
        DrawingContext ctx, SN.Matrix4x4 vp, Size sz, Light light, SN.Vector3 pos, Color tint)
    {
        var dir = light.GetWorldDirection();
        if (dir.LengthSquared() < 1e-10f) dir = new SN.Vector3(0, -1, 0);
        dir = SN.Vector3.Normalize(dir);

        float range = Math.Clamp(light.Range, 0.25f, 200f);
        OverlayPrimitives.DrawDirectionArrow(ctx, vp, sz, pos, dir, range, tint, 2);

        // Outer cone ring at the end of the range.
        float outerRad = MathF.Tan(Math.Clamp(light.OuterAngle, 1f, 89f) * (MathF.PI / 180f)) * range;
        float innerRad = MathF.Tan(Math.Clamp(light.InnerAngle, 0.5f, light.OuterAngle) * (MathF.PI / 180f)) * range;
        var tip = pos + dir * range;

        var up = MathF.Abs(SN.Vector3.Dot(dir, SN.Vector3.UnitY)) > 0.95f ? SN.Vector3.UnitX : SN.Vector3.UnitY;
        var right = SN.Vector3.Normalize(SN.Vector3.Cross(up, dir));
        up = SN.Vector3.Normalize(SN.Vector3.Cross(dir, right));

        DrawConeRing(ctx, vp, sz, pos, tip, right, up, outerRad, Color.FromArgb(160, tint.R, tint.G, tint.B));
        DrawConeRing(ctx, vp, sz, pos, tip, right, up, innerRad, Color.FromArgb(90, tint.R, tint.G, tint.B), spokes: false);
    }

    static void DrawConeRing(
        DrawingContext ctx, SN.Matrix4x4 vp, Size sz,
        SN.Vector3 origin, SN.Vector3 tip, SN.Vector3 right, SN.Vector3 up, float radius,
        Color color, bool spokes = true)
    {
        const int segments = 24;
        SN.Vector3 prev = default;
        for (int i = 0; i <= segments; i++)
        {
            float a = (i / (float)segments) * MathF.PI * 2f;
            var p = tip + right * (MathF.Cos(a) * radius) + up * (MathF.Sin(a) * radius);
            if (i > 0)
                OverlayPrimitives.DrawLine3D(ctx, vp, sz, prev, p, color, 1);
            if (spokes && i % 6 == 0)
                OverlayPrimitives.DrawLine3D(ctx, vp, sz, origin, p, color, 1);
            prev = p;
        }
    }
}
