#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Input;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

/// <summary>Short ray from the main camera; calls <see cref="IInteractable"/> on action.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class InteractRay : Behavior
{
    [Persist] public float MaxDistance { get; set; } = 3f;
    [Persist] public string InteractAction { get; set; } = "Interact";
    [Persist] public KeyCode FallbackKey { get; set; } = KeyCode.E;

    public IInteractable? CurrentTarget { get; private set; }
    public GameObject? CurrentTargetObject { get; private set; }
    public string Prompt { get; set; } = "Press E";

    public override void Update()
    {
        CurrentTarget = null;
        CurrentTargetObject = null;
        if (GameplayPause.IsPaused || UIInputField.AnyFocused) return;

        var cam = CameraService.MainOrFirst();
        if (cam?.gameObject == null) return;

        var w = SceneGraphUtil.AccumulateWorld(cam.gameObject);
        var origin = new SN.Vector3(w.M41, w.M42, w.M43);
        var fwd = SN.Vector3.TransformNormal(new SN.Vector3(0f, 0f, -1f), w);
        if (fwd.LengthSquared() < 1e-8f) return;
        fwd = SN.Vector3.Normalize(fwd);

        if (!Physics.Raycast(origin, fwd, out var hit, MaxDistance))
            return;

        var hitGo = hit.Collider?.gameObject;
        if (hitGo == null) return;

        var interactable = SampleHelpers.FindBehaviorInParents<IInteractable>(hitGo);
        if (interactable == null) return;

        CurrentTarget = interactable;
        CurrentTargetObject = (interactable as Behavior)?.gameObject ?? hitGo;

        bool pressed = Input.GetKeyDown(FallbackKey);
        if (!pressed && !string.IsNullOrWhiteSpace(InteractAction))
            pressed = Input.GetActionDown(InteractAction);
        if (pressed)
            interactable.Interact(gameObject);
    }
}
