#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Destroys this GameObject after a delay (debris / FX shells).</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class TimedDestroy : Behavior
{
    [Persist] public float DelaySeconds { get; set; } = 3f;
    [Persist] public bool PauseAware { get; set; } = true;

    float _left;

    public override void Start() => _left = Math.Max(0f, DelaySeconds);

    public override void Update()
    {
        if (PauseAware && GameplayPause.IsPaused) return;
        _left -= Time.deltaTime;
        if (_left > 0f) return;
        if (gameObject != null)
            SceneService.Destroy(gameObject);
    }
}
