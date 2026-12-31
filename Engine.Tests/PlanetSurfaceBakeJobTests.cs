using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using Xunit;

namespace Engine.Tests;

/// <summary>A surface bake outlives the terrain that asked for it and can be picked up again.</summary>
public sealed class PlanetSurfaceBakeJobTests : IDisposable
{
    const int Small = PlanetSurfaceCubemap.MinResolution;
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ge_job_" + Guid.NewGuid().ToString("N"));

    public PlanetSurfaceBakeJobTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    sealed record Planet(PlanetConfig Config, BiomeMap Map, PlanetNoiseCache Noise);

    static Planet Make(float ridge = 0.3f)
    {
        var config = new PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            RidgeStrength = ridge,
            GeologyNoise = new SimplexNoise(42 + 11000),
            Biomes = BiomeDefinition.AllPresets,
        };
        var map = new BiomeMap(config.Seed, config.Biomes);
        var noise = PlanetNoiseCache.Create(config);
        map.BindClimateCoupling(config, noise.RiverPrimary, noise.RiverMeander, noise.RidgeNoise);
        return new Planet(config, map, noise);
    }

    PlanetSurfaceBakeJob Claim(Planet p, int res, string name = "Earth")
    {
        ulong key = PlanetBakeCacheIO.ComputeKey(p.Config, res);
        return PlanetSurfaceBakeJob.Claim(name, PathFor(p, res, name), key, res, p.Config, p.Map, p.Noise);
    }

    string PathFor(Planet p, int res, string name = "Earth")
        => Path.Combine(_dir, $"{name}-{PlanetBakeCacheIO.ComputeKey(p.Config, res):x16}.surfbake");

    static void WaitUntil(Func<bool> done, string what)
        => Assert.True(SpinWait.SpinUntil(done, TimeSpan.FromSeconds(60)), what);

    [Fact]
    public async Task ReloadedTerrain_JoinsTheRunningBake()
    {
        var first = Claim(Make(), 1024);
        WaitUntil(() => first.Progress.Fraction > 0f, "bake did not start");
        first.Release(settingsChanged: false);

        // A reloaded scene has its own config and noise objects for the same settings.
        var second = Claim(Make(), 1024);
        Assert.Same(first, second);
        Assert.Contains(PlanetSurfaceBakeJob.GetActive(), s => s.Planet == "Earth" && s.Phase == PlanetBakePhase.Baking);

        second.Release(settingsChanged: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(second.GetResultAsync);
        Assert.Equal(PlanetBakePhase.Stopped, second.Phase);
    }

    [Fact]
    public async Task UnclaimedBake_StopsAfterTheGracePeriod()
    {
        var before = PlanetSurfaceBakeJob.UnclaimedGrace;
        PlanetSurfaceBakeJob.UnclaimedGrace = TimeSpan.FromMilliseconds(100);
        try
        {
            var job = Claim(Make(), PlanetSurfaceCubemap.MaxResolution, "Mars");
            job.Release(settingsChanged: false);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(job.GetResultAsync);
        }
        finally { PlanetSurfaceBakeJob.UnclaimedGrace = before; }
    }

    [Fact]
    public async Task FinishedBake_IsSaved_SharedInMemory_AndLeavesNoFaceFiles()
    {
        var planet = Make();
        var job = Claim(planet, Small, "Venus");
        var a = await job.GetResultAsync();
        Assert.False(job.FromCache);
        string path = PathFor(planet, Small, "Venus");
        WaitUntil(() => File.Exists(path) && Directory.GetFiles(_dir, "Venus*.face*").Length == 0, "bake was not saved");
        job.Release(settingsChanged: false);

        WaitUntil(() => PlanetSurfaceBakeJob.GetActive().Length == 0 || !ReferenceEquals(Claim2(planet), job), "job stayed registered");
        var again = Claim2(planet);
        var b = await again.GetResultAsync();
        Assert.True(again.FromCache);
        Assert.Same(a.Surface.Height, b.Surface.Height);
        Assert.NotSame(a.Surface.HeightDelta, b.Surface.HeightDelta);
        GC.KeepAlive(a.Surface);

        PlanetSurfaceBakeJob Claim2(Planet p)
        {
            var j = Claim(p, Small, "Venus");
            j.Release(settingsChanged: false);
            return j;
        }
    }

    [Fact]
    public void InterruptedBake_ResumesFromItsFinishedFaces_WithTheSameHeights()
    {
        var planet = Make();
        ulong key = PlanetBakeCacheIO.ComputeKey(planet.Config, Small);
        string path = PathFor(planet, Small);
        var whole = PlanetCubemapBaker.Bake(planet.Config, planet.Map, planet.Noise, Small);

        // Stop after two faces, as closing the editor would.
        using var cancel = new CancellationTokenSource();
        int saved = 0;
        var cut = new PlanetBakeProgress
        {
            FaceFinished = (surface, face) =>
            {
                Assert.True(PlanetBakeCacheIO.TrySaveFace(path, key, surface, face));
                if (Interlocked.Increment(ref saved) == 2) cancel.Cancel();
            },
        };
        Assert.ThrowsAny<OperationCanceledException>(() =>
            PlanetCubemapBaker.Bake(planet.Config, planet.Map, planet.Noise, Small, null, cancel.Token, cut));

        int restored = 0;
        var resumed = new PlanetBakeProgress
        {
            RestoreFace = (surface, face) =>
            {
                bool ok = PlanetBakeCacheIO.TryLoadFace(path, key, surface, face);
                if (ok) restored++;
                return ok;
            },
        };
        var result = PlanetCubemapBaker.Bake(planet.Config, planet.Map, planet.Noise, Small, null, default, resumed);

        Assert.InRange(restored, 2, 5);
        Assert.Equal(1f, resumed.Fraction);
        for (int f = 0; f < 6; f++)
            Assert.Equal(whole.Surface.Height[f], result.Surface.Height[f]);

        // A face of other settings is not used.
        Assert.False(PlanetBakeCacheIO.TryLoadFace(path, key + 1, result.Surface, 0));
    }

    [Fact]
    public void Bake_StartsAtTheGroundInView_AndHandsOutFinishedHeights()
    {
        var focus = PlanetSurfaceCubemap.TexelDirection(1024, 4, 500, 900);
        var progress = new PlanetBakeProgress { Focus = focus };
        var surface = new PlanetSurfaceCubemap(1024, 1);
        progress.Begin(surface, 64);

        Assert.True(progress.TryTakeBatch(out int face, out int first, out int end));
        Assert.Equal(4, face);
        Assert.InRange(900, first, end - 1);

        surface.Height[4][900 * 1024 + 500] = 77f;
        Assert.False(progress.TryGetHeight(1024, 4, 500, 900, out _));
        progress.RowDone(4, 900);
        Assert.True(progress.TryGetHeight(1024, 4, 500, 900, out float height));
        Assert.Equal(77f, height);
        Assert.False(progress.TryGetHeight(2048, 4, 500, 900, out _));

        int batches = 1;
        while (progress.TryTakeBatch(out _, out _, out _)) batches++;
        Assert.Equal(6 * 1024 / PlanetBakeProgress.RowsPerBatch, batches);
    }

    [Fact]
    public void StatusLine_SaysWhatIsBakingAndHowLongItTakes()
    {
        Assert.Null(PlanetSurfaceBakeJob.Describe(Array.Empty<PlanetBakeStatus>()));
        Assert.Equal("Baking Earth 42%, about 3 min left (+1 more)", PlanetSurfaceBakeJob.Describe(new[]
        {
            new PlanetBakeStatus("Earth", PlanetBakePhase.Baking, 0.426f, TimeSpan.FromSeconds(130)),
            new PlanetBakeStatus("Ares", PlanetBakePhase.Queued, 0f, null),
        }));
        Assert.Equal("Baking Earth 0%", PlanetSurfaceBakeJob.Describe(new[]
            { new PlanetBakeStatus("Earth", PlanetBakePhase.Baking, 0f, null) }));
    }
}
