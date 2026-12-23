using System.Linq;
using System.Text.Json;
using Avalonia.Media;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class NumericsVectorSerializationTests
{
    static GameObject RoundTrip(GameObject go)
        => SceneSerialization.DeserializeGameObjectFromJson(SceneSerialization.SerializeGameObjectToJson(go))!;

    [Fact]
    public void Water_VectorAndColorProperties_RoundTrip()
    {
        var go = new GameObject("WaterPersist");
        var w = go.AddBehavior<Water>();
        w.ShallowColor = new SN.Vector4(0.11f, 0.22f, 0.33f, 0.44f);
        w.DeepColor = new SN.Vector4(0.01f, 0.02f, 0.03f, 0.95f);
        w.FoamColor = new SN.Vector3(0.5f, 0.6f, 0.7f);
        w.UnderwaterTint = new SN.Vector3(0.05f, 0.25f, 0.45f);
        w.WaveDirection = new SN.Vector2(-0.3f, 0.9f);
        w.Wave2Direction = new SN.Vector2(0.7f, -0.2f);
        w.Absorption = new Vector3(0.4, 0.1, 0.05);

        var w2 = RoundTrip(go).Behaviors.OfType<Water>().Single();
        Assert.Equal(w.ShallowColor, w2.ShallowColor);
        Assert.Equal(w.DeepColor, w2.DeepColor);
        Assert.Equal(w.FoamColor, w2.FoamColor);
        Assert.Equal(w.UnderwaterTint, w2.UnderwaterTint);
        Assert.Equal(w.WaveDirection, w2.WaveDirection);
        Assert.Equal(w.Wave2Direction, w2.Wave2Direction);
        Assert.Equal((0.4, 0.1, 0.05), (w2.Absorption.X, w2.Absorption.Y, w2.Absorption.Z));
    }

    [Fact]
    public void VectorAndColorProperties_RoundTrip()
    {
        var go = new GameObject("VectorPersist");
        var pp = go.AddBehavior<PostProcessVolume>();
        pp.FogColor = new SN.Vector3(0.1f, 0.2f, 0.3f);
        pp.ColorFilter = new SN.Vector3(1f, 0.9f, 0.8f);
        pp.Lift = new SN.Vector3(0.01f, -0.02f, 0.03f);
        pp.Gamma = new SN.Vector3(1.1f, 1f, 0.9f);
        pp.Gain = new SN.Vector3(0.95f, 1.05f, 1f);
        pp.Shadows = new SN.Vector3(0.9f, 1f, 1.2f);
        pp.Midtones = new SN.Vector3(1.05f, 1f, 0.95f);
        pp.Highlights = new SN.Vector3(1.2f, 1.1f, 0.8f);
        pp.VolumetricFogColor = new SN.Vector3(0.6f, 0.7f, 0.8f);
        var probe = go.AddBehavior<ReflectionProbe>();
        probe.BoxSize = new SN.Vector3(12f, 6f, 30f);
        probe.BoxOffset = new SN.Vector3(1f, -2f, 3.5f);
        var pe = go.AddBehavior<ParticleEmitter>();
        pe.StartColor = new SN.Vector4(0.2f, 0.4f, 0.6f, 0.8f);
        pe.EndColor = new SN.Vector4(0.9f, 0.7f, 0.5f, 0.1f);
        pe.SizeOverLifetime = new SN.Vector4(0.1f, 0.5f, 0.9f, 0.3f);
        pe.EmissionDirection = new SN.Vector3(0f, 0.6f, 0.8f);
        var decal = go.AddBehavior<Decal>();
        decal.Color = new SN.Vector4(1f, 0.5f, 0.25f, 0.75f);
        var light = go.AddBehavior<Light>();
        light.Color = Color.Parse("#FF336699");
        var sky = go.AddBehavior<Skybox>();
        sky.GroundColor = Color.Parse("#FF204060");

        var back = RoundTrip(go);
        var pp2 = back.Behaviors.OfType<PostProcessVolume>().Single();
        Assert.Equal(pp.FogColor, pp2.FogColor);
        Assert.Equal(pp.ColorFilter, pp2.ColorFilter);
        Assert.Equal(pp.Lift, pp2.Lift);
        Assert.Equal(pp.Gamma, pp2.Gamma);
        Assert.Equal(pp.Gain, pp2.Gain);
        Assert.Equal(pp.Shadows, pp2.Shadows);
        Assert.Equal(pp.Midtones, pp2.Midtones);
        Assert.Equal(pp.Highlights, pp2.Highlights);
        Assert.Equal(pp.VolumetricFogColor, pp2.VolumetricFogColor);
        var probe2 = back.Behaviors.OfType<ReflectionProbe>().Single();
        Assert.Equal(probe.BoxSize, probe2.BoxSize);
        Assert.Equal(probe.BoxOffset, probe2.BoxOffset);
        var pe2 = back.Behaviors.OfType<ParticleEmitter>().Single();
        Assert.Equal(pe.StartColor, pe2.StartColor);
        Assert.Equal(pe.EndColor, pe2.EndColor);
        Assert.Equal(pe.SizeOverLifetime, pe2.SizeOverLifetime);
        Assert.Equal(pe.EmissionDirection, pe2.EmissionDirection);
        Assert.Equal(decal.Color, back.Behaviors.OfType<Decal>().Single().Color);
        Assert.Equal(light.Color, back.Behaviors.OfType<Light>().Single().Color);
        Assert.Equal(sky.GroundColor, back.Behaviors.OfType<Skybox>().Single().GroundColor);
    }

    [Fact]
    public void NumericsVectors_AreWrittenAsArrays()
    {
        var go = new GameObject("Fmt");
        go.AddBehavior<Water>().FoamColor = new SN.Vector3(0.25f, 0.5f, 1f);

        using var doc = JsonDocument.Parse(SceneSerialization.SerializeGameObjectToJson(go));
        var props = doc.RootElement.GetProperty("behaviors").EnumerateArray()
            .Single(b => b.GetProperty("type").GetString()!.StartsWith(typeof(Water).FullName + ","))
            .GetProperty("properties");
        var foam = props.GetProperty("FoamColor");
        Assert.Equal(JsonValueKind.Array, foam.ValueKind);
        Assert.Equal(new[] { 0.25f, 0.5f, 1f }, foam.EnumerateArray().Select(e => e.GetSingle()).ToArray());
    }

    [Fact]
    public void LegacyScenes_WithoutOrWithObjectVectors_StillLoad()
    {
        var type = typeof(Water).AssemblyQualifiedName;
        // Older saves had no vector keys at all; hand-edited / older tooling may use {x,y,z} objects or {}.
        var json = "{\"name\":\"Legacy\",\"behaviors\":[{\"type\":\"" + type + "\",\"properties\":{"
                   + "\"ShallowColor\":{\"X\":0.1,\"y\":0.2,\"Z\":0.3,\"w\":0.4},"
                   + "\"FoamColor\":{},"
                   + "\"WaveDirection\":[0.5,\"0.25\"],"
                   + "\"Roughness\":0.3}}]}";

        var w = SceneSerialization.DeserializeGameObjectFromJson(json)!.Behaviors.OfType<Water>().Single();
        Assert.Equal(new SN.Vector4(0.1f, 0.2f, 0.3f, 0.4f), w.ShallowColor);
        Assert.Equal(SN.Vector3.Zero, w.FoamColor);
        Assert.Equal(new SN.Vector2(0.5f, 0.25f), w.WaveDirection);
        Assert.Equal(new Water().DeepColor, w.DeepColor);
        Assert.Equal(0.3f, w.Roughness);
    }

    [Fact]
    public void PrefabOverride_NumericsVector_IsApplied()
    {
        var go = new GameObject("PrefabInst") { PrefabId = "p1" };
        var w = go.AddBehavior<Water>();
        var color = new SN.Vector4(0.3f, 0.4f, 0.5f, 0.6f);
        Prefab.RecordOverride(go, "Water.ShallowColor", color);

        w.ShallowColor = SN.Vector4.Zero;
        Prefab.ApplyOverrides(go);
        Assert.Equal(color, w.ShallowColor);
    }
}
