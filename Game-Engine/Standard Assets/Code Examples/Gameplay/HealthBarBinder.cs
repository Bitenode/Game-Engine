#nullable enable
using System;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Events;

/// <summary>Drives a UIText and/or fill RectTransform from a named player's <see cref="Health"/>.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class HealthBarBinder : Behavior
{
    [Persist] public string HealthOwnerName { get; set; } = "Player";
    [Persist] public string FillObjectName { get; set; } = "";
    [Persist] public float FullWidth { get; set; } = 200f;
    [Persist] public bool ShowNumericText { get; set; } = true;

    Health? _health;
    UIText? _text;
    RectTransform? _fill;
    float _fullWidth;

    public override void Start()
    {
        Resolve();
        _text = GetComponent<UIText>();
        if (!string.IsNullOrWhiteSpace(FillObjectName))
        {
            var fillGo = SampleHelpers.FindByName(FillObjectName) ?? FindChildNamed(gameObject, FillObjectName);
            _fill = fillGo?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            if (_fill != null)
                _fullWidth = Math.Abs(_fill.SizeDeltaX) > 1f ? _fill.SizeDeltaX : FullWidth;
        }
        EventBus.Subscribe<HealthChangedEvent>(this, _ => Refresh());
        EventBus.Subscribe<HealthDiedEvent>(this, _ => Refresh());
        EventBus.Subscribe<HealthRevivedEvent>(this, _ => Refresh());
        Refresh();
    }

    public override void Update()
    {
        if (_health == null) Resolve();
    }

    void Resolve()
    {
        var owner = SampleHelpers.FindByName(HealthOwnerName) ?? gameObject;
        _health = owner?.Behaviors.OfType<Health>().FirstOrDefault()
                  ?? SampleHelpers.FindBehaviorInParents<Health>(owner);
    }

    void Refresh()
    {
        if (_health == null) return;
        float n = _health.Normalized;
        if (_fill != null)
            _fill.SizeDeltaX = _fullWidth * n;
        if (ShowNumericText && _text != null)
            _text.Text = $"{_health.Current:0}/{_health.MaxHealth:0}";
    }

    static GameObject? FindChildNamed(GameObject? root, string name)
    {
        if (root == null) return null;
        foreach (var c in root.Children)
        {
            if (string.Equals(c.Name, name, StringComparison.Ordinal)) return c;
            var d = FindChildNamed(c, name);
            if (d != null) return d;
        }
        return null;
    }
}
