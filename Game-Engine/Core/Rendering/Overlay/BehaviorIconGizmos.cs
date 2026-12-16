#nullable enable
using System;
using System.Collections.Generic;
using Avalonia;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core;

/// <summary>
/// Scene View camera and light glyphs as line lists. World lines use the scene view-projection.
/// Icon lines are already in NDC so they stay a constant pixel size (draw with identity MVP).
/// </summary>
public static class BehaviorIconGizmos
{
    const float CameraRay = 1.6f;
    const float DirectionalRay = 2.2f;
    const float IconPx = 18f;

    public static void Collect(
        Size viewport,
        in SN.Matrix4x4 view,
        in SN.Matrix4x4 proj,
        Camera? skipCamera,
        bool cameras,
        bool lights,
        List<float> cameraWorld,
        List<float> lightWorld,
        List<float> iconNdc)
    {
        var vp = view * proj;
        if (cameras)
        {
            foreach (var cam in SceneQuery.FindBehaviors<Camera>())
            {
                if (!cam.IsActiveAndEnabled || cam == skipCamera) continue;
                if (cam.gameObject is not { } go) continue;
                var world = SceneGraphUtil.AccumulateWorld(go);
                var pos = new SN.Vector3(world.M41, world.M42, world.M43);
                var fwd = cam.UseLookOverride && cam.LookForward.LengthSquared() > 1e-8f
                    ? SN.Vector3.Normalize(cam.LookForward)
                    : ForwardFromWorld(world);

                AddArrow(cameraWorld, pos, fwd, CameraRay);
                AddShortFrustum(cameraWorld, cam, viewport, pos, fwd, world);
                if (Project(pos, in vp, viewport, out float px, out float py))
                    AddCameraIcon(iconNdc, viewport, px, py, ProjectedDir(pos, fwd, in vp, viewport, px, py));
            }
        }

        if (!lights) return;
        var all = Light.AllLights;
        for (int i = 0; i < all.Count; i++)
        {
            var light = all[i];
            if (light == null || !light.IsActiveAndEnabled) continue;
            var pos = light.GetWorldPosition();
            var dir = light.GetWorldDirection();
            if (dir.LengthSquared() < 1e-8f) dir = new SN.Vector3(0f, -1f, 0f);
            else dir = SN.Vector3.Normalize(dir);

            switch (light.Type)
            {
                case LightType.Spot:
                    AddArrow(lightWorld, pos, dir, Math.Clamp(light.Range, 0.4f, 12f));
                    AddSpotRing(lightWorld, pos, dir, Math.Clamp(light.Range, 0.4f, 12f), light.OuterAngle);
                    break;
                case LightType.Point:
                    AddRangeCross(lightWorld, pos, Math.Clamp(light.Range, 0.4f, 8f));
                    break;
                default:
                    AddArrow(lightWorld, pos, dir, DirectionalRay);
                    break;
            }

            if (!Project(pos, in vp, viewport, out float px, out float py)) continue;
            var kind = light.Type switch
            {
                LightType.Spot => LightIconKind.Spot,
                LightType.Point => LightIconKind.Point,
                _ => LightIconKind.Directional
            };
            AddLightIcon(iconNdc, viewport, px, py, kind,
                ProjectedDir(pos, dir, in vp, viewport, px, py));
        }
    }

    static SN.Vector3 ForwardFromWorld(SN.Matrix4x4 world)
    {
        var f = SN.Vector3.TransformNormal(new SN.Vector3(0f, 0f, -1f), world);
        return f.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(f) : new SN.Vector3(0f, 0f, -1f);
    }

    static void AddShortFrustum(List<float> dst, Camera cam, Size viewport, SN.Vector3 pos, SN.Vector3 fwd, SN.Matrix4x4 world)
    {
        // A short look-cone (not the full far plane) so direction reads at editor scale.
        float depth = 1.35f;
        float aspect = (float)(viewport.Width / Math.Max(1.0, viewport.Height));
        float halfH;
        float halfW;
        if (cam.Projection == Game_Engine.Core.Component.Projection.Orthographic)
        {
            halfH = Math.Max(0.15f, cam.OrthoSize * 0.5f);
            halfW = halfH * aspect;
        }
        else
        {
            float fov = Math.Clamp(cam.FieldOfView, 1f, 179f) * (MathF.PI / 180f);
            halfH = MathF.Tan(fov * 0.5f) * depth;
            halfW = halfH * aspect;
        }

        var up = SN.Vector3.TransformNormal(new SN.Vector3(0f, 1f, 0f), world);
        if (up.LengthSquared() < 1e-8f) up = SN.Vector3.UnitY;
        up = SN.Vector3.Normalize(up - fwd * SN.Vector3.Dot(up, fwd));
        if (up.LengthSquared() < 1e-8f) up = SN.Vector3.UnitY;
        else up = SN.Vector3.Normalize(up);
        var right = SN.Vector3.Normalize(SN.Vector3.Cross(up, fwd));
        var center = pos + fwd * depth;
        var c0 = center + right * halfW + up * halfH;
        var c1 = center - right * halfW + up * halfH;
        var c2 = center - right * halfW - up * halfH;
        var c3 = center + right * halfW - up * halfH;
        AddSeg(dst, pos, c0); AddSeg(dst, pos, c1); AddSeg(dst, pos, c2); AddSeg(dst, pos, c3);
        AddSeg(dst, c0, c1); AddSeg(dst, c1, c2); AddSeg(dst, c2, c3); AddSeg(dst, c3, c0);
    }

    static void AddSpotRing(List<float> dst, SN.Vector3 origin, SN.Vector3 dir, float range, float outerDeg)
    {
        float radius = MathF.Tan(Math.Clamp(outerDeg, 1f, 89f) * (MathF.PI / 180f)) * range;
        var tip = origin + dir * range;
        var seed = MathF.Abs(dir.Y) > 0.95f ? SN.Vector3.UnitX : SN.Vector3.UnitY;
        var right = SN.Vector3.Normalize(SN.Vector3.Cross(seed, dir));
        var up = SN.Vector3.Normalize(SN.Vector3.Cross(dir, right));
        const int n = 16;
        SN.Vector3 prev = default;
        for (int i = 0; i <= n; i++)
        {
            float a = i / (float)n * MathF.PI * 2f;
            var p = tip + right * (MathF.Cos(a) * radius) + up * (MathF.Sin(a) * radius);
            if (i > 0) AddSeg(dst, prev, p);
            if (i % 4 == 0) AddSeg(dst, origin, p);
            prev = p;
        }
    }

    static void AddRangeCross(List<float> dst, SN.Vector3 pos, float range)
    {
        AddSeg(dst, pos - new SN.Vector3(range, 0, 0), pos + new SN.Vector3(range, 0, 0));
        AddSeg(dst, pos - new SN.Vector3(0, range, 0), pos + new SN.Vector3(0, range, 0));
        AddSeg(dst, pos - new SN.Vector3(0, 0, range), pos + new SN.Vector3(0, 0, range));
        const int n = 20;
        SN.Vector3 prev = default;
        for (int i = 0; i <= n; i++)
        {
            float a = i / (float)n * MathF.PI * 2f;
            var p = pos + new SN.Vector3(MathF.Cos(a) * range, 0f, MathF.Sin(a) * range);
            if (i > 0) AddSeg(dst, prev, p);
            prev = p;
        }
    }

    static void AddArrow(List<float> dst, SN.Vector3 origin, SN.Vector3 dir, float length)
    {
        var tip = origin + dir * length;
        AddSeg(dst, origin, tip);
        var seed = MathF.Abs(dir.Y) > 0.9f ? SN.Vector3.UnitX : SN.Vector3.UnitY;
        var side = SN.Vector3.Normalize(SN.Vector3.Cross(dir, seed));
        float head = MathF.Min(0.28f, length * 0.18f);
        AddSeg(dst, tip, tip - dir * head + side * head * 0.55f);
        AddSeg(dst, tip, tip - dir * head - side * head * 0.55f);
    }

    static (float x, float y) ProjectedDir(SN.Vector3 origin, SN.Vector3 dir, in SN.Matrix4x4 vp, Size viewport, float ox, float oy)
    {
        if (!Project(origin + dir, in vp, viewport, out float tx, out float ty))
            return (1f, 0f);
        float dx = tx - ox;
        float dy = ty - oy;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 0.5f) return (1f, 0f);
        return (dx / len, dy / len);
    }

    static void AddCameraIcon(List<float> ndc, Size viewport, float cx, float cy, (float x, float y) dir)
    {
        float s = IconPx;
        // Body
        float x0 = cx - s * 0.15f;
        float y0 = cy - s * 0.32f;
        float x1 = cx + s * 0.22f;
        float y1 = cy + s * 0.32f;
        AddRect(ndc, viewport, x0, y0, x1, y1);
        // Lens pointing along look
        float lx = cx + dir.x * s * 0.55f;
        float ly = cy + dir.y * s * 0.55f;
        float px = -dir.y;
        float py = dir.x;
        AddPxSeg(ndc, viewport, x1, cy - s * 0.16f, lx + px * s * 0.16f, ly + py * s * 0.16f);
        AddPxSeg(ndc, viewport, x1, cy + s * 0.16f, lx - px * s * 0.16f, ly - py * s * 0.16f);
        AddPxSeg(ndc, viewport, lx + px * s * 0.16f, ly + py * s * 0.16f, lx - px * s * 0.16f, ly - py * s * 0.16f);
    }

    static void AddLightIcon(List<float> ndc, Size viewport, float cx, float cy, LightIconKind kind, (float x, float y) dir)
    {
        AddCircle(ndc, viewport, cx, cy, IconPx * 0.28f, 10);
        if (kind == LightIconKind.Point)
        {
            AddPxSeg(ndc, viewport, cx - 4f, cy + 6f, cx + 4f, cy + 6f);
            AddPxSeg(ndc, viewport, cx - 3f, cy + 6f, cx - 3f, cy + 10f);
            AddPxSeg(ndc, viewport, cx + 3f, cy + 6f, cx + 3f, cy + 10f);
            AddPxSeg(ndc, viewport, cx - 3f, cy + 10f, cx + 3f, cy + 10f);
            return;
        }

        if (kind == LightIconKind.Directional)
        {
            for (int i = 0; i < 8; i++)
            {
                double a = i * (Math.PI / 4.0);
                float c = (float)Math.Cos(a);
                float s = (float)Math.Sin(a);
                AddPxSeg(ndc, viewport, cx + c * 7f, cy + s * 7f, cx + c * 12f, cy + s * 12f);
            }
        }

        // Shine tick along world direction so the icon itself points.
        AddPxSeg(ndc, viewport, cx, cy, cx + dir.x * 16f, cy + dir.y * 16f);
        float px = -dir.y;
        float py = dir.x;
        float tx = cx + dir.x * 16f;
        float ty = cy + dir.y * 16f;
        AddPxSeg(ndc, viewport, tx, ty, tx - dir.x * 5f + px * 3.5f, ty - dir.y * 5f + py * 3.5f);
        AddPxSeg(ndc, viewport, tx, ty, tx - dir.x * 5f - px * 3.5f, ty - dir.y * 5f - py * 3.5f);
    }

    static void AddCircle(List<float> ndc, Size viewport, float cx, float cy, float r, int n)
    {
        float prevX = cx + r, prevY = cy;
        for (int i = 1; i <= n; i++)
        {
            float a = i / (float)n * MathF.PI * 2f;
            float x = cx + MathF.Cos(a) * r;
            float y = cy + MathF.Sin(a) * r;
            AddPxSeg(ndc, viewport, prevX, prevY, x, y);
            prevX = x; prevY = y;
        }
    }

    static void AddRect(List<float> ndc, Size viewport, float x0, float y0, float x1, float y1)
    {
        AddPxSeg(ndc, viewport, x0, y0, x1, y0);
        AddPxSeg(ndc, viewport, x1, y0, x1, y1);
        AddPxSeg(ndc, viewport, x1, y1, x0, y1);
        AddPxSeg(ndc, viewport, x0, y1, x0, y0);
    }

    static bool Project(SN.Vector3 world, in SN.Matrix4x4 vp, Size viewport, out float x, out float y)
    {
        if (!Projection.ProjectToScreenVP(world, in vp, viewport, out var p))
        {
            x = y = 0;
            return false;
        }
        x = (float)p.X;
        y = (float)p.Y;
        return true;
    }

    static void AddPxSeg(List<float> ndc, Size viewport, float x0, float y0, float x1, float y1)
    {
        ToNdc(viewport, x0, y0, out float ax, out float ay);
        ToNdc(viewport, x1, y1, out float bx, out float by);
        ndc.Add(ax); ndc.Add(ay); ndc.Add(0f);
        ndc.Add(bx); ndc.Add(by); ndc.Add(0f);
    }

    static void ToNdc(Size viewport, float x, float y, out float nx, out float ny)
    {
        float w = Math.Max(1f, (float)viewport.Width);
        float h = Math.Max(1f, (float)viewport.Height);
        nx = (x / w) * 2f - 1f;
        ny = 1f - (y / h) * 2f;
    }

    static void AddSeg(List<float> dst, SN.Vector3 a, SN.Vector3 b)
    {
        dst.Add(a.X); dst.Add(a.Y); dst.Add(a.Z);
        dst.Add(b.X); dst.Add(b.Y); dst.Add(b.Z);
    }
}
