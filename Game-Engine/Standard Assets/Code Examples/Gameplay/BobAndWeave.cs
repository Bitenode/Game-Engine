#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Sine bob on local Y (pickups, floating lights).</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class BobAndWeave : Behavior
{
    [Persist] public float Amplitude { get; set; } = 0.25f;
    [Persist] public float FrequencyHz { get; set; } = 1f;
    [Persist] public float PhaseRadians { get; set; }

    float _baseY;
    bool _captured;

    public override void Start()
    {
        _baseY = (float)Transform.Position.Y;
        _captured = true;
    }

    public override void Update()
    {
        if (!_captured || GameplayPause.IsPaused) return;
        float y = _baseY + Amplitude * MathF.Sin(Time.time * FrequencyHz * MathF.Tau + PhaseRadians);
        var p = Transform.Position;
        Transform.Position = new Vector3(p.X, y, p.Z);
    }
}
