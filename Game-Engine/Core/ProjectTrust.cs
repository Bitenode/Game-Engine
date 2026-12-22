#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Game_Engine.Core;

/// <summary>
/// Opening a project compiles and runs its scripts inside the editor. A project that has not been trusted
/// on this machine can be opened in Restricted Mode instead: no project scripts are compiled or loaded,
/// and scene components whose scripts are unavailable stay as <see cref="MissingBehavior"/> placeholders.
/// Trust is remembered per user (path + hash of the project id), not inside the project.
/// </summary>
public static class ProjectTrust
{
    /// <summary>True while the open project runs without its scripts.</summary>
    public static bool IsRestricted { get; private set; }

    public static event Action? RestrictedChanged;

    public static void SetRestricted(bool restricted)
    {
        if (IsRestricted == restricted) return;
        IsRestricted = restricted;
        Log.Warning(restricted
            ? "[Trust] Project opened in Restricted Mode: project scripts are not compiled or run."
            : "[Trust] Restricted Mode off: project scripts are enabled.");
        RestrictedChanged?.Invoke();
    }

#if !PLAYER
    sealed class StoreModel
    {
        public int Version { get; set; } = 1;
        public List<Entry> Trusted { get; set; } = new();
    }

    sealed class Entry
    {
        public string Path { get; set; } = "";
        public string ProjectIdHash { get; set; } = "";
        public DateTime TrustedUtc { get; set; }
    }

    static readonly JsonSerializerOptions s_json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    static readonly object s_lock = new();

    internal static string StorePath { get; set; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameEngine", "trusted-projects.json");

    /// <summary>True when this user trusted the project at this location before.</summary>
    public static bool IsTrusted(Project proj)
    {
        if (proj == null) return false;
        var root = Normalize(proj.RootPath);
        var hash = HashId(proj.Id);
        lock (s_lock)
        {
            var store = LoadOrSeed();
            return store.Trusted.Any(e => string.Equals(e.Path, root, StringComparison.OrdinalIgnoreCase)
                                          && string.Equals(e.ProjectIdHash, hash, StringComparison.Ordinal));
        }
    }

    public static void Trust(Project proj)
    {
        if (proj == null) return;
        var root = Normalize(proj.RootPath);
        var hash = HashId(proj.Id);
        lock (s_lock)
        {
            var store = LoadOrSeed();
            store.Trusted.RemoveAll(e => string.Equals(e.Path, root, StringComparison.OrdinalIgnoreCase));
            store.Trusted.Add(new Entry { Path = root, ProjectIdHash = hash, TrustedUtc = DateTime.UtcNow });
            Save(store);
        }
    }

    public static void Revoke(Project proj)
    {
        if (proj == null) return;
        var root = Normalize(proj.RootPath);
        lock (s_lock)
        {
            var store = LoadOrSeed();
            if (store.Trusted.RemoveAll(e => string.Equals(e.Path, root, StringComparison.OrdinalIgnoreCase)) > 0)
                Save(store);
        }
    }

    /// <summary>
    /// First run of the trust store: projects already in the recent list were opened (and their scripts run)
    /// before trust prompts existed, so they are trusted rather than prompting for every one of them.
    /// </summary>
    static StoreModel LoadOrSeed()
    {
        try
        {
            if (File.Exists(StorePath))
                return JsonSerializer.Deserialize<StoreModel>(File.ReadAllText(StorePath), s_json) ?? new StoreModel();
        }
        catch (Exception ex)
        {
            Log.Warning("[Trust] Could not read trusted projects list: " + ex.Message);
            return new StoreModel();
        }

        var seeded = new StoreModel();
        try
        {
            foreach (var manifest in RecentProjectsStore.GetRecents().Concat(RecentProjectsStore.GetPinned()))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                    if (!doc.RootElement.TryGetProperty("id", out var idEl) || !idEl.TryGetGuid(out var id)) continue;
                    var root = Normalize(System.IO.Path.GetDirectoryName(manifest)!);
                    if (seeded.Trusted.Any(e => string.Equals(e.Path, root, StringComparison.OrdinalIgnoreCase))) continue;
                    seeded.Trusted.Add(new Entry { Path = root, ProjectIdHash = HashId(id), TrustedUtc = DateTime.UtcNow });
                }
                catch { }
            }
        }
        catch { }
        Save(seeded);
        return seeded;
    }

    static void Save(StoreModel store)
    {
        try { IO.AtomicFile.WriteAllTextAtomic(StorePath, JsonSerializer.Serialize(store, s_json), keepBackup: false); }
        catch (Exception ex) { Log.Warning("[Trust] Could not save trusted projects list: " + ex.Message); }
    }

    static string Normalize(string path)
    {
        try { return System.IO.Path.GetFullPath(path).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar); }
        catch { return path ?? ""; }
    }

    static string HashId(Guid id)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToString("N"))));
#endif
}
