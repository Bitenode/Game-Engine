#nullable enable
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Input;

/// <summary>Toggles a Light (self or named child) on an input action.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class FlashlightToggle : Behavior
{
    [Persist] public string ToggleAction { get; set; } = "Flashlight";
    [Persist] public string ChildLightName { get; set; } = "";
    [Persist] public bool StartsOn { get; set; } = true;
    [Persist] public KeyCode FallbackKey { get; set; } = KeyCode.F;

    Light? _light;

    public override void Start()
    {
        _light = ResolveLight();
        if (_light != null)
            _light.Enabled = StartsOn;
    }

    public override void Update()
    {
        if (GameplayPause.IsPaused || UIInputField.AnyFocused) return;
        bool hit = Input.GetKeyDown(FallbackKey);
        if (!hit && !string.IsNullOrWhiteSpace(ToggleAction))
            hit = Input.GetActionDown(ToggleAction);
        if (!hit) return;

        _light ??= ResolveLight();
        if (_light == null) return;
        _light.Enabled = !_light.Enabled;
    }

    Light? ResolveLight()
    {
        if (!string.IsNullOrWhiteSpace(ChildLightName) && gameObject != null)
        {
            foreach (var c in gameObject.Children)
            {
                if (!string.Equals(c.Name, ChildLightName, System.StringComparison.Ordinal)) continue;
                return c.Behaviors.OfType<Light>().FirstOrDefault();
            }
        }
        return GetComponent<Light>();
    }
}
