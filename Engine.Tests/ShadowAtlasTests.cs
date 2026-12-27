using System;
using System.Collections.Generic;
using Game_Engine.Core.Rendering;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class ShadowAtlasTests : IDisposable
{
    public ShadowAtlasTests() => ShadowCasterMotion.Reset();

    public void Dispose() => ShadowCasterMotion.Reset();

    static void AssertValidLayout(ShadowAtlasPacker packer, IReadOnlyList<ShadowAtlasRect> rects)
    {
        for (int i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            Assert.True(ShadowAtlasPacker.IsPowerOfTwo(r.Size), $"size {r.Size}");
            Assert.True(r.X >= 0 && r.Y >= 0 && r.X + r.Size <= packer.AtlasSize && r.Y + r.Size <= packer.AtlasSize, $"outside: {r}");
            Assert.Equal(0, r.X % r.Size);
            Assert.Equal(0, r.Y % r.Size);
            for (int j = i + 1; j < rects.Count; j++)
                Assert.False(r.Overlaps(rects[j]), $"{r} overlaps {rects[j]}");
        }
    }

    // ── Packer ──

    [Fact]
    public void Packer_MixedSizesStayInsideAndNeverOverlap()
    {
        var packer = new ShadowAtlasPacker(2048);
        int[] sizes = { 64, 512, 128, 256, 64, 1024, 128, 64, 256, 512, 64, 128, 64, 64 };
        var rects = new List<ShadowAtlasRect>();
        foreach (int s in sizes)
        {
            Assert.True(packer.TryAllocate(s, out var r), $"alloc {s}");
            Assert.Equal(s, r.Size);
            rects.Add(r);
        }
        AssertValidLayout(packer, rects);
        long area = 0;
        foreach (int s in sizes) area += (long)s * s;
        Assert.Equal(area, packer.UsedArea);
    }

    [Fact]
    public void Packer_DescendingSizesFillTheAtlasExactlyThenFail()
    {
        var packer = new ShadowAtlasPacker(1024);
        var rects = new List<ShadowAtlasRect>();
        void Alloc(int size, int count)
        {
            for (int i = 0; i < count; i++)
            {
                Assert.True(packer.TryAllocate(size, out var r), $"alloc {size} #{i}");
                rects.Add(r);
            }
        }
        Alloc(512, 1);
        Alloc(256, 4);
        Alloc(128, 16);
        Alloc(64, 64);
        Assert.Equal(0, packer.FreeArea);
        Assert.False(packer.TryAllocate(32, out _));
        AssertValidLayout(packer, rects);
    }

    [Fact]
    public void Packer_FailsWhenFull()
    {
        var packer = new ShadowAtlasPacker(1024);
        for (int i = 0; i < 4; i++) Assert.True(packer.TryAllocate(512, out _));
        Assert.False(packer.TryAllocate(512, out _));
        Assert.False(packer.TryAllocate(packer.MinTileSize, out _));
        packer.Clear();
        Assert.True(packer.TryAllocate(1024, out var whole));
        Assert.Equal(new ShadowAtlasRect(0, 0, 1024), whole);
    }

    [Fact]
    public void Packer_IsDeterministic()
    {
        int[] sizes = { 256, 64, 512, 64, 128, 128, 256, 64 };
        var a = new ShadowAtlasPacker(2048);
        var b = new ShadowAtlasPacker(2048);
        foreach (int s in sizes)
        {
            Assert.True(a.TryAllocate(s, out var ra));
            Assert.True(b.TryAllocate(s, out var rb));
            Assert.Equal(ra, rb);
        }
    }

    [Fact]
    public void Packer_RejectsInvalidSizesAndReservations()
    {
        var packer = new ShadowAtlasPacker(1024);
        Assert.Equal(32, packer.MinTileSize);
        Assert.False(packer.TryAllocate(100, out _));
        Assert.False(packer.TryAllocate(16, out _));
        Assert.False(packer.TryAllocate(2048, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShadowAtlasPacker(1000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShadowAtlasPacker(16));

        Assert.True(packer.TryReserve(new ShadowAtlasRect(512, 256, 256)));
        Assert.False(packer.TryReserve(new ShadowAtlasRect(512, 256, 64)));   // overlaps
        Assert.False(packer.TryReserve(new ShadowAtlasRect(100, 0, 64)));     // misaligned
        Assert.False(packer.TryReserve(new ShadowAtlasRect(1024, 0, 64)));    // outside
        packer.Free(new ShadowAtlasRect(512, 256, 256));
        Assert.Equal(0, packer.UsedArea);
        Assert.True(packer.TryReserve(new ShadowAtlasRect(512, 256, 64)));
    }

    [Fact]
    public void Packer_RectUvMatchesTexels()
    {
        var uv = new ShadowAtlasRect(512, 256, 256).ToUv(1024);
        Assert.Equal(new SN.Vector4(0.5f, 0.25f, 0.25f, 0.25f), uv);
    }

    // ── Screen size → tile size ──

    [Fact]
    public void ProjectedRadius_MatchesPerspectiveAndShrinksWithDistance()
    {
        var view = SN.Matrix4x4.CreateLookAt(SN.Vector3.Zero, -SN.Vector3.UnitZ, SN.Vector3.UnitY);
        var proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 1000f);
        float near = LocalShadowPlanner.ProjectedRadiusPixels(new SN.Vector3(0, 0, -20), 5f, in view, in proj, 1080);
        float far = LocalShadowPlanner.ProjectedRadiusPixels(new SN.Vector3(0, 0, -40), 5f, in view, in proj, 1080);
        float expected = 5f / MathF.Sqrt(400f - 25f) / MathF.Tan(MathF.PI / 6f) * 540f;
        Assert.InRange(near, expected * 0.99f, expected * 1.01f);
        Assert.True(far < near);
        Assert.Equal(1080f, LocalShadowPlanner.ProjectedRadiusPixels(new SN.Vector3(0, 0, -1), 5f, in view, in proj, 1080));
        Assert.Equal(0f, LocalShadowPlanner.ProjectedRadiusPixels(new SN.Vector3(0, 0, -20), 5f, in view, in proj, 0));
    }

    [Fact]
    public void TileSize_IsMonotonicPowerOfTwoAndClamped()
    {
        const int atlas = 2048;
        int prevSpot = 0, prevPoint = 0;
        for (float r = 0f; r <= 3000f; r += 7f)
        {
            int spot = LocalShadowPlanner.TileSizeForScreenRadius(r, atlas, isPoint: false);
            int point = LocalShadowPlanner.TileSizeForScreenRadius(r, atlas, isPoint: true);
            Assert.True(ShadowAtlasPacker.IsPowerOfTwo(spot) && ShadowAtlasPacker.IsPowerOfTwo(point));
            Assert.InRange(spot, atlas / 32, atlas / 4);
            Assert.InRange(point, atlas / 32, atlas / 8);
            Assert.True(point <= spot);
            Assert.True(spot >= prevSpot && point >= prevPoint);
            prevSpot = spot;
            prevPoint = point;
        }
        Assert.Equal(atlas / 32, LocalShadowPlanner.TileSizeForScreenRadius(0f, atlas, false));
        Assert.Equal(atlas / 4, LocalShadowPlanner.TileSizeForScreenRadius(1e5f, atlas, false));
        Assert.Equal(atlas / 8, LocalShadowPlanner.TileSizeForScreenRadius(1e5f, atlas, true));
        Assert.Equal(256, LocalShadowPlanner.TileSizeForScreenRadius(128f, atlas, false));
        Assert.Equal(128, LocalShadowPlanner.TileSizeForScreenRadius(128f, atlas, true));
        Assert.Equal(atlas / 32, LocalShadowPlanner.TileSizeForScreenRadius(float.NaN, atlas, false));
    }

    [Fact]
    public void TileSize_HysteresisKeepsPreviousSizeNearTheBoundary()
    {
        float slightlyOver = 128f * MathF.Pow(2f, 0.6f);   // ideal 2^8.6 → rounds to 512
        float wellOver = 128f * MathF.Pow(2f, 0.8f);
        Assert.Equal(512, LocalShadowPlanner.TileSizeForScreenRadius(slightlyOver, 4096, false));
        Assert.Equal(256, LocalShadowPlanner.TileSizeForScreenRadius(slightlyOver, 4096, false, previousSize: 256));
        Assert.Equal(512, LocalShadowPlanner.TileSizeForScreenRadius(wellOver, 4096, false, previousSize: 256));
    }

    // ── Budgets ──

    static ProjectQualitySettings Quality(int cap, bool dynamic, bool enabled = true) => new()
    {
        ShadowsEnabled = enabled, ShadowResolutionCap = cap, DynamicShadowResolution = dynamic,
    };

    [Theory]
    [InlineData(512, false)]
    [InlineData(1024, false)]
    [InlineData(2048, false)]
    [InlineData(4096, false)]
    [InlineData(512, true)]
    [InlineData(4096, true)]
    public void Budget_LegacyModeMatchesOldBudget(int cap, bool limitedUniforms)
    {
        var q = Quality(cap, dynamic: false);
        q.LocalShadowBudget(out int spot, out int point, out int res);
        var b = LocalShadowPlanner.ResolveBudget(q, limitedUniforms);
        Assert.True(b.Enabled);
        Assert.False(b.Dynamic);
        Assert.Equal(spot, b.MaxSpot);
        Assert.Equal(point, b.MaxPoint);
        Assert.Equal(res, b.FixedTileSize);
        Assert.Equal(res * LocalShadowPlanner.Grid, b.AtlasSize);
        Assert.Equal(LocalShadowPlanner.MaxTiles, b.MaxTiles);
    }

    [Theory]
    [InlineData(1024, false, 2, 1, 32)]
    [InlineData(2048, false, 8, 4, 32)]
    [InlineData(4096, false, 8, 4, 32)]
    [InlineData(2048, true, 4, 2, 16)]
    [InlineData(4096, true, 4, 2, 16)]
    public void Budget_DynamicRaisesDesktopCapsOnly(int cap, bool limitedUniforms, int spot, int point, int tiles)
    {
        var b = LocalShadowPlanner.ResolveBudget(Quality(cap, dynamic: true), limitedUniforms);
        Assert.True(b.Dynamic);
        Assert.Equal((spot, point, tiles), (b.MaxSpot, b.MaxPoint, b.MaxTiles));
        Assert.True(b.MaxSpot + b.MaxPoint * LocalShadowPlanner.TilesPerPoint <= b.MaxTiles);
    }

    [Fact]
    public void Budget_HonorsOverridesAndDisabledShadows()
    {
        var q = Quality(4096, dynamic: true);
        q.MaxShadowedSpotLights = 6;
        q.MaxShadowedPointLights = 1;
        var b = LocalShadowPlanner.ResolveBudget(q, limitedUniforms: false);
        Assert.Equal((6, 1), (b.MaxSpot, b.MaxPoint));

        q.MaxShadowedPointLights = 9;
        Assert.Equal(LocalShadowPlanner.MaxTilesDesktop / LocalShadowPlanner.TilesPerPoint,
            LocalShadowPlanner.ResolveBudget(q, limitedUniforms: false).MaxPoint);
        Assert.Equal(LocalShadowPlanner.MaxTiles / LocalShadowPlanner.TilesPerPoint,
            LocalShadowPlanner.ResolveBudget(q, limitedUniforms: true).MaxPoint);

        Assert.False(LocalShadowPlanner.ResolveBudget(Quality(4096, dynamic: true, enabled: false), false).Enabled);
        var none = Quality(4096, dynamic: true);
        none.MaxShadowedSpotLights = 0;
        none.MaxShadowedPointLights = 0;
        Assert.False(LocalShadowPlanner.ResolveBudget(none, false).Enabled);
    }

    // ── Planning / packing ──

    static LocalShadowCandidate[] Lights(int points, int spots, int tileSize)
    {
        var c = new LocalShadowCandidate[points + spots];
        for (int i = 0; i < c.Length; i++)
            c[i] = new LocalShadowCandidate { IsPoint = i < points, Score = 100f - i, TileSize = tileSize };
        return c;
    }

    [Fact]
    public void Plan_DesktopFitsFourPointsAndEightSpotsInConsecutiveSlots()
    {
        var cands = Lights(points: 5, spots: 10, tileSize: 128);
        var slots = new int[cands.Length];
        int used = LocalShadowPlanner.Plan(cands, 8, 4, slots, LocalShadowPlanner.MaxTilesDesktop);
        Assert.Equal(32, used);
        Assert.Equal(new[] { 0, 6, 12, 18, -1 }, slots[..5]);
        for (int i = 0; i < 8; i++) Assert.Equal(24 + i, slots[5 + i]);
        Assert.Equal(-1, slots[13]);
    }

    [Fact]
    public void Plan_LimitedContextsNeverExceedSixteenTiles()
    {
        var cands = Lights(points: 4, spots: 20, tileSize: 64);
        var slots = new int[cands.Length];
        int used = LocalShadowPlanner.Plan(cands, 20, 4, slots, LocalShadowPlanner.MaxTilesFor(limitedUniforms: true));
        Assert.True(used <= 16);
        Assert.Equal(new[] { 0, 6, -1, -1 }, slots[..4]);
        foreach (int s in slots) Assert.True(s < 16);
    }

    [Fact]
    public void Pack_LegacyBudgetAlwaysFitsAndKeepsPlanSlots()
    {
        var q = Quality(2048, dynamic: false);
        var b = LocalShadowPlanner.ResolveBudget(q, limitedUniforms: false);
        var cands = Lights(points: 2, spots: 6, tileSize: b.FixedTileSize);
        var planned = new int[cands.Length];
        int tiles = LocalShadowPlanner.Plan(cands, 4, 2, planned, b.MaxTiles);
        Assert.Equal(16, tiles);

        var packer = new ShadowAtlasPacker(b.AtlasSize);
        var slots = (int[])planned.Clone();
        var sizes = new int[cands.Length];
        for (int i = 0; i < cands.Length; i++) sizes[i] = cands[i].TileSize;
        var rects = new ShadowAtlasRect[cands.Length * LocalShadowPlanner.TilesPerPoint];
        Assert.True(LocalShadowPlanner.Pack(packer, cands, slots, sizes, Array.Empty<bool>(), allowShrink: false, rects));
        Assert.Equal(tiles, LocalShadowPlanner.CompactSlots(cands, slots));
        Assert.Equal(planned, slots);
        Assert.Equal(0, packer.FreeArea);

        var used = new List<ShadowAtlasRect>();
        for (int i = 0; i < cands.Length; i++)
        {
            if (slots[i] < 0) continue;
            Assert.Equal(b.FixedTileSize, sizes[i]);
            for (int f = 0; f < (cands[i].IsPoint ? 6 : 1); f++) used.Add(rects[i * 6 + f]);
        }
        Assert.Equal(16, used.Count);
        AssertValidLayout(packer, used);
    }

    [Fact]
    public void Pack_DropsLowestScoreWhenFull_OrShrinksWithDynamicResolution()
    {
        // 1024 atlas: three 512 spots use 3/4; the weakest light (a point at 256/face) needs 1.5/4.
        var cands = new[]
        {
            new LocalShadowCandidate { IsPoint = true, Score = 1f, TileSize = 256 },
            new LocalShadowCandidate { IsPoint = false, Score = 9f, TileSize = 512 },
            new LocalShadowCandidate { IsPoint = false, Score = 8f, TileSize = 512 },
            new LocalShadowCandidate { IsPoint = false, Score = 7f, TileSize = 512 },
        };
        foreach (bool shrink in new[] { false, true })
        {
            var slots = new int[cands.Length];
            LocalShadowPlanner.Plan(cands, 8, 4, slots, 32);
            var sizes = new int[cands.Length];
            for (int i = 0; i < cands.Length; i++) sizes[i] = cands[i].TileSize;
            var rects = new ShadowAtlasRect[cands.Length * 6];
            var packer = new ShadowAtlasPacker(1024);
            Assert.True(LocalShadowPlanner.Pack(packer, cands, slots, sizes, Array.Empty<bool>(), shrink, rects));
            int tiles = LocalShadowPlanner.CompactSlots(cands, slots);

            Assert.Equal(512, sizes[1]);
            Assert.Equal(512, sizes[2]);
            Assert.Equal(512, sizes[3]);
            var used = new List<ShadowAtlasRect> { rects[6], rects[12], rects[18] };
            if (shrink)
            {
                Assert.Equal(0, slots[0]);
                Assert.Equal(128, sizes[0]);
                Assert.Equal(new[] { 0, 6, 7, 8 }, slots);
                Assert.Equal(9, tiles);
                for (int f = 0; f < 6; f++) used.Add(rects[f]);
            }
            else
            {
                Assert.Equal(-1, slots[0]);
                Assert.Equal(new[] { -1, 0, 1, 2 }, slots);
                Assert.Equal(3, tiles);
            }
            AssertValidLayout(packer, used);
        }
    }

    [Fact]
    public void Pack_ReportsFragmentationFromKeptRects()
    {
        var packer = new ShadowAtlasPacker(1024);
        var cands = new LocalShadowCandidate[5];
        var keep = new bool[5];
        var slots = new int[5];
        var sizes = new int[5];
        for (int i = 0; i < 4; i++)
        {
            cands[i] = new LocalShadowCandidate { Score = 1f, TileSize = 32 };
            keep[i] = true;
            slots[i] = i;
            sizes[i] = 32;
            Assert.True(packer.TryReserve(new ShadowAtlasRect((i & 1) * 512, (i >> 1) * 512, 32)));
        }
        cands[4] = new LocalShadowCandidate { Score = 9f, TileSize = 512 };
        slots[4] = 4;
        sizes[4] = 512;
        var rects = new ShadowAtlasRect[5 * 6];
        Assert.False(LocalShadowPlanner.Pack(packer, cands, slots, sizes, keep, allowShrink: false, rects));
        Assert.Equal(-1, slots[4]);
        Assert.Equal(new[] { 0, 1, 2, 3 }, slots[..4]);
        Assert.Equal(4 * 32 * 32, packer.UsedArea);
    }

    [Fact]
    public void CompactSlots_RenumbersSurvivorsAndKeepsPointBlocks()
    {
        var cands = new[]
        {
            new LocalShadowCandidate { IsPoint = true, Score = 1f },
            new LocalShadowCandidate { IsPoint = true, Score = 1f },
            new LocalShadowCandidate { IsPoint = false, Score = 1f },
            new LocalShadowCandidate { IsPoint = false, Score = 1f },
        };
        var slots = new[] { 6, -1, 13, 12 };
        Assert.Equal(8, LocalShadowPlanner.CompactSlots(cands, slots));
        Assert.Equal(new[] { 0, -1, 7, 6 }, slots);
    }

    // ── Cache invalidation ──

    static LocalShadowSignature Spot() => new()
    {
        Position = new SN.Vector3(1, 2, 3), Direction = -SN.Vector3.UnitY, Range = 10f,
        InnerAngle = 25f, OuterAngle = 35f, Bias = 0.05f, IsPoint = false, TileSize = 256,
    };

    [Fact]
    public void Cache_UnchangedLightIsReused()
    {
        var s = Spot();
        Assert.False(LocalShadowCache.NeedsRender(true, true, in s, in s, false, 1, 60));
        Assert.False(LocalShadowCache.NeedsRender(true, true, in s, in s, false, 59, 60));
    }

    [Fact]
    public void Cache_RendersWhenDisabledEmptyOrForcedRefresh()
    {
        var s = Spot();
        Assert.True(LocalShadowCache.NeedsRender(false, true, in s, in s, false, 1, 60));
        Assert.True(LocalShadowCache.NeedsRender(true, false, in s, in s, false, 1, 60));
        Assert.True(LocalShadowCache.NeedsRender(true, true, in s, in s, false, 60, 60));
        Assert.True(LocalShadowCache.NeedsRender(true, true, in s, in s, casterMovedNear: true, 1, 60));
    }

    [Fact]
    public void Cache_LightChangesInvalidate()
    {
        var s = Spot();
        void Changed(LocalShadowSignature changed) => Assert.True(LocalShadowCache.NeedsRender(true, true, in s, in changed, false, 1, 60));

        var c = s; c.Position += new SN.Vector3(0.01f, 0, 0); Changed(c);
        c = s; c.Direction = SN.Vector3.Normalize(new SN.Vector3(0.1f, -1f, 0f)); Changed(c);
        c = s; c.Range = 12f; Changed(c);
        c = s; c.OuterAngle = 40f; Changed(c);
        c = s; c.InnerAngle = 20f; Changed(c);
        c = s; c.Bias = 0.1f; Changed(c);
        c = s; c.TileSize = 512; Changed(c);

        var p = s; p.IsPoint = true;
        var p2 = p; p2.Direction = SN.Vector3.UnitX; p2.OuterAngle = 80f;
        Assert.False(LocalShadowCache.NeedsRender(true, true, in p, in p2, false, 1, 60));
    }

    [Fact]
    public void CasterMotion_CoversCurrentAndPreviousFrame()
    {
        ShadowCasterMotion.BeginFrame();
        long frame = ShadowCasterMotion.Frame;
        ShadowCasterMotion.ReportMovedBounds(new SN.Vector3(10, 0, 0), 1f);
        Assert.False(ShadowCasterMotion.AnyMovedNear(SN.Vector3.Zero, 5f));
        Assert.True(ShadowCasterMotion.AnyMovedNear(new SN.Vector3(7, 0, 0), 2.5f));

        ShadowCasterMotion.BeginFrame();
        Assert.Equal(frame + 1, ShadowCasterMotion.Frame);
        Assert.True(ShadowCasterMotion.AnyMovedNear(new SN.Vector3(7, 0, 0), 2.5f));

        ShadowCasterMotion.BeginFrame();
        Assert.False(ShadowCasterMotion.AnyMovedNear(new SN.Vector3(7, 0, 0), 2.5f));

        int version = ShadowCasterMotion.Version;
        ShadowCasterMotion.InvalidateAll();
        Assert.Equal(version + 1, ShadowCasterMotion.Version);
    }

    [Fact]
    public void CasterMotion_OverflowIsConservative()
    {
        ShadowCasterMotion.BeginFrame();
        for (int i = 0; i <= ShadowCasterMotion.MaxReportsPerFrame; i++)
            ShadowCasterMotion.ReportMovedBounds(new SN.Vector3(1000, 0, 0), 0.1f);
        Assert.True(ShadowCasterMotion.AnyMovedNear(SN.Vector3.Zero, 1f));
        ShadowCasterMotion.BeginFrame();
        ShadowCasterMotion.BeginFrame();
        Assert.False(ShadowCasterMotion.AnyMovedNear(SN.Vector3.Zero, 1f));
    }
}
