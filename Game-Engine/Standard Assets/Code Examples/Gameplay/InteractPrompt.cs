#nullable enable
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;

/// <summary>Shows/hides UIText based on nearby <see cref="InteractRay.CurrentTarget"/>.</summary>
[ComponentCategory("Samples/Gameplay")]
[Require(typeof(UIText))]
public sealed class InteractPrompt : Behavior
{
    [Persist] public string InteractRayOwnerName { get; set; } = "Player";
    [Persist] public string DefaultPrompt { get; set; } = "Press E to interact";

    InteractRay? _ray;
    UIText? _text;

    public override void Start()
    {
        _text = GetComponent<UIText>();
        ResolveRay();
        if (_text != null) _text.Enabled = false;
    }

    public override void Update()
    {
        _ray ??= ResolveRay();
        if (_text == null) return;

        if (_ray?.CurrentTarget != null)
        {
            _text.Enabled = true;
            _text.Text = string.IsNullOrWhiteSpace(_ray.Prompt) ? DefaultPrompt : _ray.Prompt;
        }
        else
        {
            _text.Enabled = false;
        }
    }

    InteractRay? ResolveRay()
    {
        var owner = SampleHelpers.FindByName(InteractRayOwnerName) ?? gameObject;
        return owner?.Behaviors.OfType<InteractRay>().FirstOrDefault()
               ?? SampleHelpers.FindBehaviorInParents<InteractRay>(owner);
    }
}
