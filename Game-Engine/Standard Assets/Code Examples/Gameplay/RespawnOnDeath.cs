#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Events;
using Game_Engine.Core.Gameplay;
using SN = System.Numerics;

/// <summary>After death, wait then restore health and move to checkpoint or start pose.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class RespawnOnDeath : Behavior
{
    [Persist] public float RespawnDelaySeconds { get; set; } = 2f;
    [Persist] public bool UseCheckpointService { get; set; } = true;

    Health? _health;
    SN.Vector3 _startPos;
    bool _waiting;
    float _timer;

    public override void Start()
    {
        _health = GetComponent<Health>() ?? SampleHelpers.FindBehaviorInParents<Health>(gameObject);
        _startPos = SampleHelpers.WorldPosition(gameObject);
        EventBus.Subscribe<HealthDiedEvent>(this, OnDied);
    }

    void OnDied(HealthDiedEvent e)
    {
        if (_health == null || !ReferenceEquals(e.Source, _health)) return;
        _waiting = true;
        _timer = Math.Max(0f, RespawnDelaySeconds);
    }

    public override void Update()
    {
        if (!_waiting || GameplayPause.IsPaused) return;
        _timer -= Time.deltaTime;
        if (_timer > 0f) return;

        _waiting = false;
        var go = gameObject;
        if (go == null || _health == null) return;

        SN.Vector3 pos = _startPos;
        if (UseCheckpointService && CheckpointService.HasCheckpoint)
        {
            var cp = CheckpointService.LastCheckpointPosition;
            pos = new SN.Vector3((float)cp.X, (float)cp.Y, (float)cp.Z);
        }
        SampleHelpers.SetWorldPosition(go, pos);
        _health.ResetToFull();
        go.Enabled = true;
    }
}
