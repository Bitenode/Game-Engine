#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Game_Engine.Core.IO;

/// <summary>
/// Ordered upgrade steps for one file format. A step registered for version N turns an N document into N+1.
/// Versions without a registered step are treated as compatible with the next one.
/// </summary>
public sealed class FormatMigrations
{
    readonly SortedDictionary<int, Func<JsonObject, JsonObject>> _steps = new();
    readonly object _lock = new();

    public FormatMigrations(string formatName, int currentVersion, string versionProperty = "version")
    {
        FormatName = formatName;
        CurrentVersion = currentVersion;
        VersionProperty = versionProperty;
    }

    public string FormatName { get; }
    public int CurrentVersion { get; }
    public string VersionProperty { get; }

    /// <summary>Register the upgrade from <paramref name="fromVersion"/> to <paramref name="fromVersion"/> + 1.</summary>
    public void Register(int fromVersion, Func<JsonObject, JsonObject> upgrade)
    {
        ArgumentNullException.ThrowIfNull(upgrade);
        lock (_lock) _steps[fromVersion] = upgrade;
    }

    /// <summary>True when at least one step applies to a file of <paramref name="fileVersion"/>.</summary>
    public bool NeedsMigration(int fileVersion)
    {
        if (fileVersion >= CurrentVersion) return false;
        lock (_lock)
        {
            foreach (var from in _steps.Keys)
                if (from >= fileVersion && from < CurrentVersion) return true;
        }
        return false;
    }

    /// <summary>Apply every step from <paramref name="fileVersion"/> up to the current version and stamp the version property.</summary>
    public JsonObject Migrate(JsonObject root, int fileVersion)
    {
        List<KeyValuePair<int, Func<JsonObject, JsonObject>>> steps;
        lock (_lock) steps = new(_steps);
        foreach (var (from, step) in steps)
        {
            if (from < fileVersion || from >= CurrentVersion) continue;
            root = step(root) ?? root;
            Log.Info($"[{FormatName}] Migrated data from format version {from} to {from + 1}.");
        }
        SetVersion(root, CurrentVersion);
        return root;
    }

    /// <summary>JSON text in, upgraded JSON text out. Returns the input unchanged when no step applies.</summary>
    public string MigrateJson(string json, int fileVersion)
    {
        if (!NeedsMigration(fileVersion)) return json;
        if (JsonNode.Parse(json) is not JsonObject obj) return json;
        return Migrate(obj, fileVersion).ToJsonString();
    }

    void SetVersion(JsonObject root, int version)
    {
        string key = VersionProperty;
        foreach (var kv in root)
        {
            if (string.Equals(kv.Key, VersionProperty, StringComparison.OrdinalIgnoreCase))
            {
                key = kv.Key;
                break;
            }
        }
        root[key] = version;
    }
}

/// <summary>
/// Protects files written by a newer engine. Loading one logs a warning; saving it again writes a copy next
/// to it instead of replacing the newer-format original with data this engine may have dropped.
/// </summary>
public static class FormatVersionGuard
{
    static readonly ConcurrentDictionary<string, int> s_newerFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Record the version of a file that was just loaded. Returns true when it is newer than supported.</summary>
    public static bool NoteLoaded(string? path, int fileVersion, int supportedVersion, string kind)
    {
        if (fileVersion <= supportedVersion) return false;
        var name = string.IsNullOrWhiteSpace(path) ? kind : Path.GetFileName(path);
        Log.Warning($"[{kind}] '{name}' was saved by a newer engine (format version {fileVersion}, this engine supports {supportedVersion}). "
                    + "Data this engine does not understand may be missing; saving will write a copy and keep the original.");
        if (!string.IsNullOrWhiteSpace(path))
        {
            try { s_newerFiles[Path.GetFullPath(path)] = fileVersion; } catch { }
        }
        return true;
    }

    /// <summary>
    /// The path a save should write to. Normally <paramref name="path"/>; when that file holds a newer format,
    /// a sibling such as <c>Main (format 2).scene</c>.
    /// </summary>
    public static string ResolveSavePath(string path, int supportedVersion, string kind, string versionProperty = "version")
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        string full;
        try { full = Path.GetFullPath(path); } catch { return path; }

        int fileVersion = s_newerFiles.TryGetValue(full, out var known) ? known : PeekVersion(full, versionProperty) ?? 0;
        if (fileVersion <= supportedVersion) return path;

        var dir = Path.GetDirectoryName(full) ?? "";
        var name = Path.GetFileName(full);
        var dot = name.IndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var ext = dot > 0 ? name[dot..] : "";
        var copy = Path.Combine(dir, $"{stem} (format {supportedVersion}){ext}");
        Log.Warning($"[{kind}] Not overwriting '{name}': it uses format {fileVersion}, newer than this engine's {supportedVersion}. "
                    + $"Saved to '{Path.GetFileName(copy)}' instead.");
        return copy;
    }

    /// <summary>Top-level integer <paramref name="versionProperty"/> of a JSON file (case-insensitive), or null.</summary>
    public static int? PeekVersion(string path, string versionProperty = "version")
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
                {
                    bool match = string.Equals(reader.GetString(), versionProperty, StringComparison.OrdinalIgnoreCase);
                    if (!reader.Read()) return null;
                    if (match)
                        return reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var v) ? v : null;
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        reader.Skip();
                }
            }
        }
        catch { }
        return null;
    }

    internal static void ResetForTests() => s_newerFiles.Clear();
}
