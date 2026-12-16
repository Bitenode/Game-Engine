#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Pulses <see cref="Material.EmissiveIntensity"/> on the sibling MeshRenderer.</summary>
[ComponentCategory("Samples/Gameplay")]
[Require(typeof(MeshRenderer))]
public sealed class EmissiveBlink : Behavior
{
    [Persist] public float MinIntensity { get; set; } = 0.1f;
    [Persist] public float MaxIntensity { get; set; } = 2.5f;
    [Persist] public float FrequencyHz { get; set; } = 1.2f;

    MeshRenderer? _mr;
    float _base;

    public override void Start()
    {
        _mr = GetComponent<MeshRenderer>();
        _base = _mr?.Material?.EmissiveIntensity ?? 0f;
    }

    public override void Update()
    {
        if (_mr?.Material == null || GameplayPause.IsPaused) return;
        float u = 0.5f + 0.5f * MathF.Sin(Time.time * FrequencyHz * MathF.Tau);
        _mr.Material.EmissiveIntensity = MinIntensity + (MaxIntensity - MinIntensity) * u;
    }

    public override void OnDisable()
    {
        if (_mr?.Material != null)
            _mr.Material.EmissiveIntensity = _base;
        base.OnDisable();
    }
}
