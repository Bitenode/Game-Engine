#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using SN = System.Numerics;

/// <summary>Yaws (or fully rotates) toward a named target or the main camera.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class LookAtTarget : Behavior
{
    [Persist] public string TargetName { get; set; } = "";
    [Persist] public bool YawOnly { get; set; } = true;
    [Persist] public bool FaceCamera { get; set; } = true;

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;
        var go = gameObject;
        if (go == null) return;

        GameObject? targetGo = null;
        if (!string.IsNullOrWhiteSpace(TargetName))
            targetGo = SampleHelpers.FindByName(TargetName);
        else if (FaceCamera)
            targetGo = CameraService.MainOrFirst()?.gameObject;
        if (targetGo == null) return;

        var from = SampleHelpers.WorldPosition(go);
        var to = SampleHelpers.WorldPosition(targetGo);
        var dir = to - from;
        if (dir.LengthSquared() < 1e-8f) return;

        if (YawOnly)
        {
            dir.Y = 0f;
            if (dir.LengthSquared() < 1e-8f) return;
            dir = SN.Vector3.Normalize(dir);
            float yaw = MathF.Atan2(-dir.X, -dir.Z) * (180f / MathF.PI);
            var r = Transform.Rotation;
            Transform.Rotation = new Vector3(r.X, yaw, r.Z);
        }
        else
        {
            dir = SN.Vector3.Normalize(dir);
            // Build look rotation with +Y up (flat-world demos).
            var forward = dir;
            var up = SN.Vector3.UnitY;
            var right = SN.Vector3.Normalize(SN.Vector3.Cross(up, -forward));
            if (right.LengthSquared() < 1e-8f) return;
            up = SN.Vector3.Normalize(SN.Vector3.Cross(-forward, right));
            var m = new SN.Matrix4x4(
                right.X, up.X, -forward.X, 0f,
                right.Y, up.Y, -forward.Y, 0f,
                right.Z, up.Z, -forward.Z, 0f,
                0f, 0f, 0f, 1f);
            Transform.SetExplicitRotationMatrix(m);
        }
    }
}
