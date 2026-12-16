#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Events;

/// <summary>Collectible: on trigger enter notifies <see cref="IPickupReceiver"/> and publishes <see cref="PickupCollectedEvent"/>.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class PickupItem : Behavior
{
    [Persist] public string ItemId { get; set; } = "coin";
    [Persist] public int Amount { get; set; } = 1;
    [Persist] public string TagFilter { get; set; } = "Player";
    [Persist] public int ScoreValue { get; set; } = 1;
    [Persist] public bool DestroyOnPickup { get; set; } = true;

    public override void OnTriggerEnter(Collider? other)
    {
        if (GameplayPause.IsPaused) return;
        if (other?.gameObject == null) return;
        if (!SampleHelpers.TagMatches(other.gameObject, TagFilter)) return;

        var receiver = SampleHelpers.FindBehaviorInParents<IPickupReceiver>(other.gameObject);
        receiver?.ReceivePickup(ItemId, Amount);

        EventBus.Publish(new PickupCollectedEvent
        {
            ItemId = ItemId,
            Amount = Amount,
            ScoreValue = ScoreValue,
            Collector = other.gameObject,
            PickupObject = gameObject
        });

        if (DestroyOnPickup && gameObject != null)
            SceneService.Destroy(gameObject);
    }
}

public struct PickupCollectedEvent
{
    public string ItemId { get; set; }
    public int Amount { get; set; }
    public int ScoreValue { get; set; }
    public GameObject? Collector { get; set; }
    public GameObject? PickupObject { get; set; }
}
