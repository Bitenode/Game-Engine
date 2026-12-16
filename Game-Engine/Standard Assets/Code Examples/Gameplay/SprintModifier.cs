#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Input;

/// <summary>
/// While an action is held, multiplies <see cref="PlayerMovement.ExternalSpeedMultiplier"/> /
/// <see cref="RigidbodyPlayer.ExternalSpeedMultiplier"/> (power-up / temporary boost sample).
/// Built-in Sprint already exists on those controllers — this stacks as an external scale.
/// </summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class SprintModifier : Behavior
{
    [Persist] public string ActionName { get; set; } = "Sprint";
    [Persist] public float Multiplier { get; set; } = 1.5f;
    [Persist] public bool RequireActionHeld { get; set; } = true;

    public override void Update()
    {
        if (GameplayPause.IsPaused)
        {
            Apply(1f);
            return;
        }

        bool held = !RequireActionHeld || Input.GetAction(ActionName);
        Apply(held ? Math.Max(0f, Multiplier) : 1f);
    }

    void Apply(float m)
    {
        var pm = GetComponent<PlayerMovement>();
        if (pm != null) pm.ExternalSpeedMultiplier = m;
        var rp = GetComponent<RigidbodyPlayer>();
        if (rp != null) rp.ExternalSpeedMultiplier = m;
    }

    public override void OnDisable()
    {
        Apply(1f);
        base.OnDisable();
    }
}
