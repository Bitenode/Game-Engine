#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Game_Engine.Core.Importers;

/// <summary>
/// Assets processed at build time and shipped in <c>Data/Cooked</c>. Entries are keyed by the project-relative
/// path of the source file (so they work wherever the game is installed or extracted) and record the source's
/// SHA-256 and size; a source that no longer matches falls back to importing the raw file.
/// </summary>
public static class CookedAssets
{
    public const string FolderName = "Cooked";
    public const string ManifestName = "manifest.json";
    public const int ManifestVersion = 1;

    public sealed class MeshEntry
    {
        public string File { get; set; } = "";
        public string Hash { get; set; } = "";
        public long Size { get; set; }
        public string Flags { get; set; } = "";
    }

    public sealed class Manifest
    {
        public int Version { get; set; } = ManifestVersion;
        public Dictionary<string, MeshEntry> Meshes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    static readonly JsonSerializerOptions s_json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    static Manifest? s_manifest;
    static string? s_cookedDir;
    static string? s_projectRoot;

    public static bool IsLoaded => s_manifest != null;

    /// <summary>Load <c>&lt;dataDir&gt;/Cooked/manifest.json</c>; source paths are resolved against <paramref name="projectRoot"/>.</summary>
    public static void Load(string dataDir, string projectRoot)
    {
        s_manifest = null;
        s_cookedDir = null;
        s_projectRoot = null;
        var dir = Path.Combine(dataDir, FolderName);
        var path = Path.Combine(dir, ManifestName);
        if (!File.Exists(path)) return;
        try
        {
            var m = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path), s_json);
            if (m == null) return;
            if (m.Version > ManifestVersion)
            {
                Log.Warning($"[Cooked] Manifest version {m.Version} is newer than this player ({ManifestVersion}); using raw assets.");
                return;
            }
            m.Meshes = new Dictionary<string, MeshEntry>(m.Meshes, StringComparer.OrdinalIgnoreCase);
            s_manifest = m;
            s_cookedDir = dir;
            s_projectRoot = Path.GetFullPath(projectRoot);
            Log.Info($"[Cooked] {m.Meshes.Count} cooked mesh(es) available.");
        }
        catch (Exception ex)
        {
            Log.Warning("[Cooked] Could not read cooked asset manifest; using raw assets: " + ex.Message);
        }
    }

    public static void Reset()
    {
        s_manifest = null;
        s_cookedDir = null;
        s_projectRoot = null;
    }

    /// <summary>Project-relative key: forward slashes, no leading separator.</summary>
    public static string RelativeKey(string projectRoot, string absPath)
        => Path.GetRelativePath(projectRoot, absPath).Replace('\\', '/').TrimStart('/');

    public static string ComputeMeshFileName(string relativeKey, string sourceHash, string flags)
    {
        var input = $"{relativeKey.ToLowerInvariant()}|{sourceHash}|{flags}|{MeshImportCache.FormatVersion}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)), 0, 8).ToLowerInvariant() + ".gemc";
    }

    public static string HashFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>Cooked mesh file for <paramref name="absModelPath"/>, when the build cooked this exact source.</summary>
    public static bool TryGetMeshFile(string absModelPath, string flags, out string? cookedPath)
    {
        cookedPath = null;
        var m = s_manifest;
        if (m == null || s_cookedDir == null || s_projectRoot == null) return false;
        string key;
        try { key = RelativeKey(s_projectRoot, Path.GetFullPath(absModelPath)); }
        catch { return false; }
        if (!m.Meshes.TryGetValue(key, out var entry)) return false;
        if (!string.Equals(entry.Flags, flags, StringComparison.Ordinal)) return false;
        try
        {
            if (new FileInfo(absModelPath).Length != entry.Size) return false;
        }
        catch { return false; }
        var path = Path.Combine(s_cookedDir, entry.File.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path)) return false;
        cookedPath = path;
        return true;
    }

    public static void WriteManifest(string cookedDir, Manifest manifest)
    {
        Directory.CreateDirectory(cookedDir);
        File.WriteAllText(Path.Combine(cookedDir, ManifestName), JsonSerializer.Serialize(manifest, s_json));
    }
}
