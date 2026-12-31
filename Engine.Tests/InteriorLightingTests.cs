using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Planet;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class InteriorLightingTests : IDisposable
{
    public InteriorLightingTests()
    {
        SceneService.Clear();
        FloatingOrigin.Reset();
        LightProbeVolume.AutoPlanetCaveOcclusion = true;
    }

    public void Dispose()
    {
        SceneService.Clear();
        FloatingOrigin.Reset();
        LightProbeVolume.AutoPlanetCaveOcclusion = true;
    }

    [Fact]
    public void LightProbeVolume_Bake_DetectsEnclosedInteriorVsOpenSky_AndPersistsBase64()
    {
        var go = new GameObject("HouseProbes");
        var vol = new LightProbeVolume
        {
            Size = new Vector3(10, 6, 10),
            GridX = 4,
            GridY = 3,
            GridZ = 4,
            BlendDistance = 0.5f,
            MinAmbientFloor = 0.05f,
            Strength = 1.0f,
            BakeOnLoad = false,
            BakeRayCount = 16
        };
        go.AddBehavior(vol);
        SceneService.Add(go);

        // Simulate a solid roof + walls enclosing x < 0, open sky for x > 1.
        vol.Bake((origin, dir, maxDist) => origin.X < 0f);

        Assert.True(vol.HasBakedData);
        Assert.Equal(4 * 3 * 4, vol.ProbeCount);
        Assert.False(string.IsNullOrWhiteSpace(vol.BakedDataBase64));

        Assert.True(vol.TrySample(new SN.Vector3(-3f, 0f, 0f), out float indoorSky, out _, out float wIn));
        Assert.True(vol.TrySample(new SN.Vector3(3f, 0f, 0f), out float outdoorSky, out _, out float wOut));
        Assert.True(wIn > 0.5f);
        Assert.True(wOut > 0.5f);
        Assert.True(indoorSky < 0.25f, $"Expected indoor sky visibility to be occluded, got {indoorSky}");
        Assert.True(outdoorSky > 0.85f, $"Expected outdoor sky visibility near 1, got {outdoorSky}");

        // Verify persistence reload from Base64
        var reloadedGo = new GameObject("ReloadedProbes");
        var reloaded = new LightProbeVolume
        {
            Size = new Vector3(10, 6, 10),
            BlendDistance = 0.5f,
            MinAmbientFloor = 0.05f,
            Strength = 1.0f,
            BakeOnLoad = false,
            BakedGridX = vol.BakedGridX,
            BakedGridY = vol.BakedGridY,
            BakedGridZ = vol.BakedGridZ,
            BakedDataBase64 = vol.BakedDataBase64
        };
        reloadedGo.AddBehavior(reloaded);
        reloaded.Awake();
        Assert.True(reloaded.HasBakedData);
        Assert.True(reloaded.TrySample(new SN.Vector3(-3f, 0f, 0f), out float reloadedSky, out _, out _));
        Assert.InRange(MathF.Abs(reloadedSky - indoorSky), 0f, 0.02f);
    }

    [Fact]
    public void LightProbeVolume_RespectsRotation_AndFloatingOriginRebase()
    {
        var go = new GameObject("TiltedProbes");
        go.Transform.Position = new Vector3(5000, 0, 0);
        go.Transform.Rotation = new Vector3(0, 0, 45);
        var vol = new LightProbeVolume
        {
            Size = new Vector3(10, 10, 10),
            GridX = 3, GridY = 3, GridZ = 3,
            BlendDistance = 0.5f,
            MinAmbientFloor = 0.05f,
            Strength = 1.0f,
            BakeOnLoad = false
        };
        go.AddBehavior(vol);
        SceneService.Add(go);

        // Fill uniform occluded interior data
        var rgba = new byte[3 * 3 * 3 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 20; rgba[i + 1] = 10; rgba[i + 2] = 5; rgba[i + 3] = 25;
        }
        vol.SetBakedData(3, 3, 3, rgba);

        Assert.True(vol.TrySample(new SN.Vector3(5000f, 0f, 0f), out float beforeSky, out _, out _));
        Assert.True(beforeSky < 0.2f);

        // Rebase floating origin
        Assert.True(FloatingOrigin.TryRebase(new SN.Vector3(5000f, 0f, 0f), thresholdOverride: 1000f));
        var newPos = go.Transform.WorldPosition;
        Assert.True(newPos.Length() < 10f);
        Assert.True(vol.TrySample(newPos, out float afterSky, out _, out _));
        Assert.InRange(MathF.Abs(afterSky - beforeSky), 0f, 0.01f);
    }

    [Fact]
    public void FogVolume_BoxAndSphere_DensityAndPacking()
    {
        var boxGo = new GameObject("CaveMist");
        boxGo.Transform.Position = new Vector3(0, 0, 0);
        var box = new FogVolume
        {
            Shape = FogVolumeShape.Box,
            Size = new Vector3(20, 10, 20),
            Density = 0.08f,
            EdgeFalloff = 0.25f,
            Priority = 1
        };
        boxGo.AddBehavior(box);
        SceneService.Add(boxGo);
        box.Awake();

        var sphereGo = new GameObject("SwampPocket");
        sphereGo.Transform.Position = new Vector3(30, 0, 0);
        var sphere = new FogVolume
        {
            Shape = FogVolumeShape.Sphere,
            Size = new Vector3(12, 12, 12),
            Density = 0.12f,
            EdgeFalloff = 0.3f,
            Priority = 5
        };
        sphereGo.AddBehavior(sphere);
        SceneService.Add(sphereGo);
        sphere.Awake();

        Assert.True(FogVolume.HasAnyActive());
        Assert.InRange(box.EvaluateDensity(SN.Vector3.Zero), 0.079f, 0.081f);
        Assert.Equal(0f, box.EvaluateDensity(new SN.Vector3(15f, 0f, 0f)));
        Assert.InRange(sphere.EvaluateDensity(new SN.Vector3(30f, 0f, 0f)), 0.119f, 0.121f);
        Assert.Equal(0f, sphere.EvaluateDensity(new SN.Vector3(36.5f, 0f, 0f)));

        Span<PackedFogVolume> packed = stackalloc PackedFogVolume[FogVolume.MaxShaderVolumes];
        int count = FogVolume.PackNearest(SN.Vector3.Zero, linearColorSpace: false, packed);
        Assert.Equal(2, count);
        // Higher priority sphere sorts first
        Assert.Equal(5f, packed[0].Params.W);
        Assert.Equal(1f, packed[1].Params.W);
    }

    [Fact]
    public void StaticRenderBvh_MatchesLinearFrustumQuery_AndShiftsWithFloatingOrigin()
    {
        var bvh = new StaticRenderBvh();
        var rng = new Random(1337);
        var boxes = new List<(SN.Vector3 min, SN.Vector3 max)>();

        for (int i = 0; i < 180; i++)
        {
            var c = new SN.Vector3(
                (float)(rng.NextDouble() * 400 - 200),
                (float)(rng.NextDouble() * 100 - 50),
                (float)(rng.NextDouble() * 400 - 200));
            var r = new SN.Vector3(1f + (float)rng.NextDouble() * 4f);
            boxes.Add((c - r, c + r));
            bvh.Add(i, c - r, c + r);
        }
        bvh.Build();
        Assert.True(bvh.UsesBvh);

        var view = SN.Matrix4x4.CreateLookAt(new SN.Vector3(0, 10, 60), SN.Vector3.Zero, SN.Vector3.UnitY);
        var proj = SN.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.5f, 300f);
        var planes = ExtractPlanes(view * proj);

        var linear = new List<int>();
        for (int i = 0; i < boxes.Count; i++)
            if (StaticRenderBvh.AabbIntersectsFrustum(boxes[i].min, boxes[i].max, planes))
                linear.Add(i);

        var queried = new List<int>();
        bvh.QueryFrustum(planes, queried);

        Assert.Equal(linear, queried);
        Assert.True(queried.Count > 0 && queried.Count < boxes.Count);

        // Shift both BVH and camera by delta — visible set must stay identical.
        var delta = new SN.Vector3(-125f, 40f, 85f);
        bvh.ShiftOrigin(delta);
        var viewShifted = SN.Matrix4x4.CreateLookAt(new SN.Vector3(0, 10, 60) + delta, delta, SN.Vector3.UnitY);
        var planesShifted = ExtractPlanes(viewShifted * proj);

        var queriedShifted = new List<int>();
        bvh.QueryFrustum(planesShifted, queriedShifted);
        Assert.Equal(linear, queriedShifted);
    }

    [Fact]
    public void Shaders_PreprocessCleanly_ForDesktopAndGLES3_WithNewLightingAndFogUniforms()
    {
        var paths = new[]
        {
            ShaderSources.Paths.DeferredLightingFrag,
            ShaderSources.Paths.StandardFrag,
            ShaderSources.Paths.PlanetTerrainFrag,
            ShaderSources.Paths.VolumetricFogFrag
        };

        foreach (var path in paths)
        {
            string desktop = ShaderPreprocessor.PreprocessBuiltin(path, new ShaderCompileOptions { IsES = false }).Source;
            string es = ShaderPreprocessor.PreprocessBuiltin(path, new ShaderCompileOptions { IsES = true }).Source;
            Assert.False(string.IsNullOrWhiteSpace(desktop), $"Desktop preprocess empty for {path}");
            Assert.False(string.IsNullOrWhiteSpace(es), $"ES preprocess empty for {path}");
        }

        string defSrc = ShaderSources.DeferredLightingFrag;
        Assert.Contains("uLightProbeCells", defSrc);
        Assert.Contains("uLightProbeWorldToUvw", defSrc);

        // Enforce GLES 3.0 / ANGLE 16-sampler ceiling on every core fragment shader!
        foreach (var path in paths)
        {
            string es = ShaderPreprocessor.PreprocessBuiltin(path, new ShaderCompileOptions { IsES = true }).Source;
            int samplerCount = System.Text.RegularExpressions.Regex.Matches(es, @"\buniform\s+(?:highp\s+|mediump\s+|lowp\s+)?sampler\w*\b").Count;
            Assert.True(samplerCount <= 16, $"{path} declares {samplerCount} samplers (> 16 GLES3 limit)");
        }

        string fogSrc = ShaderSources.VolumetricFogFrag;
        Assert.Contains("uFogPlanetRadius", fogSrc);
        Assert.Contains("uFogVolInvWorld", fogSrc);

        string planetSrc = ShaderSources.PlanetTerrainFrag;
        Assert.Contains("uPlanetClusteredLights", planetSrc);
        Assert.Contains("uPlanetFwdPosRange", planetSrc);

        string planetXbox = ShaderSources.PlanetTerrainFragXbox;
        Assert.Contains("uPlanetClusteredLights", planetXbox);
        Assert.Contains("uLightProbeSample", planetXbox);
    }

    static SN.Vector4[] ExtractPlanes(in SN.Matrix4x4 m)
    {
        static SN.Vector4 Norm(float a, float b, float c, float d)
        {
            float inv = 1f / MathF.Sqrt(a * a + b * b + c * c);
            return new SN.Vector4(a * inv, b * inv, c * inv, d * inv);
        }

        return new[]
        {
            Norm(m.M14 + m.M11, m.M24 + m.M21, m.M34 + m.M31, m.M44 + m.M41), // Left
            Norm(m.M14 - m.M11, m.M24 - m.M21, m.M34 - m.M31, m.M44 - m.M41), // Right
            Norm(m.M14 + m.M12, m.M24 + m.M22, m.M34 + m.M32, m.M44 + m.M42), // Bottom
            Norm(m.M14 - m.M12, m.M24 - m.M22, m.M34 - m.M32, m.M44 - m.M42), // Top
            Norm(m.M13,         m.M23,         m.M33,         m.M43),         // Near
            Norm(m.M14 - m.M13, m.M24 - m.M23, m.M34 - m.M33, m.M44 - m.M43)  // Far
        };
    }
}
