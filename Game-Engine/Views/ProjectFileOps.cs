#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Game_Engine.Core.Assets;
using Microsoft.VisualBasic.FileIO;

namespace Game_Engine.Views;

/// <summary>Project-panel file operations that keep sidecar files (.import.json, .meta) with their asset.</summary>
public static class ProjectFileOps
{
    /// <summary>Existing sidecar files of <paramref name="assetPath"/>.</summary>
    public static IEnumerable<string> ExistingSidecars(string assetPath, bool isFolder)
    {
        foreach (var suffix in AssetReferenceRewriter.SidecarSuffixes(isFolder))
        {
            var side = assetPath + suffix;
            if (File.Exists(side)) yield return side;
        }
    }

    /// <summary>"Name.ext" → "Name (1).ext" (folders: "Name (1)"), first path not on disk.</summary>
    public static string UniquePath(string path, bool isFolder)
    {
        if (isFolder)
        {
            if (!Directory.Exists(path) && !File.Exists(path)) return path;
            int i = 1;
            while (Directory.Exists($"{path} ({i})")) i++;
            return $"{path} ({i})";
        }
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        int n = 1;
        string candidate;
        do { candidate = Path.Combine(dir, $"{name} ({n++}){ext}"); }
        while (File.Exists(candidate));
        return candidate;
    }

    /// <summary>Copy a file or folder next to itself with a unique name, carrying sidecars. Returns the new path.</summary>
    public static string Duplicate(string path)
    {
        bool isFolder = Directory.Exists(path);
        var dst = UniquePath(path, isFolder);
        if (isFolder) CopyDirectory(path, dst);
        else File.Copy(path, dst, overwrite: false);

        foreach (var side in ExistingSidecars(path, isFolder))
        {
            var suffix = side.Substring(path.Length);
            var sideDst = dst + suffix;
            if (!File.Exists(sideDst)) File.Copy(side, sideDst, overwrite: false);
        }
        return dst;
    }

    public static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: false);
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }

    /// <summary>
    /// Delete an asset and its sidecars. With <paramref name="toRecycleBin"/> the files go to the Windows Recycle Bin
    /// (recoverable); otherwise they are removed permanently.
    /// </summary>
    public static void Delete(string path, bool toRecycleBin = true)
    {
        bool isFolder = Directory.Exists(path);
        var sidecars = new List<string>(ExistingSidecars(path, isFolder));
        var recycle = toRecycleBin ? RecycleOption.SendToRecycleBin : RecycleOption.DeletePermanently;

        if (isFolder) FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, recycle);
        else if (File.Exists(path)) FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, recycle);

        foreach (var side in sidecars)
            if (File.Exists(side)) FileSystem.DeleteFile(side, UIOption.OnlyErrorDialogs, recycle);
    }
}

/// <summary>Sorts files reported by the Assets watcher into textures to re-import and scripts that went stale.</summary>
public static class ProjectAssetChanges
{
    public sealed record Result(List<string> Textures, List<string> Scripts);

    const string ImportSidecar = ".import.json";

    public static Result Classify(IEnumerable<string> paths)
    {
        var textures = new List<string>();
        var scripts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var path = raw.EndsWith(ImportSidecar, StringComparison.OrdinalIgnoreCase)
                ? raw.Substring(0, raw.Length - ImportSidecar.Length)
                : raw;
            if (!seen.Add(path)) continue;
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                scripts.Add(path);
            else if (Inspector.ObjectReferenceEditor.IsImagePath(path))
                textures.Add(path);
        }
        return new Result(textures, scripts);
    }

    /// <summary>Drop cached pixels, import settings and materials so renderers reload <paramref name="imagePath"/>.</summary>
    public static void ReimportTexture(string imagePath)
    {
        Core.Rendering.TextureImportSettings.Invalidate(imagePath);
        Core.Texture2D.EvictFromFileCache(imagePath);
        Core.ProjectService.InvalidateCachedMaterial();
        Core.MaterialRebind.MarkDirty();
    }
}
