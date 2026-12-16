#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>
/// Sample DPS zone via <see cref="Behavior.OnTriggerStay"/>. Prefer built-in
/// <see cref="TriggerVolume"/> DamageZone preset for production; this is a teaching copy.
/// Requires a sibling trigger <see cref="Collider"/>.
/// </summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class DamageZone : Behavior
{
    [Persist] public float DamagePerSecond { get; set; } = 10f;
    [Persist] public string TagFilter { get; set; } = "Player";

    public override void OnTriggerStay(Collider? other)
    {
        if (GameplayPause.IsPaused) return;
        if (other?.gameObject == null) return;
        if (!SampleHelpers.TagMatches(other.gameObject, TagFilter)) return;

        float dt = Time.fixedDeltaTime > 0f ? Time.fixedDeltaTime : Time.deltaTime;
        float dmg = DamagePerSecond * Math.Max(0f, dt);
        if (dmg <= 0f) return;

        foreach (var b in other.gameObject.Behaviors)
        {
            if (b is IDamageable d)
                d.ApplyDamage(dmg);
        }
    }
}
