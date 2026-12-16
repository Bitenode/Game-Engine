#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Events;

/// <summary>Destroys or disables this object when sibling/parent <see cref="Health"/> dies.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class DestroyOnDeath : Behavior
{
    [Persist] public bool DisableInsteadOfDestroy { get; set; }
    [Persist] public float DelaySeconds { get; set; }

    Health? _health;
    bool _armed;
    float _timer;

    public override void Start()
    {
        _health = GetComponent<Health>() ?? SampleHelpers.FindBehaviorInParents<Health>(gameObject);
        EventBus.Subscribe<HealthDiedEvent>(this, OnDied);
        if (_health != null && _health.IsDead)
            Arm();
    }

    void OnDied(HealthDiedEvent e)
    {
        if (_health == null || !ReferenceEquals(e.Source, _health)) return;
        Arm();
    }

    void Arm()
    {
        if (_armed) return;
        _armed = true;
        _timer = Math.Max(0f, DelaySeconds);
        if (_timer <= 0f) Finish();
    }

    public override void Update()
    {
        if (!_armed || GameplayPause.IsPaused) return;
        _timer -= Time.deltaTime;
        if (_timer <= 0f) Finish();
    }

    void Finish()
    {
        _armed = false;
        var go = gameObject;
        if (go == null) return;
        if (DisableInsteadOfDestroy)
            go.Enabled = false;
        else
            SceneService.Destroy(go);
    }
}
