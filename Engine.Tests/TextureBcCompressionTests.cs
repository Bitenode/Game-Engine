using System;
using System.IO;
using BCnEncoder.Shared;
using Game_Engine.Core;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Xunit;
using TexUsage = Game_Engine.Core.MaterialTexture.TexUsage;

namespace Engine.Tests;

/// <summary>CPU-side BCn encode/decode via BCnEncoder.Net; no GL context is created.</summary>
[Collection("EngineStaticState")]
public sealed class TextureBcCompressionTests : IDisposable
{
    private readonly string _tempDir;

    public TextureBcCompressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EngineBcTex_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "BcTexTest",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static byte[] Rgba(int w, int h, byte alpha)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 4;
            px[i] = (byte)(x * 255 / Math.Max(1, w - 1));
            px[i + 1] = (byte)(y * 255 / Math.Max(1, h - 1));
            px[i + 2] = 64;
            px[i + 3] = alpha;
        }
        return px;
    }

    private string WriteSourceImage(string name)
    {
        // Contents are irrelevant: only the path and timestamp are used for the sidecar.
        var path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        return path;
    }

    [Theory]
    [InlineData(TexUsage.Normal, false, false, CompressionFormat.Bc5)]
    [InlineData(TexUsage.Normal, true, true, CompressionFormat.Bc5)]
    [InlineData(TexUsage.Metallic, true, true, CompressionFormat.Bc4)]
    [InlineData(TexUsage.Roughness, false, false, CompressionFormat.Bc4)]
    [InlineData(TexUsage.Specular, false, true, CompressionFormat.Bc4)]
    [InlineData(TexUsage.AmbientOcclusion, true, false, CompressionFormat.Bc4)]
    [InlineData(TexUsage.Opacity, true, false, CompressionFormat.Bc1)]
    [InlineData(TexUsage.Albedo, false, false, CompressionFormat.Bc1)]
    [InlineData(TexUsage.Albedo, true, false, CompressionFormat.Bc3)]
    [InlineData(TexUsage.Albedo, true, true, CompressionFormat.Bc7)]
    [InlineData(TexUsage.Emissive, false, true, CompressionFormat.Bc7)]
    public void ChooseFormat_MapsUsageAlphaAndBptcToExpectedFormat(TexUsage usage, bool hasAlpha, bool bptc, CompressionFormat expected)
    {
        Assert.Equal(expected, TextureBcCompression.ChooseFormat(usage, hasAlpha, bptc));
    }

    [Fact]
    public void HasMeaningfulAlpha_DetectsAnyNonOpaquePixel()
    {
        var opaque = Rgba(4, 4, 255);
        Assert.False(TextureBcCompression.HasMeaningfulAlpha(opaque, 4, 4));

        opaque[(2 * 4 + 3) * 4 + 3] = 254;
        Assert.True(TextureBcCompression.HasMeaningfulAlpha(opaque, 4, 4));
    }

    [Theory]
    [InlineData(4, 4, CompressionFormat.Bc1, 8)]
    [InlineData(5, 5, CompressionFormat.Bc1, 32)]
    [InlineData(1, 1, CompressionFormat.Bc4, 8)]
    [InlineData(0, 0, CompressionFormat.Bc3, 16)]
    [InlineData(8, 4, CompressionFormat.Bc7, 32)]
    [InlineData(16, 16, CompressionFormat.Bc5, 256)]
    [InlineData(16, 16, CompressionFormat.Rgba, 0)]
    public void ExpectedCompressedMipSize_UsesFourByFourBlocks(int w, int h, CompressionFormat fmt, int expected)
    {
        Assert.Equal(expected, TextureBcCompression.ExpectedCompressedMipSize(w, h, fmt));
    }

    [Fact]
    public void DropsAlpha_OnlyForFormatsWithoutAlphaChannel()
    {
        Assert.True(TextureBcCompression.DropsAlpha(CompressionFormat.Bc1));
        Assert.True(TextureBcCompression.DropsAlpha(CompressionFormat.Bc4));
        Assert.True(TextureBcCompression.DropsAlpha(CompressionFormat.Bc5));
        Assert.False(TextureBcCompression.DropsAlpha(CompressionFormat.Bc1WithAlpha));
        Assert.False(TextureBcCompression.DropsAlpha(CompressionFormat.Bc3));
        Assert.False(TextureBcCompression.DropsAlpha(CompressionFormat.Bc7));
    }

    [Fact]
    public void GetSidecarDdsPath_And_ResolveAbsoluteImagePath_UseProjectRoot()
    {
        Assert.Equal(Path.Combine(_tempDir, "a.dds"), TextureBcCompression.GetSidecarDdsPath(Path.Combine(_tempDir, "a.png")));

        var resolved = TextureBcCompression.ResolveAbsoluteImagePath("Assets/Textures/brick.png");
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempDir, "Assets", "Textures", "brick.png")), resolved);
        Assert.Null(TextureBcCompression.ResolveAbsoluteImagePath("  "));

        var rooted = Path.Combine(_tempDir, "x.png");
        Assert.Equal(Path.GetFullPath(rooted), TextureBcCompression.ResolveAbsoluteImagePath(rooted));
    }

    [Fact]
    public void ResolveAbsoluteImagePath_RelativeWithoutProject_ReturnsNull()
    {
        ProjectService.Close();
        Assert.Null(TextureBcCompression.ResolveAbsoluteImagePath("Assets/a.png"));
    }

    [Fact]
    public void TryEnsureSidecarDds_OpaqueBc1_EncodesAndLoadsBack()
    {
        var img = WriteSourceImage("opaque.png");
        var rgba = Rgba(16, 16, 255);

        Assert.True(TextureBcCompression.TryEnsureSidecarDds(img, rgba, 16, 16, CompressionFormat.Bc1, ignoreRuntimeCaps: true));
        var dds = TextureBcCompression.GetSidecarDdsPath(img);
        Assert.True(File.Exists(dds));

        Assert.True(TextureBcCompression.TryLoadDdsForGpu(dds, out var file, out var fmt));
        Assert.NotNull(file);
        Assert.True(fmt is CompressionFormat.Bc1 or CompressionFormat.Bc1WithAlpha, $"unexpected format {fmt}");
        Assert.Equal(16u, file!.header.dwWidth);
        Assert.Equal(16u, file.header.dwHeight);
        Assert.Equal(TextureBcCompression.ExpectedCompressedMipSize(16, 16, CompressionFormat.Bc1), file.Faces[0].MipMaps[0].Data.Length);
    }

    [Fact]
    public void TryEnsureSidecarDds_Bc7WithAlphaAndIgnoreCaps_KeepsBc7()
    {
        var img = WriteSourceImage("alpha.png");
        var rgba = Rgba(8, 8, 128);

        Assert.True(TextureBcCompression.TryEnsureSidecarDds(img, rgba, 8, 8, CompressionFormat.Bc7, ignoreRuntimeCaps: true));
        Assert.True(TextureBcCompression.TryLoadDdsForGpu(TextureBcCompression.GetSidecarDdsPath(img), out _, out var fmt));
        Assert.Equal(CompressionFormat.Bc7, fmt);
    }

    [Fact]
    public void TryEnsureSidecarDds_Bc4_EncodesAndLoadsBack()
    {
        var img = WriteSourceImage("rough.png");
        Assert.True(TextureBcCompression.TryEnsureSidecarDds(img, Rgba(16, 16, 255), 16, 16, CompressionFormat.Bc4, ignoreRuntimeCaps: true));
        Assert.True(TextureBcCompression.TryLoadDdsForGpu(TextureBcCompression.GetSidecarDdsPath(img), out var file, out var fmt));
        Assert.Equal(CompressionFormat.Bc4, fmt);
        Assert.Equal(TextureBcCompression.ExpectedCompressedMipSize(16, 16, CompressionFormat.Bc4), file!.Faces[0].MipMaps[0].Data.Length);
    }

    [Fact]
    public void Dxt1GlEnums_MatchSpec()
    {
        Assert.Equal(0x83F0, (int)TextureBcCompression.ToGlInternalFormat(CompressionFormat.Bc1));
        Assert.Equal(0x83F1, (int)TextureBcCompression.ToGlInternalFormat(CompressionFormat.Bc1WithAlpha));
        Assert.Equal(0x8C4C, TextureImportSettings.ToSrgbCompressedFormat(0x83F0));
    }

    [Fact]
    public void TryEnsureSidecarDds_UpToDateSidecar_IsNotRewritten()
    {
        var img = WriteSourceImage("cached.png");
        var dds = TextureBcCompression.GetSidecarDdsPath(img);
        File.WriteAllText(dds, "stale-but-newer");
        File.SetLastWriteTimeUtc(img, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(dds, DateTime.UtcNow);

        Assert.True(TextureBcCompression.TryEnsureSidecarDds(img, Rgba(4, 4, 255), 4, 4, CompressionFormat.Bc1, ignoreRuntimeCaps: true));
        Assert.Equal("stale-but-newer", File.ReadAllText(dds));
    }

    [Fact]
    public void TryEnsureSidecarDds_WithoutS3tcSupport_ReturnsFalseAndWritesNothing()
    {
        if (GpuCompressionCaps.S3tc)
            return; // caps were initialized by a GL context elsewhere; the no-GPU branch can't be exercised

        var img = WriteSourceImage("nocaps.png");
        Assert.False(TextureBcCompression.TryEnsureSidecarDds(img, Rgba(4, 4, 255), 4, 4, CompressionFormat.Bc1));
        Assert.False(File.Exists(TextureBcCompression.GetSidecarDdsPath(img)));
        Assert.False(TextureBcCompression.IsFormatUploadSupported(CompressionFormat.Bc1));
    }

    [Fact]
    public void TryLoadDdsForGpu_MissingOrCorruptFile_ReturnsFalse()
    {
        Assert.False(TextureBcCompression.TryLoadDdsForGpu(Path.Combine(_tempDir, "missing.dds"), out var file, out _));
        Assert.Null(file);

        var corrupt = Path.Combine(_tempDir, "corrupt.dds");
        File.WriteAllBytes(corrupt, new byte[] { 1, 2, 3, 4, 5 });
        Assert.False(TextureBcCompression.TryLoadDdsForGpu(corrupt, out file, out _));
        Assert.Null(file);
    }
}
