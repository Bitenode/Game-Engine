#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using SN = System.Numerics;

/// <summary>Ping-pongs local position between Point A and Point B.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class PlatformMover : Behavior
{
    [Persist] public float PointAX { get; set; }
    [Persist] public float PointAY { get; set; }
    [Persist] public float PointAZ { get; set; }
    [Persist] public float PointBX { get; set; }
    [Persist] public float PointBY { get; set; } = 0f;
    [Persist] public float PointBZ { get; set; } = 4f;
    [Persist] public float DurationSeconds { get; set; } = 3f;
    [Persist] public bool UseStartAsPointA { get; set; } = true;

    float _t;
    int _dir = 1;
    SN.Vector3 _a, _b;

    public override void Start()
    {
        _a = new SN.Vector3(PointAX, PointAY, PointAZ);
        _b = new SN.Vector3(PointBX, PointBY, PointBZ);
        if (UseStartAsPointA)
            _a = new SN.Vector3((float)Transform.Position.X, (float)Transform.Position.Y, (float)Transform.Position.Z);
    }

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;
        float dur = Math.Max(0.05f, DurationSeconds);
        _t += _dir * (Time.deltaTime / dur);
        if (_t >= 1f) { _t = 1f; _dir = -1; }
        else if (_t <= 0f) { _t = 0f; _dir = 1; }
        var p = SN.Vector3.Lerp(_a, _b, Smooth01(_t));
        Transform.Position = new Vector3(p.X, p.Y, p.Z);
    }

    static float Smooth01(float t) => t * t * (3f - 2f * t);
}
