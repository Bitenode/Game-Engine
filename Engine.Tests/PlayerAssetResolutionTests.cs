using System;
using System.IO;
using System.Linq;
using System.Text;
using Game_Engine.Core;
using Game_Engine.Core.Rendering;
using Xunit;

namespace Engine.Tests;

/// <summary>
/// HDR skies and <c>.cube</c> LUTs resolve through the same <see cref="AssetPathRemap"/> lookup as textures,
/// so they load from an unpacked player Assets folder even when the scene holds the authoring machine's path.
/// </summary>
[Collection("EngineStaticState")]
public sealed class PlayerAssetResolutionTests : IDisposable
{
    const string ForeignRoot = "C:/OtherMachine/Checkout/Assets/";
    readonly string _tempDir;

    public PlayerAssetResolutionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PlayerAssets_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_tempDir, "Assets", "Sky"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "Assets", "Luts"));
        ProjectService.SetRuntime(new Project { Id = Guid.NewGuid(), Name = "PlayerAssets", RootPath = _tempDir });
        AssetPathRemap.InvalidateIndex();
        CubeLutCache.Clear();
    }

    public void Dispose()
    {
        CubeLutCache.Clear();
        AssetPathRemap.InvalidateIndex();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    string WriteHdr()
    {
        var header = Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 1 +X 2\n");
        byte[] px = { 128, 0, 0, 129, 0, 128, 0, 129 };
        var path = Path.Combine(_tempDir, "Assets", "Sky", "studio.hdr");
        File.WriteAllBytes(path, header.Concat(px).ToArray());
        return path;
    }

    [Fact]
    public void HdrSky_LoadsFromProjectRelativeAndForeignAbsolutePaths()
    {
        var file = WriteHdr();

        var img = RadianceHdr.LoadAsset("Assets/Sky/studio.hdr");
        Assert.Equal((2, 1), (img.Width, img.Height));
        Assert.Equal(new[] { 1f, 0f, 0f, 0f, 1f, 0f }, img.Rgb);

        Assert.Equal(2, RadianceHdr.LoadAsset(ForeignRoot + "Sky/studio.hdr").Width);
        Assert.Equal(Path.GetFullPath(file), Texture2D.ResolveExisting(ForeignRoot + "Sky/studio.hdr"));
        Assert.Throws<FileNotFoundException>(() => RadianceHdr.LoadAsset("Assets/Sky/none.hdr"));
    }

    [Fact]
    public void CubeLut_LoadsFromForeignAbsolutePath()
    {
        File.WriteAllText(Path.Combine(_tempDir, "Assets", "Luts", "look.cube"), CubeLutParsingTests.IdentityCube(2));

        var lut = CubeLutCache.Get(ForeignRoot + "Luts/look.cube");
        Assert.NotNull(lut);
        Assert.Equal(2, lut!.Size);
    }
}
