#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Events;
using Game_Engine.Core.SaveSystem;

/// <summary>Sample health pool for players and NPCs; works with damage zones via <see cref="IDamageable"/>.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class Health : Behavior, IDamageable, ISaveable
{
    [Persist] public float MaxHealth { get; set; } = 100f;
    [Persist] public float Current { get; set; } = 100f;

    public string SaveId => (gameObject?.Name ?? "Health") + ":Health";

    public void OnSave(Dictionary<string, object> data)
    {
        data["current"] = Current;
        data["max"] = MaxHealth;
    }

    public void OnLoad(Dictionary<string, object> data)
    {
        if (data.TryGetValue("max", out var mx))
            MaxHealth = Convert.ToSingle(mx);
        if (data.TryGetValue("current", out var cur))
            Current = Convert.ToSingle(cur);
        Current = Math.Clamp(Current, 0f, Math.Max(0.01f, MaxHealth));
        _deathPublished = IsDead;
        EventBus.Publish(new HealthChangedEvent { Source = this, Current = Current, Max = MaxHealth });
    }

    public bool IsDead => Current <= 0f;
    public float Normalized => MaxHealth > 0f ? Math.Clamp(Current / MaxHealth, 0f, 1f) : 0f;

    bool _deathPublished;

    public override void OnEnable()
    {
        base.OnEnable();
        Current = Math.Clamp(Current, 0f, Math.Max(0.01f, MaxHealth));
        _deathPublished = IsDead;
    }

    public void ApplyDamage(float amount)
    {
        if (amount <= 0f || IsDead) return;
        Current = Math.Max(0f, Current - amount);
        EventBus.Publish(new HealthChangedEvent { Source = this, Current = Current, Max = MaxHealth });
        if (IsDead && !_deathPublished)
        {
            _deathPublished = true;
            EventBus.Publish(new HealthDiedEvent { Source = this, Object = gameObject });
        }
    }

    public void Heal(float amount)
    {
        if (amount <= 0f || MaxHealth <= 0f) return;
        bool wasDead = IsDead;
        Current = Math.Min(MaxHealth, Current + amount);
        if (Current > 0f) _deathPublished = false;
        EventBus.Publish(new HealthChangedEvent { Source = this, Current = Current, Max = MaxHealth });
        if (wasDead && !IsDead)
            EventBus.Publish(new HealthRevivedEvent { Source = this, Object = gameObject });
    }

    public void ResetToFull()
    {
        Current = Math.Max(0.01f, MaxHealth);
        _deathPublished = false;
        EventBus.Publish(new HealthChangedEvent { Source = this, Current = Current, Max = MaxHealth });
    }
}

public struct HealthChangedEvent
{
    public Health Source { get; set; }
    public float Current { get; set; }
    public float Max { get; set; }
}

public struct HealthDiedEvent
{
    public Health Source { get; set; }
    public GameObject? Object { get; set; }
}

public struct HealthRevivedEvent
{
    public Health Source { get; set; }
    public GameObject? Object { get; set; }
}
