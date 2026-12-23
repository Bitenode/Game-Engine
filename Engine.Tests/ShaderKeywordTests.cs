using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game_Engine.Core.Rendering.GPU;
using Xunit;

namespace Engine.Tests;

public sealed class ShaderKeywordTests
{
    // ── ShaderKeywordSet ──────────────────────────────────────────────────────

    [Fact]
    public void KeywordSet_IsOrderIndependent()
    {
        var a = ShaderKeywordSet.Of("VEGETATION", "DEBUG_VIEW");
        var b = ShaderKeywordSet.Of("DEBUG_VIEW", "VEGETATION");

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal(a.StableHash, b.StableHash);
        Assert.Equal("DEBUG_VIEW;VEGETATION", a.Canonical);
        Assert.Equal(a.ToVariantKey(), b.ToVariantKey());
        Assert.Equal(a, ShaderKeywordSet.Empty.With("VEGETATION").With("DEBUG_VIEW"));
    }

    [Fact]
    public void KeywordSet_IgnoresNonePlaceholdersBlanksAndDuplicates()
    {
        var set = ShaderKeywordSet.Of("_", "__", "A", "A", " ", " A ");
        Assert.Equal(new[] { "A" }, set.Keywords);
        Assert.Same(ShaderKeywordSet.Empty, ShaderKeywordSet.Of());
        Assert.Same(ShaderKeywordSet.Empty, ShaderKeywordSet.Of("_"));
        Assert.Same(ShaderKeywordSet.Empty, ShaderKeywordSet.From(null));
        Assert.True(ShaderKeywordSet.Of("A").Without("A").IsEmpty);
    }

    [Fact]
    public void KeywordSet_StableHash_MatchesKnownFnv1a64Values()
    {
        // Changing these values changes every keyword cache file name.
        Assert.Equal(0xcbf29ce484222325UL, ShaderKeywordSet.Empty.StableHash);
        Assert.Equal(0xaf63dc4c8601ec8cUL, ShaderKeyword.Fnv1a64("a"));

        var set = ShaderKeywordSet.Of("VEGETATION", "DEBUG_VIEW");
        Assert.Equal(0x306116fd4213ac01UL, set.StableHash);
        Assert.Equal("306116fd4213ac01", set.StableHashHex);
        Assert.Equal(0x9adc4702d7e25e7bUL, ShaderKeywordSet.Of("HAS_ALBEDO_TEX").StableHash);
    }

    [Fact]
    public void KeywordSet_ToVariantKey_MapsToValuelessDefines()
    {
        var set = ShaderKeywordSet.Of("VEGETATION", "DEBUG_VIEW");
        var key = set.ToVariantKey();

        Assert.Equal(ShaderVariantKey.Of(("DEBUG_VIEW", null), ("VEGETATION", null)), key);
        Assert.Equal(set.Canonical, key.ToString());
        var defines = key.ToDictionary();
        Assert.NotNull(defines);
        Assert.Equal(2, defines!.Count);
        Assert.All(defines.Values, v => Assert.Null(v));
    }

    [Fact]
    public void EmptyKeywordSet_ReturnsBaseVariantUnchanged()
    {
        Assert.Same(ShaderVariantKey.Empty, ShaderKeywordSet.Empty.ToVariantKey());
        var baseKey = ShaderVariantKey.Of(("QUALITY", "2"));
        Assert.Same(baseKey, ShaderKeywordSet.Empty.ToVariantKey(baseKey));
    }

    [Fact]
    public void KeywordSet_MergesOverBaseVariant()
    {
        var baseKey = ShaderVariantKey.Of(("QUALITY", "2"), ("FOO", "1"));
        var key = ShaderKeywordSet.Of("FOO", "BAR").ToVariantKey(baseKey);
        Assert.Equal("BAR;FOO;QUALITY=2", key.ToString());
    }

    [Theory]
    [InlineData("1ABC")]
    [InlineData("GL_FOO")]
    [InlineData("A-B")]
    [InlineData("A__B")]
    public void KeywordSet_RejectsInvalidNames(string name)
    {
        Assert.Throws<ArgumentException>(() => ShaderKeywordSet.Of(name));
    }

    // ── Groups / exclusivity ──────────────────────────────────────────────────

    static ShaderKeywordDeclarations QualityDecl() => new(new[]
    {
        new ShaderKeywordGroup(new[] { "LOW", "MED", "HIGH" }),
        new ShaderKeywordGroup(new[] { "_", "DEBUG_VIEW" }),
    });

    [Fact]
    public void Declarations_Enable_LastKeywordOfAGroupWins()
    {
        var decl = QualityDecl();
        var set = decl.Enable(ShaderKeywordSet.Empty, "LOW");
        set = decl.Enable(set, "DEBUG_VIEW");
        set = decl.Enable(set, "HIGH");

        Assert.Equal(ShaderKeywordSet.Of("HIGH", "DEBUG_VIEW"), set);
        Assert.Equal(ShaderKeywordSet.Of("MED"), decl.Resolve(new[] { "HIGH", "LOW", "MED" }));
        Assert.Equal(ShaderKeywordSet.Of("HIGH"), decl.Enable(set, "_").Without("DEBUG_VIEW"));
        Assert.Equal(ShaderKeywordSet.Of("HIGH", "DEBUG_VIEW", "EXTRA"), decl.Enable(set, "EXTRA"));
    }

    [Fact]
    public void Declarations_Resolve_IsOrderIndependentAcrossGroups()
    {
        var decl = QualityDecl();
        Assert.Equal(decl.Resolve(new[] { "DEBUG_VIEW", "MED" }), decl.Resolve(new[] { "MED", "DEBUG_VIEW" }));
    }

    [Fact]
    public void Group_SingleShaderFeatureImpliesNone()
    {
        var feature = new ShaderKeywordGroup(new[] { "HAS_ALBEDO_TEX" }, isFeature: true);
        Assert.Equal(new[] { "_", "HAS_ALBEDO_TEX" }, feature.Options);
        Assert.True(feature.HasNone);

        var multi = new ShaderKeywordGroup(new[] { "ALWAYS_ON" });
        Assert.Equal(new[] { "ALWAYS_ON" }, multi.Options);
        Assert.False(multi.HasNone);
    }

    // ── Pragma parsing ────────────────────────────────────────────────────────

    const string PragmaSource = """
        #pragma once
        #pragma multi_compile _ DEBUG_VIEW
          #  pragma   multi_compile_fragment LOW MED HIGH // trailing comment
        #pragma shader_feature HAS_ALBEDO_TEX
        #pragma shader_feature_local __ VEGETATION
        // #pragma multi_compile _ COMMENTED_OUT
        /* #pragma multi_compile _ BLOCK_COMMENTED
        #pragma multi_compile _ STILL_IN_BLOCK */
        #pragma optimize(off)
        void main() {}
        """;

    [Fact]
    public void ParsePragmas_FindsMultiCompileAndShaderFeature()
    {
        var decl = ShaderKeywordDeclarations.Parse(PragmaSource);

        Assert.Equal(4, decl.Groups.Count);
        Assert.Equal(new[] { "_", "DEBUG_VIEW" }, decl.Groups[0].Options);
        Assert.False(decl.Groups[0].IsFeature);
        Assert.Equal(new[] { "LOW", "MED", "HIGH" }, decl.Groups[1].Options);
        Assert.False(decl.Groups[1].HasNone);
        Assert.Equal(new[] { "_", "HAS_ALBEDO_TEX" }, decl.Groups[2].Options);
        Assert.True(decl.Groups[2].IsFeature);
        Assert.Equal(new[] { "_", "VEGETATION" }, decl.Groups[3].Options);
        Assert.True(decl.Groups[3].IsFeature);

        Assert.Null(decl.FindGroup("COMMENTED_OUT"));
        Assert.Null(decl.FindGroup("BLOCK_COMMENTED"));
        Assert.Null(decl.FindGroup("STILL_IN_BLOCK"));
        Assert.Same(decl.Groups[1], decl.FindGroup("MED"));
    }

    [Fact]
    public void ParsePragmas_DuplicateDeclarationsAcrossStagesCollapse()
    {
        const string vert = "#pragma multi_compile _ VEGETATION\nvoid main(){}";
        const string frag = "#pragma multi_compile _ VEGETATION\n#pragma multi_compile _ VEGETATION DEBUG_VIEW\nvoid main(){}";
        var decl = ShaderKeywordDeclarations.ParseAll(new[] { vert, frag });

        Assert.Equal(2, decl.Groups.Count);
        Assert.Equal(new[] { "_", "VEGETATION" }, decl.Groups[0].Options);
        Assert.Equal(new[] { "_", "DEBUG_VIEW" }, decl.Groups[1].Options);
    }

    [Fact]
    public void ParsePragmas_NoPragmasYieldsEmptyDeclarations()
    {
        Assert.True(ShaderKeywordDeclarations.Parse("#pragma once\nvoid main(){}").IsEmpty);
        Assert.False(ShaderKeywordDeclarations.TryParsePragma("multi_compile _", out _));
        Assert.False(ShaderKeywordDeclarations.TryParsePragma("optimize(off)", out _));
        Assert.True(ShaderKeywordDeclarations.IsKeywordPragma("multi_compile_local _ A"));
    }

    // ── Enumeration / stripping ───────────────────────────────────────────────

    [Fact]
    public void Enumerate_FullCartesianProductInDeterministicOrder()
    {
        var decl = new ShaderKeywordDeclarations(new[]
        {
            new ShaderKeywordGroup(new[] { "_", "A" }),
            new ShaderKeywordGroup(new[] { "_", "B", "C" }),
        });

        var result = ShaderVariantStripper.Enumerate(decl);

        Assert.Equal(6L, result.TotalCombinations);
        Assert.False(result.Truncated);
        Assert.Equal(
            new[] { "", "B", "C", "A", "A;B", "A;C" },
            result.Variants.Select(v => v.Canonical).ToArray());
    }

    [Fact]
    public void Enumerate_RespectsCap()
    {
        var groups = Enumerable.Range(0, 9).Select(i => new ShaderKeywordGroup(new[] { "_", "K" + i })).ToArray();
        var decl = new ShaderKeywordDeclarations(groups);

        var capped = ShaderVariantStripper.Enumerate(decl);
        Assert.Equal(512L, capped.TotalCombinations);
        Assert.Equal(ShaderVariantStripOptions.DefaultMaxVariants, capped.Variants.Count);
        Assert.True(capped.Truncated);
        Assert.Equal(capped.Variants.Count, capped.Variants.Distinct().Count());

        var small = ShaderVariantStripper.Enumerate(decl, new ShaderVariantStripOptions { MaxVariants = 10 });
        Assert.Equal(10, small.Variants.Count);
        Assert.True(small.Truncated);

        var exact = ShaderVariantStripper.Enumerate(decl, new ShaderVariantStripOptions { MaxVariants = 512 });
        Assert.Equal(512, exact.Variants.Count);
        Assert.False(exact.Truncated);
    }

    [Fact]
    public void Enumerate_PlayerBuildStripsDebugKeywords()
    {
        var decl = ShaderKeywordDeclarations.Parse("#pragma multi_compile _ DEBUG_VIEW\n#pragma multi_compile _ VEGETATION\n");

        var editor = ShaderVariantStripper.Enumerate(decl, ShaderVariantStripOptions.ForPlatform(isPlayerBuild: false, isES: false));
        Assert.Equal(4, editor.Variants.Count);

        var player = ShaderVariantStripper.Enumerate(decl, ShaderVariantStripOptions.ForPlatform(isPlayerBuild: true, isES: false));
        Assert.Equal(2, player.Variants.Count);
        Assert.DoesNotContain(player.Variants, v => v.Contains("DEBUG_VIEW"));
        Assert.Contains(player.Variants, v => v.Contains("VEGETATION"));
    }

    [Fact]
    public void Enumerate_EsStripsDesktopOnlyKeywords()
    {
        var decl = ShaderKeywordDeclarations.Parse(
            "#pragma multi_compile _ DESKTOP_HQ_SHADOWS\n#pragma multi_compile _ TESS\n#pragma multi_compile _ FOG\n");
        var extra = new[] { "TESS" };

        var desktop = ShaderVariantStripper.Enumerate(decl, new ShaderVariantStripOptions { DesktopOnlyKeywords = extra });
        Assert.Equal(8, desktop.Variants.Count);

        var esBase = ShaderVariantStripOptions.ForPlatform(isPlayerBuild: true, isES: true);
        var es = ShaderVariantStripper.Enumerate(decl, new ShaderVariantStripOptions
        {
            StripEditorOnlyKeywords = esBase.StripEditorOnlyKeywords,
            StripDesktopOnlyKeywords = esBase.StripDesktopOnlyKeywords,
            DesktopOnlyKeywords = extra,
        });
        Assert.Equal(new[] { "", "FOG" }, es.Variants.Select(v => v.Canonical).ToArray());

        Assert.True(ShaderVariantStripOptions.ForPlatform(false, false, isXbox: true).StripDesktopOnlyKeywords);
    }

    [Fact]
    public void Enumerate_GroupWithoutNoneCollapsesWhenAllKeywordsStripped()
    {
        var decl = ShaderKeywordDeclarations.Parse("#pragma multi_compile DEBUG_A DEBUG_B\n");
        var player = ShaderVariantStripper.Enumerate(decl, ShaderVariantStripOptions.ForPlatform(true, false));
        Assert.Single(player.Variants);
        Assert.True(player.Variants[0].IsEmpty);
    }

    [Fact]
    public void Enumerate_UsedCombinationsStripUnusedShaderFeatures()
    {
        var decl = ShaderKeywordDeclarations.Parse(
            "#pragma multi_compile _ VEGETATION\n#pragma shader_feature HAS_ALBEDO_TEX\n#pragma shader_feature HAS_NORMAL_TEX\n");

        var albedoOnly = ShaderVariantStripper.Enumerate(decl, new ShaderVariantStripOptions
        {
            UsedCombinations = new[] { ShaderKeywordSet.Of("HAS_ALBEDO_TEX") },
        });
        Assert.Equal(
            new[] { "", "HAS_ALBEDO_TEX", "VEGETATION", "HAS_ALBEDO_TEX;VEGETATION" },
            albedoOnly.Variants.Select(v => v.Canonical).ToArray());

        var both = ShaderVariantStripper.Enumerate(decl, new ShaderVariantStripOptions
        {
            UsedCombinations = new[] { ShaderKeywordSet.Of("HAS_ALBEDO_TEX", "HAS_NORMAL_TEX", "VEGETATION") },
        });
        Assert.Equal(4, both.Variants.Count);
        Assert.DoesNotContain(both.Variants, v => v.Contains("HAS_ALBEDO_TEX") != v.Contains("HAS_NORMAL_TEX"));
    }

    [Fact]
    public void Enumerate_NoDeclarationsYieldsOnlyTheEmptyVariant()
    {
        var result = ShaderVariantStripper.Enumerate(ShaderKeywordDeclarations.None);
        Assert.Single(result.Variants);
        Assert.Same(ShaderKeywordSet.Empty, result.Variants[0]);
        Assert.Same(ShaderVariantKey.Empty, result.Variants[0].ToVariantKey());
    }

    [Fact]
    public void Enumerate_PredicateFiltersVariants()
    {
        var decl = ShaderKeywordDeclarations.Parse("#pragma multi_compile _ A\n#pragma multi_compile _ B\n");
        var result = ShaderVariantStripper.Enumerate(decl, new ShaderVariantStripOptions
        {
            Predicate = s => !(s.Contains("A") && s.Contains("B")),
        });
        Assert.Equal(new[] { "", "B", "A" }, result.Variants.Select(v => v.Canonical).ToArray());
    }

    // ── ShaderVariantKey (unchanged semantics) ────────────────────────────────

    [Fact]
    public void VariantKey_ExistingSemanticsUnchanged()
    {
        Assert.True(ShaderVariantKey.Empty.IsEmpty);
        Assert.Equal(string.Empty, ShaderVariantKey.Empty.ToString());
        Assert.Equal(0, ShaderVariantKey.Empty.GetHashCode());
        Assert.Null(ShaderVariantKey.Empty.ToDictionary());

        Assert.Same(ShaderVariantKey.Empty, ShaderVariantKey.Of());
        Assert.Same(ShaderVariantKey.Empty, ShaderVariantKey.Of(("", "1"), ("  ", null)));
        Assert.Same(ShaderVariantKey.Empty, ShaderVariantKey.FromDefines(null));
        Assert.Same(ShaderVariantKey.Empty, ShaderVariantKey.FromDefines(new Dictionary<string, string?>()));

        var key = ShaderVariantKey.Of(("B", "1"), ("A", null));
        Assert.Equal("A;B=1", key.ToString());
        Assert.Equal(key, ShaderVariantKey.FromDefines(new Dictionary<string, string?> { ["A"] = null, ["B"] = "1" }));
        Assert.Equal(key.GetHashCode(), ShaderVariantKey.Of(("A", null), ("B", "1")).GetHashCode());
        Assert.Equal("A=2", ShaderVariantKey.Of(("A", "1"), ("A", "2")).ToString());
        Assert.NotEqual(ShaderVariantKey.Of(("A", null)), ShaderVariantKey.Of(("A", "1")));
    }

    // ── Preprocessor integration ──────────────────────────────────────────────

    [Fact]
    public void Preprocessor_RemovesKeywordPragmasAndCollectsThem()
    {
        const string withPragmas = "#pragma multi_compile _ DEBUG_VIEW\nuniform float uX;\n#pragma shader_feature HAS_ALBEDO_TEX\nvoid main() {}\n";
        const string without = "uniform float uX;\nvoid main() {}\n";

        foreach (var opts in new[] { ShaderCompileOptions.Desktop, ShaderCompileOptions.OpenGLES })
        {
            var a = ShaderPreprocessor.PreprocessSource(withPragmas, "<test>", opts);
            var b = ShaderPreprocessor.PreprocessSource(without, "<test>", opts);

            Assert.DoesNotContain("multi_compile", a.Source);
            Assert.DoesNotContain("shader_feature", a.Source);
            Assert.Equal(b.Source, a.Source);
            Assert.Equal(new[] { "multi_compile _ DEBUG_VIEW", "shader_feature HAS_ALBEDO_TEX" }, a.KeywordPragmas);
            Assert.Empty(b.KeywordPragmas);
        }
    }

    [Fact]
    public void Preprocessor_KeepsOtherPragmas()
    {
        var result = ShaderPreprocessor.PreprocessSource("#pragma optimize(off)\nvoid main() {}\n", "<test>");
        Assert.Contains("#pragma optimize(off)", result.Source);
        Assert.Empty(result.KeywordPragmas);
    }

    [Fact]
    public void Preprocessor_CollectsKeywordPragmasThroughIncludes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ShaderKw_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "inc.glsl"), "#pragma multi_compile _ VEGETATION\nfloat incFn() { return 1.0; }\n");
            string rootPath = Path.Combine(dir, "root.glsl");
            const string root = "#include \"inc.glsl\"\n#pragma multi_compile _ DEBUG_VIEW\nvoid main() {}\n";
            File.WriteAllText(rootPath, root);

            var result = ShaderPreprocessor.PreprocessSource(root, "root.glsl", ShaderCompileOptions.Desktop, rootPath);

            Assert.Contains("float incFn()", result.Source);
            Assert.DoesNotContain("multi_compile", result.Source);
            var decl = ShaderKeywordDeclarations.FromPragmas(result.KeywordPragmas);
            Assert.NotNull(decl.FindGroup("VEGETATION"));
            Assert.NotNull(decl.FindGroup("DEBUG_VIEW"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Preprocessor_EmitsKeywordVariantDefines()
    {
        var key = ShaderKeywordSet.Of("VEGETATION", "DEBUG_VIEW").ToVariantKey();
        var opts = new ShaderCompileOptions { Defines = key.ToDictionary() };
        var result = ShaderPreprocessor.PreprocessSource("void main() {}\n", "<test>", opts);

        Assert.Contains("#define DEBUG_VIEW\n", result.Source);
        Assert.Contains("#define VEGETATION\n", result.Source);
        Assert.True(result.Source.IndexOf("#define DEBUG_VIEW", StringComparison.Ordinal)
                    < result.Source.IndexOf("#define VEGETATION", StringComparison.Ordinal));
    }
}
