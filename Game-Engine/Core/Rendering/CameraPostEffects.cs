#nullable enable
using System;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>Per-frame camera inputs of the final post pass: motion blur reprojection and the sun's screen position.</summary>
public readonly record struct CameraPostInputs(bool HasMotion, SN.Matrix4x4 ClipToPreviousClip, bool HasSun, SN.Vector2 SunUv, SN.Vector3 SunColor);

/// <summary>Previous camera of one view, for camera motion blur.</summary>
public sealed class CameraMotionHistory
{
    SN.Matrix4x4 _view, _proj;
    SN.Vector3 _pos;
    bool _valid;

    public void Reset() => _valid = false;

    /// <summary>
    /// Matrix from this frame's clip space to the previous frame's (row vectors), then remember this camera.
    /// Built relative to the camera, so it stays precise far from the origin. False on the first frame and on a cut.
    /// </summary>
    public bool Advance(in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 camPos, out SN.Matrix4x4 clipToPrevious)
    {
        var rotation = view;
        rotation.M41 = rotation.M42 = rotation.M43 = 0f;
        clipToPrevious = SN.Matrix4x4.Identity;
        bool ok = false;
        if (_valid && !IsCut(in rotation, camPos) && SN.Matrix4x4.Invert(rotation * proj, out var inverse))
        {
            clipToPrevious = inverse * SN.Matrix4x4.CreateTranslation(camPos - _pos) * _view * _proj;
            ok = true;
        }
        _view = rotation;
        _proj = proj;
        _pos = camPos;
        _valid = true;
        return ok;
    }

    // A teleport, respawn or camera switch must not smear the whole screen.
    bool IsCut(in SN.Matrix4x4 rotation, SN.Vector3 camPos)
    {
        float facing = rotation.M13 * _view.M13 + rotation.M23 * _view.M23 + rotation.M33 * _view.M33;
        return facing < 0.7f || (camPos - _pos).LengthSquared() > 25f * 25f;
    }
}

public static class CameraPostEffects
{
    /// <summary>Screen position of the sun of <paramref name="light"/>; false when it is not a directional light or is behind the camera.</summary>
    public static bool TryProjectSun(Light? light, in SN.Matrix4x4 view, in SN.Matrix4x4 proj, out SN.Vector2 uv)
    {
        uv = default;
        if (light?.gameObject == null || light.Type != LightType.Directional) return false;
        var world = TransformUtil.WorldFromTransform(light.gameObject.Transform);
        return TryProjectDirection(new SN.Vector3(world.M13, world.M23, world.M33), in view, in proj, out uv);
    }

    /// <summary>UV (0-1 on screen) of a point infinitely far along <paramref name="towardSun"/>.</summary>
    public static bool TryProjectDirection(SN.Vector3 towardSun, in SN.Matrix4x4 view, in SN.Matrix4x4 proj, out SN.Vector2 uv)
    {
        var clip = SN.Vector4.Transform(new SN.Vector4(towardSun, 0f), view * proj);
        uv = default;
        if (!(clip.W > 1e-4f)) return false;
        uv = new SN.Vector2(clip.X / clip.W * 0.5f + 0.5f, clip.Y / clip.W * 0.5f + 0.5f);
        // Too far outside the picture to throw visible shafts into it.
        return uv.X > -0.6f && uv.X < 1.6f && uv.Y > -0.6f && uv.Y < 1.6f;
    }
}