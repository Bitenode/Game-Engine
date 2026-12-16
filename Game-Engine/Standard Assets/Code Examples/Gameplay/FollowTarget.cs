#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using SN = System.Numerics;

/// <summary>Smooth-damps this object toward a named target (or Main camera if empty).</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class FollowTarget : Behavior
{
    [Persist] public string TargetName { get; set; } = "";
    [Persist] public float SmoothTime { get; set; } = 0.25f;
    [Persist] public float MaxSpeed { get; set; } = 40f;
    [Persist] public float OffsetX { get; set; }
    [Persist] public float OffsetY { get; set; } = 1.5f;
    [Persist] public float OffsetZ { get; set; }

    SN.Vector3 _vel;

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;
        var go = gameObject;
        if (go == null) return;

        var targetGo = ResolveTarget();
        if (targetGo == null) return;

        var desired = SampleHelpers.WorldPosition(targetGo) + new SN.Vector3(OffsetX, OffsetY, OffsetZ);
        var current = SampleHelpers.WorldPosition(go);
        float st = Math.Max(0.01f, SmoothTime);
        var next = SmoothDamp(current, desired, ref _vel, st, MaxSpeed, Time.deltaTime);
        SampleHelpers.SetWorldPosition(go, next);
    }

    GameObject? ResolveTarget()
    {
        if (!string.IsNullOrWhiteSpace(TargetName))
            return SampleHelpers.FindByName(TargetName);
        return CameraService.MainOrFirst()?.gameObject;
    }

    static SN.Vector3 SmoothDamp(SN.Vector3 current, SN.Vector3 target, ref SN.Vector3 velocity, float smoothTime, float maxSpeed, float dt)
    {
        // Critically-damped style damp (Unity-like).
        float omega = 2f / smoothTime;
        float x = omega * dt;
        float exp = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        var change = current - target;
        float maxChange = maxSpeed * smoothTime;
        float len = change.Length();
        if (len > maxChange && len > 1e-6f)
            change *= maxChange / len;
        var temp = (velocity + omega * change) * dt;
        velocity = (velocity - omega * temp) * exp;
        var output = target + (change + temp) * exp;
        if (SN.Vector3.Dot(target - current, output - target) > 0f)
        {
            output = target;
            velocity = SN.Vector3.Zero;
        }
        return output;
    }
}
