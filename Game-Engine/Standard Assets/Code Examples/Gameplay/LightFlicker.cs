#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Randomizes sibling Light intensity each frame (torches / neon).</summary>
[ComponentCategory("Samples/Gameplay")]
[Require(typeof(Light))]
public sealed class LightFlicker : Behavior
{
    [Persist] public float MinIntensity { get; set; } = 0.55f;
    [Persist] public float MaxIntensity { get; set; } = 1.15f;
    [Persist] public float Speed { get; set; } = 18f;

    Light? _light;
    float _base;
    readonly Random _rng = new();

    public override void Start()
    {
        _light = GetComponent<Light>();
        _base = _light?.Intensity ?? 1f;
        if (MaxIntensity < MinIntensity) (MinIntensity, MaxIntensity) = (MaxIntensity, MinIntensity);
    }

    public override void Update()
    {
        if (_light == null || GameplayPause.IsPaused) return;
        float t = Math.Clamp(Speed * Time.deltaTime, 0f, 1f);
        float target = MinIntensity + (float)_rng.NextDouble() * (MaxIntensity - MinIntensity);
        _light.Intensity = _light.Intensity + (target - _light.Intensity) * t;
    }

    public override void OnDisable()
    {
        if (_light != null) _light.Intensity = _base;
        base.OnDisable();
    }
}
