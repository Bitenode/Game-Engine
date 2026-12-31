#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Game_Engine.Core;
using Game_Engine.Core.IO;

namespace Game_Engine.Core.SaveSystem
{
    /// <summary>
    /// Manages runtime game state persistence with slot-based saving.
    /// Iterates all ISaveable components and serializes their state to JSON.
    /// Objects spawned with <see cref="SpawnTracked"/> / <see cref="TrackSpawned"/> are re-created on load,
    /// and scene objects removed with <see cref="DestroyTracked"/> / <see cref="MarkDestroyed"/> stay removed.
    /// </summary>
    public static class SaveManager
    {
        /// <summary>Save file format. v2 added spawned prefab instances and destroyed-object tombstones.</summary>
        public const int CurrentVersion = 2;

        /// <summary>Upgrade steps for older save files (register with <see cref="FormatMigrations.Register"/>).</summary>
        public static readonly FormatMigrations Migrations = CreateMigrations();

        private static readonly JsonSerializerOptions _jsonOpts = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new ObjectJsonConverter() }
        };

        static FormatMigrations CreateMigrations()
        {
            var m = new FormatMigrations("Save", CurrentVersion);
            m.Register(1, root =>
            {
                root["spawned"] ??= new JsonArray();
                root["destroyed"] ??= new JsonArray();
                return root;
            });
            return m;
        }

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
                    Version = CurrentVersion,
                    SceneName = SceneManager.CurrentSceneName ?? ""
                };

                var seen = new Dictionary<string, string>(StringComparer.Ordinal);
                var duplicates = new List<string>();
                foreach (var root in SceneService.Root.ToArray())
                    CollectSaveables(root, saveData.Entries, seen, duplicates);
                if (duplicates.Count > 0)
                    Log.Warning($"[SaveManager] Duplicate SaveId(s) — only the last one restores correctly on load: {string.Join("; ", duplicates.Distinct())}");

                CollectSpawned(saveData.Spawned);
                saveData.Destroyed = CurrentTombstones().OrderBy(s => s, StringComparer.Ordinal).ToList();

                var json = JsonSerializer.Serialize(saveData, _jsonOpts);
                var path = GetSlotPath(slotId);
                AtomicFile.WriteAllTextAtomic(path, json);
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
                var saveData = ReadSlot(slotId);
                if (saveData == null)
                {
                    Log.Warning($"[SaveManager] Save slot {slotId} not found");
                    return false;
                }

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
                var saveData = ReadSlot(slotId);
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

        static SaveData? ReadSlot(int slotId)
        {
            var path = GetSlotPath(slotId);
            if (!File.Exists(path) && !File.Exists(path + ".bak")) return null;
            var json = AtomicFile.ReadAllTextWithBackupFallback(path);
            return ParseSaveJson(json, path);
        }

        internal static SaveData? ParseSaveJson(string json, string? sourcePath = null)
        {
            if (JsonNode.Parse(json) is not JsonObject root) return null;
            int version = ReadVersion(root);
            if (version <= 0) version = 1;
            FormatVersionGuard.NoteLoaded(sourcePath ?? "save", version, CurrentVersion, "Save");
            if (Migrations.NeedsMigration(version))
                root = Migrations.Migrate(root, version);
            return root.Deserialize<SaveData>(_jsonOpts);
        }

        static int ReadVersion(JsonObject root)
        {
            foreach (var kv in root)
            {
                if (string.Equals(kv.Key, "version", StringComparison.OrdinalIgnoreCase)
                    && kv.Value is JsonValue v && v.TryGetValue<int>(out var n))
                    return n;
            }
            return 0;
        }

        static void ApplySaveData(SaveData saveData)
        {
            // Order matters: remove tombstoned objects, re-create spawned instances, then restore ISaveable state
            // (which also covers saveables inside the re-created instances).
            ApplyTombstones(saveData.Destroyed);
            RespawnTracked(saveData.Spawned);

            var lookup = new Dictionary<string, Dictionary<string, object>>();
            var xforms = new Dictionary<string, SaveEntry>();
            foreach (var entry in saveData.Entries)
            {
                lookup[entry.SaveId] = entry.Data;
                xforms[entry.SaveId] = entry;
            }

            foreach (var root in SceneService.Root.ToArray())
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

        /// <summary>Delete a save slot, including its <c>.bak</c> backup and leftover temp files.</summary>
        public static bool DeleteSlot(int slotId)
        {
            var path = GetSlotPath(slotId);
            bool existed = File.Exists(path) || File.Exists(path + ".bak");
            TryDelete(path);
            TryDelete(path + ".bak");
            var dir = Path.GetDirectoryName(path);
            if (dir != null && Directory.Exists(dir))
            {
                foreach (var tmp in Directory.GetFiles(dir, Path.GetFileName(path) + ".tmp*"))
                    TryDelete(tmp);
            }
            return existed;
        }

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { Log.Warning($"[SaveManager] Could not delete '{path}': {ex.Message}"); }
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
                    var saveData = ParseSaveJson(File.ReadAllText(file), file);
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

        // ── Spawned instances and tombstones ──

        sealed class TrackedSpawn
        {
            public required GameObject Instance;
            public required string PrefabPath;
        }

        static readonly List<TrackedSpawn> s_spawned = new();
        static readonly Dictionary<string, HashSet<string>> s_tombstones = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Instantiate a prefab and remember it so saves re-create it on load.</summary>
        public static GameObject? SpawnTracked(string prefabPath, System.Numerics.Vector3 position, System.Numerics.Quaternion rotation, GameObject? parent = null)
        {
            var go = Prefab.Instantiate(prefabPath, position, rotation, parent);
            if (go != null) TrackSpawned(go, prefabPath);
            return go;
        }

        /// <summary>Remember a runtime-spawned prefab instance so saves re-create it on load.</summary>
        public static void TrackSpawned(GameObject instance, string? prefabPath = null)
        {
            if (instance == null) return;
            prefabPath ??= instance.PrefabPath;
            if (string.IsNullOrWhiteSpace(prefabPath))
            {
                Log.Warning($"[SaveManager] TrackSpawned('{instance.Name}'): no prefab path, the object will not be re-created on load.");
                return;
            }
            s_spawned.RemoveAll(s => ReferenceEquals(s.Instance, instance));
            s_spawned.Add(new TrackedSpawn { Instance = instance, PrefabPath = prefabPath });
        }

        /// <summary>Destroy an object and remember it so loading a save made afterwards removes it again.</summary>
        public static void DestroyTracked(GameObject go)
        {
            if (go == null) return;
            bool wasSpawned = s_spawned.RemoveAll(s => ReferenceEquals(s.Instance, go)) > 0;
            if (!wasSpawned)
            {
                foreach (var id in SaveIdsIn(go))
                    MarkDestroyed(id);
            }
            SceneService.Destroy(go);
        }

        /// <summary>Record that the scene object owning <paramref name="saveId"/> was destroyed in the current scene.</summary>
        public static void MarkDestroyed(string saveId)
        {
            if (string.IsNullOrWhiteSpace(saveId)) return;
            CurrentTombstones().Add(saveId);
        }

        /// <summary>Forget tracked spawns and tombstones (call when starting a new game).</summary>
        public static void ResetTracking()
        {
            s_spawned.Clear();
            s_tombstones.Clear();
        }

        static HashSet<string> CurrentTombstones()
        {
            var scene = SceneManager.CurrentSceneName ?? "";
            if (!s_tombstones.TryGetValue(scene, out var set))
                s_tombstones[scene] = set = new HashSet<string>(StringComparer.Ordinal);
            return set;
        }

        static IEnumerable<string> SaveIdsIn(GameObject go)
        {
            foreach (var b in go.Behaviors)
                if (b is ISaveable s && !string.IsNullOrWhiteSpace(s.SaveId))
                    yield return s.SaveId;
            foreach (var c in go.Children)
                foreach (var id in SaveIdsIn(c))
                    yield return id;
        }

        static bool IsInScene(GameObject go)
        {
            var root = go;
            while (root.Parent != null) root = root.Parent;
            return SceneService.Root.Contains(root);
        }

        static void CollectSpawned(List<SpawnedEntry> into)
        {
            s_spawned.RemoveAll(s => !IsInScene(s.Instance));
            foreach (var s in s_spawned)
            {
                var t = s.Instance.Transform;
                into.Add(new SpawnedEntry
                {
                    PrefabPath = s.PrefabPath,
                    Name = s.Instance.Name,
                    ParentName = s.Instance.Parent?.Name,
                    PosX = (float)(t.Position.X + Offset(s.Instance).X),
                    PosY = (float)(t.Position.Y + Offset(s.Instance).Y),
                    PosZ = (float)(t.Position.Z + Offset(s.Instance).Z),
                    RotX = (float)t.Rotation.X, RotY = (float)t.Rotation.Y, RotZ = (float)t.Rotation.Z,
                    ScaleX = (float)t.Scale.X, ScaleY = (float)t.Scale.Y, ScaleZ = (float)t.Scale.Z
                });
            }
        }

        static void ApplyTombstones(List<string>? destroyed)
        {
            var set = CurrentTombstones();
            set.Clear();
            if (destroyed == null || destroyed.Count == 0) return;
            foreach (var id in destroyed) set.Add(id);
            var victims = new List<GameObject>();
            foreach (var root in SceneService.Root.ToArray())
                FindOwnersOf(root, set, victims);
            foreach (var go in victims)
                SceneService.Destroy(go);
        }

        static void FindOwnersOf(GameObject go, HashSet<string> ids, List<GameObject> into)
        {
            foreach (var b in go.Behaviors)
            {
                if (b is ISaveable s && ids.Contains(s.SaveId))
                {
                    into.Add(go);
                    return;
                }
            }
            foreach (var c in go.Children.ToArray())
                FindOwnersOf(c, ids, into);
        }

        static void RespawnTracked(List<SpawnedEntry>? spawned)
        {
            foreach (var s in s_spawned.ToArray())
                if (IsInScene(s.Instance)) SceneService.Destroy(s.Instance);
            s_spawned.Clear();
            if (spawned == null) return;

            foreach (var e in spawned)
            {
                var parent = string.IsNullOrEmpty(e.ParentName) ? null : FindByName(e.ParentName);
                var go = Prefab.Instantiate(e.PrefabPath, System.Numerics.Vector3.Zero, System.Numerics.Quaternion.Identity, parent);
                if (go == null)
                {
                    Log.Warning($"[SaveManager] Could not re-create spawned '{e.Name}' from prefab '{e.PrefabPath}'.");
                    continue;
                }
                if (!string.IsNullOrEmpty(e.Name)) go.Name = e.Name;
                go.Transform.Position = FromSaved(go, e.PosX, e.PosY, e.PosZ);
                go.Transform.Rotation = new Vector3(e.RotX, e.RotY, e.RotZ);
                go.Transform.Scale = new Vector3(e.ScaleX, e.ScaleY, e.ScaleZ);
                s_spawned.Add(new TrackedSpawn { Instance = go, PrefabPath = e.PrefabPath });
            }
        }

        static GameObject? FindByName(string name)
        {
            GameObject? Walk(GameObject go)
            {
                if (go.Name == name) return go;
                foreach (var c in go.Children)
                    if (Walk(c) is { } hit) return hit;
                return null;
            }
            foreach (var r in SceneService.Root)
                if (Walk(r) is { } hit) return hit;
            return null;
        }

        // ── Internal ──

        private static void CollectSaveables(GameObject go, List<SaveEntry> entries, Dictionary<string, string> seen, List<string> duplicates)
        {
            foreach (var behavior in go.Behaviors)
            {
                if (behavior is ISaveable saveable && behavior.Enabled)
                {
                    var id = saveable.SaveId ?? "";
                    if (seen.TryGetValue(id, out var firstOwner))
                        duplicates.Add($"'{id}' ({firstOwner}, {go.Name})");
                    else
                        seen[id] = go.Name;

                    var data = new Dictionary<string, object>();
                    saveable.OnSave(data);
                    var t = go.Transform;
                    entries.Add(new SaveEntry
                    {
                        SaveId = id,
                        ComponentType = behavior.GetType().Name,
                        ObjectName = go.Name,
                        PosX = (float)(t.Position.X + Offset(go).X),
                        PosY = (float)(t.Position.Y + Offset(go).Y),
                        PosZ = (float)(t.Position.Z + Offset(go).Z),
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
                CollectSaveables(child, entries, seen, duplicates);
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
                        go.Transform.Position = FromSaved(go, xf.PosX, xf.PosY, xf.PosZ);
                        go.Transform.Rotation = new Vector3(xf.RotX, xf.RotY, xf.RotZ);
                        go.Transform.Scale = new Vector3(xf.ScaleX, xf.ScaleY, xf.ScaleZ);
                    }
                }
            }

            foreach (var child in go.Children)
                ApplySaveables(child, lookup, xforms);
        }

        // Saves store authored coordinates, independent of any floating-origin shift.
        static (double X, double Y, double Z) Offset(GameObject go)
            => go.Parent == null ? Planet.FloatingOrigin.WorldOffset : (0.0, 0.0, 0.0);

        static Vector3 FromSaved(GameObject go, float x, float y, float z)
        {
            var o = Offset(go);
            return new Vector3(x - o.X, y - o.Y, z - o.Z);
        }

        /// <summary>Per-game save folder (per project in the editor).</summary>
        internal static string SavesDirectory => GetSavesDirectory();

        internal static string GetSavesDirectoryForTests() => GetSavesDirectory();

        /// <summary>Overrides the saves folder (tests).</summary>
        internal static string? SavesDirectoryOverride { get; set; }

        /// <summary>Saves folder before per-game folders existed; shared by every game built with the engine.</summary>
        internal static string LegacyPlayerSavesDirectory
            => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameEngine", "Saves");

        static string? s_migratedFor;

        private static string GetSavesDirectory()
        {
            if (!string.IsNullOrEmpty(SavesDirectoryOverride)) return SavesDirectoryOverride;
#if PLAYER
            var dir = GameIdentity.SavesDirectory;
            if (!string.Equals(s_migratedFor, dir, StringComparison.OrdinalIgnoreCase))
            {
                s_migratedFor = dir;
                MigrateLegacySaves(LegacyPlayerSavesDirectory, dir);
            }
            return dir;
#else
            var proj = ProjectService.Current;
            if (proj != null)
                return Path.Combine(proj.RootPath, "Saves");
            return LegacyPlayerSavesDirectory;
#endif
        }

        /// <summary>
        /// One-time copy of slot files from the shared legacy folder into the per-game folder. Copies (not moves)
        /// because the legacy folder may hold another game's saves; a marker file prevents repeating it.
        /// </summary>
        internal static int MigrateLegacySaves(string legacyDir, string newDir)
        {
            try
            {
                var marker = Path.Combine(newDir, ".legacy-migrated");
                if (File.Exists(marker) || !Directory.Exists(legacyDir)) return 0;
                if (string.Equals(Path.GetFullPath(legacyDir).TrimEnd('\\', '/'), Path.GetFullPath(newDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    return 0;
                Directory.CreateDirectory(newDir);
                int copied = 0;
                foreach (var file in Directory.GetFiles(legacyDir, "slot_*.json*"))
                {
                    if (file.Contains(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    var dest = Path.Combine(newDir, Path.GetFileName(file));
                    if (File.Exists(dest)) continue;
                    File.Copy(file, dest);
                    copied++;
                }
                File.WriteAllText(marker, $"Copied {copied} file(s) from {legacyDir} on {DateTime.UtcNow:o}\n");
                if (copied > 0)
                    Log.Info($"[SaveManager] Copied {copied} save file(s) from the legacy folder {legacyDir} to {newDir}.");
                return copied;
            }
            catch (Exception ex)
            {
                Log.Warning($"[SaveManager] Legacy save migration failed: {ex.Message}");
                return 0;
            }
        }

        private static string GetSlotPath(int slotId)
            => Path.Combine(GetSavesDirectory(), $"slot_{slotId}.json");

        // ── DTOs ──

        internal class SaveData
        {
            public int SlotId { get; set; }
            public string Description { get; set; } = "";
            public string Timestamp { get; set; } = "";
            public int Version { get; set; } = CurrentVersion;
            public string SceneName { get; set; } = "";
            public List<SaveEntry> Entries { get; set; } = new();
            public List<SpawnedEntry> Spawned { get; set; } = new();
            public List<string> Destroyed { get; set; } = new();
        }

        internal class SaveEntry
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

        internal class SpawnedEntry
        {
            public string PrefabPath { get; set; } = "";
            public string Name { get; set; } = "";
            public string? ParentName { get; set; }
            public float PosX { get; set; }
            public float PosY { get; set; }
            public float PosZ { get; set; }
            public float RotX { get; set; }
            public float RotY { get; set; }
            public float RotZ { get; set; }
            public float ScaleX { get; set; } = 1f;
            public float ScaleY { get; set; } = 1f;
            public float ScaleZ { get; set; } = 1f;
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
