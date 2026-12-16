#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using SN = System.Numerics;

/// <summary>Moves forward and damages <see cref="IDamageable"/> on trigger enter, then destroys self.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class SimpleProjectile : Behavior
{
    [Persist] public float Speed { get; set; } = 20f;
    [Persist] public float Damage { get; set; } = 25f;
    [Persist] public float LifetimeSeconds { get; set; } = 4f;
    [Persist] public string IgnoreTag { get; set; } = "Player";

    float _age;
    SN.Vector3 _dir = new(0f, 0f, -1f);

    public override void Start()
    {
        var w = SceneGraphUtil.AccumulateWorld(gameObject!);
        var fwd = SN.Vector3.TransformNormal(new SN.Vector3(0f, 0f, -1f), w);
        _dir = fwd.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(fwd) : new SN.Vector3(0f, 0f, -1f);
    }

    /// <summary>Optional: set travel direction in world space (e.g. from a gun).</summary>
    public void Launch(SN.Vector3 worldDirection)
    {
        if (worldDirection.LengthSquared() > 1e-8f)
            _dir = SN.Vector3.Normalize(worldDirection);
    }

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;
        var go = gameObject;
        if (go == null) return;

        _age += Time.deltaTime;
        if (_age >= LifetimeSeconds)
        {
            SceneService.Destroy(go);
            return;
        }

        var pos = SampleHelpers.WorldPosition(go);
        SampleHelpers.SetWorldPosition(go, pos + _dir * (Speed * Time.deltaTime));
    }

    public override void OnTriggerEnter(Collider? other)
    {
        if (other?.gameObject == null) return;
        if (SampleHelpers.TagMatches(other.gameObject, IgnoreTag)) return;

        foreach (var b in other.gameObject.Behaviors)
        {
            if (b is IDamageable d)
                d.ApplyDamage(Damage);
        }

        if (gameObject != null)
            SceneService.Destroy(gameObject);
    }
}
