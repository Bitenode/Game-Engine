#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.SaveSystem;

/// <summary>Minimal <see cref="IPickupReceiver"/> that tallies item counts (for PickupItem demos).</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class SimpleInventory : Behavior, IPickupReceiver, ISaveable
{
    readonly Dictionary<string, int> _counts = new(System.StringComparer.OrdinalIgnoreCase);

    public string SaveId => (gameObject?.Name ?? "Inventory") + ":SimpleInventory";

    public void OnSave(Dictionary<string, object> data)
    {
        var sb = new StringBuilder();
        foreach (var kv in _counts)
        {
            if (sb.Length > 0) sb.Append(';');
            sb.Append(kv.Key).Append('=').Append(kv.Value);
        }
        data["counts"] = sb.ToString();
    }

    public void OnLoad(Dictionary<string, object> data)
    {
        _counts.Clear();
        if (!data.TryGetValue("counts", out var raw) || raw == null) return;
        var s = raw.ToString() ?? "";
        foreach (var part in s.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string id = part[..eq];
            if (int.TryParse(part[(eq + 1)..], out int n))
                _counts[id] = n;
        }
    }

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
