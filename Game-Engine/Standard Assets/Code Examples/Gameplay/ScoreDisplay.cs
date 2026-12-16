#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Events;

/// <summary>Listens for <see cref="PickupCollectedEvent"/> and updates a UIText score.</summary>
[ComponentCategory("Samples/Gameplay")]
[Require(typeof(UIText))]
public sealed class ScoreDisplay : Behavior
{
    [Persist] public string Prefix { get; set; } = "Score: ";
    [Persist] public int Score { get; set; }

    UIText? _text;

    public override void Start()
    {
        _text = GetComponent<UIText>();
        EventBus.Subscribe<PickupCollectedEvent>(this, OnPickup);
        Refresh();
    }

    void OnPickup(PickupCollectedEvent e)
    {
        Score += e.ScoreValue > 0 ? e.ScoreValue : e.Amount;
        Refresh();
    }

    void Refresh()
    {
        if (_text != null)
            _text.Text = Prefix + Score;
    }
}
