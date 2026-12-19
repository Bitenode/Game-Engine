#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Fills a sibling <see cref="Tilemap"/> with a checker floor for the 2D playground.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class TilemapDemoFiller : Behavior
{
    [Persist] public int FillWidth { get; set; } = 12;
    [Persist] public int FillHeight { get; set; } = 8;
    [Persist] public int TileA { get; set; } = 0;
    [Persist] public int TileB { get; set; } = 1;

    public override void Start()
    {
        var map = GetComponent<Tilemap>();
        if (map == null) return;
        if (map.TileCount > 0) return;
        int w = System.Math.Min(FillWidth, map.Width);
        int h = System.Math.Min(FillHeight, map.Height);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                map.SetTile(x, y, ((x + y) & 1) == 0 ? TileA : TileB, collision: y == 0);
        map.RebuildMesh();
    }
}
