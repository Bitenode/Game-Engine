#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using SN = System.Numerics;

/// <summary>Faces the main camera each frame (distant POI markers).</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class LandmarkBillboard : Behavior
{
    [Persist] public bool YawOnly { get; set; } = true;

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;
        var cam = CameraService.MainOrFirst()?.gameObject;
        if (cam == null || gameObject == null) return;

        var from = SampleHelpers.WorldPosition(gameObject);
        var to = SampleHelpers.WorldPosition(cam);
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
            var up = SN.Vector3.UnitY;
            var right = SN.Vector3.Normalize(SN.Vector3.Cross(up, -dir));
            if (right.LengthSquared() < 1e-8f) return;
            up = SN.Vector3.Normalize(SN.Vector3.Cross(-dir, right));
            var m = new SN.Matrix4x4(
                right.X, up.X, -dir.X, 0f,
                right.Y, up.Y, -dir.Y, 0f,
                right.Z, up.Z, -dir.Z, 0f,
                0f, 0f, 0f, 1f);
            Transform.SetExplicitRotationMatrix(m);
        }
    }
}
