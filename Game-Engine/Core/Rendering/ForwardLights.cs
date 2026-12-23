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
    /// <summary>Distance falloff: <see cref="LightModel.FalloffLegacy"/> or <see cref="LightModel.FalloffInverseSquare"/>.</summary>
    public int Falloff;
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

        // Inverse-square ranking is clamped at 10 cm so a light touching the bounds doesn't dominate by 1/d².
        float atten = light.Falloff == LightModel.FalloffInverseSquare
            ? LightModel.Attenuation(MathF.Max(d, 0.1f), light.Range, light.Falloff)
            : LightModel.Attenuation(d, light.Range, light.Falloff);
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
    /// <summary>Requested tile edge in texels (per cube face for point lights). 0 = unspecified.</summary>
    public int TileSize;
}

/// <summary>Local shadow budget for one view, resolved from <see cref="ProjectQualitySettings"/>.</summary>
public readonly struct LocalShadowBudgetInfo
{
    public int MaxSpot { get; init; }
    public int MaxPoint { get; init; }
    /// <summary>Tile slots available to the shaders (<c>MAX_LOCAL_SHADOW_TILES</c>).</summary>
    public int MaxTiles { get; init; }
    /// <summary>Atlas edge in texels (power of two).</summary>
    public int AtlasSize { get; init; }
    /// <summary>Tile edge used for every light when <see cref="Dynamic"/> is off (the legacy 4×4 grid cell).</summary>
    public int FixedTileSize { get; init; }
    public bool Dynamic { get; init; }
    public bool Cache { get; init; }
    public bool Enabled => AtlasSize > 0 && MaxTiles > 0 && MaxSpot + MaxPoint > 0;
}

/// <summary>
/// Assigns local-light shadows to tiles of the depth atlas: point lights take 6 consecutive tile slots
/// (one per cube face, order +X −X +Y −Y +Z −Z), spot lights one. Tile rectangles come from
/// <see cref="ShadowAtlasPacker"/>; with dynamic resolution each light gets its own power-of-two size.
/// GL-free for unit tests.
/// </summary>
public static class LocalShadowPlanner
{
    /// <summary>Legacy fixed grid (atlas = 4×4 tiles of the budget's tile resolution).</summary>
    public const int Grid = 4;
    /// <summary>Tile slots on GLES / Xbox and in legacy mode (<c>MAX_LOCAL_SHADOW_TILES</c> = 16).</summary>
    public const int MaxTiles = Grid * Grid;
    /// <summary>Tile slots on desktop GL with dynamic resolution (<c>MAX_LOCAL_SHADOW_TILES</c> = 32).</summary>
    public const int MaxTilesDesktop = 32;
    public const int TilesPerPoint = 6;

    /// <summary>Smallest tile = atlas / 32; largest spot tile = atlas / 4; largest cube face = atlas / 8.</summary>
    public const int MinTileDivisor = ShadowAtlasPacker.CellsPerSide;
    public const int MaxSpotTileDivisor = 4;
    public const int MaxPointTileDivisor = 8;

    /// <summary>Raised desktop caster counts (dynamic resolution, cap &gt;= <see cref="RaisedBudgetMinCap"/>).</summary>
    public const int DesktopMaxSpot = 8;
    public const int DesktopMaxPoint = 4;
    public const int RaisedBudgetMinCap = 2048;

    /// <summary>Keeps the previous tile size until the ideal size is this many octaves past the rounding point.</summary>
    public const float SizeHysteresis = 0.2f;

    /// <summary>Importance used to pick which lights get a shadow when over budget.</summary>
    public static float Score(float intensity, float range, float distanceToCamera)
        => MathF.Max(0f, intensity) * MathF.Max(0.05f, range) / (1f + MathF.Max(0f, distanceToCamera - range));

    /// <summary>Tile slots the shaders declare: 16 on GLES / Xbox (fragment uniform limits), 32 on desktop.</summary>
    public static int MaxTilesFor(bool limitedUniforms) => limitedUniforms ? MaxTiles : MaxTilesDesktop;

    /// <summary>
    /// Resolve the per-view budget. With <see cref="ProjectQualitySettings.DynamicShadowResolution"/> off this is
    /// exactly the legacy budget (16 tiles of <see cref="ProjectQualitySettings.LocalShadowBudget"/>'s resolution).
    /// The atlas is always 4× the legacy tile resolution, so GPU memory is unchanged.
    /// </summary>
    public static LocalShadowBudgetInfo ResolveBudget(ProjectQualitySettings q, bool limitedUniforms)
    {
        q.LocalShadowBudget(out int maxSpot, out int maxPoint, out int tileRes);
        tileRes = ShadowAtlasPacker.FloorPowerOfTwo(tileRes);
        if (maxSpot + maxPoint <= 0 || tileRes <= 0) return default;
        int atlas = Math.Max(ShadowAtlasPacker.CellsPerSide, tileRes * Grid);

        if (!q.DynamicShadowResolution)
        {
            return new LocalShadowBudgetInfo
            {
                MaxSpot = Math.Max(0, maxSpot),
                MaxPoint = Math.Clamp(maxPoint, 0, MaxTiles / TilesPerPoint),
                MaxTiles = MaxTiles,
                AtlasSize = atlas,
                FixedTileSize = tileRes,
                Dynamic = false,
                Cache = q.CacheStaticShadows,
            };
        }

        int maxTiles = MaxTilesFor(limitedUniforms);
        int cap = Math.Clamp(q.ShadowResolutionCap, ProjectQualitySettings.MinShadowResolution, ProjectQualitySettings.MaxShadowResolution);
        if (!limitedUniforms && cap >= RaisedBudgetMinCap)
        {
            maxSpot = DesktopMaxSpot;
            maxPoint = DesktopMaxPoint;
        }
        if (q.MaxShadowedSpotLights >= 0) maxSpot = q.MaxShadowedSpotLights;
        if (q.MaxShadowedPointLights >= 0) maxPoint = q.MaxShadowedPointLights;
        return new LocalShadowBudgetInfo
        {
            MaxSpot = Math.Clamp(maxSpot, 0, maxTiles),
            MaxPoint = Math.Clamp(maxPoint, 0, maxTiles / TilesPerPoint),
            MaxTiles = maxTiles,
            AtlasSize = atlas,
            FixedTileSize = tileRes,
            Dynamic = true,
            Cache = q.CacheStaticShadows,
        };
    }

    /// <summary>
    /// Approximate on-screen radius in pixels of a world-space sphere (rotation invariant, so turning the
    /// camera doesn't change shadow resolution). Capped at <paramref name="viewportHeight"/>.
    /// </summary>
    public static float ProjectedRadiusPixels(SN.Vector3 center, float radius, in SN.Matrix4x4 view, in SN.Matrix4x4 proj, int viewportHeight)
    {
        if (viewportHeight <= 0 || !(radius > 0f)) return 0f;
        float halfH = viewportHeight * 0.5f;
        float yScale = MathF.Abs(proj.M22);
        float px;
        if (MathF.Abs(proj.M34) < 1e-6f)
        {
            px = radius * yScale * halfH;
        }
        else
        {
            var v = SN.Vector3.Transform(center, view);
            float d2 = v.LengthSquared();
            float r2 = radius * radius;
            if (d2 <= r2 * 1.0001f) return viewportHeight;
            px = radius / MathF.Sqrt(d2 - r2) * yScale * halfH;
        }
        return float.IsFinite(px) ? Math.Clamp(px, 0f, viewportHeight) : viewportHeight;
    }

    /// <summary>
    /// Power-of-two tile edge for a light covering <paramref name="radiusPixels"/> on screen: about one shadow
    /// texel per pixel across the spot's diameter, cube faces one step smaller. Clamped to
    /// [atlas/32, atlas/4] for spots and [atlas/32, atlas/8] for cube faces. Keeps <paramref name="previousSize"/>
    /// unless the ideal size moved more than <see cref="SizeHysteresis"/> octaves past the rounding point.
    /// </summary>
    public static int TileSizeForScreenRadius(float radiusPixels, int atlasSize, bool isPoint, int previousSize = 0)
    {
        if (atlasSize <= 0) return 0;
        int min = Math.Max(1, atlasSize / MinTileDivisor);
        int max = Math.Max(min, atlasSize / (isPoint ? MaxPointTileDivisor : MaxSpotTileDivisor));
        float r = float.IsNaN(radiusPixels) ? 0f : Math.Clamp(radiusPixels, 0f, 1e6f);
        float target = MathF.Max(1f, 2f * r * (isPoint ? 0.5f : 1f));
        float log = MathF.Log2(target);
        if (previousSize >= min && previousSize <= max && ShadowAtlasPacker.IsPowerOfTwo(previousSize)
            && MathF.Abs(log - MathF.Log2(previousSize)) < 0.5f + SizeHysteresis)
            return previousSize;
        int exp = Math.Clamp((int)MathF.Round(log), 0, 30);
        return Math.Clamp(1 << exp, min, max);
    }

    /// <summary>
    /// Fill <paramref name="slots"/> (same length as <paramref name="candidates"/>) with each light's first
    /// tile or -1, respecting the per-type budgets. Returns the number of tiles used.
    /// </summary>
    public static int Plan(ReadOnlySpan<LocalShadowCandidate> candidates, int maxSpot, int maxPoint, Span<int> slots)
        => Plan(candidates, maxSpot, maxPoint, slots, MaxTiles);

    /// <summary>As <see cref="Plan(ReadOnlySpan{LocalShadowCandidate}, int, int, Span{int})"/> with <paramref name="maxTiles"/> slots.</summary>
    public static int Plan(ReadOnlySpan<LocalShadowCandidate> candidates, int maxSpot, int maxPoint, Span<int> slots, int maxTiles)
    {
        for (int i = 0; i < slots.Length; i++) slots[i] = -1;
        maxTiles = Math.Clamp(maxTiles, 0, MaxTilesDesktop);
        maxPoint = Math.Clamp(maxPoint, 0, maxTiles / TilesPerPoint);
        maxSpot = Math.Max(0, maxSpot);

        int tile = 0;
        int points = 0;
        // Points first so their 6-tile blocks stay contiguous.
        while (points < maxPoint && tile + TilesPerPoint <= maxTiles)
        {
            int best = PickBest(candidates, slots, wantPoint: true);
            if (best < 0) break;
            slots[best] = tile;
            tile += TilesPerPoint;
            points++;
        }

        int spots = 0;
        while (spots < maxSpot && tile < maxTiles)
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

    /// <summary>Legacy fixed-grid UV origin (in 0..1) of <paramref name="tile"/>; each tile spans 1/<see cref="Grid"/>.</summary>
    public static SN.Vector2 TileOrigin(int tile)
        => new SN.Vector2(tile % Grid, tile / Grid) / Grid;

    /// <summary>
    /// Place the lights selected by <see cref="Plan(ReadOnlySpan{LocalShadowCandidate}, int, int, Span{int}, int)"/>
    /// (<paramref name="slots"/>[i] &gt;= 0) in <paramref name="packer"/>. <paramref name="sizes"/>[i] is the requested
    /// tile edge and receives the allocated one; tile rects go to <paramref name="rects"/>[i * 6 + face].
    /// Lights with <paramref name="keep"/>[i] already own reserved rects and are left untouched. By score, each light
    /// takes its size if the remaining area allows, otherwise (with <paramref name="allowShrink"/>) the largest
    /// smaller size that fits, otherwise it is dropped (slot -1). Survivors are allocated largest first, which always
    /// succeeds in an atlas without kept rects; returns false when kept rects fragmented the atlas so a light that
    /// fit by area could not be placed (it is dropped; the caller may repack without kept rects).
    /// </summary>
    public static bool Pack(ShadowAtlasPacker packer, ReadOnlySpan<LocalShadowCandidate> candidates, Span<int> slots,
        Span<int> sizes, ReadOnlySpan<bool> keep, bool allowShrink, Span<ShadowAtlasRect> rects)
    {
        int n = Math.Min(candidates.Length, Math.Min(slots.Length, sizes.Length));
        n = Math.Min(n, rects.Length / TilesPerPoint);
        for (int i = n; i < slots.Length; i++) slots[i] = -1;

        int k = 0;
        for (int i = 0; i < n; i++)
            if (slots[i] >= 0 && !IsKept(keep, i)) k++;
        Span<int> order = k <= 64 ? stackalloc int[64] : new int[k];

        k = 0;
        for (int i = 0; i < n; i++)
            if (slots[i] >= 0 && !IsKept(keep, i)) order[k++] = i;
        for (int a = 1; a < k; a++)
        {
            int v = order[a];
            int b = a - 1;
            while (b >= 0 && ScoreBefore(candidates, v, order[b])) { order[b + 1] = order[b]; b--; }
            order[b + 1] = v;
        }

        long remaining = packer.FreeArea;
        int m = 0;
        for (int o = 0; o < k; o++)
        {
            int i = order[o];
            int tiles = candidates[i].IsPoint ? TilesPerPoint : 1;
            int size = ClampTileSize(packer, sizes[i]);
            while (allowShrink && TileArea(size, tiles) > remaining && size / 2 >= packer.MinTileSize) size /= 2;
            if (TileArea(size, tiles) > remaining)
            {
                slots[i] = -1;
                sizes[i] = 0;
                continue;
            }
            remaining -= TileArea(size, tiles);
            sizes[i] = size;
            order[m++] = i;
        }

        for (int a = 1; a < m; a++)
        {
            int v = order[a];
            int b = a - 1;
            while (b >= 0 && (sizes[v] > sizes[order[b]] || (sizes[v] == sizes[order[b]] && ScoreBefore(candidates, v, order[b]))))
            {
                order[b + 1] = order[b];
                b--;
            }
            order[b + 1] = v;
        }

        bool ok = true;
        for (int o = 0; o < m; o++)
        {
            int i = order[o];
            int tiles = candidates[i].IsPoint ? TilesPerPoint : 1;
            int baseIdx = i * TilesPerPoint;
            int placed = 0;
            while (placed < tiles && packer.TryAllocate(sizes[i], out rects[baseIdx + placed])) placed++;
            if (placed == tiles) continue;
            for (int f = 0; f < placed; f++) packer.Free(rects[baseIdx + f]);
            slots[i] = -1;
            sizes[i] = 0;
            ok = false;
        }
        return ok;
    }

    /// <summary>
    /// Renumber surviving slots (after <see cref="Pack"/> dropped some) to consecutive tiles, keeping their order
    /// so point lights still own 6 consecutive tiles. Returns the tile count.
    /// </summary>
    public static int CompactSlots(ReadOnlySpan<LocalShadowCandidate> candidates, Span<int> slots)
    {
        int n = Math.Min(candidates.Length, slots.Length);
        int k = 0;
        for (int i = 0; i < n; i++)
            if (slots[i] >= 0) k++;
        Span<int> order = k <= 64 ? stackalloc int[64] : new int[k];

        k = 0;
        for (int i = 0; i < n; i++)
            if (slots[i] >= 0) order[k++] = i;
        for (int a = 1; a < k; a++)
        {
            int v = order[a];
            int b = a - 1;
            while (b >= 0 && slots[v] < slots[order[b]]) { order[b + 1] = order[b]; b--; }
            order[b + 1] = v;
        }

        int tile = 0;
        for (int o = 0; o < k; o++)
        {
            int i = order[o];
            slots[i] = tile;
            tile += candidates[i].IsPoint ? TilesPerPoint : 1;
        }
        return tile;
    }

    static bool IsKept(ReadOnlySpan<bool> keep, int i) => i < keep.Length && keep[i];

    static bool ScoreBefore(ReadOnlySpan<LocalShadowCandidate> c, int a, int b)
        => c[a].Score > c[b].Score || (c[a].Score == c[b].Score && a < b);

    static long TileArea(int size, int tiles) => (long)size * size * tiles;

    static int ClampTileSize(ShadowAtlasPacker packer, int size)
        => ShadowAtlasPacker.FloorPowerOfTwo(Math.Clamp(size, packer.MinTileSize, packer.AtlasSize));
}
