using System;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class TerrainRenderPathTests : IDisposable
{
    public TerrainRenderPathTests()
    {
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
    }

    public void Dispose()
    {
        ProjectQualitySettings.SetCurrent(ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
    }

    // ── Resolution ──

    [Theory]
    // Auto follows the color space: legacy Gamma projects keep the forward look.
    [InlineData(TerrainRenderPath.Auto, false, true, TerrainRenderPath.Forward)]
    [InlineData(TerrainRenderPath.Auto, true, true, TerrainRenderPath.Deferred)]
    [InlineData(TerrainRenderPath.Forward, false, true, TerrainRenderPath.Forward)]
    [InlineData(TerrainRenderPath.Forward, true, true, TerrainRenderPath.Forward)]
    [InlineData(TerrainRenderPath.Deferred, false, true, TerrainRenderPath.Deferred)]
    [InlineData(TerrainRenderPath.Deferred, true, true, TerrainRenderPath.Deferred)]
    // No deferred frame / no G-buffer shader: always forward.
    [InlineData(TerrainRenderPath.Auto, false, false, TerrainRenderPath.Forward)]
    [InlineData(TerrainRenderPath.Auto, true, false, TerrainRenderPath.Forward)]
    [InlineData(TerrainRenderPath.Forward, false, false, TerrainRenderPath.Forward)]
    [InlineData(TerrainRenderPath.Forward, true, false, TerrainRenderPath.Forward)]
    [InlineData(TerrainRenderPath.Deferred, false, false, TerrainRenderPath.Forward)]
    [InlineData(TerrainRenderPath.Deferred, true, false, TerrainRenderPath.Forward)]
    public void Resolve_CoversPathColorSpaceAndAvailability(TerrainRenderPath requested, bool linear, bool available, TerrainRenderPath expected)
    {
        Assert.Equal(expected, TerrainRenderPaths.Resolve(requested, linear, available));
    }

    [Fact]
    public void Resolve_UnknownValue_TreatedAsAuto()
    {
        Assert.Equal(TerrainRenderPath.Deferred, TerrainRenderPaths.Resolve((TerrainRenderPath)42, true, true));
        Assert.Equal(TerrainRenderPath.Forward, TerrainRenderPaths.Resolve((TerrainRenderPath)42, false, true));
    }

    [Fact]
    public void DrawsDeferred_UsesActiveProjectColorSpace()
    {
        var q = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        q.ColorSpace = RenderColorSpace.Gamma;
        ProjectQualitySettings.SetCurrent(q);
        Assert.False(TerrainRenderPaths.DrawsDeferred(TerrainRenderPath.Auto, deferredAvailable: true));
        Assert.True(TerrainRenderPaths.DrawsDeferred(TerrainRenderPath.Deferred, deferredAvailable: true));

        q = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        q.ColorSpace = RenderColorSpace.Linear;
        ProjectQualitySettings.SetCurrent(q);
        Assert.True(TerrainRenderPaths.DrawsDeferred(TerrainRenderPath.Auto, deferredAvailable: true));
        Assert.False(TerrainRenderPaths.DrawsDeferred(TerrainRenderPath.Forward, deferredAvailable: true));
        Assert.False(TerrainRenderPaths.DrawsDeferred(TerrainRenderPath.Auto, deferredAvailable: false));
    }

    [Fact]
    public void PlanetDrawsDeferred_DesktopAutoFollowsColorSpace_ForwardStaysForward()
    {
        var q = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        q.ColorSpace = RenderColorSpace.Gamma;
        ProjectQualitySettings.SetCurrent(q);
        Assert.False(TerrainRenderPaths.PlanetDrawsDeferred(TerrainRenderPath.Auto, deferredAvailable: true));
        Assert.False(TerrainRenderPaths.PlanetDrawsDeferred(TerrainRenderPath.Forward, deferredAvailable: true));
        Assert.True(TerrainRenderPaths.PlanetDrawsDeferred(TerrainRenderPath.Deferred, deferredAvailable: true));

        q = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        q.ColorSpace = RenderColorSpace.Linear;
        ProjectQualitySettings.SetCurrent(q);
        Assert.True(TerrainRenderPaths.PlanetDrawsDeferred(TerrainRenderPath.Auto, deferredAvailable: true));
        Assert.False(TerrainRenderPaths.PlanetDrawsDeferred(TerrainRenderPath.Auto, deferredAvailable: false));
    }

    // ── Defaults and persistence ──

    [Fact]
    public void Defaults_AreAuto()
    {
        Assert.Equal(TerrainRenderPath.Auto, default(TerrainRenderPath));
        Assert.Equal(TerrainRenderPath.Auto, new Terrain { AutoLoadOnStart = false }.RenderPath);
        Assert.Equal(TerrainRenderPath.Auto, new PlanetTerrain().RenderPath);
    }

    [Fact]
    public void RenderPath_IsPersisted_OnBothComponents()
    {
        var terrainDto = SceneSerialization.ExportBehaviorForClipboard(
            new Terrain { AutoLoadOnStart = false, RenderPath = TerrainRenderPath.Forward });
        Assert.True(terrainDto.Properties!.ContainsKey(nameof(Terrain.RenderPath)));
        Assert.Equal("Forward", terrainDto.Properties[nameof(Terrain.RenderPath)]?.ToString());

        var planetDto = SceneSerialization.ExportBehaviorForClipboard(
            new PlanetTerrain { RenderPath = TerrainRenderPath.Deferred });
        Assert.True(planetDto.Properties!.ContainsKey(nameof(PlanetTerrain.RenderPath)));
        Assert.Equal("Deferred", planetDto.Properties[nameof(PlanetTerrain.RenderPath)]?.ToString());
    }

    [Theory]
    [InlineData(TerrainRenderPath.Auto)]
    [InlineData(TerrainRenderPath.Forward)]
    [InlineData(TerrainRenderPath.Deferred)]
    public void Terrain_RenderPath_RoundTripsThroughSceneJson(TerrainRenderPath path)
    {
        var go = new GameObject("Terrain");
        go.AddBehavior(new Terrain { ResX = 5, ResZ = 5, UseChunking = false, AutoLoadOnStart = false, RenderPath = path });

        var json = SceneSerialization.SerializeGameObjectToJson(go);
        var copy = SceneSerialization.DeserializeGameObjectFromJson(json);

        Assert.Equal(path, copy!.Behaviors.OfType<Terrain>().Single().RenderPath);
    }

    [Fact]
    public void Terrain_MissingRenderPathKey_LoadsAsAuto()
    {
        var go = new GameObject("Terrain");
        go.AddBehavior(new Terrain { ResX = 5, ResZ = 5, UseChunking = false, AutoLoadOnStart = false, RenderPath = TerrainRenderPath.Deferred });
        var json = SceneSerialization.SerializeGameObjectToJson(go);

        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        Assert.True(RemoveKey(node, nameof(Terrain.RenderPath)));
        var copy = SceneSerialization.DeserializeGameObjectFromJson(node.ToJsonString());

        Assert.Equal(TerrainRenderPath.Auto, copy!.Behaviors.OfType<Terrain>().Single().RenderPath);
    }

    static bool RemoveKey(System.Text.Json.Nodes.JsonNode node, string key)
    {
        bool removed = false;
        if (node is System.Text.Json.Nodes.JsonObject obj)
        {
            if (obj.ContainsKey(key)) { obj.Remove(key); removed = true; }
            foreach (var kv in obj.ToList())
                if (kv.Value != null) removed |= RemoveKey(kv.Value, key);
        }
        else if (node is System.Text.Json.Nodes.JsonArray arr)
        {
            foreach (var item in arr)
                if (item != null) removed |= RemoveKey(item, key);
        }
        return removed;
    }
}
