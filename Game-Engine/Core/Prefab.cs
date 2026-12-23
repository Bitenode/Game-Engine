#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Game_Engine.Core.Component;

namespace Game_Engine.Core
{
    /// <summary>
    /// Prefab asset — a serialized GameObject hierarchy that can be instantiated
    /// multiple times. Saved as .prefab files (JSON format).
    /// </summary>
    public sealed class Prefab
    {
        public const int CurrentFormatVersion = 1;

        /// <summary>Upgrade steps for older prefab files.</summary>
        public static readonly Game_Engine.Core.IO.FormatMigrations Migrations = new("Prefab", CurrentFormatVersion);

        /// <summary>Format version of this prefab file (missing in legacy files -> treated as 1).</summary>
        [System.Text.Json.Serialization.JsonPropertyName("version")]
        public int Version { get; set; } = CurrentFormatVersion;

        /// <summary>Display name of the prefab.</summary>
        public string Name { get; set; } = "New Prefab";

        /// <summary>File path where this prefab is stored (relative to project).</summary>
        public string FilePath { get; set; } = "";

        /// <summary>Serialized JSON data of the root GameObject hierarchy.</summary>
        public string SerializedData { get; set; } = "";

        /// <summary>Unique ID to track prefab instances.</summary>
        public string PrefabId { get; set; } = Guid.NewGuid().ToString("N");

        // ── Static cache ──
        private static readonly Dictionary<string, Prefab> _cache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, DateTime> _cacheStamp = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Create a prefab from an existing GameObject hierarchy.
        /// </summary>
        public static Prefab CreateFrom(GameObject go, string savePath)
        {
            var prefab = new Prefab
            {
                Name = go.Name,
                FilePath = savePath,
                SerializedData = SerializeGameObject(go)
            };

            // Mark the source GO and all its children as part of this prefab
            StampPrefabRecursive(go, prefab.PrefabId, savePath);

            return prefab;
        }

        /// <summary>Save this prefab to disk.</summary>
        public void Save()
        {
            if (string.IsNullOrEmpty(FilePath)) return;

            string abs = FilePath;
            var proj = ProjectService.Current;
            if (proj != null && !Path.IsPathRooted(FilePath))
                abs = Path.GetFullPath(Path.Combine(proj.RootPath, FilePath));

            var target = Game_Engine.Core.IO.FormatVersionGuard.ResolveSavePath(abs, CurrentFormatVersion, "Prefab");
            Version = CurrentFormatVersion;
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(target, json);

            _cache[abs] = this;
            if (File.Exists(abs)) _cacheStamp[abs] = File.GetLastWriteTimeUtc(abs);
            Log.Info($"[Prefab] Saved: {Name} → {abs}");
        }

        /// <summary>Load a prefab from disk.</summary>
        public static Prefab? Load(string path)
        {
            string abs = path;
            var proj = ProjectService.Current;
            if (proj != null && !Path.IsPathRooted(path))
                abs = Path.GetFullPath(Path.Combine(proj.RootPath, path));

            if (_cache.TryGetValue(abs, out var cached))
            {
                // Edited on disk (another editor, VCS update): reload instead of spawning stale data.
                if (!_cacheStamp.TryGetValue(abs, out var stamp) || !File.Exists(abs) || File.GetLastWriteTimeUtc(abs) == stamp)
                    return cached;
                _cache.Remove(abs);
            }

            if (!File.Exists(abs) && !File.Exists(abs + ".bak")) return null;

            try
            {
                var json = Game_Engine.Core.IO.AtomicFile.ReadAllTextWithBackupFallback(abs);
                var prefab = JsonSerializer.Deserialize<Prefab>(json);
                if (prefab != null)
                {
                    if (!Game_Engine.Core.IO.FormatVersionGuard.NoteLoaded(abs, prefab.Version, CurrentFormatVersion, "Prefab")
                        && Migrations.NeedsMigration(prefab.Version))
                        prefab = JsonSerializer.Deserialize<Prefab>(Migrations.MigrateJson(json, prefab.Version)) ?? prefab;
                    prefab.FilePath = path;
                    _cache[abs] = prefab;
                    if (File.Exists(abs)) _cacheStamp[abs] = File.GetLastWriteTimeUtc(abs);
                }
                return prefab;
            }
            catch (Exception ex)
            {
                Log.Error($"[Prefab] Failed to load {abs}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Instantiate this prefab as a new GameObject hierarchy in the scene.
        /// </summary>
        public GameObject? Instantiate(GameObject? parent = null)
        {
            var go = Build();
            if (go == null) return null;
            if (parent != null)
                parent.AddChild(go);
            else
                SceneService.Add(go);
            return go;
        }

        /// <summary>Instantiate at a world position / rotation, optionally under <paramref name="parent"/>.</summary>
        public GameObject? Instantiate(System.Numerics.Vector3 position, System.Numerics.Quaternion rotation, GameObject? parent = null)
        {
            var go = Build();
            if (go == null) return null;
            GameObject.PlaceAndAttach(go, position, rotation, parent);
            return go;
        }

        /// <summary>Load (cached) and instantiate the prefab at <paramref name="path"/>.</summary>
        public static GameObject? Instantiate(string path, System.Numerics.Vector3 position, System.Numerics.Quaternion rotation, GameObject? parent = null)
            => Load(path)?.Instantiate(position, rotation, parent);

        // Parsed once per SerializedData string; Apply / UpdateFromInstance assign a new string, which re-parses.
        GameObjectDTO? _parsedDto;
        string? _parsedFrom;

        GameObject? Build()
        {
            var data = SerializedData;
            if (string.IsNullOrEmpty(data)) return null;
            try
            {
                if (_parsedDto == null || !ReferenceEquals(_parsedFrom, data))
                {
                    _parsedDto = SceneSerialization.ParseGameObjectJson(data);
                    _parsedFrom = data;
                }
                if (_parsedDto == null) return null;
                var go = SceneSerialization.InstantiateGameObjectDto(_parsedDto);
                go.Name = Name;
                StampPrefabRecursive(go, PrefabId, FilePath);
                ApplyOverrides(go);
                return go;
            }
            catch (Exception ex)
            {
                _parsedDto = null;
                Log.Error($"[Prefab] Instantiate failed for '{Name}': {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Apply prefab changes to all instance roots in the current scene (deep apply including children).
        /// <paramref name="source"/> (the instance the data was taken from) is re-stamped but not rebuilt.
        /// </summary>
        public void ApplyToInstances(GameObject? source = null)
        {
            var instances = FindInstances(PrefabId);
            if (source != null && !instances.Contains(source))
                instances.Add(source);
            foreach (var inst in instances)
            {
                if (ReferenceEquals(inst, source))
                {
                    ClearOverridesRecursive(inst, inst.PrefabId);
                    StampPrefabRecursive(inst, PrefabId, FilePath);
                    continue;
                }

                var memberOverrides = CollectMemberOverrides(inst);
                var fresh = DeserializeGameObject(SerializedData);
                if (fresh == null) continue;

                ReplaceContents(inst, fresh, keepRootState: true);
                StampPrefabRecursive(inst, PrefabId, FilePath);
                ClearOverridesRecursive(inst, PrefabId);
                RestoreMemberOverrides(inst, memberOverrides);
            }

            SceneService.NotifyChanged();
            Log.Info($"[Prefab] Applied changes to {instances.Count} instances of {Name}");
        }

        /// <summary>
        /// Revert a prefab instance to its prefab state (reload from file). Members resolve to their instance root.
        /// </summary>
        public static bool RevertInstance(GameObject go)
        {
            var root = GetInstanceRoot(go);
            if (root == null || string.IsNullOrEmpty(root.PrefabPath)) return false;

            var prefab = Load(root.PrefabPath);
            if (prefab == null) return false;

            var fresh = DeserializeGameObject(prefab.SerializedData);
            if (fresh == null) return false;

            ReplaceContents(root, fresh, keepRootState: true);
            StampPrefabRecursive(root, prefab.PrefabId, prefab.FilePath);
            ClearOverridesRecursive(root, prefab.PrefabId);

            SceneService.NotifyChanged();
            Log.Info($"[Prefab] Reverted instance: {root.Name}");
            return true;
        }

        /// <summary>
        /// Update this prefab's data from a live instance (save overrides back to prefab).
        /// Members resolve to their instance root so a child never overwrites the whole asset.
        /// </summary>
        public void UpdateFromInstance(GameObject instance)
        {
            var root = GetInstanceRoot(instance) ?? instance;
            ClearOverridesRecursive(root, root.PrefabId);
            SerializedData = SerializeGameObject(root);
            Name = root.Name;
            Save();
            Log.Info($"[Prefab] Updated prefab from instance: {Name}");
        }

        /// <summary>Unpack a prefab instance — break the prefab link of the instance root and its members.</summary>
        public static void Unpack(GameObject go)
        {
            var root = GetInstanceRoot(go) ?? go;
            UnpackRecursive(root, root.PrefabId);
            SceneService.NotifyChanged();
            Log.Info($"[Prefab] Unpacked: {root.Name}");
        }

        static void UnpackRecursive(GameObject go, string? prefabId)
        {
            if (!string.Equals(go.PrefabId, prefabId, StringComparison.Ordinal)) return;
            go.PrefabId = null;
            go.PrefabPath = null;
            go.PrefabOverrides.Clear();
            foreach (var child in go.Children)
                UnpackRecursive(child, prefabId);
        }

        /// <summary>Check if a GameObject is part of a prefab instance (root or member).</summary>
        public static bool IsPrefabInstance(GameObject go) => go != null && !string.IsNullOrEmpty(go.PrefabId);

        /// <summary>True when <paramref name="go"/> is the top object of a prefab instance (its parent is not a member of the same prefab).</summary>
        public static bool IsPrefabInstanceRoot(GameObject go)
            => IsPrefabInstance(go) && (go.Parent == null || !string.Equals(go.Parent.PrefabId, go.PrefabId, StringComparison.Ordinal));

        /// <summary>Resolve the instance root of a prefab member (itself when already the root); null when not a prefab instance.</summary>
        public static GameObject? GetInstanceRoot(GameObject go)
        {
            if (!IsPrefabInstance(go)) return null;
            var root = go;
            while (root.Parent != null && string.Equals(root.Parent.PrefabId, root.PrefabId, StringComparison.Ordinal))
                root = root.Parent;
            return root;
        }

        // ── Undoable editor operations ──

        /// <summary>Apply the instance containing <paramref name="member"/> to its prefab asset and every instance (undoable).</summary>
        public static bool ApplyInstanceUndoable(GameObject member)
        {
            var root = GetInstanceRoot(member);
            if (root == null || string.IsNullOrEmpty(root.PrefabPath)) return false;
            var prefab = Load(root.PrefabPath);
            if (prefab == null) return false;

            var affected = FindInstances(prefab.PrefabId);
            if (!affected.Contains(root)) affected.Add(root);
            var before = CaptureSnapshots(affected);
            string oldData = prefab.SerializedData, oldName = prefab.Name;

            prefab.UpdateFromInstance(root);
            prefab.ApplyToInstances(root);

            var after = CaptureSnapshots(affected);
            string newData = prefab.SerializedData, newName = prefab.Name;

            UndoService.RecordAction(
                $"Apply Prefab {prefab.Name}",
                undo: () => { RestorePrefabData(prefab, oldData, oldName); RestoreSnapshots(before); },
                redo: () => { RestorePrefabData(prefab, newData, newName); RestoreSnapshots(after); });
            return true;
        }

        /// <summary>Revert the instance containing <paramref name="member"/> (undoable).</summary>
        public static bool RevertInstanceUndoable(GameObject member)
        {
            var root = GetInstanceRoot(member);
            if (root == null) return false;
            var before = CaptureSnapshots(new[] { root });
            if (!RevertInstance(root)) return false;
            var after = CaptureSnapshots(new[] { root });
            UndoService.RecordAction(
                $"Revert Prefab {root.Name}",
                undo: () => RestoreSnapshots(before),
                redo: () => RestoreSnapshots(after));
            return true;
        }

        /// <summary>Unpack the instance containing <paramref name="member"/> (undoable).</summary>
        public static bool UnpackUndoable(GameObject member)
        {
            var root = GetInstanceRoot(member);
            if (root == null) return false;
            var links = new List<(GameObject Go, string? Id, string? Path, Dictionary<string, string> Overrides)>();
            CollectLinks(root, root.PrefabId, links);
            Unpack(root);
            UndoService.RecordAction(
                $"Unpack Prefab {root.Name}",
                undo: () =>
                {
                    foreach (var l in links)
                    {
                        l.Go.PrefabId = l.Id;
                        l.Go.PrefabPath = l.Path;
                        l.Go.PrefabOverrides.Clear();
                        foreach (var kv in l.Overrides) l.Go.PrefabOverrides[kv.Key] = kv.Value;
                    }
                    SceneService.NotifyChanged();
                },
                redo: () => Unpack(root));
            return true;

            static void CollectLinks(GameObject go, string? id, List<(GameObject, string?, string?, Dictionary<string, string>)> dst)
            {
                if (!string.Equals(go.PrefabId, id, StringComparison.Ordinal)) return;
                dst.Add((go, go.PrefabId, go.PrefabPath, new Dictionary<string, string>(go.PrefabOverrides)));
                foreach (var c in go.Children) CollectLinks(c, id, dst);
            }
        }

        static void RestorePrefabData(Prefab prefab, string data, string name)
        {
            prefab.SerializedData = data;
            prefab.Name = name;
            prefab.Save();
        }

        static List<(GameObject Go, string Json)> CaptureSnapshots(IEnumerable<GameObject> roots)
        {
            var list = new List<(GameObject, string)>();
            foreach (var r in roots)
                list.Add((r, SerializeGameObject(r)));
            return list;
        }

        static void RestoreSnapshots(List<(GameObject Go, string Json)> snapshots)
        {
            foreach (var (go, json) in snapshots)
            {
                var fresh = DeserializeGameObject(json);
                if (fresh != null)
                    ReplaceContents(go, fresh, keepRootState: false);
            }
            SceneService.NotifyChanged();
        }

        /// <summary>
        /// Replace <paramref name="target"/>'s components and children with those of <paramref name="fresh"/>,
        /// tearing the old ones down through the normal destroy path. The target keeps its identity.
        /// </summary>
        internal static void ReplaceContents(GameObject target, GameObject fresh, bool keepRootState)
        {
            foreach (var b in new List<Behavior>(target.Behaviors))
            {
                target.RemoveBehavior(b);
                try { b.__OnDestroy(); } catch { }
            }
            foreach (var child in new List<GameObject>(target.Children))
                SceneService.Destroy(child);

            foreach (var b in new List<Behavior>(fresh.Behaviors))
            {
                bool enabled = b.Enabled;
                if (enabled) b.OnDisable();
                fresh.Behaviors.Remove(b);
                target.AddBehaviorForDeserialization(b);
                if (enabled) b.OnEnable();
            }
            foreach (var child in new List<GameObject>(fresh.Children))
                target.AddChild(child);

            target.Tag = fresh.Tag;
            target.Layer = fresh.Layer;
            if (keepRootState) return;

            target.Name = fresh.Name;
            target.Enabled = fresh.Enabled;
            target.PrefabId = fresh.PrefabId;
            target.PrefabPath = fresh.PrefabPath;
            target.PrefabOverrides.Clear();
            foreach (var kv in fresh.PrefabOverrides) target.PrefabOverrides[kv.Key] = kv.Value;
            target.Transform.Position = fresh.Transform.Position;
            target.Transform.Rotation = fresh.Transform.Rotation;
            target.Transform.Scale = fresh.Transform.Scale;
        }

        static void ClearOverridesRecursive(GameObject go, string? prefabId)
        {
            go.PrefabOverrides.Clear();
            foreach (var c in go.Children)
                if (string.Equals(c.PrefabId, prefabId, StringComparison.Ordinal))
                    ClearOverridesRecursive(c, prefabId);
        }

        /// <summary>Overrides of the instance root ("") and its members keyed by name path relative to the root.</summary>
        static Dictionary<string, Dictionary<string, string>> CollectMemberOverrides(GameObject root)
        {
            var map = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            Walk(root, "");
            return map;

            void Walk(GameObject go, string path)
            {
                if (go.PrefabOverrides.Count > 0)
                    map[path] = new Dictionary<string, string>(go.PrefabOverrides);
                foreach (var c in go.Children)
                    if (string.Equals(c.PrefabId, root.PrefabId, StringComparison.Ordinal))
                        Walk(c, path.Length == 0 ? c.Name : path + "/" + c.Name);
            }
        }

        static void RestoreMemberOverrides(GameObject root, Dictionary<string, Dictionary<string, string>> map)
        {
            foreach (var kv in map)
            {
                var go = root;
                if (kv.Key.Length > 0)
                {
                    foreach (var part in kv.Key.Split('/'))
                    {
                        GameObject? next = null;
                        foreach (var c in go.Children)
                            if (c.Name == part) { next = c; break; }
                        if (next == null) { go = null!; break; }
                        go = next;
                    }
                }
                if (go == null) continue;
                foreach (var o in kv.Value) go.PrefabOverrides[o.Key] = o.Value;
                ApplyOverrides(go);
            }
        }

        public static void RecordOverride(GameObject go, string key, object? value)
        {
            if (go == null || string.IsNullOrEmpty(go.PrefabId) || string.IsNullOrEmpty(key)) return;
            go.PrefabOverrides[key] = value == null ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        }

        public static void ApplyOverrides(GameObject go)
        {
            if (go == null || go.PrefabOverrides.Count == 0) return;
            foreach (var kv in go.PrefabOverrides)
                TryApplyOverride(go, kv.Key, kv.Value);
        }

        static void TryApplyOverride(GameObject go, string key, string value)
        {
            var dot = key.IndexOf('.');
            if (dot <= 0) return;
            var typeName = key[..dot];
            var propName = key[(dot + 1)..];

            object? target = null;
            if (string.Equals(typeName, "Transform", StringComparison.OrdinalIgnoreCase))
                target = go.Transform;
            else if (string.Equals(typeName, "GameObject", StringComparison.OrdinalIgnoreCase))
                target = go;
            else
            {
                foreach (var b in go.Behaviors)
                {
                    if (b.GetType().Name == typeName) { target = b; break; }
                }
            }
            if (target == null) return;
            var prop = target.GetType().GetProperty(propName);
            if (prop == null || !prop.CanWrite) return;
            try
            {
                var converted = ConvertOverride(prop.PropertyType, value);
                prop.SetValue(target, converted);
            }
            catch { /* ignore bad override */ }
        }

        static object? ConvertOverride(Type t, string value)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t == typeof(string)) return value;
            if (t == typeof(bool)) return bool.Parse(value);
            if (t.IsEnum) return Enum.Parse(t, value, true);
            if (t == typeof(Vector3))
            {
                var parts = value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3
                    && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                    && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                    return new Vector3(x, y, z);
            }
            if (t == typeof(System.Numerics.Vector2) || t == typeof(System.Numerics.Vector3) || t == typeof(System.Numerics.Vector4))
            {
                // RecordOverride's Convert.ToString formats these as "<x, y, z>".
                var parts = value.Trim('<', '>', ' ').Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var c = new float[4];
                for (int i = 0; i < parts.Length && i < 4; i++)
                    c[i] = float.Parse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture);
                if (t == typeof(System.Numerics.Vector2)) return new System.Numerics.Vector2(c[0], c[1]);
                if (t == typeof(System.Numerics.Vector3)) return new System.Numerics.Vector3(c[0], c[1], c[2]);
                return new System.Numerics.Vector4(c[0], c[1], c[2], c[3]);
            }
            return Convert.ChangeType(value, t, CultureInfo.InvariantCulture);
        }

        /// <summary>Recursively set PrefabId and PrefabPath on a GO and all its descendants.</summary>
        private static void StampPrefabRecursive(GameObject go, string prefabId, string prefabPath)
        {
            go.PrefabId = prefabId;
            go.PrefabPath = prefabPath;
            foreach (var child in go.Children)
                StampPrefabRecursive(child, prefabId, prefabPath);
        }

        // ── Helpers ──

        /// <summary>Instance roots of <paramref name="prefabId"/> in the scene (members are not returned).</summary>
        internal static List<GameObject> FindInstances(string prefabId)
        {
            var result = new List<GameObject>();
            foreach (var root in SceneService.Root)
                FindInstancesRecursive(root, prefabId, result);
            return result;
        }

        private static void FindInstancesRecursive(GameObject go, string prefabId, List<GameObject> result)
        {
            if (go.PrefabId == prefabId && IsPrefabInstanceRoot(go))
                result.Add(go);
            foreach (var child in go.Children)
                FindInstancesRecursive(child, prefabId, result);
        }

        private static string SerializeGameObject(GameObject go)
        {
            // Use the engine's DTO pipeline which properly handles children, behaviors, transforms.
            // includeAll: true so ALL children are captured (no "Grass"/"chunk_" filtering).
            try
            {
                return SceneSerialization.SerializeGameObjectToJson(go, includeAll: true);
            }
            catch (Exception ex)
            {
                Log.Error($"[Prefab] Serialize failed: {ex.Message}");
                return "{}";
            }
        }

        private static GameObject? DeserializeGameObject(string json)
        {
            try
            {
                return SceneSerialization.DeserializeGameObjectFromJson(json);
            }
            catch (Exception ex)
            {
                Log.Error($"[Prefab] Deserialize failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>Clear the prefab cache.</summary>
        public static void ClearCache() => _cache.Clear();
    }
}
