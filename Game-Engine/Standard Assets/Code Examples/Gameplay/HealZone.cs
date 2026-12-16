#nullable enable
using System;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Heals <see cref="Health"/> on trigger stay. Requires a sibling trigger collider.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class HealZone : Behavior
{
    [Persist] public float HealPerSecond { get; set; } = 15f;
    [Persist] public string TagFilter { get; set; } = "Player";

    public override void OnTriggerStay(Collider? other)
    {
        if (GameplayPause.IsPaused) return;
        if (other?.gameObject == null) return;
        if (!SampleHelpers.TagMatches(other.gameObject, TagFilter)) return;

        float dt = Time.fixedDeltaTime > 0f ? Time.fixedDeltaTime : Time.deltaTime;
        float heal = HealPerSecond * Math.Max(0f, dt);
        if (heal <= 0f) return;

        var health = other.gameObject.Behaviors.OfType<Health>().FirstOrDefault()
                     ?? SampleHelpers.FindBehaviorInParents<Health>(other.gameObject);
        health?.Heal(heal);
    }
}
