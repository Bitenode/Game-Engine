using System;
using System.IO;
using System.Threading;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using Xunit;

namespace Engine.Tests;

/// <summary>Saved surface bakes: what is stored, what is kept, and stopping a bake nobody needs any more.</summary>
public sealed class PlanetBakeCacheTests : IDisposable
{
    const int Res = PlanetSurfaceCubemap.MinResolution;
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ge_bake_" + Guid.NewGuid().ToString("N"));

    public PlanetBakeCacheTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    string FileFor(string planet, ulong key) => Path.Combine(_dir, $"{planet}-{key:x16}.surfbake");

    static PlanetCubemapBaker.BakeResult Flat(PlanetConfig config, float height)
    {
        var surface = new PlanetSurfaceCubemap(Res, config.RecipeHash);
        surface.Height[2][5] = height;
        surface.MarkBaseHeightsReady();
        return new PlanetCubemapBaker.BakeResult(surface, new PlanetClimateAtlas(64, config.RecipeHash));
    }

    [Fact]
    public void Save_KeepsTheKeyTheBakeStartedWith_WhenThePlanetIsResizedMeanwhile()
    {
        var config = new PlanetConfig { Radius = 10000f, Seed = 7 };
        ulong key = PlanetBakeCacheIO.ComputeKey(config, Res);
        var bake = Flat(config, 123f);

        config.Radius = 1000f;
        string path = FileFor("Earth", key);
        Assert.True(PlanetBakeCacheIO.TrySave(path, key, Res, bake, out var error), error);
        Assert.False(PlanetBakeCacheIO.TryLoad(path, config, Res, out _, out _));

        config.Radius = 10000f;
        Assert.True(PlanetBakeCacheIO.TryLoad(path, config, Res, out var loaded, out var reason), reason);
        Assert.Equal(123f, loaded.Surface.Height[2][5]);
    }

    [Fact]
    public void Save_RefusesABakeOfAnotherResolution()
    {
        var config = new PlanetConfig { Radius = 10000f };
        ulong key = PlanetBakeCacheIO.ComputeKey(config, PlanetSurfaceCubemap.MaxResolution);
        string path = FileFor("Earth", key);
        Assert.False(PlanetBakeCacheIO.TrySave(path, key, PlanetSurfaceCubemap.MaxResolution, Flat(config, 1f), out _));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Save_KeepsRecentBakes_AndLeavesOtherPlanetsAlone()
    {
        var config = new PlanetConfig();
        var bake = Flat(config, 1f);
        string other = FileFor("Earth-2", 99);
        File.WriteAllText(other, "x");
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-30));

        int total = PlanetBakeCacheIO.BakesKeptPerPlanet + 1;
        for (int i = 0; i < total; i++)
        {
            string path = FileFor("Earth", (ulong)(i + 1));
            Assert.True(PlanetBakeCacheIO.TrySave(path, (ulong)(i + 1), Res, bake, out var error), error);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(i - 60));
        }
        Assert.False(File.Exists(FileFor("Earth", 1)));
        for (int i = 1; i < total; i++)
            Assert.True(File.Exists(FileFor("Earth", (ulong)(i + 1))));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void Bake_StopsWhenCancelled()
    {
        var config = new PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            GeologyNoise = new SimplexNoise(42 + 11000),
            Biomes = BiomeDefinition.AllPresets,
        };
        var map = new BiomeMap(config.Seed, config.Biomes);
        map.BindClimateCoupling(config);
        var noise = PlanetNoiseCache.Create(config);

        using var cancel = new CancellationTokenSource(200);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            PlanetCubemapBaker.Bake(config, map, noise, PlanetSurfaceCubemap.MaxResolution, cancellation: cancel.Token));
        Assert.True(watch.Elapsed.TotalSeconds < 10, $"The cancelled bake ran for {watch.Elapsed.TotalSeconds:F1} s.");
        Assert.Equal(ThreadPriority.Normal, Thread.CurrentThread.Priority);
    }
}
