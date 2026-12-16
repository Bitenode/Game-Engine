#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Sine-pulses Light Intensity and optional Range.</summary>
[ComponentCategory("Samples/Gameplay")]
[Require(typeof(Light))]
public sealed class LightPulse : Behavior
{
    [Persist] public float MinIntensity { get; set; } = 0.4f;
    [Persist] public float MaxIntensity { get; set; } = 1.2f;
    [Persist] public float FrequencyHz { get; set; } = 0.8f;
    [Persist] public bool PulseRange { get; set; }
    [Persist] public float MinRange { get; set; } = 4f;
    [Persist] public float MaxRange { get; set; } = 8f;

    Light? _light;

    public override void Start() => _light = GetComponent<Light>();

    public override void Update()
    {
        if (_light == null || GameplayPause.IsPaused) return;
        float u = 0.5f + 0.5f * MathF.Sin(Time.time * FrequencyHz * MathF.Tau);
        _light.Intensity = MinIntensity + (MaxIntensity - MinIntensity) * u;
        if (PulseRange)
            _light.Range = MinRange + (MaxRange - MinRange) * u;
    }
}
