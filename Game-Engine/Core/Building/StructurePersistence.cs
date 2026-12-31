#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SN = System.Numerics;

namespace Game_Engine.Core.Building;

/// <summary>Serialized record of one runtime-placed primitive block.</summary>
public sealed class PlacedBlockRecord
{
    public string PlacementId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string PrimitiveId { get; set; } = "";
    public string PlanetName { get; set; } = "";
    /// <summary>When true, <see cref="Position"/> is stored relative to the named planet's world center.</summary>
    public bool IsLocalToPlanet { get; set; }

    public float PosX { get; set; }
    public float PosY { get; set; }
    public float PosZ { get; set; }

    public float RotX { get; set; }
    public float RotY { get; set; }
    public float RotZ { get; set; }
    public float RotW { get; set; } = 1f;

    public float ScaleX { get; set; } = 1f;
    public float ScaleY { get; set; } = 1f;
    public float ScaleZ { get; set; } = 1f;

    public int YawQuarterTurns { get; set; }

    [JsonIgnore]
    public SN.Vector3 Position
    {
        get => new(PosX, PosY, PosZ);
        set { PosX = value.X; PosY = value.Y; PosZ = value.Z; }
    }

    [JsonIgnore]
    public SN.Quaternion Rotation
    {
        get
        {
            var q = new SN.Quaternion(RotX, RotY, RotZ, RotW);
            return q.LengthSquared() > 1e-12f ? SN.Quaternion.Normalize(q) : SN.Quaternion.Identity;
        }
        set
        {
            var q = value.LengthSquared() > 1e-12f ? SN.Quaternion.Normalize(value) : SN.Quaternion.Identity;
            RotX = q.X; RotY = q.Y; RotZ = q.Z; RotW = q.W;
        }
    }

    [JsonIgnore]
    public SN.Vector3 Scale
    {
        get => new(ScaleX, ScaleY, ScaleZ);
        set { ScaleX = value.X; ScaleY = value.Y; ScaleZ = value.Z; }
    }

    public PlacedBlockRecord Clone() => new()
    {
        PlacementId = PlacementId,
        PrimitiveId = PrimitiveId,
        PlanetName = PlanetName,
        IsLocalToPlanet = IsLocalToPlanet,
        PosX = PosX, PosY = PosY, PosZ = PosZ,
        RotX = RotX, RotY = RotY, RotZ = RotZ, RotW = RotW,
        ScaleX = ScaleX, ScaleY = ScaleY, ScaleZ = ScaleZ,
        YawQuarterTurns = YawQuarterTurns & 3
    };
}

/// <summary>Root JSON container for saved runtime base builds.</summary>
public sealed class RuntimeBuildSaveFile
{
    public int Version { get; set; } = 1;
    public string WorldKey { get; set; } = "default";
    public DateTime SavedUtc { get; set; } = DateTime.UtcNow;
    public List<PlacedBlockRecord> Blocks { get; set; } = new();
}

/// <summary>
/// Persists runtime-placed player structures under
/// <c>&lt;saves folder&gt;/RuntimeBuilds/&lt;worldKey&gt;.builds.json</c> (or any explicit path).
/// The saves folder is the same per-game location <see cref="SaveSystem.SaveManager"/> uses.
/// </summary>
public static class StructurePersistence
{
    public const string BuildsFolderName = "RuntimeBuilds";

    static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string GetDefaultFilePath(string? worldKey, string? projectRootOverride = null)
    {
        string saves = string.IsNullOrWhiteSpace(projectRootOverride)
            ? SaveSystem.SaveManager.SavesDirectory
            : Path.Combine(projectRootOverride, "Saves");
        string safeKey = SanitizeKey(string.IsNullOrWhiteSpace(worldKey) ? "default" : worldKey.Trim());
        return Path.Combine(saves, BuildsFolderName, $"{safeKey}.builds.json");
    }

    public static void Save(string filePath, IReadOnlyList<PlacedBlockRecord> records, string? worldKey = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path is required.", nameof(filePath));

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var payload = new RuntimeBuildSaveFile
        {
            Version = 1,
            WorldKey = string.IsNullOrWhiteSpace(worldKey)
                ? Path.GetFileNameWithoutExtension(filePath).Replace(".builds", "", StringComparison.OrdinalIgnoreCase)
                : worldKey.Trim(),
            SavedUtc = DateTime.UtcNow,
            Blocks = records != null ? records.Select(r => r.Clone()).ToList() : new List<PlacedBlockRecord>()
        };

        string json = JsonSerializer.Serialize(payload, s_json);
        Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(filePath, json, keepBackup: false);
    }

    public static List<PlacedBlockRecord> Load(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new List<PlacedBlockRecord>();

        try
        {
            string json = File.ReadAllText(filePath);
            if (string.IsNullOrWhiteSpace(json))
                return new List<PlacedBlockRecord>();

            string trimmed = json.TrimStart();
            if (trimmed.StartsWith('['))
            {
                return JsonSerializer.Deserialize<List<PlacedBlockRecord>>(json, s_json) ?? new List<PlacedBlockRecord>();
            }

            var wrapper = JsonSerializer.Deserialize<RuntimeBuildSaveFile>(json, s_json);
            return wrapper?.Blocks ?? new List<PlacedBlockRecord>();
        }
        catch (Exception ex)
        {
            Log.Warning($"[StructurePersistence] Failed to load '{filePath}': {ex.Message}");
            return new List<PlacedBlockRecord>();
        }
    }

    static string SanitizeKey(string key)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = key.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] == '/' || chars[i] == '\\')
                chars[i] = '_';
        return new string(chars);
    }
}
