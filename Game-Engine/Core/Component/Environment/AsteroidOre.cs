namespace Game_Engine.Core.Component;

/// <summary>One ore type painted onto an <see cref="Asteroid"/> base texture.</summary>
public sealed class AsteroidOre
{
    /// <summary>Id returned to gameplay when this ore is mined.</summary>
    [Persist] public string OreId { get; set; } = "Ore";

    /// <summary>Project-relative or absolute ore texture. Empty uses a flat color from <see cref="OreId"/>.</summary>
    [Persist, AssetPath(AssetPathKind.Image)] public string TexturePath { get; set; } = "";

    /// <summary>Units still in the asteroid.</summary>
    [Persist] public int Amount { get; set; } = 8;

    /// <summary>Units the asteroid started with. Mining shrinks the visible patch toward this.</summary>
    [Persist] public int MaxAmount { get; set; } = 8;

    /// <summary>Share of the surface this ore covers while full, 0 to 1.</summary>
    [Persist] public float Coverage { get; set; } = 0.28f;

    public AsteroidOre Clone() => new()
    {
        OreId = OreId,
        TexturePath = TexturePath,
        Amount = Amount,
        MaxAmount = MaxAmount,
        Coverage = Coverage,
    };
}
