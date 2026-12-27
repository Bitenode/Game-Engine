#if !PLAYER
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Game_Engine.Core.Rendering;

namespace Game_Engine.Core.Editor;

/// <summary>How an Android build compresses material textures (Build Settings → Android Textures).</summary>
public enum AndroidTextureMode
{
    /// <summary>ETC2/EAC always; ASTC as well when astcenc is installed.</summary>
    Auto,
    /// <summary>ETC2/EAC only (OpenGL ES 3.0 baseline, built-in encoder).</summary>
    Etc2,
    /// <summary>ASTC plus the ETC2 fallback. Warns and ships ETC2 only when astcenc is missing.</summary>
    AstcAndEtc2,
    /// <summary>Ship source images (the pre-Milestone-2 behaviour).</summary>
    Uncompressed
}

public sealed class MobileCookOptions
{
    public AndroidTextureMode Mode { get; init; } = AndroidTextureMode.Auto;
    /// <summary>ASTC footprint for color maps (normals always use 4x4).</summary>
    public int AstcColorBlock { get; init; } = 6;
    /// <summary>astcenc speed/quality preset: fastest, fast, medium, thorough, exhaustive.</summary>
    public string AstcQuality { get; init; } = "medium";
    /// <summary>Explicit astcenc executable; null searches the usual places (<see cref="MobileTextureCooker.FindAstcenc"/>).</summary>
    public string? AstcencPath { get; init; }
    /// <summary>The project renders in Linear color space: color mips are filtered in linear light and tagged sRGB.</summary>
    public bool LinearProject { get; init; }
    public string? ProjectRoot { get; init; }
}

/// <summary>What the cooker did, for the build log and <c>BuildAssetsReport.txt</c>.</summary>
public sealed class MobileCookReport
{
    public string Encoder { get; set; } = "";
    public string? AstcencPath { get; set; }
    public string? AstcNote { get; set; }
    public int Images { get; set; }
    public int Encoded { get; set; }
    public int FromCache { get; set; }
    public int SkippedSmall { get; set; }
    public int SkippedOpacity { get; set; }
    public int Failed { get; set; }
    public int AstcFiles { get; set; }
    public int AstcFailed { get; set; }
    public long SourceBytes { get; set; }
    public long CookedBytes { get; set; }
    public List<string> Details { get; } = new();

    public IEnumerable<string> ToReportLines()
    {
        yield return "== Android texture compression ==";
        yield return "Encoder: " + Encoder;
        if (AstcencPath != null) yield return "astcenc: " + AstcencPath;
        if (AstcNote != null) yield return AstcNote;
        yield return $"Material images: {Images}; cooked {Encoded + FromCache} ({Encoded} encoded, {FromCache} from cache), "
                     + $"{SkippedSmall} kept uncompressed (<= {TextureImportSettings.SmallTextureEdge} px), "
                     + $"{SkippedOpacity} opacity maps kept, {Failed} failed.";
        if (AstcFiles > 0 || AstcFailed > 0)
            yield return $"ASTC sidecars: {AstcFiles} ({AstcFailed} failed, ETC2 used for those).";
        if (SourceBytes > 0)
            yield return $"Source size {SourceBytes / 1024.0 / 1024.0:0.0} MB -> cooked {CookedBytes / 1024.0 / 1024.0:0.0} MB.";
        foreach (var d in Details) yield return "  " + d;
    }
}

/// <summary>
/// Cooks material textures for Android into KTX2 sidecars: ETC2/EAC with the built-in encoder (always, so every
/// OpenGL ES 3.0 device and the CPU fallback have a format) and ASTC through an external astcenc when one is found.
/// Outputs are cached under <c>Library/Cooked/Android</c>, keyed by cook version, format and source size/time.
/// </summary>
public static class MobileTextureCooker
{
    /// <summary>Bump when encoder output changes so cached sidecars are rebuilt.</summary>
    public const int CookVersion = 1;
    public const string AstcencEnvVar = "GAMEENGINE_ASTCENC";

    static readonly string[] AstcencNames =
    {
        "astcenc-avx2.exe", "astcenc-sse4.1.exe", "astcenc-sse2.exe", "astcenc.exe",
        "astcenc-avx2", "astcenc-sse4.1", "astcenc-sse2", "astcenc", "astcenc-neon"
    };

    /// <summary>
    /// astcenc executable: <see cref="AstcencEnvVar"/> (file or folder), then <c>&lt;project&gt;/Tools[/astcenc]</c>,
    /// the editor's <c>Tools[/astcenc]</c> folder, then PATH. Null when none is installed.
    /// </summary>
    public static string? FindAstcenc(string? projectRoot, out string searched)
    {
        var dirs = new List<string>();
        var env = Environment.GetEnvironmentVariable(AstcencEnvVar);
        var log = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(env))
        {
            env = env.Trim().Trim('"');
            if (File.Exists(env)) { searched = "$" + AstcencEnvVar; return Path.GetFullPath(env); }
            dirs.Add(env);
        }
        if (!string.IsNullOrEmpty(projectRoot))
        {
            dirs.Add(Path.Combine(projectRoot, "Tools", "astcenc"));
            dirs.Add(Path.Combine(projectRoot, "Tools"));
        }
        dirs.Add(Path.Combine(AppContext.BaseDirectory, "Tools", "astcenc"));
        dirs.Add(Path.Combine(AppContext.BaseDirectory, "Tools"));
        log.Append(string.Join("; ", dirs.Select(d => d)));
        log.Append("; PATH");
        searched = log.ToString();

        foreach (var dir in dirs)
        {
            var hit = FindIn(dir);
            if (hit != null) return hit;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var hit = FindIn(dir.Trim().Trim('"'));
            if (hit != null) return hit;
        }
        return null;

        static string? FindIn(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return null;
                foreach (var name in AstcencNames)
                {
                    var p = Path.Combine(dir, name);
                    if (File.Exists(p)) return Path.GetFullPath(p);
                }
                // Release zips unpack to astcenc/bin/.
                var bin = Path.Combine(dir, "bin");
                if (Directory.Exists(bin))
                    foreach (var name in AstcencNames)
                    {
                        var p = Path.Combine(bin, name);
                        if (File.Exists(p)) return Path.GetFullPath(p);
                    }
            }
            catch { }
            return null;
        }
    }

    /// <summary>
    /// Cook every material image under <paramref name="assetsRoot"/> and return the KTX2 files with the Assets entry
    /// they belong at (next to the image: <c>Textures/rock.etc2.ktx2</c>, <c>Textures/rock.astc.ktx2</c>).
    /// </summary>
    public static List<(string Source, string Entry)> CookTextures(BuildAssetCollector.Result collected, string assetsRoot,
        string cacheRoot, MobileCookOptions options, MobileCookReport report, Action<string>? status = null)
    {
        var result = new List<(string, string)>();
        if (options.Mode == AndroidTextureMode.Uncompressed)
        {
            report.Encoder = "none (Android Textures = Uncompressed; source images ship as-is)";
            return result;
        }

        string? astcenc = null;
        if (options.Mode is AndroidTextureMode.Auto or AndroidTextureMode.AstcAndEtc2)
        {
            string where = "the explicit path";
            astcenc = options.AstcencPath is { } explicitPath && File.Exists(explicitPath)
                ? Path.GetFullPath(explicitPath)
                : FindAstcenc(options.ProjectRoot, out where);
            if (astcenc == null)
            {
                report.AstcNote = $"astcenc not found (searched {where}); ASTC skipped, ETC2/EAC only. "
                                  + $"Install it from https://github.com/ARM-software/astc-encoder/releases and put it in <project>/Tools/astcenc, "
                                  + $"on PATH, or set {AstcencEnvVar}.";
                if (options.Mode == AndroidTextureMode.AstcAndEtc2)
                    Log.Warning("[Build] " + report.AstcNote);
                else
                    Log.Info("[Build] " + report.AstcNote);
            }
        }
        report.AstcencPath = astcenc;
        report.Encoder = astcenc != null
            ? $"ASTC {options.AstcColorBlock}x{options.AstcColorBlock} (normals 4x4) via astcenc + ETC2/EAC fallback (built-in C# encoder)"
            : "ETC2/EAC (built-in C# encoder)";

        var root = Path.GetFullPath(assetsRoot);
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var images = collected.MaterialTextures.Where(BuildContentStager.IsBakeableImage).Where(File.Exists)
            .Where(t => Path.GetFullPath(t).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        report.Images = images.Count;

        for (int i = 0; i < images.Count; i++)
        {
            var image = images[i];
            var rel = Path.GetRelativePath(root, image);
            if (i == 0 || i % 5 == 0) status?.Invoke($"Compressing texture {i + 1}/{images.Count} for Android ({Path.GetFileName(image)})...");
            collected.MaterialTextureUsages.TryGetValue(Path.GetFullPath(image), out var usages);
            try
            {
                CookOne(image, rel, cacheRoot, usages, astcenc, options, report, result);
            }
            catch (Exception ex)
            {
                report.Failed++;
                report.Details.Add($"{rel}: failed ({ex.Message}); source image ships instead.");
                Log.Warning($"[Build] Android texture compression skipped for {Path.GetFileName(image)}: {ex.Message}");
            }
        }
        return result;
    }

    static void CookOne(string image, string rel, string cacheRoot, HashSet<MaterialTexture.TexUsage>? usages, string? astcenc,
        MobileCookOptions options, MobileCookReport report, List<(string, string)> result)
    {
        if (usages != null && usages.Contains(MaterialTexture.TexUsage.Opacity))
        {
            report.SkippedOpacity++;
            return;
        }
        var import = TextureImportSettings.Load(image);
        var srcInfo = new FileInfo(image);
        string relBase = MobileTextureCompression.BaseImagePath(rel).Replace('\\', '/');
        string etcOut = Path.Combine(cacheRoot, MobileTextureCompression.BaseImagePath(rel) + MobileTextureCompression.Etc2Suffix);
        string astcOut = Path.Combine(cacheRoot, MobileTextureCompression.BaseImagePath(rel) + MobileTextureCompression.AstcSuffix);

        // Header-only check first: a cached cook skips decoding the source entirely.
        var cls = ClassFor(image, usages, import);
        bool mips = import?.Mipmaps ?? true;
        bool srgbTag = cls == TextureChannelClass.Color && (options.LinearProject || import?.Srgb == true);
        var filter = cls == TextureChannelClass.Normal ? MipFilter.NormalMap
            : srgbTag ? MipFilter.SrgbLinearLight : MipFilter.Box;
        string srcStamp = $"{srcInfo.Length}:{srcInfo.LastWriteTimeUtc.Ticks}";
        string commonKey = $"v{CookVersion};{cls};{filter};mips={mips};force={import?.ForceCompression == true};src={srcStamp}";

        bool etcCached = IsCached(etcOut, commonKey + ";etc2", out uint etcFormat);
        uint astcWanted = astcenc != null
            ? MobileTextureCompression.ChooseAstcFormat(cls, options.AstcColorBlock, srgbTag)
            : VkFormat.Undefined;
        string astcKey = commonKey + $";astc={VkFormat.Name(astcWanted)};q={options.AstcQuality}";
        bool astcCached = astcWanted == VkFormat.Undefined || IsCached(astcOut, astcKey, out _);

        if (etcCached && astcCached)
        {
            report.FromCache++;
            AddOutputs(etcOut, astcWanted != VkFormat.Undefined ? astcOut : null, relBase, srcInfo.Length, report, result);
            report.Details.Add($"{rel}: {VkFormat.Name(etcFormat)}{(astcWanted != VkFormat.Undefined ? " + " + VkFormat.Name(astcWanted) : "")} (cached)");
            return;
        }

        var tex = Texture2D.FromFileUncached(image);
        if (!TextureImportSettings.PassesCompressionSizeRule(tex.Width, tex.Height, import))
        {
            report.SkippedSmall++;
            return;
        }
        bool hasAlpha = cls == TextureChannelClass.Color && TextureBcCompression.HasMeaningfulAlpha(tex.Rgba, tex.Width, tex.Height);
        var chain = TextureMipChain.Build(tex.Rgba, tex.Width, tex.Height, filter, mips);

        Directory.CreateDirectory(Path.GetDirectoryName(etcOut)!);
        if (!etcCached)
        {
            etcFormat = MobileTextureCompression.ChooseEtc2Format(cls, hasAlpha, srgbTag);
            var ktx = EncodeEtc2(chain, tex.Width, tex.Height, etcFormat);
            ktx.KeyValues[MobileTextureCompression.CookKey] = commonKey + ";etc2";
            WriteAtomic(etcOut, ktx.ToArray());
        }

        string astcLabel = "";
        if (astcWanted != VkFormat.Undefined && !astcCached)
        {
            var astc = EncodeAstc(astcenc!, chain, tex.Width, tex.Height, astcWanted, options.AstcQuality, out string? error);
            if (astc != null)
            {
                astc.KeyValues[MobileTextureCompression.CookKey] = astcKey;
                WriteAtomic(astcOut, astc.ToArray());
                astcLabel = " + " + VkFormat.Name(astcWanted);
            }
            else
            {
                report.AstcFailed++;
                astcWanted = VkFormat.Undefined;
                TryDelete(astcOut);
                astcLabel = $" (ASTC failed: {error})";
                Log.Warning($"[Build] astcenc failed for {Path.GetFileName(image)}: {error}. Shipping ETC2 only.");
            }
        }
        else if (astcWanted != VkFormat.Undefined)
        {
            astcLabel = " + " + VkFormat.Name(astcWanted) + " (cached)";
        }

        report.Encoded++;
        AddOutputs(etcOut, astcWanted != VkFormat.Undefined ? astcOut : null, relBase, srcInfo.Length, report, result);
        report.Details.Add($"{rel}: {tex.Width}x{tex.Height} {cls} -> {VkFormat.Name(etcFormat)}{astcLabel}");
    }

    static void AddOutputs(string etcOut, string? astcOut, string relBase, long sourceBytes, MobileCookReport report, List<(string, string)> result)
    {
        report.SourceBytes += sourceBytes;
        result.Add((etcOut, relBase + MobileTextureCompression.Etc2Suffix));
        report.CookedBytes += SafeLength(etcOut);
        if (astcOut != null && File.Exists(astcOut))
        {
            result.Add((astcOut, relBase + MobileTextureCompression.AstcSuffix));
            report.AstcFiles++;
            report.CookedBytes += SafeLength(astcOut);
        }
    }

    /// <summary>
    /// Channel class from the material slots that use the image; when the collector saw none, a normal-map import
    /// type or a normal-ish file name (<c>_n</c>, <c>_nrm</c>, <c>normal</c>) means normal, else color.
    /// </summary>
    internal static TextureChannelClass ClassFor(string image, IReadOnlyCollection<MaterialTexture.TexUsage>? usages, TextureImportSettings? import)
    {
        if (usages != null && usages.Count > 0) return MobileTextureCompression.Classify(usages);
        if (import?.Type == TextureImportType.NormalMap) return TextureChannelClass.Normal;
        var n = Path.GetFileNameWithoutExtension(image).ToLowerInvariant();
        if (n.Contains("normal") || n.EndsWith("_n") || n.EndsWith("_nrm") || n.EndsWith("_nor")) return TextureChannelClass.Normal;
        return TextureChannelClass.Color;
    }

    static bool IsCached(string path, string key, out uint vkFormat)
    {
        vkFormat = VkFormat.Undefined;
        if (!File.Exists(path)) return false;
        var header = Ktx2File.TryReadHeader(path);
        if (header == null) return false;
        vkFormat = header.VkFormat;
        return header.KeyValues.TryGetValue(MobileTextureCompression.CookKey, out var stored) && stored == key;
    }

    /// <summary>ETC2/EAC KTX2 for a prepared mip chain (level 0 = <paramref name="width"/>×<paramref name="height"/>).</summary>
    public static Ktx2File EncodeEtc2(IReadOnlyList<(int Width, int Height, byte[] Rgba)> chain, int width, int height, uint vkFormat)
    {
        var ktx = new Ktx2File { VkFormat = vkFormat, Width = width, Height = height };
        foreach (var (w, h, rgba) in chain)
            ktx.Levels.Add(Etc2Codec.Encode(rgba, w, h, vkFormat));
        return ktx;
    }

    /// <summary>
    /// ASTC KTX2 through astcenc, one process per mip (astcenc does not build mips). Null with <paramref name="error"/>
    /// set when a level fails or the output does not match the requested footprint.
    /// </summary>
    public static Ktx2File? EncodeAstc(string astcenc, IReadOnlyList<(int Width, int Height, byte[] Rgba)> chain, int width, int height,
        uint vkFormat, string quality, out string? error)
    {
        error = null;
        var (bw, bh) = VkFormat.BlockSize(vkFormat);
        bool srgb = VkFormat.IsSrgb(vkFormat);
        var temp = Path.Combine(Path.GetTempPath(), "ge_astc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var ktx = new Ktx2File { VkFormat = vkFormat, Width = width, Height = height };
            for (int level = 0; level < chain.Count; level++)
            {
                var (w, h, rgba) = chain[level];
                var tga = Path.Combine(temp, $"l{level}.tga");
                var outFile = Path.Combine(temp, $"l{level}.astc");
                File.WriteAllBytes(tga, EncodeTga(rgba, w, h));
                var args = $"{(srgb ? "-cs" : "-cl")} \"{tga}\" \"{outFile}\" {bw}x{bh} -{quality} -silent";
                if (!RunTool(astcenc, args, out var output))
                {
                    error = $"level {level}: {output}";
                    return null;
                }
                var data = ReadAstcFile(outFile, bw, bh, w, h, out var parseError);
                if (data == null)
                {
                    error = $"level {level}: {parseError}";
                    return null;
                }
                ktx.Levels.Add(data);
            }
            return ktx;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    static bool RunTool(string exe, string args, out string output)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi);
        if (p == null) { output = "could not start " + exe; return false; }
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(180_000))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            output = "timed out after 180 s";
            return false;
        }
        p.WaitForExit();
        output = (stderr.Result + " " + stdout.Result).Trim();
        if (output.Length > 300) output = output[..300];
        if (p.ExitCode != 0)
        {
            output = $"exit code {p.ExitCode}: {output}";
            return false;
        }
        return true;
    }

    /// <summary>Uncompressed 32-bit top-left-origin TGA, the simplest input every astcenc build reads.</summary>
    internal static byte[] EncodeTga(byte[] rgba, int width, int height)
    {
        var data = new byte[18 + width * height * 4];
        data[2] = 2; // uncompressed true-color
        data[12] = (byte)width; data[13] = (byte)(width >> 8);
        data[14] = (byte)height; data[15] = (byte)(height >> 8);
        data[16] = 32;
        data[17] = 0x28; // 8 alpha bits, top-left origin
        int o = 18;
        for (int i = 0; i < width * height * 4; i += 4)
        {
            data[o++] = rgba[i + 2];
            data[o++] = rgba[i + 1];
            data[o++] = rgba[i];
            data[o++] = rgba[i + 3];
        }
        return data;
    }

    /// <summary>Block data of an astcenc <c>.astc</c> file after checking its 16-byte header against what was asked for.</summary>
    internal static byte[]? ReadAstcFile(string path, int blockW, int blockH, int width, int height, out string? error)
    {
        error = null;
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 16 || bytes[0] != 0x13 || bytes[1] != 0xAB || bytes[2] != 0xA1 || bytes[3] != 0x5C)
        {
            error = "not an .astc file";
            return null;
        }
        int bx = bytes[4], by = bytes[5];
        int w = bytes[7] | (bytes[8] << 8) | (bytes[9] << 16);
        int h = bytes[10] | (bytes[11] << 8) | (bytes[12] << 16);
        if (bx != blockW || by != blockH || w != width || h != height)
        {
            error = $"astcenc wrote {bx}x{by} blocks for {w}x{h}, expected {blockW}x{blockH} for {width}x{height}";
            return null;
        }
        int expected = ((width + blockW - 1) / blockW) * ((height + blockH - 1) / blockH) * 16;
        if (bytes.Length - 16 != expected)
        {
            error = $"size {bytes.Length - 16} bytes, expected {expected}";
            return null;
        }
        return bytes.AsSpan(16).ToArray();
    }

    static void WriteAtomic(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        BuildContentStager.MakeWritable(path);
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, overwrite: true);
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    /// <summary>Format the Android Textures setting for logs and the asset report.</summary>
    public static string Describe(AndroidTextureMode mode) => mode switch
    {
        AndroidTextureMode.Etc2 => "ETC2",
        AndroidTextureMode.AstcAndEtc2 => "ASTC + ETC2",
        AndroidTextureMode.Uncompressed => "Uncompressed",
        _ => "Auto (ASTC when astcenc is installed, ETC2 always)"
    };
}
#endif
