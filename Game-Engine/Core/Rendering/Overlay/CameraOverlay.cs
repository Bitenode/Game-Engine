#nullable enable
using Avalonia;
using Avalonia.Media;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core;

/// <summary>
/// Scene View–only camera helpers: frustum wires plus a small camera icon and look direction.
/// </summary>
public static class CameraOverlay
{
    const float DirectionLength = 1.35f;
    const double IconPixels = 16;

    public static void DrawCameraFrustums(
        DrawingContext ctx,
        SN.Matrix4x4 view, SN.Matrix4x4 proj,
        Size sz, Camera? activeCam)
    {
        var vpScene = view * proj;

        foreach (var cam in SceneQuery.FindBehaviors<Camera>())
        {
            if (!cam.IsActiveAndEnabled) continue;
            if (cam == activeCam) continue; // skip the one we’re looking through
            if (cam.gameObject is not { } go) continue;

            var W = SceneGraphUtil.AccumulateWorld(go);
            var camPos = new SN.Vector3(W.M41, W.M42, W.M43);
            var fwd = WorldForward(cam, W);
            var col = cam.IsMain ? Colors.Gold : Colors.Orange;

            // Frustum wires
            DrawFrustum(ctx, vpScene, sz, cam, col);

            // Direction ray (look / -Z)
            OverlayPrimitives.DrawDirectionArrow(ctx, vpScene, sz, camPos, fwd, DirectionLength, col, 2);

            // Tiny local axes at the pivot
            const float s = 0.18f;
            OverlayPrimitives.DrawLine3D(ctx, vpScene, sz, camPos, camPos + s * new SN.Vector3(W.M11, W.M12, W.M13), Colors.Red, 1.5);
            OverlayPrimitives.DrawLine3D(ctx, vpScene, sz, camPos, camPos + s * new SN.Vector3(W.M21, W.M22, W.M23), Colors.Lime, 1.5);
            OverlayPrimitives.DrawLine3D(ctx, vpScene, sz, camPos, camPos + s * new SN.Vector3(W.M31, W.M32, W.M33), Colors.DeepSkyBlue, 1.5);

            // Screen-space icon so it stays readable at any distance
            if (OverlayPrimitives.TryProject(camPos, in vpScene, sz, out var screen))
                OverlayPrimitives.DrawCameraIcon(ctx, screen, col, IconPixels);
        }
    }

    static SN.Vector3 WorldForward(Camera cam, SN.Matrix4x4 world)
    {
        if (cam.UseLookOverride && cam.LookForward.LengthSquared() > 1e-10f)
            return SN.Vector3.Normalize(cam.LookForward);

        var forward = SN.Vector3.TransformNormal(new SN.Vector3(0f, 0f, -1f), world);
        if (forward.LengthSquared() <= 1e-10f)
            return new SN.Vector3(0f, 0f, -1f);
        return SN.Vector3.Normalize(forward);
    }

    static void DrawFrustum(DrawingContext ctx, SN.Matrix4x4 vpScene, Size sz, Camera cam, Color col)
    {
        var camView = cam.GetViewMatrix();
        var camProj = cam.GetProjectionMatrix(sz);
        if (!SN.Matrix4x4.Invert(camView * camProj, out var invVP)) return;

        // NDC cube corners (DX-style: z in [0..1])
        var ndc = new SN.Vector4[]
        {
            new(-1,-1,0,1), new( 1,-1,0,1), new( 1, 1,0,1), new(-1, 1,0,1), // near
            new(-1,-1,1,1), new( 1,-1,1,1), new( 1, 1,1,1), new(-1, 1,1,1)  // far
        };

        var cW = new SN.Vector3[8];
        for (int i = 0; i < 8; i++)
        {
            var w = SN.Vector4.Transform(ndc[i], invVP);
            float iw = System.Math.Abs(w.W) < 1e-6f ? 1f : 1f / w.W;
            cW[i] = new SN.Vector3(w.X * iw, w.Y * iw, w.Z * iw);
        }

        int[][] edges =
        {
            new[]{0,1}, new[]{1,2}, new[]{2,3}, new[]{3,0}, // near
            new[]{4,5}, new[]{5,6}, new[]{6,7}, new[]{7,4}, // far
            new[]{0,4}, new[]{1,5}, new[]{2,6}, new[]{3,7}  // links
        };

        foreach (var e in edges)
            OverlayPrimitives.DrawLine3D(ctx, vpScene, sz, cW[e[0]], cW[e[1]], col, 1.5);
    }
}
