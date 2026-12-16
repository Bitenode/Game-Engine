#nullable enable
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Minimal <see cref="IPickupReceiver"/> that tallies item counts (for PickupItem demos).</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class SimpleInventory : Behavior, IPickupReceiver
{
    readonly Dictionary<string, int> _counts = new(System.StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, int> Counts => _counts;

    public void ReceivePickup(string itemId, int amount)
    {
        if (string.IsNullOrWhiteSpace(itemId) || amount == 0) return;
        var key = itemId.Trim();
        _counts.TryGetValue(key, out int cur);
        _counts[key] = cur + amount;
        Log.Info($"[SimpleInventory] {key} x{_counts[key]}");
    }

    public int GetCount(string itemId)
        => _counts.TryGetValue(itemId ?? "", out var n) ? n : 0;
}
