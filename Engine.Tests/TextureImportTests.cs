using System;
using System.IO;
using Game_Engine.Core;
using Game_Engine.Core.Rendering;
using Silk.NET.OpenGL;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class TextureImportTests : IDisposable
{
    readonly string _tempDir;

    public TextureImportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TextureImport_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        TextureImportSettings.ResetForTests();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "TextureImportTest",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        TextureImportSettings.ResetForTests();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    string ImagePath(string name = "hero.png")
    {
        var p = Path.Combine(_tempDir, name);
        File.WriteAllBytes(p, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        return p;
    }

    [Fact]
    public void Sidecar_SaveLoad_RoundTripsAllFields()
    {
        var img = ImagePath();
        var s = new TextureImportSettings
        {
            Type = TextureImportType.UI,
            Filter = TextureImportFilter.Bilinear,
            Wrap = TextureImportWrap.Mirror,
            Mipmaps = false,
            Anisotropy = 4,
            Srgb = true
        };

        TextureImportSettings.Save(img, s);

        Assert.True(File.Exists(img + ".import.json"));
        Assert.Equal(img + ".import.json", TextureImportSettings.GetSidecarPath(img));
        var loaded = TextureImportSettings.Load(img);
        Assert.NotNull(loaded);
        Assert.Equal(s, loaded);
        Assert.Contains("\"mirror\"", File.ReadAllText(img + ".import.json"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NoSidecar_ResolvesToNull_AndEngineDefaultsMatchLegacyUpload()
    {
        var img = ImagePath();
        Assert.Null(TextureImportSettings.Load(img));
        Assert.Null(TextureImportSettings.Resolve(img));
        Assert.Null(TextureImportSettings.Resolve(null));

        var d = TextureImportSettings.Default;
        Assert.Equal(TextureImportType.Default, d.Type);
        Assert.Equal(TextureImportFilter.Trilinear, d.Filter);
        Assert.Equal(TextureImportWrap.Repeat, d.Wrap);
        Assert.True(d.Mipmaps);
        Assert.Equal(16, d.Anisotropy);
        Assert.False(d.Srgb);

        // Same GL state the pre-import-settings Upload() always set.
        var gl = TextureImportSettings.ToGl(d);
        Assert.Equal((int)TextureMinFilter.LinearMipmapLinear, gl.MinFilter);
        Assert.Equal((int)TextureMagFilter.Linear, gl.MagFilter);
        Assert.Equal((int)TextureWrapMode.Repeat, gl.WrapS);
        Assert.Equal((int)TextureWrapMode.Repeat, gl.WrapT);
        Assert.Equal(16f, gl.MaxAnisotropy);
        Assert.True(gl.GenerateMipmaps);
        Assert.Equal((int)InternalFormat.Rgba8, gl.InternalFormat);
    }

    [Fact]
    public void SpriteUsage_WithoutSidecar_DefaultsToPointClampNoMips_SidecarWins()
    {
        var img = ImagePath("tiles.png");
        int before = TextureImportSettings.Revision;

        TextureImportSettings.RegisterSpriteUsage(img);
        Assert.NotEqual(before, TextureImportSettings.Revision);
        var resolved = TextureImportSettings.Resolve(img);
        Assert.NotNull(resolved);
        Assert.Equal(TextureImportFilter.Point, resolved!.Filter);
        Assert.Equal(TextureImportWrap.Clamp, resolved.Wrap);
        Assert.False(resolved.Mipmaps);

        TextureImportSettings.Save(img, new TextureImportSettings { Filter = TextureImportFilter.Bilinear });
        Assert.Equal(TextureImportFilter.Bilinear, TextureImportSettings.Resolve(img)!.Filter);

        Assert.True(TextureImportSettings.DeleteSidecar(img));
        Assert.Equal(TextureImportFilter.Point, TextureImportSettings.Resolve(img)!.Filter);
    }

    [Fact]
    public void Save_InvalidatesCachedResolution_AndBumpsRevision()
    {
        var img = ImagePath();
        Assert.Null(TextureImportSettings.Resolve(img));
        int rev = TextureImportSettings.Revision;

        TextureImportSettings.Save(img, TextureImportSettings.ForType(TextureImportType.Sprite));

        Assert.True(TextureImportSettings.Revision > rev);
        Assert.Equal(TextureImportType.Sprite, TextureImportSettings.Resolve(img)!.Type);
    }

    [Fact]
    public void PixelArtPreset_SetsPointClampNoMips_KeepsType()
    {
        var s = TextureImportSettings.ForType(TextureImportType.UI);
        s.ApplyPixelArtPreset();
        Assert.Equal(TextureImportType.UI, s.Type);
        Assert.Equal(TextureImportFilter.Point, s.Filter);
        Assert.Equal(TextureImportWrap.Clamp, s.Wrap);
        Assert.False(s.Mipmaps);

        var gl = TextureImportSettings.ToGl(s);
        Assert.Equal((int)TextureMinFilter.Nearest, gl.MinFilter);
        Assert.Equal((int)TextureMagFilter.Nearest, gl.MagFilter);
        Assert.Equal((int)TextureWrapMode.ClampToEdge, gl.WrapS);
        Assert.Equal(1f, gl.MaxAnisotropy);
        Assert.False(gl.GenerateMipmaps);
    }

    [Fact]
    public void TypeDefaults_SpriteAndNormalMap()
    {
        var sprite = TextureImportSettings.ForType(TextureImportType.Sprite);
        Assert.Equal(TextureImportFilter.Point, sprite.Filter);
        Assert.Equal(TextureImportWrap.Clamp, sprite.Wrap);
        Assert.False(sprite.Mipmaps);

        var normal = TextureImportSettings.ForType(TextureImportType.NormalMap);
        normal.Srgb = true;
        Assert.Equal((int)InternalFormat.Rgba8, TextureImportSettings.ToGl(normal).InternalFormat);
        normal.Sanitize();
        Assert.False(normal.Srgb);
    }

    [Theory]
    [InlineData(TextureImportFilter.Point, true, (int)TextureMinFilter.NearestMipmapNearest, (int)TextureMagFilter.Nearest)]
    [InlineData(TextureImportFilter.Point, false, (int)TextureMinFilter.Nearest, (int)TextureMagFilter.Nearest)]
    [InlineData(TextureImportFilter.Bilinear, true, (int)TextureMinFilter.LinearMipmapNearest, (int)TextureMagFilter.Linear)]
    [InlineData(TextureImportFilter.Bilinear, false, (int)TextureMinFilter.Linear, (int)TextureMagFilter.Linear)]
    [InlineData(TextureImportFilter.Trilinear, true, (int)TextureMinFilter.LinearMipmapLinear, (int)TextureMagFilter.Linear)]
    [InlineData(TextureImportFilter.Trilinear, false, (int)TextureMinFilter.Linear, (int)TextureMagFilter.Linear)]
    public void ToGl_MapsFilterAndMips(TextureImportFilter filter, bool mips, int expectedMin, int expectedMag)
    {
        var s = new TextureImportSettings { Filter = filter, Mipmaps = mips };
        var gl = TextureImportSettings.ToGl(s);
        Assert.Equal(expectedMin, gl.MinFilter);
        Assert.Equal(expectedMag, gl.MagFilter);
        Assert.Equal(mips, gl.GenerateMipmaps);
    }

    [Fact]
    public void ToGl_SingleLevelSource_UsesNonMipFilter()
    {
        var gl = TextureImportSettings.ToGl(TextureImportSettings.Default, hasMipChain: false);
        Assert.Equal((int)TextureMinFilter.Linear, gl.MinFilter);
        Assert.False(gl.GenerateMipmaps);
    }

    [Theory]
    [InlineData(TextureImportWrap.Repeat, 0x2901)]
    [InlineData(TextureImportWrap.Clamp, 0x812F)]
    [InlineData(TextureImportWrap.Mirror, 0x8370)]
    public void ToGlWrap_MapsToGlEnums(TextureImportWrap wrap, int expected)
    {
        Assert.Equal(expected, TextureImportSettings.ToGlWrap(wrap));
        var gl = TextureImportSettings.ToGl(new TextureImportSettings { Wrap = wrap });
        Assert.Equal(expected, gl.WrapS);
        Assert.Equal(expected, gl.WrapT);
    }

    [Fact]
    public void ToGl_SrgbAndAnisotropy()
    {
        var s = new TextureImportSettings { Srgb = true, Anisotropy = 40 };
        var gl = TextureImportSettings.ToGl(s);
        Assert.Equal((int)InternalFormat.Srgb8Alpha8, gl.InternalFormat);
        Assert.Equal(16f, gl.MaxAnisotropy);

        s.Anisotropy = 4;
        Assert.Equal(4f, TextureImportSettings.ToGl(s).MaxAnisotropy);

        Assert.Equal(0x8C4F, TextureImportSettings.ToSrgbCompressedFormat(0x83F3)); // DXT5
        Assert.Equal(0x8E8D, TextureImportSettings.ToSrgbCompressedFormat(0x8E8C)); // BC7
        Assert.Equal(0x8DBB, TextureImportSettings.ToSrgbCompressedFormat(0x8DBB)); // BC4 has no sRGB form
    }

    [Fact]
    public void Load_CorruptOrOutOfRangeSidecar_IsSafe()
    {
        var img = ImagePath();
        File.WriteAllText(img + ".import.json", "{ not json");
        Assert.Null(TextureImportSettings.Load(img));

        File.WriteAllText(img + ".import.json", "{ \"filter\": \"Point\", \"anisotropy\": 99 }");
        var s = TextureImportSettings.Load(img);
        Assert.NotNull(s);
        Assert.Equal(TextureImportFilter.Point, s!.Filter);
        Assert.Equal(16, s.Anisotropy);
        Assert.Equal(TextureImportWrap.Repeat, s.Wrap);
    }
}
