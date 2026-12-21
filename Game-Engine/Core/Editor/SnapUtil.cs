#if !PLAYER
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Editor;

/// <summary>Snapping math shared by the Scene View transform gizmos.</summary>
public static class SnapUtil
{
    /// <summary>Snapping is on when the toolbar toggle is on, or temporarily inverted while Ctrl is held.</summary>
    public static bool IsActive(bool toggled, bool ctrlHeld) => toggled ^ ctrlHeld;

    /// <summary>Round <paramref name="value"/> to the nearest multiple of <paramref name="step"/> (no-op for step ≤ 0).</summary>
    public static float Snap(float value, float step)
        => step > 1e-6f ? MathF.Round(value / step) * step : value;

    /// <summary>Snap a rotation delta in degrees to <paramref name="stepDegrees"/> increments.</summary>
    public static float SnapAngle(float degrees, float stepDegrees) => Snap(degrees, stepDegrees);

    /// <summary>
    /// Snap a scale multiplier to <paramref name="increment"/> steps (1.0, 1.1, 1.2 … for 0.1).
    /// Never returns less than one increment (or 0.001 when snapping is off) so objects can't collapse.
    /// </summary>
    public static float SnapScaleFactor(float factor, float increment)
    {
        if (increment <= 1e-6f) return MathF.Max(0.001f, factor);
        return MathF.Max(increment, Snap(factor, increment));
    }
}

/// <summary>Orthographic 2D Scene View camera math (XY plane, camera looking down −Z).</summary>
public static class SceneView2DMath
{
    public const float MinViewHeight = 0.05f;
    public const float MaxViewHeight = 5000f;
    public const float DefaultViewHeight = 10f;

    public static float ClampHeight(float height)
        => float.IsFinite(height) ? Math.Clamp(height, MinViewHeight, MaxViewHeight) : DefaultViewHeight;

    /// <summary>World units per screen pixel for a view <paramref name="viewHeight"/> units tall.</summary>
    public static float WorldPerPixel(float viewHeight, double viewportHeightPx)
        => viewportHeightPx > 0 ? viewHeight / (float)viewportHeightPx : 0f;

    /// <summary>Screen pixel (origin top-left, y down) → world XY.</summary>
    public static SN.Vector2 ScreenToWorld(SN.Vector2 center, float viewHeight, double px, double py, double viewportW, double viewportH)
    {
        float wpp = WorldPerPixel(viewHeight, viewportH);
        return new SN.Vector2(
            center.X + (float)(px - viewportW * 0.5) * wpp,
            center.Y - (float)(py - viewportH * 0.5) * wpp);
    }

    /// <summary>Scale the view by <paramref name="factor"/> keeping <paramref name="anchorWorld"/> fixed on screen.</summary>
    public static (SN.Vector2 Center, float Height) ZoomAt(SN.Vector2 center, float viewHeight, SN.Vector2 anchorWorld, float factor)
    {
        float newHeight = ClampHeight(viewHeight * factor);
        float k = viewHeight > 1e-6f ? newHeight / viewHeight : 1f;
        return (anchorWorld + (center - anchorWorld) * k, newHeight);
    }

    /// <summary>Move the view so the world under the cursor follows a drag of (<paramref name="dxPx"/>, <paramref name="dyPx"/>).</summary>
    public static SN.Vector2 PanByPixels(SN.Vector2 center, float viewHeight, double dxPx, double dyPx, double viewportH)
    {
        float wpp = WorldPerPixel(viewHeight, viewportH);
        return new SN.Vector2(center.X - (float)dxPx * wpp, center.Y + (float)dyPx * wpp);
    }

    /// <summary>Center and view height that fit a world AABB (XY extents) with some padding.</summary>
    public static (SN.Vector2 Center, float Height) Frame(SN.Vector3 min, SN.Vector3 max, float aspect, float padding = 1.25f)
    {
        var c = (min + max) * 0.5f;
        float w = MathF.Abs(max.X - min.X);
        float h = MathF.Abs(max.Y - min.Y);
        float a = aspect > 1e-6f ? aspect : 1f;
        float need = MathF.Max(h, w / a) * padding;
        if (need < 1f) need = 1f;
        return (new SN.Vector2(c.X, c.Y), ClampHeight(need));
    }

    /// <summary>Grid line spacing for the 2D background grid: 1-2-5 steps keeping roughly ≤ <paramref name="maxLines"/> lines.</summary>
    public static float GridStep(float viewHeight, int maxLines = 60)
    {
        float step = 0.01f;
        int i = 0;
        while (viewHeight / step > maxLines && step < 1e6f)
        {
            step *= (i % 3) == 1 ? 2.5f : 2f;
            i++;
        }
        return step;
    }
}
#endif
