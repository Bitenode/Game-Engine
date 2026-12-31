using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using Xunit;
using Xunit.Abstractions;
using SN = System.Numerics;

namespace Engine.Tests;

/// <summary>
/// Terrain LOD in Play mode on a 10 km planet with a camera that stands still. The leaf budget is
/// smaller than what the split distances ask for, so patches compete for it.
/// </summary>
[Collection("EngineStaticState")]
public sealed class PlanetRefineSettleTests : IDisposable
{
    readonly bool _wasPlaying = SceneService.PlayMode;
    readonly ITestOutputHelper _out;

    public PlanetRefineSettleTests(ITestOutputHelper output)
    {
        _out = output;
        SceneService.PlayMode = true;
    }

    public void Dispose() => SceneService.PlayMode = _wasPlaying;

    [Fact]
    public void StandingStill_ReachesTheFinestLod_AndStopsRebuilding()
    {
        const float radius = 10000f;
        int cap = PlanetConfig.PlaySurfaceLeafCap(radius, 160, xbox: false);
        var cfg = new PlanetConfig
        {
            Radius = radius,
            Seed = 42,
            ChunkSize = 4,
            EnableCaves = false,
            GeologyNoise = new SimplexNoise(42 + 11000),
            Biomes = BiomeDefinition.AllPresets,
            MaxLodDepth = PlanetConfig.LodDepthForWorldRadius(radius, 32),
            // PlanetTerrain.ApplyChunkBudgets, play mode on a large planet.
            LodDistanceMultiplier = 2.25f,
            SplitDistanceScale = 0.55f,
            MergeDistanceScale = 1.8f,
            MaxActiveChunks = cap,
            MaxLeafNodes = cap,
            MaxMeshAppliesPerUpdate = 12,
            MaxGenerationSchedulesPerUpdate = 6,
        };
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        map.BindClimateCoupling(cfg);

        var rng = new Random(11);
        var restless = new List<string>();
        var coarse = new List<string>();
        const int spots = 8;
        for (int s = 0; s < spots; s++)
        {
            SN.Vector3 dir;
            do dir = new SN.Vector3(rng.NextSingle() - 0.5f, rng.NextSingle() - 0.5f, rng.NextSingle() - 0.5f);
            while (dir.LengthSquared() < 1e-2f);
            dir = SN.Vector3.Normalize(dir);
            float height = 2f + 60f * rng.NextSingle();
            var (requests, leaves, lod) = WalkThenStand(cfg, map, dir, rng, radius + height);
            string line = $"spot {s} height {height:0}: {requests} rebuilds in the last 60 frames, leaves {leaves}, lod {lod}/{cfg.MaxLodDepth}";
            if (requests > 0) restless.Add(line);
            if (lod != cfg.MaxLodDepth) coarse.Add(line);
        }
        _out.WriteLine($"cap {cap}, restless {restless.Count}, coarse {coarse.Count} of {spots}");
        Assert.True(restless.Count == 0, $"{restless.Count} of {spots} spots keep rebuilding:\n" + string.Join("\n", restless));
        Assert.True(coarse.Count == 0, $"{coarse.Count} of {spots} spots stay coarse:\n" + string.Join("\n", coarse));
    }

    static (int Requests, string Leaves, int Lod) WalkThenStand(PlanetConfig cfg, BiomeMap map, SN.Vector3 dir, Random rng, float camRadius)
    {
        var chunks = new PlanetChunkManager(cfg, map, new PlanetVoxelEditStore());
        try
        {
            // Every patch gets the same small mesh at once: only the split and merge decisions are under test.
            var mesh = chunks.ServerGenerateMeshForBounds(0, 0f, 0f, 1f, 1f)!.ToEngineMesh();
            int requests = 0;
            chunks.SetClientStreamingMode(true, node =>
            {
                requests++;
                node.GeneratedMesh = mesh;
                node.IsGenerating = false;
            });
            // The patches left over from the walk are what the standing camera has to settle with.
            var side = SN.Vector3.Normalize(SN.Vector3.Cross(dir, new SN.Vector3(rng.NextSingle() - 0.5f, rng.NextSingle() - 0.5f, 0.3f)));
            float walk = 1500f * rng.NextSingle() / camRadius;
            int min = int.MaxValue, max = 0;
            for (int frame = 0; frame < 320; frame++)
            {
                if (frame == 260) requests = 0;
                Time.BeginUpdate(1.0 / 60.0);
                float left = walk * Math.Max(0f, 1f - frame / 120f);
                chunks.Update(SN.Vector3.Normalize(dir + side * left) * camRadius, SN.Vector3.Zero);
                if (frame < 260) continue;
                int leaves = 0;
                foreach (var face in chunks.Faces) leaves += face.GetLeafNodes().Count;
                min = Math.Min(min, leaves);
                max = Math.Max(max, leaves);
            }
            return (requests, $"{min}-{max}", chunks.FindRenderableAtDirection(dir)?.LodLevel ?? -1);
        }
        finally
        {
            chunks.Dispose();
        }
    }
}
