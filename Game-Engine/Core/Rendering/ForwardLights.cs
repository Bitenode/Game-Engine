#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>Packed point/spot light used by the forward per-object light list and the local shadow planner.</summary>
public struct LocalLightInfo
{
    public SN.Vector3 Position;
    public float Range;
    /// <summary>Chromaticity (0..1); radiance = Color * Intensity.</summary>
    public SN.Vector3 Color;
    public float Intensity;
    /// <summary>Spot direction (from the light). Ignored for point lights.</summary>
    public SN.Vector3 Direction;
    public bool IsSpot;
    public float CosInner;
    public float CosOuter;
    /// <summary>First tile in the local shadow atlas, or -1 when the light casts no shadow this frame.</summary>
    public int ShadowSlot;
}

/// <summary>
/// Picks the lights that matter most for one draw (by estimated contribution over its bounding
/// sphere) so the forward shader only loops a short, fixed-size list. GL-free for unit tests.
/// </summary>
public static class ForwardLightSelector
{
    /// <summary>Matches <c>MAX_FWD_LIGHTS</c> in <c>Core/Standard.frag.glsl</c>.</summary>
    public const int MaxPerObject = 8;

    /// <summary>
    /// Estimated light reaching the closest point of the sphere (0 when the sphere is out of range
    /// or entirely outside a spot cone). Uses the same smooth window as the shaders.
    /// </summary>
    public static float Influence(in LocalLightInfo light, SN.Vector3 center, float radius)
    {
        if (light.Intensity <= 0f || light.Range <= 0f) return 0f;
        var toCenter = center - light.Position;
        float centerDist = toCenter.Length();
        float d = MathF.Max(0f, centerDist - MathF.Max(0f, radius));
        if (d >= light.Range) return 0f;

        if (light.IsSpot && centerDist > radius && centerDist > 1e-4f)
        {
            float cosAxis = SN.Vector3.Dot(toCenter / centerDist, SN.Vector3.Normalize(light.Direction));
            float axisAngle = MathF.Acos(Math.Clamp(cosAxis, -1f, 1f));
            float sphereHalfAngle = MathF.Asin(Math.Clamp(radius / centerDist, 0f, 1f));
            float outerAngle = MathF.Acos(Math.Clamp(light.CosOuter, -1f, 1f));
            if (axisAngle - sphereHalfAngle > outerAngle) return 0f;
        }

        float t = d / light.Range;
        float atten = Math.Clamp(1f - t * t, 0f, 1f);
        atten *= atten;
        float lum = 0.2126f * light.Color.X + 0.7152f * light.Color.Y + 0.0722f * light.Color.Z;
        return light.Intensity * MathF.Max(lum, 0.05f) * atten;
    }

    /// <summary>
    /// Write up to <paramref name="indices"/>.Length light indices into <paramref name="indices"/>,
    /// strongest first. <paramref name="weights"/> must be at least as long as <paramref name="indices"/>.
    /// </summary>
    public static int Select(ReadOnlySpan<LocalLightInfo> lights, SN.Vector3 center, float radius,
        Span<int> indices, Span<float> weights)
    {
        int max = Math.Min(indices.Length, weights.Length);
        int count = 0;
        for (int i = 0; i < lights.Length; i++)
        {
            float w = Influence(in lights[i], center, radius);
            if (w <= 1e-5f) continue;

            int pos = count;
            while (pos > 0 && weights[pos - 1] < w) pos--;
            if (pos >= max) continue;

            int last = Math.Min(count, max - 1);
            for (int k = last; k > pos; k--)
            {
                indices[k] = indices[k - 1];
                weights[k] = weights[k - 1];
            }
            indices[pos] = i;
            weights[pos] = w;
            if (count < max) count++;
        }
        return count;
    }
}

/// <summary>Shadow candidate for <see cref="LocalShadowPlanner"/>.</summary>
public struct LocalShadowCandidate
{
    public bool IsPoint;
    /// <summary>Higher = more important (closer / brighter / larger).</summary>
    public float Score;
}

/// <summary>
/// Assigns local-light shadows to tiles of a fixed 4×4 depth atlas: point lights take 6 consecutive
/// tiles (one per cube face, order +X −X +Y −Y +Z −Z), spot lights one tile. GL-free for unit tests.
/// </summary>
public static class LocalShadowPlanner
{
    public const int Grid = 4;
    public const int MaxTiles = Grid * Grid;
    public const int TilesPerPoint = 6;

    /// <summary>Importance used to pick which lights get a shadow when over budget.</summary>
    public static float Score(float intensity, float range, float distanceToCamera)
        => MathF.Max(0f, intensity) * MathF.Max(0.05f, range) / (1f + MathF.Max(0f, distanceToCamera - range));

    /// <summary>
    /// Fill <paramref name="slots"/> (same length as <paramref name="candidates"/>) with each light's first
    /// tile or -1, respecting the per-type budgets. Returns the number of tiles used.
    /// </summary>
    public static int Plan(ReadOnlySpan<LocalShadowCandidate> candidates, int maxSpot, int maxPoint, Span<int> slots)
    {
        for (int i = 0; i < slots.Length; i++) slots[i] = -1;
        maxPoint = Math.Clamp(maxPoint, 0, MaxTiles / TilesPerPoint);
        maxSpot = Math.Max(0, maxSpot);

        int tile = 0;
        int points = 0;
        // Points first so their 6-tile blocks stay contiguous.
        while (points < maxPoint && tile + TilesPerPoint <= MaxTiles)
        {
            int best = PickBest(candidates, slots, wantPoint: true);
            if (best < 0) break;
            slots[best] = tile;
            tile += TilesPerPoint;
            points++;
        }

        int spots = 0;
        while (spots < maxSpot && tile < MaxTiles)
        {
            int best = PickBest(candidates, slots, wantPoint: false);
            if (best < 0) break;
            slots[best] = tile;
            tile++;
            spots++;
        }
        return tile;
    }

    static int PickBest(ReadOnlySpan<LocalShadowCandidate> candidates, Span<int> slots, bool wantPoint)
    {
        int best = -1;
        float bestScore = 0f;
        for (int i = 0; i < candidates.Length && i < slots.Length; i++)
        {
            if (slots[i] >= 0 || candidates[i].IsPoint != wantPoint) continue;
            if (candidates[i].Score <= 0f) continue;
            if (best < 0 || candidates[i].Score > bestScore)
            {
                best = i;
                bestScore = candidates[i].Score;
            }
        }
        return best;
    }

    /// <summary>Atlas UV rectangle origin (in 0..1) of <paramref name="tile"/>; each tile spans 1/<see cref="Grid"/>.</summary>
    public static SN.Vector2 TileOrigin(int tile)
        => new SN.Vector2(tile % Grid, tile / Grid) / Grid;
}
