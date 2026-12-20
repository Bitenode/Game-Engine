#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Game_Engine.Core;

namespace Game_Engine.Core.SaveSystem
{
    /// <summary>
    /// Manages runtime game state persistence with slot-based saving.
    /// Iterates all ISaveable components and serializes their state to JSON.
    /// </summary>
    public static class SaveManager
    {
        private static readonly JsonSerializerOptions _jsonOpts = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new ObjectJsonConverter() }
        };

        /// <summary>Save the current game state to a numbered slot.</summary>
        public static bool Save(int slotId, string? description = null)
        {
            try
            {
                var saveData = new SaveData
                {
                    SlotId = slotId,
                    Description = description ?? $"Save {slotId}",
                    Timestamp = DateTime.UtcNow.ToString("o"),
                    Version = 1,
                    SceneName = SceneManager.CurrentSceneName ?? ""
                };

                // Collect data from all ISaveable components
                foreach (var root in SceneService.Root)
                    CollectSaveables(root, saveData.Entries);

                var json = JsonSerializer.Serialize(saveData, _jsonOpts);
                var path = GetSlotPath(slotId);
                Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(path, json);
                Log.Info($"[SaveManager] Game saved to slot {slotId}");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "SaveManager.Save");
                return false;
            }
        }

        static int? _pendingSlotAfterScene;
        static Action<string>? _pendingSceneHandler;

        /// <summary>Load game state from a numbered slot. Loads the saved scene first when it differs from the current scene.</summary>
        public static bool Load(int slotId)
        {
            try
            {
                var path = GetSlotPath(slotId);
                if (!File.Exists(path) && !File.Exists(path + ".bak"))
                {
                    Log.Warning($"[SaveManager] Save slot {slotId} not found");
                    return false;
                }

                var json = Game_Engine.Core.IO.AtomicFile.ReadAllTextWithBackupFallback(path);
                var saveData = JsonSerializer.Deserialize<SaveData>(json, _jsonOpts);
                if (saveData == null) return false;

                string wanted = saveData.SceneName ?? "";
                string current = SceneManager.CurrentSceneName ?? "";
                if (!string.IsNullOrWhiteSpace(wanted)
                    && !string.Equals(wanted, current, StringComparison.OrdinalIgnoreCase))
                {
                    CancelPendingSceneApply();
                    _pendingSlotAfterScene = slotId;
                    _pendingSceneHandler = scene =>
                    {
                        if (!string.Equals(scene, wanted, StringComparison.OrdinalIgnoreCase))
                            return;
                        SceneManager.SceneLoaded -= _pendingSceneHandler;
                        _pendingSceneHandler = null;
                        _pendingSlotAfterScene = null;
                        ApplySaveData(saveData);
                    };
                    SceneManager.SceneLoaded += _pendingSceneHandler;
                    SceneManager.LoadScene(wanted);
                    Log.Info($"[SaveManager] Queued scene '{wanted}' then slot {slotId}");
                    return true;
                }

                ApplySaveData(saveData);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "SaveManager.Load");
                return false;
            }
        }

        /// <summary>Apply ISaveable data to the scene that is already loaded.</summary>
        public static bool LoadIntoCurrentScene(int slotId)
        {
            try
            {
                var path = GetSlotPath(slotId);
                if (!File.Exists(path) && !File.Exists(path + ".bak")) return false;
                var json = Game_Engine.Core.IO.AtomicFile.ReadAllTextWithBackupFallback(path);
                var saveData = JsonSerializer.Deserialize<SaveData>(json, _jsonOpts);
                if (saveData == null) return false;
                ApplySaveData(saveData);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "SaveManager.LoadIntoCurrentScene");
                return false;
            }
        }

        static void ApplySaveData(SaveData saveData)
        {
            var lookup = new Dictionary<string, Dictionary<string, object>>();
            var xforms = new Dictionary<string, SaveEntry>();
            foreach (var entry in saveData.Entries)
            {
                lookup[entry.SaveId] = entry.Data;
                xforms[entry.SaveId] = entry;
            }

            foreach (var root in SceneService.Root)
                ApplySaveables(root, lookup, xforms);

            Log.Info($"[SaveManager] Game loaded from slot {saveData.SlotId}");
        }

        internal static void CancelPendingLoads() => CancelPendingSceneApply();

        static void CancelPendingSceneApply()
        {
            if (_pendingSceneHandler != null)
                SceneManager.SceneLoaded -= _pendingSceneHandler;
            _pendingSceneHandler = null;
            _pendingSlotAfterScene = null;
        }

        /// <summary>Delete a save slot.</summary>
        public static bool DeleteSlot(int slotId)
        {
            var path = GetSlotPath(slotId);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }

        /// <summary>Check if a save slot exists.</summary>
        public static bool SlotExists(int slotId) => File.Exists(GetSlotPath(slotId));

        /// <summary>Get information about all save slots.</summary>
        public static List<SaveSlotInfo> ListSlots()
        {
            var result = new List<SaveSlotInfo>();
            var savesDir = GetSavesDirectory();
            if (!Directory.Exists(savesDir)) return result;

            foreach (var file in Directory.GetFiles(savesDir, "slot_*.json"))
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var saveData = JsonSerializer.Deserialize<SaveData>(json, _jsonOpts);
                    if (saveData != null)
                    {
                        result.Add(new SaveSlotInfo
                        {
                            SlotId = saveData.SlotId,
                            Description = saveData.Description,
                            Timestamp = saveData.Timestamp,
                            SceneName = saveData.SceneName
                        });
                    }
                }
                catch { }
            }

            result.Sort((a, b) => a.SlotId.CompareTo(b.SlotId));
            return result;
        }

        // ── Internal ──

        private static void CollectSaveables(GameObject go, List<SaveEntry> entries)
        {
            foreach (var behavior in go.Behaviors)
            {
                if (behavior is ISaveable saveable && behavior.Enabled)
                {
                    var data = new Dictionary<string, object>();
                    saveable.OnSave(data);
                    var t = go.Transform;
                    entries.Add(new SaveEntry
                    {
                        SaveId = saveable.SaveId,
                        ComponentType = behavior.GetType().Name,
                        ObjectName = go.Name,
                        PosX = (float)t.Position.X,
                        PosY = (float)t.Position.Y,
                        PosZ = (float)t.Position.Z,
                        RotX = (float)t.Rotation.X,
                        RotY = (float)t.Rotation.Y,
                        RotZ = (float)t.Rotation.Z,
                        ScaleX = (float)t.Scale.X,
                        ScaleY = (float)t.Scale.Y,
                        ScaleZ = (float)t.Scale.Z,
                        TransformSaved = true,
                        Data = data
                    });
                }
            }

            foreach (var child in go.Children)
                CollectSaveables(child, entries);
        }

        private static void ApplySaveables(GameObject go, Dictionary<string, Dictionary<string, object>> lookup,
            Dictionary<string, SaveEntry> xforms)
        {
            foreach (var behavior in go.Behaviors)
            {
                if (behavior is ISaveable saveable && lookup.TryGetValue(saveable.SaveId, out var data))
                {
                    saveable.OnLoad(data);
                    if (xforms.TryGetValue(saveable.SaveId, out var xf) && xf.TransformSaved)
                    {
                        go.Transform.Position = new Vector3(xf.PosX, xf.PosY, xf.PosZ);
                        go.Transform.Rotation = new Vector3(xf.RotX, xf.RotY, xf.RotZ);
                        go.Transform.Scale = new Vector3(xf.ScaleX, xf.ScaleY, xf.ScaleZ);
                    }
                }
            }

            foreach (var child in go.Children)
                ApplySaveables(child, lookup, xforms);
        }

        internal static string GetSavesDirectoryForTests() => GetSavesDirectory();

        private static string GetSavesDirectory()
        {
#if PLAYER
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GameEngine", "Saves");
#else
            var proj = ProjectService.Current;
            if (proj != null)
                return Path.Combine(proj.RootPath, "Saves");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GameEngine", "Saves");
#endif
        }

        private static string GetSlotPath(int slotId)
            => Path.Combine(GetSavesDirectory(), $"slot_{slotId}.json");

        // ── DTOs ──

        private class SaveData
        {
            public int SlotId { get; set; }
            public string Description { get; set; } = "";
            public string Timestamp { get; set; } = "";
            public int Version { get; set; } = 1;
            public string SceneName { get; set; } = "";
            public List<SaveEntry> Entries { get; set; } = new();
        }

        private class SaveEntry
        {
            public string SaveId { get; set; } = "";
            public string ComponentType { get; set; } = "";
            public string ObjectName { get; set; } = "";
            public float PosX { get; set; }
            public float PosY { get; set; }
            public float PosZ { get; set; }
            public float RotX { get; set; }
            public float RotY { get; set; }
            public float RotZ { get; set; }
            public float ScaleX { get; set; } = 1f;
            public float ScaleY { get; set; } = 1f;
            public float ScaleZ { get; set; } = 1f;
            public bool TransformSaved { get; set; }
            public Dictionary<string, object> Data { get; set; } = new();
        }

        /// <summary>Custom converter that handles object types in the save data dictionary.</summary>
        private class ObjectJsonConverter : JsonConverter<object>
        {
            public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                return reader.TokenType switch
                {
                    JsonTokenType.True => true,
                    JsonTokenType.False => false,
                    JsonTokenType.Number when reader.TryGetInt64(out long l) => l,
                    JsonTokenType.Number => reader.GetDouble(),
                    JsonTokenType.String => reader.GetString() ?? "",
                    _ => JsonDocument.ParseValue(ref reader).RootElement.Clone()
                };
            }

            public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
            {
                JsonSerializer.Serialize(writer, value, value.GetType(), options);
            }
        }
    }

    /// <summary>Information about a save slot for display in UI.</summary>
    public class SaveSlotInfo
    {
        public int SlotId { get; set; }
        public string Description { get; set; } = "";
        public string Timestamp { get; set; } = "";
        public string SceneName { get; set; } = "";
    }
}
