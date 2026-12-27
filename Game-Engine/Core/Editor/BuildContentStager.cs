#if !PLAYER
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Game_Engine.Core.Importers;
using Game_Engine.Core.Rendering;

namespace Game_Engine.Core.Editor;

/// <summary>
/// Build steps shared by every target: clearing stale output, staging scenes with absolute paths rewritten,
/// the list of files that go into Assets.dll (including files from outside the project), cooking meshes and
/// textures, and the hashes the player checks before it loads anything.
/// </summary>
public static class BuildContentStager
{
    /// <summary>
    /// Remove what a previous build left in <paramref name="dataDir"/> that this build regenerates: scenes,
    /// project settings, scripts, the asset pack, cooked data and the manifest. A scene dropped from the
    /// build list, or a script deleted from the project, must not keep shipping.
    /// </summary>
    public static int CleanStaleOutputs(string dataDir, bool keepAssetPack = false)
    {
        int removed = 0;
        if (!Directory.Exists(dataDir)) return 0;
        foreach (var dir in new[] { "Scenes", "ProjectSettings", CookedAssets.FolderName })
        {
            var full = Path.Combine(dataDir, dir);
            if (!Directory.Exists(full)) continue;
            foreach (var f in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories).ToList())
                if (TryDelete(f)) removed++;
            try { Directory.Delete(full, recursive: true); } catch { }
        }
        var files = new List<string> { "GameScripts.dll", "GameScripts.pdb", "build.json" };
        if (!keepAssetPack) files.Add("Assets.dll");
        foreach (var name in files)
            if (TryDelete(Path.Combine(dataDir, name))) removed++;
        if (removed > 0)
            Log.Info($"[Build] Removed {removed} file(s) left by the previous build in {dataDir}.");
        return removed;
    }

    /// <summary>
    /// Copy the build scenes into <c>Data/Scenes</c> (flat, by file name: the player loads scenes by name),
    /// replacing absolute asset paths with the paths the build ships. Returns how many paths were rewritten.
    /// </summary>
    public static int StageScenes(IReadOnlyList<string> scenePaths, string dataDir, IReadOnlyDictionary<string, string> remap)
    {
        var outDir = Path.Combine(dataDir, "Scenes");
        Directory.CreateDirectory(outDir);
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Regex? rx = null;
        if (remap.Count > 0)
        {
            // Longest first, so a path that is a prefix of another cannot win.
            var alternatives = remap.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape);
            rx = new Regex("\"(" + string.Join("|", alternatives) + ")\"", RegexOptions.CultureInvariant);
        }

        int total = 0;
        foreach (var src in scenePaths)
        {
            if (!File.Exists(src)) continue;
            var dest = Path.Combine(outDir, Path.GetFileName(src));
            kept.Add(Path.GetFullPath(dest));
            MakeWritable(dest);

            if (rx == null)
            {
                using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
                continue;
            }

            string text;
            using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(input, Encoding.UTF8))
                text = reader.ReadToEnd();
            int replaced = 0;
            text = rx.Replace(text, m =>
            {
                replaced++;
                return "\"" + remap[m.Groups[1].Value] + "\"";
            });
            File.WriteAllText(dest, text, new UTF8Encoding(false));
            total += replaced;
            if (replaced > 0)
                Log.Info($"[Build] {Path.GetFileName(src)}: {replaced} absolute path(s) rewritten to project-relative paths.");
        }

        foreach (var old in Directory.EnumerateFiles(outDir, "*.scene"))
        {
            if (kept.Contains(Path.GetFullPath(old))) continue;
            TryDelete(old);
        }
        return total;
    }

    /// <summary>Scene file names used by more than one build scene (the player could not tell them apart).</summary>
    public static List<string> DuplicateSceneNames(IEnumerable<string> scenePaths)
        => scenePaths.GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToList();

    /// <summary>
    /// Everything that goes into Assets.dll: project files (entry = path under Assets) and files from outside
    /// the project at the location the collector assigned (<c>_external/...</c>), which the rewritten scenes name.
    /// </summary>
    public static List<(string Source, string Entry)> PakEntries(BuildAssetCollector.Result collected, string assetsRoot)
    {
        var root = Path.GetFullPath(assetsRoot);
        var list = new List<(string, string)>(collected.Files.Count + collected.External.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in collected.Files)
        {
            var entry = Path.GetRelativePath(root, f).Replace('\\', '/');
            if (seen.Add(entry)) list.Add((f, entry));
        }
        foreach (var (source, rel) in collected.External)
        {
            var entry = rel.Replace('\\', '/');
            if (seen.Add(entry)) list.Add((source, entry));
        }
        return list;
    }

    /// <summary>
    /// Material-only images whose cooked <c>.dds</c> is in <paramref name="cooked"/> are left out: the player
    /// resolves a missing image to its <c>.dds</c>. Their import settings move to the <c>.dds</c> sidecar name.
    /// Images also used outside materials (terrain, UI, sky) keep their source.
    /// </summary>
    public static List<(string Source, string Entry)> DropSourcesReplacedByDds(
        IReadOnlyList<(string Source, string Entry)> entries,
        IReadOnlyList<(string Source, string Entry)> cooked,
        BuildAssetCollector.Result collected,
        out int dropped)
        => DropSourcesReplacedByCooked(entries, cooked, collected, e => Path.ChangeExtension(e, ".dds"), out dropped);

    /// <summary>
    /// <see cref="DropSourcesReplacedByDds"/> for any cooked format: <paramref name="cookedEntryFor"/> maps an image
    /// entry to the cooked entry the player falls back to (<c>.dds</c>, or <c>.etc2.ktx2</c> on Android).
    /// </summary>
    public static List<(string Source, string Entry)> DropSourcesReplacedByCooked(
        IReadOnlyList<(string Source, string Entry)> entries,
        IReadOnlyList<(string Source, string Entry)> cooked,
        BuildAssetCollector.Result collected,
        Func<string, string> cookedEntryFor,
        out int dropped)
    {
        var ddsEntries = new HashSet<string>(cooked.Select(c => c.Entry), StringComparer.OrdinalIgnoreCase);
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, entry) in entries)
        {
            if (!IsBakeableImage(entry)) continue;
            if (!ddsEntries.Contains(cookedEntryFor(entry).Replace('\\', '/'))) continue;
            var full = Path.GetFullPath(source);
            if (!collected.MaterialTextures.Contains(full) || collected.NonMaterialFiles.Contains(full)) continue;
            replaced.Add(entry);
        }

        var suffix = TextureImportSettings.SidecarSuffix;
        var result = new List<(string, string)>(entries.Count + cooked.Count);
        foreach (var (source, entry) in entries)
        {
            if (replaced.Contains(entry)) continue;
            if (entry.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var image = entry[..^suffix.Length];
                if (replaced.Contains(image))
                {
                    result.Add((source, cookedEntryFor(image).Replace('\\', '/') + suffix));
                    continue;
                }
            }
            result.Add((source, entry));
        }
        result.AddRange(cooked);
        dropped = replaced.Count;
        return result;
    }

    /// <summary>
    /// Copy <paramref name="entries"/> to <c>Data/Assets</c> as loose files (the player reads them in place, no
    /// unpacking). Unchanged files (same size and time) are skipped, and files a previous build left that are
    /// no longer listed are removed. Returns the number of bytes copied.
    /// </summary>
    public static long StageLooseAssets(IReadOnlyList<(string Source, string Entry)> entries, string dataDir,
        Action<int, int, long, long>? progress = null)
    {
        var assetsDir = Path.Combine(dataDir, "Assets");
        Directory.CreateDirectory(assetsDir);
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = entries.Where(e => File.Exists(e.Source)).ToList();
        long totalBytes = files.Sum(e => SafeLength(e.Source));
        long doneBytes = 0, copiedBytes = 0;
        for (int i = 0; i < files.Count; i++)
        {
            var (source, entry) = files[i];
            var dest = Path.GetFullPath(Path.Combine(assetsDir, entry.Replace('/', Path.DirectorySeparatorChar)));
            keep.Add(dest);
            long len = SafeLength(source);
            try
            {
                var srcTime = File.GetLastWriteTimeUtc(source);
                bool same = File.Exists(dest) && new FileInfo(dest).Length == len && File.GetLastWriteTimeUtc(dest) == srcTime;
                if (!same)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    MakeWritable(dest);
                    File.Copy(source, dest, overwrite: true);
                    File.SetLastWriteTimeUtc(dest, srcTime);
                    copiedBytes += len;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[Build] Could not copy '{entry}': {ex.Message}");
            }
            doneBytes += len;
            progress?.Invoke(i + 1, files.Count, doneBytes, totalBytes);
        }

        int removed = 0;
        foreach (var f in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories).ToList())
            if (!keep.Contains(Path.GetFullPath(f)) && TryDelete(f)) removed++;
        foreach (var d in Directory.EnumerateDirectories(assetsDir, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length).ToList())
        {
            try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
        }
        if (removed > 0)
            Log.Info($"[Build] Removed {removed} asset file(s) no longer used by the build.");
        return copiedBytes;
    }

    static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    // ---------------------------------------------------------------- cooking

    public sealed record CookSummary(int Meshes, int MeshesFailed, int Textures);

    static bool IsModel(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".fbx" or ".obj" or ".gltf" or ".glb" or ".dae";

    internal static bool IsBakeableImage(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".tif" or ".tiff";

    /// <summary>
    /// Import each model once here and write it in the mesh cache format to <c>Data/Cooked/Meshes</c>, keyed by
    /// project-relative path and content hash. The player loads these instead of running Assimp.
    /// </summary>
    public static CookSummary CookMeshes(IEnumerable<string> files, string projectRoot, string dataDir, Action<string>? status = null)
    {
        var cookedDir = Path.Combine(dataDir, CookedAssets.FolderName);
        var meshDir = Path.Combine(cookedDir, "Meshes");
        var manifest = new CookedAssets.Manifest();
        var flags = ModelImporter.DefaultImportFlagsKey;
        var models = files.Where(IsModel).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int ok = 0, failed = 0;
        for (int i = 0; i < models.Count; i++)
        {
            var model = models[i];
            if (i == 0 || i % 5 == 0) status?.Invoke($"Cooking mesh {i + 1}/{models.Count} ({Path.GetFileName(model)})...");
            try
            {
                var parts = ModelImporter.LoadModelMeshParts(model);
                var bytes = MeshImportCache.Serialize(parts);
                if (bytes == null) { failed++; continue; }
                var key = CookedAssets.RelativeKey(projectRoot, model);
                var hash = CookedAssets.HashFile(model);
                var fileName = CookedAssets.ComputeMeshFileName(key, hash, flags);
                Directory.CreateDirectory(meshDir);
                File.WriteAllBytes(Path.Combine(meshDir, fileName), bytes);
                manifest.Meshes[key] = new CookedAssets.MeshEntry
                {
                    File = "Meshes/" + fileName,
                    Hash = hash,
                    Size = new FileInfo(model).Length,
                    Flags = flags
                };
                ok++;
            }
            catch (Exception ex)
            {
                failed++;
                Log.Warning($"[Build] Could not cook mesh {Path.GetFileName(model)} (the player will import it): {ex.Message}");
            }
        }
        if (manifest.Meshes.Count > 0)
            CookedAssets.WriteManifest(cookedDir, manifest);
        return new CookSummary(ok, failed, 0);
    }

    /// <summary>
    /// BC-compress material textures into a build cache (<paramref name="cacheRoot"/>) and return the <c>.dds</c>
    /// files with the Assets.dll entry they belong at (next to the image, where the renderer looks for them).
    /// Images whose sidecar is already packed are skipped.
    /// </summary>
    public static List<(string Source, string Entry)> CookTextures(BuildAssetCollector.Result collected, string assetsRoot, string cacheRoot,
        ISet<string> existingEntries, Action<string>? status = null)
    {
        var root = Path.GetFullPath(assetsRoot);
        var result = new List<(string, string)>();
        var textures = collected.MaterialTextures.Where(IsBakeableImage).Where(File.Exists)
            .Where(t => IsUnder(t, root)).OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        int done = 0;
        foreach (var image in textures)
        {
            done++;
            var rel = Path.GetRelativePath(root, image);
            var ddsEntry = Path.ChangeExtension(rel, ".dds").Replace('\\', '/');
            if (existingEntries.Contains(ddsEntry)) continue;
            if (done == 1 || done % 10 == 0) status?.Invoke($"Compressing texture {done}/{textures.Count} ({Path.GetFileName(image)})...");

            var staged = Path.Combine(cacheRoot, rel);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                if (!File.Exists(staged) || File.GetLastWriteTimeUtc(staged) != File.GetLastWriteTimeUtc(image) || new FileInfo(staged).Length != new FileInfo(image).Length)
                {
                    MakeWritable(staged);
                    File.Copy(image, staged, overwrite: true);
                    File.SetLastWriteTimeUtc(staged, File.GetLastWriteTimeUtc(image));
                }
                var dds = TextureBcCompression.GetSidecarDdsPath(staged);
                var import = TextureImportSettings.Load(image);
                bool fresh = IsCookedDdsCurrent(staged, dds, import);
                if (fresh || BakeTexture(staged, ignoreRuntimeCaps: true, import))
                {
                    if (File.Exists(dds)) result.Add((dds, ddsEntry));
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[Build] Texture compression skipped for {Path.GetFileName(image)}: {ex.Message}");
            }
        }
        return result;
    }

    /// <summary>
    /// True when <paramref name="ddsPath"/> is a usable cook of <paramref name="imagePath"/>: at least as new as the
    /// image and still wanted by the size rule. A cook of a small image whose Force Compression was turned off
    /// since is deleted, so the build ships the source again.
    /// </summary>
    internal static bool IsCookedDdsCurrent(string imagePath, string ddsPath, TextureImportSettings? import)
    {
        if (!File.Exists(ddsPath)) return false;
        if (TryReadDdsSize(ddsPath, out int w, out int h) && !TextureImportSettings.PassesCompressionSizeRule(w, h, import))
        {
            try { MakeWritable(ddsPath); File.Delete(ddsPath); }
            catch (Exception ex) { Log.Warning($"[Build] Could not remove stale compressed texture '{ddsPath}': {ex.Message}"); }
            return false;
        }
        return File.GetLastWriteTimeUtc(ddsPath) >= File.GetLastWriteTimeUtc(imagePath);
    }

    static bool TryReadDdsSize(string ddsPath, out int width, out int height)
    {
        width = height = 0;
        try
        {
            Span<byte> head = stackalloc byte[20];
            using var fs = File.OpenRead(ddsPath);
            if (fs.Read(head) != head.Length || head[0] != 'D' || head[1] != 'D' || head[2] != 'S' || head[3] != ' ')
                return false;
            height = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(head[12..]);
            width = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(head[16..]);
            return width > 0 && height > 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Write a BC-compressed sidecar <c>.dds</c> for <paramref name="imagePath"/>. Small images (the renderer only
    /// compresses above 512 px unless the import settings force it) and failures return false. Normal maps get BC5,
    /// other maps BC1/BC3. <paramref name="import"/> defaults to the image's own sidecar.
    /// </summary>
    public static bool BakeTexture(string imagePath, bool ignoreRuntimeCaps, TextureImportSettings? import = null)
    {
        try
        {
            var tex = Texture2D.FromFileUncached(imagePath);
            if (!TextureImportSettings.PassesCompressionSizeRule(tex.Width, tex.Height, import ?? TextureImportSettings.Load(imagePath)))
                return false;
            bool alpha = TextureBcCompression.HasMeaningfulAlpha(tex.Rgba, tex.Width, tex.Height);
            var usage = GuessUsage(imagePath);
            // bptc: false. BC7 needs feature level 11, which an Xbox One UWP title and older GPUs lack.
            var format = TextureBcCompression.ChooseFormat(usage, alpha, bptc: false);
            return TextureBcCompression.TryEnsureSidecarDds(imagePath, tex.Rgba, tex.Width, tex.Height, format, ignoreRuntimeCaps);
        }
        catch (Exception ex)
        {
            Log.Warning($"[Build] Texture compression skipped for {Path.GetFileName(imagePath)}: {ex.Message}");
            return false;
        }
    }

    static MaterialTexture.TexUsage GuessUsage(string path)
    {
        var n = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (n.Contains("normal") || n.EndsWith("_n") || n.EndsWith("_nrm") || n.EndsWith("_nor")) return MaterialTexture.TexUsage.Normal;
        return MaterialTexture.TexUsage.Albedo;
    }

    // ---------------------------------------------------------------- integrity

    /// <summary>SHA-256 of the packaged code and data files the player verifies (only files that exist).</summary>
    public static Dictionary<string, string> ComputeHashes(string dataDir)
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "GameScripts.dll", "Assets.dll" })
        {
            var path = Path.Combine(dataDir, name);
            if (File.Exists(path))
                hashes[name] = PlayerBootstrap.ComputeSha256(path);
        }
        return hashes;
    }

    // ---------------------------------------------------------------- helpers

    static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            MakeWritable(path);
            File.Delete(path);
            return true;
        }
        catch { return false; }
    }

    internal static void MakeWritable(string path)
    {
        if (!File.Exists(path)) return;
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }

    static bool IsUnder(string path, string root)
    {
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
#endif
