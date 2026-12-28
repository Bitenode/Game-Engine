using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Xunit;

namespace Engine.Tests;

public sealed class ShaderDrawSpeedupTests
{
    static Texture2D Tex() => new(1, 1, new byte[] { 255, 255, 255, 255 });

    static Material Mat(params (string Usage, Texture2D Tex)[] slots)
    {
        var mat = new Material();
        foreach (var s in slots)
            mat.Textures.Add(new RuntimeTexSlot { Usage = s.Usage, Texture = s.Tex });
        return mat;
    }

    [Fact]
    public void Classify_SelectsUntexturedAlbedoAndFullMaps()
    {
        Assert.Equal(StandardMaterialKind.Untextured, StandardMaterialMath.Classify(null));
        Assert.Equal(StandardMaterialKind.Untextured, StandardMaterialMath.Classify(new Material()));

        var albedo = Mat(("Albedo", Tex()));
        Assert.Equal(StandardMaterialKind.AlbedoOnly, StandardMaterialMath.Classify(albedo));

        var maps = Mat(("Albedo", Tex()), ("Normal", Tex()));
        Assert.Equal(StandardMaterialKind.FullMaps, StandardMaterialMath.Classify(maps));

        var opacity = Mat(("Albedo", Tex()), ("Opacity", Tex()));
        Assert.Equal(StandardMaterialKind.FullMaps, StandardMaterialMath.Classify(opacity));

        var spec = new Material();
        spec.Textures.Add(new MaterialTexture { Usage = MaterialTexture.TexUsage.Specular, Texture = Tex() });
        Assert.Equal(StandardMaterialKind.FullMaps, StandardMaterialMath.Classify(spec));
    }

    [Fact]
    public void VariantKey_UsesMatKeywordsAndOptionalMotionVectors()
    {
        Assert.Equal(StandardMaterialMath.UntexturedVariant, StandardMaterialMath.VariantKey(StandardMaterialKind.Untextured, false));
        Assert.Equal(StandardMaterialMath.AlbedoVariant, StandardMaterialMath.VariantKey(StandardMaterialKind.AlbedoOnly, false));
        Assert.Equal(StandardMaterialMath.MapsVariant, StandardMaterialMath.VariantKey(StandardMaterialKind.FullMaps, false));

        ShadowSampling.ActiveMode = ShadowSampling.ModePcf;
        var lit = StandardMaterialMath.VariantKey(StandardMaterialKind.FullMaps, false, shadowFilter: true);
        Assert.Contains("MAT_MAPS", lit.ToString(), StringComparison.Ordinal);
        Assert.Contains("SHADOW_PCF", lit.ToString(), StringComparison.Ordinal);

        var mvMaps = StandardMaterialMath.VariantKey(StandardMaterialKind.FullMaps, true);
        Assert.True(mvMaps.ToString().Contains("MAT_MAPS", StringComparison.Ordinal));
        Assert.True(mvMaps.ToString().Contains("MOTION_VECTORS", StringComparison.Ordinal));
        Assert.False(ShaderVariantKey.Empty.Equals(StandardMaterialMath.MapsVariant));
    }

    [Fact]
    public void ShouldSkipTextureBind_NeverSkipsFirstBindOrChangedRevision()
    {
        var mat = Mat(("Albedo", Tex()));
        int hash = StandardMaterialMath.TextureRevisionHash(mat);

        Assert.False(StandardMaterialMath.ShouldSkipTextureBind(false, mat, hash, mat, hash));
        Assert.True(StandardMaterialMath.ShouldSkipTextureBind(true, mat, hash, mat, hash));
        Assert.False(StandardMaterialMath.ShouldSkipTextureBind(true, mat, hash, new Material(), hash));
        Assert.False(StandardMaterialMath.ShouldSkipTextureBind(true, mat, hash, mat, hash + 1));
    }

    [Fact]
    public void TextureBindCache_SkipsOnlyAfterBeginPassAndRemember()
    {
        var tex = Tex();
        var mat = Mat(("Albedo", tex));
        var other = Mat(("Albedo", Tex()));
        var bound = new StandardMaterialDraw.TextureBindResult { HasAlbedo = true };

        StandardMaterialDraw.BeginPass();
        Assert.False(StandardMaterialDraw.TrySkipTextureBind(mat, out _));
        StandardMaterialDraw.RememberTextureBind(mat, in bound);
        Assert.True(StandardMaterialDraw.TrySkipTextureBind(mat, out var skipped));
        Assert.True(skipped.HasAlbedo);

        Assert.False(StandardMaterialDraw.TrySkipTextureBind(other, out _));

        tex.ReplacePixels(new byte[] { 0, 0, 0, 255 });
        Assert.False(StandardMaterialDraw.TrySkipTextureBind(mat, out _));

        StandardMaterialDraw.RememberTextureBind(mat, in bound);
        StandardMaterialDraw.InvalidateBind();
        Assert.False(StandardMaterialDraw.TrySkipTextureBind(mat, out _));

        StandardMaterialDraw.RememberTextureBind(mat, in bound);
        StandardMaterialDraw.BeginPass();
        Assert.False(StandardMaterialDraw.TrySkipTextureBind(mat, out _));
    }

    [Fact]
    public void MaterialUboData_IsStd140Size96()
    {
        Assert.Equal(96, Marshal.SizeOf<MaterialUboData>());
        Assert.Equal(MaterialUniforms.ExpectedUboSize, Marshal.SizeOf<MaterialUboData>());
    }

    [Fact]
    public void ObjectUboData_IsStd140Size240()
    {
        Assert.Equal(240, Marshal.SizeOf<ObjectUboData>());
        Assert.Equal(ObjectUniforms.ExpectedUboSize, Marshal.SizeOf<ObjectUboData>());
    }

    [Fact]
    public void PlanetTerrain_HighQualityPreprocessKeepsCheaperSampling()
    {
        var src = ShaderPreprocessor.PreprocessBuiltin(ShaderSources.Paths.PlanetTerrainFrag, ShaderCompileOptions.Desktop).Source;
        Assert.Contains("uPlanetGroundQuality < 2.5", src);
        var lit = ShaderPreprocessor.PreprocessBuiltin(
            ShaderSources.Paths.PlanetTerrainFrag,
            new ShaderCompileOptions { Defines = ShadowSampling.FilterVariant(ShadowSampling.ModeSoft).ToDictionary() }).Source;
        Assert.Contains("#define SHADOW_SOFT", lit);
    }

    [Fact]
    public void PrewarmList_UnknownScene_IncludesStandardMaterialVariants()
    {
        var q = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
        var list = ShaderPrewarmList.Build(q, deferred: true, ScenePrewarmFeatures.Unknown);
        Assert.Contains(list, r => r.FragPath == ShaderSources.Paths.StandardFrag
            && (r.Variant ?? ShaderVariantKey.Empty).ToString().Contains("MAT_UNTEXTURED", StringComparison.Ordinal)
            && (r.Variant ?? ShaderVariantKey.Empty).ToString().Contains("SHADOW_PCF", StringComparison.Ordinal));
        Assert.Contains(list, r => r.FragPath == ShaderSources.Paths.StandardFrag
            && (r.Variant ?? ShaderVariantKey.Empty).ToString().Contains("MAT_ALBEDO", StringComparison.Ordinal));
        Assert.Contains(list, r => r.FragPath == ShaderSources.Paths.GBufferFrag
            && (r.Variant ?? ShaderVariantKey.Empty).Equals(StandardMaterialMath.MapsVariant));
        Assert.DoesNotContain(list, r => r.FragPath == ShaderSources.Paths.PlanetTerrainFrag
            && (r.Variant ?? ShaderVariantKey.Empty).Equals(StandardMaterialMath.MapsVariant));
    }

    [Fact]
    public void PrewarmList_KnownScene_QueuesOnlyUsedMaterialKinds()
    {
        var scene = new ScenePrewarmFeatures(true, MatAlbedo: true);
        var list = new List<ShaderPrewarmRequest>();
        ShaderPrewarmList.AddStandardMaterialVariants(list, deferred: false, scene, ProjectQualitySettings.CreatePreset(QualityLevel.Medium));
        Assert.Contains(list, r => (r.Variant ?? ShaderVariantKey.Empty).ToString().Contains("MAT_ALBEDO", StringComparison.Ordinal));
        Assert.DoesNotContain(list, r => (r.Variant ?? ShaderVariantKey.Empty).ToString().Contains("MAT_UNTEXTURED", StringComparison.Ordinal));
        Assert.DoesNotContain(list, r => (r.Variant ?? ShaderVariantKey.Empty).ToString().Contains("MAT_MAPS", StringComparison.Ordinal));
        Assert.All(list, r => Assert.Equal(ShaderSources.Paths.StandardFrag, r.FragPath));
    }

    [Fact]
    public void SceneScan_RecordsStandardMaterialKindsAndSkipsCustomShaders()
    {
        var root = new GameObject("Root");
        root.Behaviors.Add(new MeshRenderer { Material = new Material() });
        var albedoGo = new GameObject("Albedo");
        albedoGo.Behaviors.Add(new MeshRenderer { Material = Mat(("Albedo", Tex())) });
        var mapsGo = new GameObject("Maps");
        mapsGo.Behaviors.Add(new MeshRenderer { Material = Mat(("Normal", Tex())) });
        var customGo = new GameObject("Custom");
        customGo.Behaviors.Add(new MeshRenderer { Material = new Material { ShaderAssetPath = "Assets/custom.shader" } });
        root.Children.Add(albedoGo);
        root.Children.Add(mapsGo);
        root.Children.Add(customGo);

        var f = ScenePrewarmFeatures.Scan(new[] { root });
        Assert.True(f.Known && f.MatUntextured && f.MatAlbedo && f.MatMaps);
    }

    [Fact]
    public void CollectCustomShaders_QueuesForwardGBufferAndShadowCaster()
    {
        var root = new GameObject("Root");
        root.Behaviors.Add(new MeshRenderer
        {
            Material = new Material { ShaderAssetPath = "Assets/Looks/Toon.shader" }
        });
        var deferred = ShaderPrewarmList.CollectCustomShaders(new[] { root }, deferred: true);
        Assert.Equal(3, deferred.Count);
        Assert.Contains(deferred, r => r.Pass == ShaderPassType.Forward);
        Assert.Contains(deferred, r => r.Pass == ShaderPassType.GBuffer);
        Assert.Contains(deferred, r => r.Pass == ShaderPassType.ShadowCaster);
        Assert.All(deferred, r => Assert.False(string.IsNullOrWhiteSpace(r.AbsolutePath)));

        var forward = ShaderPrewarmList.CollectCustomShaders(new[] { root }, deferred: false);
        Assert.Equal(2, forward.Count);
        Assert.DoesNotContain(forward, r => r.Pass == ShaderPassType.GBuffer);

        Assert.Empty(ShaderPrewarmList.CollectCustomShaders(Array.Empty<GameObject>(), deferred: true));
    }

    [Fact]
    public void StandardShaders_PreprocessMaterialBlockAndVariants()
    {
        foreach (var opts in new[] { ShaderCompileOptions.Desktop, ShaderCompileOptions.OpenGLES })
        {
            var std = ShaderPreprocessor.PreprocessBuiltin(ShaderSources.Paths.StandardFrag, opts).Source;
            Assert.Contains("MaterialGlobals", std);
            Assert.Contains("int(uMatFlags0.x + 0.5)", std);
            Assert.Contains("ObjectGlobals", std);
            Assert.Contains("void main", std);

            var gbuf = ShaderPreprocessor.PreprocessBuiltin(ShaderSources.Paths.GBufferFrag, opts).Source;
            Assert.Contains("MaterialGlobals", gbuf);
            Assert.Contains("int(uMatFlags0.x + 0.5)", gbuf);

            var vel = ShaderPreprocessor.PreprocessBuiltin(ShaderSources.Paths.ForwardVelocityFrag, opts).Source;
            Assert.Contains("MaterialGlobals", vel);
            Assert.Contains("int(uMatFlags0.x + 0.5)", vel);
        }

        var untextured = ShaderPreprocessor.PreprocessBuiltin(
            ShaderSources.Paths.StandardFrag,
            new ShaderCompileOptions { Defines = StandardMaterialMath.UntexturedVariant.ToDictionary() }).Source;
        Assert.Contains("#define MAT_UNTEXTURED", untextured);

        var lit = ShaderPreprocessor.PreprocessBuiltin(
            ShaderSources.Paths.StandardFrag,
            new ShaderCompileOptions { Defines = ShadowSampling.WithFilter(StandardMaterialMath.MapsVariant, ShadowSampling.ModePcf).ToDictionary() }).Source;
        Assert.Contains("#define SHADOW_PCF", lit);
        Assert.Contains("SampleShadowPCF", lit);

        var mapsMv = ShaderPreprocessor.PreprocessBuiltin(
            ShaderSources.Paths.GBufferFrag,
            new ShaderCompileOptions { Defines = StandardMaterialMath.VariantKey(StandardMaterialKind.FullMaps, true).ToDictionary() }).Source;
        Assert.Contains("#define MAT_MAPS", mapsMv);
        Assert.Contains("#define MOTION_VECTORS", mapsMv);
    }

    [Fact]
    public void PlanetTerrain_QualityPathsPreprocessOnDesktopGlesAndXbox()
    {
        var xbox = new ShaderCompileOptions { IsES = false, IsXbox = true };
        foreach (var opts in new[] { ShaderCompileOptions.Desktop, ShaderCompileOptions.OpenGLES, xbox })
        {
            var src = ShaderPreprocessor.PreprocessBuiltin(ShaderSources.Paths.PlanetTerrainFrag, opts).Source;
            Assert.Contains("uPlanetGroundQuality", src);
            Assert.Contains("void main", src);
        }

        var xboxSrc = ShaderPreprocessor.PreprocessBuiltin(ShaderSources.Paths.PlanetTerrainFrag, xbox).Source;
        Assert.Contains("TARGET_XBOX", xboxSrc);
    }
}
