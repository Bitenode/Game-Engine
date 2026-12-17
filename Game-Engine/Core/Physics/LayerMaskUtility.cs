namespace Game_Engine.Core.Physics;

/// <summary>Bit mask helpers for 32 physics layers (indices 0–31). Prefers <see cref="PhysicsLayerMask"/>.</summary>
public static class LayerMaskUtility
{
    /// <summary>
    /// True if <paramref name="mask"/> includes <paramref name="layerIndex"/>.
    /// <c>-1</c> matches all layers (same as <see cref="PhysicsLayerMask.Includes"/>).
    /// </summary>
    public static bool Contains(int mask, int layerIndex)
        => PhysicsLayerMask.Includes(mask, layerIndex);

    public static int SetLayer(int mask, int layerIndex, bool enabled)
    {
        if (layerIndex < 0 || layerIndex > 31) return mask;
        if (enabled) return mask | (1 << layerIndex);
        return mask & ~(1 << layerIndex);
    }
}
