using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Editor;
using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Xunit;
using TexUsage = Game_Engine.Core.MaterialTexture.TexUsage;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class MobileTextureCompressionTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "MobileTex_" + Guid.NewGuid().ToString("N")[..8]);

    public MobileTextureCompressionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        GpuCompressionCaps.ResetForTests();
        AssetPathRemap.AllowCookedTextureFallback = false;
        TextureImportSettings.ResetForTests();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    static byte[] Gradient(int w, int h, bool alpha = false)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 4;
            px[i] = (byte)(x * 255 / Math.Max(1, w - 1));
            px[i + 1] = (byte)(y * 255 / Math.Max(1, h - 1));
            px[i + 2] = (byte)((x + y) * 255 / Math.Max(1, w + h - 2));
            px[i + 3] = alpha ? (byte)(255 - x * 255 / Math.Max(1, w - 1)) : (byte)255;
        }
        return px;
    }

    static double Psnr(byte[] a, byte[] b, int channels, int stride = 4)
    {
        double se = 0;
        long n = 0;
        for (int i = 0; i < a.Length; i += stride)
        for (int c = 0; c < channels; c++)
        {
            double d = a[i + c] - b[i + c];
            se += d * d;
            n++;
        }
        double mse = se / Math.Max(1, n);
        return mse <= 1e-9 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }

    // ── GPU caps parsing ──

    [Fact]
    public void Caps_DesktopGl46_HasBcFamilyAndEtc2ViaEs3Compat()
    {
        var caps = GpuCompressionCaps.FromExtensions(new[]
        {
            "GL_EXT_texture_compression_s3tc", "GL_EXT_texture_sRGB", "GL_ARB_texture_compression_bptc", "GL_ARB_ES3_compatibility"
        }, "4.6.0 NVIDIA 551.23");

        Assert.True(caps.S3tc);
        Assert.True(caps.S3tcSrgb);
        Assert.True(caps.Rgtc);
        Assert.True(caps.Bptc);
        Assert.True(caps.Etc2);
        Assert.False(caps.AstcLdr);
    }

    [Fact]
    public void Caps_Gl33WithoutExtensions_HasRgtcOnly()
    {
        var caps = GpuCompressionCaps.FromExtensions(Array.Empty<string>(), "3.3.0 Mesa");
        Assert.False(caps.S3tc);
        Assert.True(caps.Rgtc);
        Assert.False(caps.Bptc);
        Assert.False(caps.Etc2);
        Assert.False(caps.AstcLdr);
    }

    [Fact]
    public void Caps_MobileEs32WithAstc_HasEtc2AndAstcButNoBc()
    {
        var caps = GpuCompressionCaps.FromExtensions(new[] { "GL_KHR_texture_compression_astc_ldr", "GL_EXT_color_buffer_float" },
            "OpenGL ES 3.2 V@0502.0 (GIT@...)");
        Assert.True(caps.Etc2);
        Assert.True(caps.AstcLdr);
        Assert.False(caps.S3tc);
        Assert.False(caps.Rgtc);
        Assert.False(caps.Bptc);
    }

    [Fact]
    public void Caps_AngleEs3WithDxtExtensions_HasS3tc()
    {
        var caps = GpuCompressionCaps.FromExtensions(new[]
        {
            "GL_EXT_texture_compression_dxt1", "GL_ANGLE_texture_compression_dxt5"
        }, "OpenGL ES 3.0.0 (ANGLE 2.1.0 git hash: abc)");
        Assert.True(caps.S3tc);
        Assert.True(caps.Etc2);
        Assert.False(caps.AstcLdr);
    }

    [Theory]
    [InlineData("4.6.0 NVIDIA 551.23", false, 4, 6)]
    [InlineData("OpenGL ES 3.2 V@0502.0", true, 3, 2)]
    [InlineData("OpenGL ES 3.0.0 (ANGLE 2.1.0)", true, 3, 0)]
    [InlineData("garbage", false, 0, 0)]
    public void ParseVersion_ReadsDesktopAndEs(string version, bool es, int major, int minor)
    {
        GpuCompressionCaps.ParseVersion(version, out bool isEs, out int maj, out int min);
        Assert.Equal(es, isEs);
        Assert.Equal(major, maj);
        Assert.Equal(minor, min);
    }

    // ── KTX2 container ──

    [Fact]
    public void Ktx2_RoundTripsLevelsFormatAndKeyValues()
    {
        var chain = TextureMipChain.Build(Gradient(32, 16), 32, 16, MipFilter.Box);
        var ktx = MobileTextureCooker.EncodeEtc2(chain, 32, 16, VkFormat.Etc2R8G8B8Srgb);
        ktx.KeyValues[MobileTextureCompression.CookKey] = "v1;test";
        var bytes = ktx.ToArray();

        Assert.True(Ktx2File.HasKtx2Signature(bytes));
        var back = Ktx2File.Parse(bytes);
        Assert.Equal(VkFormat.Etc2R8G8B8Srgb, back.VkFormat);
        Assert.Equal(32, back.Width);
        Assert.Equal(16, back.Height);
        Assert.Equal(TextureMipChain.LevelCount(32, 16), back.Levels.Count);
        for (int i = 0; i < ktx.Levels.Count; i++)
            Assert.Equal(ktx.Levels[i], back.Levels[i]);
        Assert.True(back.LevelsMatchFormat());
        Assert.Equal("v1;test", back.KeyValues[MobileTextureCompression.CookKey]);

        var path = Path.Combine(_dir, "a.etc2.ktx2");
        File.WriteAllBytes(path, bytes);
        var header = Ktx2File.TryReadHeader(path);
        Assert.NotNull(header);
        Assert.Equal(VkFormat.Etc2R8G8B8Srgb, header!.VkFormat);
        Assert.Equal("v1;test", header.KeyValues[MobileTextureCompression.CookKey]);
    }

    [Fact]
    public void Ktx2_RejectsGarbageAndTruncatedFiles()
    {
        Assert.ThrowsAny<Exception>(() => Ktx2File.Parse(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 }));
        var ktx = new Ktx2File { VkFormat = VkFormat.EacR11Unorm, Width = 8, Height = 8 };
        ktx.Levels.Add(new byte[VkFormat.LevelSize(VkFormat.EacR11Unorm, 8, 8)]);
        var bytes = ktx.ToArray();
        Assert.ThrowsAny<Exception>(() => Ktx2File.Parse(bytes.AsSpan(0, bytes.Length - 4)));
        var bad = Path.Combine(_dir, "bad.ktx2");
        File.WriteAllBytes(bad, new byte[] { 0, 1, 2 });
        Assert.Null(Ktx2File.TryReadHeader(bad));
    }

    [Fact]
    public void VkFormat_BlockSizesAndGlEnums_MatchSpecs()
    {
        Assert.Equal((6, 6), VkFormat.BlockSize(VkFormat.Astc6x6Unorm));
        Assert.Equal(VkFormat.Astc6x6Srgb, VkFormat.AstcFormat(6, 6, true));
        Assert.Equal(VkFormat.Undefined, VkFormat.AstcFormat(7, 7, false));
        Assert.Equal(16 * 16 * 16, VkFormat.LevelSize(VkFormat.Astc6x6Unorm, 96, 96));
        Assert.Equal(8, VkFormat.LevelSize(VkFormat.Etc2R8G8B8Unorm, 1, 1));

        Assert.Equal(0x9274, MobileTextureCompression.ToGlInternalFormat(VkFormat.Etc2R8G8B8Unorm, false));
        Assert.Equal(0x9275, MobileTextureCompression.ToGlInternalFormat(VkFormat.Etc2R8G8B8Unorm, true));
        Assert.Equal(0x9278, MobileTextureCompression.ToGlInternalFormat(VkFormat.Etc2R8G8B8A8Unorm, false));
        Assert.Equal(0x9279, MobileTextureCompression.ToGlInternalFormat(VkFormat.Etc2R8G8B8A8Srgb, true));
        Assert.Equal(0x9270, MobileTextureCompression.ToGlInternalFormat(VkFormat.EacR11Unorm, true));
        Assert.Equal(0x9272, MobileTextureCompression.ToGlInternalFormat(VkFormat.EacR11G11Unorm, false));
        Assert.Equal(0x93B0, MobileTextureCompression.ToGlInternalFormat(VkFormat.Astc4x4Unorm, false));
        Assert.Equal(0x93B4, MobileTextureCompression.ToGlInternalFormat(VkFormat.Astc6x6Unorm, false));
        Assert.Equal(0x93D4, MobileTextureCompression.ToGlInternalFormat(VkFormat.Astc6x6Srgb, true));
    }

    // ── ETC2 / EAC codec ──

    [Fact]
    public void Etc2Rgb_GradientRoundTrip_HasGoodPsnr()
    {
        var src = Gradient(64, 64);
        var enc = Etc2Codec.Encode(src, 64, 64, VkFormat.Etc2R8G8B8Unorm);
        Assert.Equal(VkFormat.LevelSize(VkFormat.Etc2R8G8B8Unorm, 64, 64), enc.Length);
        var dec = Etc2Codec.Decode(enc, 64, 64, VkFormat.Etc2R8G8B8Unorm);
        Assert.True(Psnr(src, dec, 3) > 34, $"PSNR {Psnr(src, dec, 3):0.0} dB");
        for (int i = 3; i < dec.Length; i += 4) Assert.Equal(255, dec[i]);
    }

    [Fact]
    public void Etc2Rgb_SolidColor_IsNearExact()
    {
        var src = new byte[8 * 8 * 4];
        for (int i = 0; i < src.Length; i += 4) { src[i] = 200; src[i + 1] = 90; src[i + 2] = 33; src[i + 3] = 255; }
        var dec = Etc2Codec.Decode(Etc2Codec.Encode(src, 8, 8, VkFormat.Etc2R8G8B8Unorm), 8, 8, VkFormat.Etc2R8G8B8Unorm);
        for (int i = 0; i < src.Length; i += 4)
        {
            Assert.InRange(Math.Abs(dec[i] - 200), 0, 4);
            Assert.InRange(Math.Abs(dec[i + 1] - 90), 0, 4);
            Assert.InRange(Math.Abs(dec[i + 2] - 33), 0, 4);
        }
    }

    [Fact]
    public void Etc2Planar_SmoothBlockDecodesAsPlane()
    {
        ulong bits = Etc2Codec.PackPlanar(32, 64, 16, 40, 80, 24, 20, 50, 40);
        Span<byte> block = stackalloc byte[64];
        Etc2Codec.DecodeRgbBlock(bits, block);
        // Planar origin (x=0,y=0) is the expanded O color: 6-bit R/B, 7-bit G.
        Assert.Equal((32 << 2) | (32 >> 4), block[0]);
        Assert.Equal((64 << 1) | (64 >> 6), block[1]);
        Assert.Equal((16 << 2) | (16 >> 4), block[2]);
    }

    [Fact]
    public void Etc2Rgba_KeepsAlphaGradient()
    {
        var src = Gradient(32, 32, alpha: true);
        var dec = Etc2Codec.Decode(Etc2Codec.Encode(src, 32, 32, VkFormat.Etc2R8G8B8A8Unorm), 32, 32, VkFormat.Etc2R8G8B8A8Unorm);
        double alphaPsnr = Psnr(src.Skip(3).ToArray(), dec.Skip(3).ToArray(), 1);
        Assert.True(alphaPsnr > 38, $"alpha PSNR {alphaPsnr:0.0} dB");
        Assert.True(Psnr(src, dec, 3) > 32);
    }

    [Fact]
    public void EacR11AndRg11_PreserveChannels_OnOddSizes()
    {
        var src = Gradient(10, 6);
        var r11 = Etc2Codec.Decode(Etc2Codec.Encode(src, 10, 6, VkFormat.EacR11Unorm), 10, 6, VkFormat.EacR11Unorm);
        Assert.Equal(10 * 6 * 4, r11.Length);
        for (int i = 0; i < src.Length; i += 4)
        {
            Assert.InRange(Math.Abs(r11[i] - src[i]), 0, 6);
            Assert.Equal(r11[i], r11[i + 1]); // grey: R replicated
        }

        var rg11 = Etc2Codec.Decode(Etc2Codec.Encode(src, 10, 6, VkFormat.EacR11G11Unorm), 10, 6, VkFormat.EacR11G11Unorm);
        for (int i = 0; i < src.Length; i += 4)
        {
            Assert.InRange(Math.Abs(rg11[i] - src[i]), 0, 6);
            Assert.InRange(Math.Abs(rg11[i + 1] - src[i + 1]), 0, 6);
        }
    }

    [Fact]
    public void DecodeToTexture2D_Rg11Normal_RebuildsZ()
    {
        const int n = 8;
        var flat = new byte[n * n * 4];
        for (int i = 0; i < flat.Length; i += 4) { flat[i] = 128; flat[i + 1] = 128; flat[i + 2] = 255; flat[i + 3] = 255; }
        var chain = TextureMipChain.Build(flat, n, n, MipFilter.NormalMap);
        var ktx = MobileTextureCooker.EncodeEtc2(chain, n, n, VkFormat.EacR11G11Unorm);
        var path = Path.Combine(_dir, "flat.etc2.ktx2");
        File.WriteAllBytes(path, ktx.ToArray());

        var tex = Texture2D.FromFileUncached(path);
        Assert.Equal(n, tex.Width);
        Assert.InRange((int)tex.Rgba[2], 250, 255);
    }

    // ── Format selection and runtime candidates ──

    [Theory]
    [InlineData(TextureChannelClass.Color, false, false, VkFormat.Etc2R8G8B8Unorm)]
    [InlineData(TextureChannelClass.Color, true, true, VkFormat.Etc2R8G8B8A8Srgb)]
    [InlineData(TextureChannelClass.Normal, true, true, VkFormat.EacR11G11Unorm)]
    [InlineData(TextureChannelClass.SingleChannel, false, true, VkFormat.EacR11Unorm)]
    public void ChooseEtc2Format_PerClass(TextureChannelClass cls, bool alpha, bool srgb, uint expected)
        => Assert.Equal(expected, MobileTextureCompression.ChooseEtc2Format(cls, alpha, srgb));

    [Fact]
    public void ChooseAstcFormat_NormalsUse4x4_SingleChannelStaysEac()
    {
        Assert.Equal(VkFormat.Astc4x4Unorm, MobileTextureCompression.ChooseAstcFormat(TextureChannelClass.Normal, 6, true));
        Assert.Equal(VkFormat.Undefined, MobileTextureCompression.ChooseAstcFormat(TextureChannelClass.SingleChannel, 6, false));
        Assert.Equal(VkFormat.Astc6x6Srgb, MobileTextureCompression.ChooseAstcFormat(TextureChannelClass.Color, 6, true));
        Assert.Equal(VkFormat.Astc8x8Unorm, MobileTextureCompression.ChooseAstcFormat(TextureChannelClass.Color, 8, false));
        Assert.Equal(VkFormat.Astc6x6Unorm, MobileTextureCompression.ChooseAstcFormat(TextureChannelClass.Color, 7, false));
    }

    [Fact]
    public void Classify_MixedUsesFallBackToColor()
    {
        Assert.Equal(TextureChannelClass.Normal, MobileTextureCompression.Classify(new[] { TexUsage.Normal }));
        Assert.Equal(TextureChannelClass.SingleChannel, MobileTextureCompression.Classify(new[] { TexUsage.Roughness, TexUsage.Metallic }));
        Assert.Equal(TextureChannelClass.Color, MobileTextureCompression.Classify(new[] { TexUsage.Roughness, TexUsage.Albedo }));
        Assert.Equal(TextureChannelClass.Normal, MobileTextureCooker.ClassFor("rock_n.png", null, null));
        Assert.Equal(TextureChannelClass.Normal, MobileTextureCooker.ClassFor("rock.png", null, TextureImportSettings.ForType(TextureImportType.NormalMap)));
        Assert.Equal(TextureChannelClass.Color, MobileTextureCooker.ClassFor("rock.png", null, null));
    }

    [Fact]
    public void AcceptsUsage_RejectsDataFormatsForColorSlots()
    {
        Assert.False(MobileTextureCompression.AcceptsUsage(VkFormat.EacR11Unorm, TexUsage.Albedo));
        Assert.True(MobileTextureCompression.AcceptsUsage(VkFormat.EacR11Unorm, TexUsage.Roughness));
        Assert.False(MobileTextureCompression.AcceptsUsage(VkFormat.EacR11G11Unorm, TexUsage.Albedo));
        Assert.True(MobileTextureCompression.AcceptsUsage(VkFormat.EacR11G11Unorm, TexUsage.Normal));
        Assert.True(MobileTextureCompression.AcceptsUsage(VkFormat.Astc6x6Srgb, TexUsage.Albedo));
        Assert.False(MobileTextureCompression.KeepsAlpha(VkFormat.Etc2R8G8B8Unorm));
        Assert.True(MobileTextureCompression.KeepsAlpha(VkFormat.Astc6x6Unorm));
    }

    [Fact]
    public void RuntimeCandidates_PreferAstcOnlyWhenSupported()
    {
        var image = Path.Combine(_dir, "Rock.png");
        File.WriteAllBytes(MobileTextureCompression.GetEtc2SidecarPath(image), new byte[] { 1 });
        File.WriteAllBytes(MobileTextureCompression.GetAstcSidecarPath(image), new byte[] { 1 });

        var mobile = new CompressionCaps(false, false, false, false, Etc2: true, AstcLdr: true, AstcHdr: false);
        var es30 = mobile with { AstcLdr = false };
        var desktopBcOnly = new CompressionCaps(true, true, true, true, false, false, false);

        var both = MobileTextureCompression.RuntimeCandidates(image, mobile);
        Assert.Equal(2, both.Count);
        Assert.EndsWith(".astc.ktx2", both[0]);
        Assert.EndsWith(".etc2.ktx2", both[1]);
        Assert.Single(MobileTextureCompression.RuntimeCandidates(image, es30));
        Assert.Empty(MobileTextureCompression.RuntimeCandidates(image, desktopBcOnly));
        // A cooked path resolves to the same sidecars as its image.
        Assert.Equal(2, MobileTextureCompression.RuntimeCandidates(MobileTextureCompression.GetEtc2SidecarPath(image), mobile).Count);
    }

    [Fact]
    public void BcRgtcSupport_FollowsCaps()
    {
        GpuCompressionCaps.SetForTests(new CompressionCaps(false, false, Rgtc: true, false, false, false, false));
        Assert.True(TextureBcCompression.IsFormatUploadSupported(BCnEncoder.Shared.CompressionFormat.Bc5));
        Assert.False(TextureBcCompression.IsFormatUploadSupported(BCnEncoder.Shared.CompressionFormat.Bc1));
        GpuCompressionCaps.SetForTests(new CompressionCaps(false, false, false, false, Etc2: true, AstcLdr: true, false));
        Assert.False(TextureBcCompression.IsFormatUploadSupported(BCnEncoder.Shared.CompressionFormat.Bc5));
    }

    [Fact]
    public void FindExisting_FallsBackToEtc2Sidecar_WhenSourceAndDdsAreMissing()
    {
        var png = Path.Combine(_dir, "Grass.png");
        var etc = MobileTextureCompression.GetEtc2SidecarPath(png);
        File.WriteAllBytes(etc, new byte[] { 1 });
        AssetPathRemap.AllowCookedTextureFallback = true;
        Assert.Equal(Path.GetFullPath(etc), AssetPathRemap.FindExisting(png));
        AssetPathRemap.AllowCookedTextureFallback = false;
        Assert.Null(AssetPathRemap.FindExisting(png));
    }

    // ── Import option ──

    [Fact]
    public void ForceCompression_OverridesSmallTextureRule_AndRoundTripsSidecar()
    {
        Assert.False(TextureImportSettings.PassesCompressionSizeRule(512, 512, null));
        Assert.True(TextureImportSettings.PassesCompressionSizeRule(513, 64, null));
        var force = new TextureImportSettings { ForceCompression = true };
        Assert.True(TextureImportSettings.PassesCompressionSizeRule(64, 64, force));
        Assert.NotEqual(TextureImportSettings.Default, force);

        var image = Path.Combine(_dir, "small.png");
        TextureImportSettings.Save(image, force);
        Assert.True(TextureImportSettings.Load(image)!.ForceCompression);

        File.WriteAllText(TextureImportSettings.GetSidecarPath(image), "{\"filter\":\"Bilinear\"}");
        Assert.False(TextureImportSettings.Load(image)!.ForceCompression);
    }

    // ── Cooker ──

    string WriteTga(string rel, int w, int h, bool alpha = false)
    {
        var path = Path.Combine(_dir, "Assets", rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, MobileTextureCooker.EncodeTga(Gradient(w, h, alpha), w, h));
        return path;
    }

    [Fact]
    public void DesktopCook_FollowsForceCompressionToggle_AndDropsStaleDds()
    {
        var small = WriteTga("Tex/Small.tga", 64, 64);
        var collected = new BuildAssetCollector.Result();
        collected.MaterialTextures.Add(Path.GetFullPath(small));
        var assets = Path.Combine(_dir, "Assets");
        var cache = Path.Combine(_dir, "Library", "Cooked", "Textures");
        var noEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Assert.Empty(BuildContentStager.CookTextures(collected, assets, cache, noEntries));

        TextureImportSettings.Save(small, new TextureImportSettings { ForceCompression = true });
        Assert.Equal("Tex/Small.dds", Assert.Single(BuildContentStager.CookTextures(collected, assets, cache, noEntries)).Entry);

        TextureImportSettings.Save(small, new TextureImportSettings());
        Assert.Empty(BuildContentStager.CookTextures(collected, assets, cache, noEntries));
        Assert.False(File.Exists(Path.Combine(cache, "Tex", "Small.dds")));
    }

    [Fact]
    public void Cooker_Etc2Only_CooksLargeAndForcedImages_CachesAndReports()
    {
        var albedo = WriteTga("Tex/Rock_albedo.tga", 520, 516);
        var normal = WriteTga("Tex/Rock_n.tga", 600, 600);
        var rough = WriteTga("Tex/Rock_rough.tga", 520, 520);
        var small = WriteTga("Tex/Small.tga", 64, 64);
        var forced = WriteTga("Tex/Forced.tga", 64, 64);
        var opacity = WriteTga("Tex/Glass.tga", 600, 600, alpha: true);
        TextureImportSettings.Save(forced, new TextureImportSettings { ForceCompression = true });

        var collected = new BuildAssetCollector.Result();
        void Add(string p, TexUsage u)
        {
            var full = Path.GetFullPath(p);
            collected.MaterialTextures.Add(full);
            if (!collected.MaterialTextureUsages.TryGetValue(full, out var set))
                collected.MaterialTextureUsages[full] = set = new HashSet<TexUsage>();
            set.Add(u);
        }
        Add(albedo, TexUsage.Albedo);
        Add(normal, TexUsage.Normal);
        Add(rough, TexUsage.Roughness);
        Add(small, TexUsage.Albedo);
        Add(forced, TexUsage.Albedo);
        Add(opacity, TexUsage.Opacity);

        var cache = Path.Combine(_dir, "Library", "Cooked", "Android");
        var options = new MobileCookOptions { Mode = AndroidTextureMode.Etc2, LinearProject = true };
        var report = new MobileCookReport();
        var outputs = MobileTextureCooker.CookTextures(collected, Path.Combine(_dir, "Assets"), cache, options, report);

        var entries = outputs.Select(o => o.Entry).OrderBy(e => e).ToList();
        Assert.Equal(new[] { "Tex/Forced.etc2.ktx2", "Tex/Rock_albedo.etc2.ktx2", "Tex/Rock_n.etc2.ktx2", "Tex/Rock_rough.etc2.ktx2" }, entries);
        Assert.Equal(4, report.Encoded);
        Assert.Equal(1, report.SkippedSmall);
        Assert.Equal(1, report.SkippedOpacity);
        Assert.Contains("ETC2", report.Encoder);
        Assert.Contains(report.ToReportLines(), l => l.Contains("Android texture compression"));

        Ktx2File Read(string entry) => Ktx2File.Load(outputs.First(o => o.Entry == entry).Source);
        var a = Read("Tex/Rock_albedo.etc2.ktx2");
        Assert.Equal(VkFormat.Etc2R8G8B8Srgb, a.VkFormat);
        Assert.Equal(TextureMipChain.LevelCount(520, 516), a.Levels.Count);
        Assert.True(a.LevelsMatchFormat());
        Assert.Equal(VkFormat.EacR11G11Unorm, Read("Tex/Rock_n.etc2.ktx2").VkFormat);
        Assert.Equal(VkFormat.EacR11Unorm, Read("Tex/Rock_rough.etc2.ktx2").VkFormat);

        var second = new MobileCookReport();
        MobileTextureCooker.CookTextures(collected, Path.Combine(_dir, "Assets"), cache, options, second);
        Assert.Equal(4, second.FromCache);
        Assert.Equal(0, second.Encoded);

        // Touching the source invalidates its cached sidecar only.
        File.SetLastWriteTimeUtc(albedo, DateTime.UtcNow.AddMinutes(1));
        var third = new MobileCookReport();
        MobileTextureCooker.CookTextures(collected, Path.Combine(_dir, "Assets"), cache, options, third);
        Assert.Equal(1, third.Encoded);
        Assert.Equal(3, third.FromCache);
    }

    [Fact]
    public void Cooker_AutoWithoutAstcenc_FallsBackToEtc2WithNote_AndUncompressedCooksNothing()
    {
        var albedo = WriteTga("Tex/Big.tga", 520, 520);
        var collected = new BuildAssetCollector.Result();
        collected.MaterialTextures.Add(Path.GetFullPath(albedo));
        var cache = Path.Combine(_dir, "cache");

        var report = new MobileCookReport();
        var outputs = MobileTextureCooker.CookTextures(collected, Path.Combine(_dir, "Assets"), cache,
            new MobileCookOptions { Mode = AndroidTextureMode.Auto, AstcencPath = Path.Combine(_dir, "missing-astcenc.exe"), ProjectRoot = _dir },
            report);
        if (report.AstcencPath == null)
        {
            Assert.Single(outputs);
            Assert.Contains("astcenc not found", report.AstcNote);
        }
        else
        {
            Assert.Contains(outputs, o => o.Entry.EndsWith(".astc.ktx2"));
        }
        Assert.Contains(outputs, o => o.Entry == "Tex/Big.etc2.ktx2");

        var none = new MobileCookReport();
        Assert.Empty(MobileTextureCooker.CookTextures(collected, Path.Combine(_dir, "Assets"), cache,
            new MobileCookOptions { Mode = AndroidTextureMode.Uncompressed }, none));
    }

    [Fact]
    public void ReadAstcFile_ValidatesHeader()
    {
        var path = Path.Combine(_dir, "x.astc");
        var data = new byte[16 + 16 * 4];
        data[0] = 0x13; data[1] = 0xAB; data[2] = 0xA1; data[3] = 0x5C;
        data[4] = 6; data[5] = 6; data[6] = 1;
        data[7] = 12; data[10] = 12; data[13] = 1;
        File.WriteAllBytes(path, data);
        Assert.NotNull(MobileTextureCooker.ReadAstcFile(path, 6, 6, 12, 12, out _));
        Assert.Null(MobileTextureCooker.ReadAstcFile(path, 4, 4, 12, 12, out var err));
        Assert.NotNull(err);
    }

    [Fact]
    public void DropSourcesReplacedByCooked_RenamesImportToEtc2Sidecar()
    {
        var rock = Path.Combine(_dir, "Rock.png");
        File.WriteAllText(rock, "x");
        var collected = new BuildAssetCollector.Result();
        collected.MaterialTextures.Add(Path.GetFullPath(rock));
        var entries = new List<(string, string)>
        {
            (rock, "Tex/Rock.png"),
            (rock + ".import.json", "Tex/Rock.png.import.json"),
        };
        var cooked = new List<(string, string)> { ("c1", "Tex/Rock.etc2.ktx2"), ("c2", "Tex/Rock.astc.ktx2") };
        var result = BuildContentStager.DropSourcesReplacedByCooked(entries, cooked, collected,
            MobileTextureCompression.GetEtc2SidecarPath, out int dropped);
        var names = result.Select(r => r.Entry).ToList();
        Assert.Equal(1, dropped);
        Assert.DoesNotContain("Tex/Rock.png", names);
        Assert.Contains("Tex/Rock.etc2.ktx2.import.json", names);
        Assert.Contains("Tex/Rock.astc.ktx2", names);
    }

    [Fact]
    public void MipChain_LevelCountsAndDimensions()
    {
        Assert.Equal(10, TextureMipChain.LevelCount(512, 300));
        Assert.Equal(1, TextureMipChain.LevelCount(1, 1));
        var chain = TextureMipChain.Build(Gradient(10, 6), 10, 6, MipFilter.SrgbLinearLight);
        Assert.Equal(4, chain.Count);
        Assert.Equal((5, 3), (chain[1].Width, chain[1].Height));
        Assert.Equal((1, 1), (chain[^1].Width, chain[^1].Height));
        Assert.Single(TextureMipChain.Build(Gradient(10, 6), 10, 6, MipFilter.Box, mipmaps: false));
    }
}
