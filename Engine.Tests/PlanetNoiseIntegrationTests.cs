using Game_Engine.Core.Biome;
using Game_Engine.Core.Biome.Graph;
using Game_Engine.Core.Noise;
using Game_Engine.Core.Planet;
using Xunit;

namespace Engine.Tests;

public sealed class PlanetNoiseIntegrationTests
{
    [Fact]
    public void PlanetNoiseCache_AddsNewSources_WithoutChangingLegacySeeds()
    {
        var config = new PlanetConfig
        {
            Radius = 1000f,
            Seed = 42,
            Biomes = BiomeDefinition.AllPresets,
        };
        var cache = PlanetNoiseCache.Create(config);

        Assert.Equal(new SimplexNoise(42 + 10000).Noise3D(0.2f, 0.4f, 0.6f), cache.RiverPrimary.Noise3D(0.2f, 0.4f, 0.6f));
        Assert.Equal(new SimplexNoise(42 + 11000).Noise3D(0.2f, 0.4f, 0.6f), cache.RiverMeander.Noise3D(0.2f, 0.4f, 0.6f));
        Assert.Equal(new CellularNoise(42 + 11500).Sample3D(1.1f, 2.2f, 3.3f).F1, cache.GeologyCellular.Sample3D(1.1f, 2.2f, 3.3f).F1);

        Assert.Equal(new ValueNoise(42 + 12000).Noise3D(0.3f, 0.5f, 0.7f), cache.Value.Noise3D(0.3f, 0.5f, 0.7f));
        Assert.Equal(new PerlinNoise(42 + 12100).Noise3D(0.3f, 0.5f, 0.7f), cache.Perlin.Noise3D(0.3f, 0.5f, 0.7f));
        Assert.Equal(new WhiteNoise(42 + 12200).Sample3D(0.3f, 0.5f, 0.7f), cache.White.Sample3D(0.3f, 0.5f, 0.7f));
        Assert.Equal(new PeriodicNoise(42 + 12300).Noise3D(0.3f, 0.5f, 0.7f, 8, 8, 8), cache.Periodic.Noise3D(0.3f, 0.5f, 0.7f, 8, 8, 8));
        Assert.Equal(new CurlNoise(42 + 12400).Sample3D(0.3f, 0.5f, 0.7f), cache.Curl.Sample3D(0.3f, 0.5f, 0.7f));
    }

    [Fact]
    public void DefaultBiomeGraph_HashUnchangedByUnusedNewNoiseNodes()
    {
        var baseline = BiomeGraph.CreateDefault();
        var withUnused = BiomeGraph.CreateDefault();
        withUnused.AddNode<BiomeValueNoiseNode>();
        withUnused.AddNode<BiomeCurlNoiseNode>();

        var ctx = new BiomeEvalContext
        {
            Latitude = 0.1f,
            Longitude = 0.2f,
            Altitude = 0.4f,
            SphereX = 0.8f,
            SphereY = 0.1f,
            SphereZ = 0.5f,
            Seed = 42,
        };

        float a = BiomeGraphEvaluator.EvaluatePort(baseline.OutputNode!.Inputs[0], in ctx);
        float b = BiomeGraphEvaluator.EvaluatePort(withUnused.OutputNode!.Inputs[0], in ctx);
        Assert.Equal(a, b);
    }

    [Fact]
    public void ValueNoiseNode_CompileMatchesEvaluator()
    {
        var graph = BiomeGraph.CreateDefault();
        var node = graph.AddNode<BiomeValueNoiseNode>();
        node.Frequency = 0.7f;
        node.Octaves = 2;
        node.Seed = 5;

        var ctx = new BiomeEvalContext
        {
            SphereX = 0.4f,
            SphereY = -0.2f,
            SphereZ = 0.9f,
            Seed = 11,
        };

        float walked = BiomeGraphEvaluator.EvaluatePort(node.Outputs[0], in ctx);
        var compiled = CompiledScalarGraph.CompilePort(node.Outputs[0], out int slot, baseSeed: 11);
        float baked = compiled.Evaluate(slot, in ctx);
        Assert.Equal(walked, baked, 5);
        Assert.True(float.IsFinite(walked));
    }
}
