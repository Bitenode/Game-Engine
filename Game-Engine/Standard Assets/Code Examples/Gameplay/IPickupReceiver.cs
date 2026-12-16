#nullable enable

/// <summary>Inventory stub for <see cref="PickupItem"/> samples.</summary>
public interface IPickupReceiver
{
    void ReceivePickup(string itemId, int amount);
}
