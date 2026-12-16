#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Enables a named GameObject after N seconds from play start.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class EnableAfterDelay : Behavior
{
    [Persist] public string TargetName { get; set; } = "";
    [Persist] public float DelaySeconds { get; set; } = 2f;
    [Persist] public bool DisableTargetOnStart { get; set; } = true;

    GameObject? _target;
    float _left;
    bool _done;

    public override void Start()
    {
        _target = SampleHelpers.FindByName(TargetName);
        if (_target != null && DisableTargetOnStart)
            _target.Enabled = false;
        _left = Math.Max(0f, DelaySeconds);
    }

    public override void Update()
    {
        if (_done || GameplayPause.IsPaused) return;
        _left -= Time.deltaTime;
        if (_left > 0f) return;
        _done = true;
        _target ??= SampleHelpers.FindByName(TargetName);
        if (_target != null)
            _target.Enabled = true;
    }
}
