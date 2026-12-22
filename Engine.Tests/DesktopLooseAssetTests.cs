using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Editor;
using Game_Engine.Core.Rendering;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class DesktopLooseAssetTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "EngineLoose_" + Guid.NewGuid().ToString("N")[..8]);

    public DesktopLooseAssetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        AssetPathRemap.AllowCookedTextureFallback = false;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    string Write(string rel, string text = "x")
    {
        var path = Path.Combine(_dir, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void DropSources_RemovesMaterialOnlyImage_KeepsSharedImage_RenamesImportSidecar()
    {
        var matOnly = Write("src/Tex/Rock.png");
        var matOnlyImport = Write("src/Tex/Rock.png" + TextureImportSettings.SidecarSuffix, "{}");
        var shared = Write("src/Tex/Sand.tif");
        var rockDds = Write("cache/Tex/Rock.dds");
        var sandDds = Write("cache/Tex/Sand.dds");

        var collected = new BuildAssetCollector.Result();
        collected.MaterialTextures.Add(Path.GetFullPath(matOnly));
        collected.MaterialTextures.Add(Path.GetFullPath(shared));
        collected.NonMaterialFiles.Add(Path.GetFullPath(shared));

        var entries = new List<(string, string)>
        {
            (matOnly, "Tex/Rock.png"),
            (matOnlyImport, "Tex/Rock.png" + TextureImportSettings.SidecarSuffix),
            (shared, "Tex/Sand.tif"),
        };
        var cooked = new List<(string, string)> { (rockDds, "Tex/Rock.dds"), (sandDds, "Tex/Sand.dds") };

        var result = BuildContentStager.DropSourcesReplacedByDds(entries, cooked, collected, out int dropped);
        var names = result.Select(e => e.Entry).ToList();

        Assert.Equal(1, dropped);
        Assert.DoesNotContain("Tex/Rock.png", names);
        Assert.Contains("Tex/Rock.dds", names);
        Assert.Contains("Tex/Rock.dds" + TextureImportSettings.SidecarSuffix, names);
        Assert.Contains("Tex/Sand.tif", names);
        Assert.Contains("Tex/Sand.dds", names);
    }

    [Fact]
    public void StageLooseAssets_CopiesOnce_SkipsUnchanged_RemovesStale()
    {
        var a = Write("src/A.txt", "alpha");
        var b = Write("src/Sub/B.txt", "beta");
        var data = Path.Combine(_dir, "Data");
        var stale = Path.Combine(data, "Assets", "Old", "Gone.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, "old");

        var entries = new List<(string, string)> { (a, "A.txt"), (b, "Sub/B.txt") };
        long first = BuildContentStager.StageLooseAssets(entries, data);
        long second = BuildContentStager.StageLooseAssets(entries, data);

        Assert.Equal("alpha", File.ReadAllText(Path.Combine(data, "Assets", "A.txt")));
        Assert.Equal("beta", File.ReadAllText(Path.Combine(data, "Assets", "Sub", "B.txt")));
        Assert.True(first > 0);
        Assert.Equal(0, second);
        Assert.False(File.Exists(stale));
        Assert.False(Directory.Exists(Path.GetDirectoryName(stale)));
    }

    [Fact]
    public void FindExisting_FallsBackToCookedDds_OnlyWhenEnabled()
    {
        var dds = Write("Assets/Tex/Grass.dds");
        var missingPng = Path.Combine(_dir, "Assets", "Tex", "Grass.png");

        AssetPathRemap.AllowCookedTextureFallback = false;
        Assert.Null(AssetPathRemap.FindExisting(missingPng));

        AssetPathRemap.AllowCookedTextureFallback = true;
        Assert.Equal(Path.GetFullPath(dds), AssetPathRemap.FindExisting(missingPng));
        Assert.Null(AssetPathRemap.FindExisting(Path.Combine(_dir, "Assets", "Tex", "Grass.wav")));
    }

    [Fact]
    public void Texture2D_DecodesCookedDds()
    {
        const int size = 16;
        var rgba = new byte[size * size * 4];
        for (int i = 0; i < rgba.Length; i += 4) { rgba[i] = 255; rgba[i + 3] = 255; }
        var image = Path.Combine(_dir, "Red.png");
        Assert.True(TextureBcCompression.TryEnsureSidecarDds(image, rgba, size, size,
            BCnEncoder.Shared.CompressionFormat.Bc1, ignoreRuntimeCaps: true));

        var tex = Texture2D.FromFileUncached(Path.ChangeExtension(image, ".dds"));

        Assert.Equal(size, tex.Width);
        Assert.Equal(size, tex.Height);
        Assert.True(tex.Rgba[0] > 240 && tex.Rgba[1] < 16 && tex.Rgba[2] < 16);
    }
}
