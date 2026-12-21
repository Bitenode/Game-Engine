#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Data;

/// <summary>
/// Example data asset: shared, designer-editable item stats stored as a JSON <c>.asset</c> file.
/// Create one via Project panel → + → Create → New Data Asset… → SampleItemData, edit it in the
/// Inspector, then reference it from a component with <c>[AssetPath(".asset")] string</c> or a typed field.
/// </summary>
public class SampleItemData : DataAsset
{
    public string DisplayName { get; set; } = "New Item";

    /// <summary>Localization key for the item name (optional). Falls back to DisplayName.</summary>
    public string NameKey { get; set; } = "";

    public int Price { get; set; } = 10;

    [Range(0f, 100f)]
    public float Weight { get; set; } = 1f;

    public bool Stackable { get; set; } = true;

    public SampleItemRarity Rarity { get; set; } = SampleItemRarity.Common;

    public List<string> Tags { get; set; } = new List<string>();

    /// <summary>Localized name when <see cref="NameKey"/> is set, otherwise <see cref="DisplayName"/>.</summary>
    public string LocalizedName => string.IsNullOrEmpty(NameKey) ? DisplayName : Localization.Get(NameKey, DisplayName);
}

public enum SampleItemRarity
{
    Common,
    Uncommon,
    Rare,
    Epic,
    Legendary
}
