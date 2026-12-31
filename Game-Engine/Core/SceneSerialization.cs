using Avalonia.Media;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Game_Engine.Core.Component;
using Game_Engine.Core.Importers;
using Game_Engine.Core.IO;
using Game_Engine.Core.Timeline;
using SN = System.Numerics;

namespace Game_Engine.Core
{
    /// <summary>
    /// Scene <-> JSON
    /// - GameObject tree + Transform
    /// - [Persist] properties on Behaviors (+ MeshFilter.Mesh back-compat)
    /// - Color as #AARRGGBB
    /// - Material with multi-texture slots: name, usage, faceMask, path (project-relative) or inline Texture2D
    /// - Texture2D: path preferred; else embedded W/H/RGBA
    /// - Mesh: if a component exposes "ModelPath" (string), Mesh is rebuilt from disk at load and is NOT persisted;
    ///         otherwise we persist geometry/preset just like the legacy format.
    /// </summary>
    public static class SceneSerialization
    {
        // Allow the app to plug in a model loader that returns a Mesh from a file path.
        // Set this once at startup: SceneSerialization.ResolveMeshFromModelPath = path => ...;
        public static Func<string, List<Mesh>>? ResolveMeshesFromModelPath;   // multi-mesh (preferred)
        public static Func<string, Mesh?>? ResolveMeshFromModelPath;     // single-mesh (fallback)

        /// <summary>
        /// Each <see cref="MeshFilter"/> with a <c>ModelPath</c> triggers mesh resolution during
        /// <see cref="DeserializeGameObjectFromJson"/>. Without this cache, spawning many trees would call
        /// <see cref="ModelImporter.ImportModel"/> once per submesh per instance. Entries are shared read-only.
        /// </summary>
        static readonly Dictionary<string, List<Mesh>> s_modelMeshPartsByAbsPath = new(StringComparer.OrdinalIgnoreCase);
        static readonly object s_modelMeshPartsLock = new();

        /// <summary>
        /// After <see cref="ModelImporter.ImportModel"/>, register meshes so the next JSON deserialize does not import again.
        /// </summary>
        public static void PrimeMeshPartsCacheFromImportRoot(string absModelPath, GameObject importRoot)
        {
            if (string.IsNullOrWhiteSpace(absModelPath) || importRoot == null) return;
            string key = Path.GetFullPath(absModelPath);
            var parts = CollectMeshesDepthFirst(importRoot);
            lock (s_modelMeshPartsLock)
                s_modelMeshPartsByAbsPath[key] = parts;
        }

        /// <summary>
        /// Resolver implementation: one import per absolute file path, then reuse lists for all instances.
        /// Wired from <c>Program</c> into <see cref="ResolveMeshesFromModelPath"/>.
        /// </summary>
        public static List<Mesh> GetOrImportMeshPartsCached(string absPath)
        {
            if (string.IsNullOrWhiteSpace(absPath))
                return new List<Mesh>();
            string key = Path.GetFullPath(absPath);
            lock (s_modelMeshPartsLock)
            {
                if (s_modelMeshPartsByAbsPath.TryGetValue(key, out var hit))
                    return hit;

                List<Mesh> list;
                try
                {
                    list = ModelImporter.LoadModelMeshParts(absPath);
                }
                catch
                {
                    list = new List<Mesh>();
                }

                s_modelMeshPartsByAbsPath[key] = list;
                return list;
            }
        }

        /// <summary>
        /// Collects <see cref="MeshFilter.Mesh"/> from an import root ordered by <see cref="MeshFilter.ModelPartIndex"/>,
        /// producing a dense list where index <c>i</c> is the mesh for importer part <c>i</c>.
        /// A naive depth-first walk can disagree with <see cref="ModelImporter"/> part order because skinned
        /// submeshes are attached as extra root children after the armature subtree, while part indices follow
        /// Assimp node visit order — wrong <c>list[partIdx]</c> breaks skinning and looks like a shredded mesh.
        /// </summary>
        public static List<Mesh> CollectMeshesOrderedByModelPartIndex(GameObject go)
        {
            var byIndex = new Dictionary<int, Mesh>();
            void Walk(GameObject n)
            {
                foreach (var b in n.Behaviors)
                {
                    if (b is MeshFilter mf && mf.Mesh != null)
                    {
                        int idx = 0;
                        if (!string.IsNullOrWhiteSpace(mf.ModelPartIndex) && !int.TryParse(mf.ModelPartIndex, out idx))
                            idx = 0;
                        byIndex[idx] = mf.Mesh;
                    }
                }
                foreach (var c in n.Children)
                    Walk(c);
            }
            Walk(go);
            if (byIndex.Count == 0)
                return new List<Mesh>();

            int max = byIndex.Keys.Max();
            var list = new List<Mesh>(max + 1);
            for (int i = 0; i <= max; i++)
                list.Add(byIndex.TryGetValue(i, out var m) ? m : null!);
            return list;
        }

        /// <summary>
        /// Depth-first collection of every <see cref="MeshFilter.Mesh"/> (behavior order, then children).
        /// This matches <see cref="ModelImporter"/> scene load used by <c>Program</c> at b09ed5c and
        /// keeps <c>list[ModelPartIndex]</c> aligned with existing saved scenes. (Part-index sorting
        /// is available as <see cref="CollectMeshesOrderedByModelPartIndex"/> when needed.)
        /// </summary>
        static List<Mesh> CollectMeshesDepthFirst(GameObject go)
        {
            var result = new List<Mesh>();
            void Walk(GameObject n)
            {
                foreach (var b in n.Behaviors)
                {
                    if (b is MeshFilter mf && mf.Mesh != null)
                        result.Add(mf.Mesh);
                }
                foreach (var c in n.Children)
                    Walk(c);
            }
            Walk(go);
            return result;
        }

        // ---------------- JSON setup ----------------
        /// <summary>Shared JSON options used for scene serialization (read-only access).</summary>
        public static JsonSerializerOptions JsonOptions => _json;

        static readonly JsonSerializerOptions _json = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReferenceHandler = ReferenceHandler.IgnoreCycles,
            Converters =
            {
                new CoreVector3Converter(),
                new NumericsVector2Converter(),
                new NumericsVector3Converter(),
                new NumericsVector4Converter(),
                new NumericsQuaternionConverter(),
                new TypeNameHandlingConverter()
            }
        };

        public const int CurrentSceneVersion = 2;

        /// <summary>Upgrade steps for older scene files (register with <see cref="FormatMigrations.Register"/>).</summary>
        public static readonly FormatMigrations Migrations = new("Scene", CurrentSceneVersion);

        // ---------------- Public API ----------------
        /// <summary>
        /// Write the scene. Returns the path actually written: a file saved by a newer engine is never
        /// overwritten, the scene goes to a sibling copy instead (see <see cref="FormatVersionGuard"/>).
        /// </summary>
        public static string SaveScene(string path, IEnumerable<GameObject> root)
        {
            var json = SerializeSceneJson(root);
            var target = FormatVersionGuard.ResolveSavePath(path, CurrentSceneVersion, "Scene");
            AtomicFile.WriteAllTextAtomic(target, json);
            return target;
        }

        /// <summary>Scene file JSON for <paramref name="root"/> (used for scene files and recovery copies).</summary>
        public static string SerializeSceneJson(IEnumerable<GameObject> root)
        {
            var dto = new SceneDTO
            {
                Version = CurrentSceneVersion,
                Root = root.Where(go => go != null && !go.IsRuntimeGenerated).Select(ToDTO).ToList()
            };
            return JsonSerializer.Serialize(dto, _json);
        }

        public static List<GameObject> LoadScene(string path)
            => InstantiateScene(ReadAndParseScene(path));

        /// <summary>Read raw scene JSON text from disk (safe to call on a background thread).</summary>
        internal static string ReadSceneJson(string path)
            => AtomicFile.ReadAllTextWithBackupFallback(path);

        /// <summary>
        /// Read and parse a scene file (safe on a background thread). A file that exists but does not parse
        /// falls back to its <c>.bak</c> copy, and <see cref="AtomicFile.BackupRecovered"/> tells the user.
        /// </summary>
        internal static SceneDTO ReadAndParseScene(string path)
        {
            var json = ReadSceneJson(path);
            try
            {
                return ParseSceneJson(json, path);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException)
            {
                var bak = path + ".bak";
                if (File.Exists(bak))
                {
                    try
                    {
                        var dto = ParseSceneJson(File.ReadAllText(bak), path);
                        AtomicFile.ReportBackupRecovery(path, $"the scene file could not be read ({ex.Message})");
                        return dto;
                    }
                    catch (Exception bakEx)
                    {
                        Log.Warning($"[SceneSerialization] Backup '{Path.GetFileName(bak)}' is unreadable too: {bakEx.Message}");
                    }
                }
                throw new InvalidDataException($"Scene '{Path.GetFileName(path)}' is corrupt and could not be loaded: {ex.Message}", ex);
            }
        }

        /// <summary>Parse raw scene JSON into a <see cref="SceneDTO"/> (safe to call on a background thread).</summary>
        internal static SceneDTO ParseSceneJson(string json, string? sourcePath = null)
        {
            var dto = JsonSerializer.Deserialize<SceneDTO>(json, _json);
            if (dto == null) throw new InvalidDataException("Scene file is empty or invalid.");
            if (dto.Version > CurrentSceneVersion)
            {
                FormatVersionGuard.NoteLoaded(sourcePath, dto.Version, CurrentSceneVersion, "Scene");
            }
            else if (Migrations.NeedsMigration(dto.Version))
            {
                dto = JsonSerializer.Deserialize<SceneDTO>(Migrations.MigrateJson(json, dto.Version), _json)
                      ?? throw new InvalidDataException("Scene migration produced no data.");
            }
            dto.Root ??= new List<GameObjectDTO>();
            return dto;
        }

        /// <summary>Instantiate <see cref="GameObject"/> hierarchies from a parsed <see cref="SceneDTO"/> (main thread).</summary>
        internal static List<GameObject> InstantiateScene(SceneDTO dto)
            => dto.Root.Where(r => r != null).Select(FromDTO).ToList();

        // ---------------- GameObject/Behavior mapping ----------------
        /// <summary>
        /// Children to skip during serialization (generated at runtime, e.g. grass chunks, planet water).
        /// Checks the explicit <see cref="GameObject.IsRuntimeGenerated"/> marker first; falls back to
        /// legacy name prefixes only when hidden in hierarchy or parented under a known terrain/vegetation
        /// generator so user-created objects with ordinary names are never silently dropped on save.
        /// </summary>
        internal static bool IsGeneratedChild(GameObject child)
        {
            if (child.IsRuntimeGenerated) return true;
            if (child.HideInHierarchy || HasLegacyGeneratorParent(child))
                return IsLegacyGeneratedName(child.Name);
            return false;
        }

        private static bool HasLegacyGeneratorParent(GameObject child)
        {
            for (var p = child.Parent; p != null; p = p.Parent)
            {
                foreach (var b in p.Behaviors)
                {
                    if (b is PlanetTerrain || b is PlanetVegetationSystem || b is VegetationPainter || b is Terrain)
                        return true;
                }
            }
            return false;
        }

        private static bool IsLegacyGeneratedName(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name == "Grass" || name.StartsWith("grass_") || name.StartsWith("chunk_")
                || name.StartsWith("PlanetChunk_") || name == "PlanetWater"
                || name == PlanetVegetationSystem.RuntimeRootName
                || name.StartsWith("BiomeGrass") || name.StartsWith("BiomeTree")
                || name.StartsWith("AssetGrass") || name.StartsWith("AssetTree")
                || name.StartsWith("planet_grass_");
        }

        /// <summary>Serialize a single GameObject hierarchy to JSON (via the DTO pipeline).
        /// When <paramref name="includeAll"/> is true, no children are filtered (use for prefabs).</summary>
        public static string SerializeGameObjectToJson(GameObject go, bool includeAll = false)
        {
            var dto = includeAll ? ToDTOFull(go) : ToDTO(go);
            return JsonSerializer.Serialize(dto, _json);
        }

        /// <summary>Parse once, instantiate many times with <see cref="InstantiateGameObjectDto"/> (prefab spawn cache).</summary>
        internal static GameObjectDTO? ParseGameObjectJson(string json)
            => JsonSerializer.Deserialize<GameObjectDTO>(json, _json);

        internal static string SerializeGameObjectDto(GameObjectDTO dto) => JsonSerializer.Serialize(dto, _json);

        internal static string SerializeDtoValue(object? value) => JsonSerializer.Serialize(value, _json);

        /// <summary>Build a new hierarchy from a parsed DTO. The DTO is only read, so it can be reused.</summary>
        internal static GameObject InstantiateGameObjectDto(GameObjectDTO dto)
        {
            var go = FromDTO(dto);
            UnshareTransformVectors(go);
            return go;
        }

        // FromDTO assigns the DTO's Vector3 instances to the Transform; copies must not share them.
        static void UnshareTransformVectors(GameObject go)
        {
            var t = go.Transform;
            t.Position = new Vector3(t.Position.X, t.Position.Y, t.Position.Z);
            t.Rotation = new Vector3(t.Rotation.X, t.Rotation.Y, t.Rotation.Z);
            t.Scale = new Vector3(t.Scale.X, t.Scale.Y, t.Scale.Z);
            foreach (var child in go.Children)
                UnshareTransformVectors(child);
        }

        /// <summary>Deserialize a single GameObject hierarchy from JSON (via the DTO pipeline).</summary>
        public static GameObject? DeserializeGameObjectFromJson(string json)
        {
            try
            {
                var dto = JsonSerializer.Deserialize<GameObjectDTO>(json, _json);
                if (dto == null) return null;
                return FromDTO(dto);
            }
            catch (Exception ex)
            {
                Log.Warning($"[SceneSerialization] Failed to deserialize GameObject JSON: {ex.Message}");
                return null;
            }
        }

        static GameObjectDTO ToDTO(GameObject go)
        {
            var dto = new GameObjectDTO
            {
                Name = go.Name,
                Enabled = go.Enabled ? null : false,   // only write when disabled (keeps files clean)
                Tag = go.Tag == "Untagged" ? null : go.Tag,
                Layer = go.Layer == 0 ? null : go.Layer,
                Transform = new TransformDTO
                {
                    LocalPosition = go.Transform.Position,
                    LocalRotationEuler = go.Transform.Rotation,
                    LocalScale = go.Transform.Scale
                },
                Behaviors = go.Behaviors.Where(b => b is not Component.Transform).Select(BehaviorToDTO).ToList(),
                Children = go.Children.Where(c => !IsGeneratedChild(c)).Select(ToDTO).ToList(),
                PrefabId = go.PrefabId,
                PrefabPath = go.PrefabPath,
                PrefabOverrides = go.PrefabOverrides.Count > 0 ? new Dictionary<string, string>(go.PrefabOverrides) : null
            };
            return dto;
        }

        /// <summary>Same as ToDTO but includes ALL children (no generated-child filter). Used for prefabs.</summary>
        static GameObjectDTO ToDTOFull(GameObject go)
        {
            var dto = new GameObjectDTO
            {
                Name = go.Name,
                Enabled = go.Enabled ? null : false,
                Tag = go.Tag == "Untagged" ? null : go.Tag,
                Layer = go.Layer == 0 ? null : go.Layer,
                Transform = new TransformDTO
                {
                    LocalPosition = go.Transform.Position,
                    LocalRotationEuler = go.Transform.Rotation,
                    LocalScale = go.Transform.Scale
                },
                Behaviors = go.Behaviors.Where(b => b is not Component.Transform).Select(BehaviorToDTO).ToList(),
                Children = go.Children.Select(ToDTOFull).ToList(),
                PrefabId = go.PrefabId,
                PrefabPath = go.PrefabPath,
                PrefabOverrides = go.PrefabOverrides.Count > 0 ? new Dictionary<string, string>(go.PrefabOverrides) : null
            };
            return dto;
        }

        static GameObject FromDTO(GameObjectDTO dto)
        {
            var go = new GameObject(dto.Name ?? "GameObject");

            if (dto.Enabled.HasValue)
                go.Enabled = dto.Enabled.Value;

            if (dto.Tag != null)
                go.Tag = dto.Tag;
            if (dto.Layer.HasValue)
                go.Layer = dto.Layer.Value;

            if (dto.Transform != null)
            {
                go.Transform.Position = dto.Transform.LocalPosition;
                go.Transform.Rotation = dto.Transform.LocalRotationEuler;
                go.Transform.Scale = dto.Transform.LocalScale;
            }

            go.PrefabId = dto.PrefabId;
            go.PrefabPath = dto.PrefabPath;
            if (dto.PrefabOverrides != null)
            {
                go.PrefabOverrides.Clear();
                foreach (var kv in dto.PrefabOverrides)
                    go.PrefabOverrides[kv.Key] = kv.Value;
            }

            if (dto.Behaviors != null)
                for (int i = 0; i < dto.Behaviors.Count; i++) RestoreBehavior(go, dto.Behaviors[i]);

            Prefab.ApplyOverrides(go);

            if (dto.Children != null)
                for (int i = 0; i < dto.Children.Count; i++) go.AddChild(FromDTO(dto.Children[i]));

            // SkinnedMeshRenderer.Skeleton is not persisted; it is recovered from MeshFilter.Mesh.
            // Mesh may be rebuilt from ModelPath in a different [Persist] order than SkinnedMeshRenderer,
            // so the first EnsureBoneMatrices can run before Mesh.Skeleton exists. Re-bind after the full subtree exists.
            FinalizeSkinnedMeshRenderersInSubtree(go);

            return go;
        }

        /// <summary>
        /// After deserialization, ensure every skinned mesh has pulled Skeleton from its MeshFilter mesh
        /// and computed bone matrices (Animator is resolved walking up the hierarchy).
        /// </summary>
        static void FinalizeSkinnedMeshRenderersInSubtree(GameObject go)
        {
            if (go == null) return;

            foreach (var b in go.Behaviors)
            {
                if (b is SkinnedMeshRenderer smr && smr.Enabled)
                {
                    try { smr.EnsureBoneMatrices(); }
                    catch { /* keep scene load resilient */ }
                }
            }

            for (int i = 0; i < go.Children.Count; i++)
                FinalizeSkinnedMeshRenderersInSubtree(go.Children[i]);
        }

        static BehaviorDTO BehaviorToDTO(Behavior behavior)
        {
            if (behavior is MissingBehavior missing)
                return missing.ToOriginalDto();

            var type = behavior.GetType();
            var props = GetPersistableProps(type);

            var bag = new Dictionary<string, object?>(StringComparer.Ordinal);

            // Runtime Animator states live in _states; flush them to [Persist] DTOs
            // before save so Stop-play restore and .scene files keep Idle/Walk/….
            if (behavior is Animator animator)
            {
                animator.EnsureBuilt();
                animator.SyncToDTO();
            }

            foreach (var p in props)
            {
                if (!p.CanRead || !p.CanWrite) continue;
                if (p.GetIndexParameters().Length > 0) continue;

                var n = p.Name;
                if (n is "Parent" or "Children" or "gameObject" or "Transform") continue;

                object? raw = null;
                try { raw = p.GetValue(behavior); } catch { }
                if (raw == null) { bag[n] = null; continue; }

                //  pass the declaring instance so PersistValue can see ModelPath etc.
                var persisted = PersistValue(p, raw, behavior);
                if (persisted is Skip) continue;
                bag[n] = persisted is KeepNull ? null : persisted;
            }

            return new BehaviorDTO { Type = type.AssemblyQualifiedName, Properties = bag };
        }

#if !PLAYER
        /// <summary>Editor: copy one component using the same rules as scene save.</summary>
        public static BehaviorDTO ExportBehaviorForClipboard(Behavior behavior) => BehaviorToDTO(behavior);

        /// <summary>Editor: paste — adds a new component instance from a clipboard DTO.</summary>
        public static void PasteBehaviorFromClipboard(GameObject go, BehaviorDTO dto) => RestoreBehavior(go, dto);
#endif

        /// <summary>
        /// Resolve a type by its AssemblyQualifiedName, with a fallback that searches
        /// all loaded assemblies by full name. This handles the case where scene files
        /// reference "Game_Engine" assembly but the runtime is "Engine.Player".
        /// </summary>
        internal static Type? ResolveType(string? aqn)
        {
            if (string.IsNullOrWhiteSpace(aqn)) return null;

            var comma = aqn.IndexOf(',');
            var fullName = comma > 0 ? aqn.Substring(0, comma).Trim() : aqn;

            // Restricted Mode: never pull in project script assemblies (on-disk EditorScripts included).
            if (!ProjectTrust.IsRestricted)
            {
                var latest = ScriptTypeReload.TryResolveLatestType(fullName);
                if (latest != null) return latest;
            }

            var playerType = ScriptTypeReload.FindPlayerScriptType(fullName);
            if (playerType != null) return playerType;

            var t = Type.GetType(aqn, false);
            if (t != null && !IsProjectScriptAssembly(t.Assembly)) return t;

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (IsProjectScriptAssembly(asm)) continue;
                try
                {
                    t = asm.GetType(fullName, false);
                    if (t != null) return t;
                }
                catch { }
            }

            return ResolveMovedType(fullName);
        }

        static bool IsProjectScriptAssembly(Assembly asm)
        {
            var asmName = asm.GetName().Name;
            return asmName != null && asmName.StartsWith("EditorScripts_", StringComparison.OrdinalIgnoreCase);
        }

        static readonly object s_movedLock = new();
        static Dictionary<string, Type>? s_movedTypes;
        static string? s_movedTypesKey;

        /// <summary>Types that declare <see cref="MovedFromAttribute"/> for <paramref name="oldFullName"/>.</summary>
        static Type? ResolveMovedType(string oldFullName)
        {
            var candidates = new List<Assembly>();
            var coreName = typeof(Behavior).Assembly.GetName().Name;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic || IsProjectScriptAssembly(asm)) continue;
                if (asm == typeof(Behavior).Assembly) { candidates.Add(asm); continue; }
                try
                {
                    if (asm.GetReferencedAssemblies().Any(r => string.Equals(r.Name, coreName, StringComparison.OrdinalIgnoreCase)
                                                               || string.Equals(r.Name, "Game_Engine", StringComparison.OrdinalIgnoreCase)))
                        candidates.Add(asm);
                }
                catch { }
            }
            if (!ProjectTrust.IsRestricted && ScriptTypeReload.LatestEditorScripts != null)
                candidates.Add(ScriptTypeReload.LatestEditorScripts);
            candidates.AddRange(ScriptTypeReload.PlayerScriptAssemblies);

            var key = string.Join("|", candidates.Select(a => a.FullName));
            lock (s_movedLock)
            {
                if (s_movedTypes == null || s_movedTypesKey != key)
                {
                    var map = new Dictionary<string, Type>(StringComparer.Ordinal);
                    foreach (var asm in candidates)
                    {
                        Type?[] types;
                        try { types = asm.GetTypes(); }
                        catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
                        catch { continue; }
                        foreach (var type in types)
                        {
                            if (type == null) continue;
                            foreach (var attr in type.GetCustomAttributes<MovedFromAttribute>(false))
                                if (!string.IsNullOrWhiteSpace(attr.OldFullName))
                                    map[attr.OldFullName.Trim()] = type;
                        }
                    }
                    s_movedTypes = map;
                    s_movedTypesKey = key;
                }
                return s_movedTypes.TryGetValue(oldFullName, out var hit) ? hit : null;
            }
        }

        static readonly HashSet<string> s_warnedMissingTypes = new(StringComparer.Ordinal);
        static readonly HashSet<string> s_warnedUnknownKeys = new(StringComparer.Ordinal);

        static MissingBehavior AddMissingPlaceholder(GameObject go, BehaviorDTO dto, string reason)
        {
            var placeholder = new MissingBehavior(dto, reason);
            placeholder.SetEnabledSilent(false);
            go.AddBehaviorForDeserialization(placeholder);
            bool first;
            lock (s_warnedMissingTypes) first = s_warnedMissingTypes.Add(dto.Type ?? "");
            if (first)
                Log.Warning($"[SceneSerialization] Missing script '{placeholder.MissingTypeDisplayName}' on '{go.Name}' ({reason}). "
                            + "Kept as a placeholder: its data is preserved on save and it is restored when the type is available again.");
            return placeholder;
        }

        /// <summary>
        /// Replace every <see cref="MissingBehavior"/> under <paramref name="roots"/> whose type now resolves
        /// (e.g. after a script compile) with the real component, at the same position. Returns how many came back.
        /// </summary>
        public static int RebindMissingBehaviors(IEnumerable<GameObject> roots)
        {
            if (roots == null) return 0;
            int restoredCount = 0;
            var stack = new Stack<GameObject>();
            foreach (var r in roots.ToList())
                if (r != null) stack.Push(r);

            while (stack.Count > 0)
            {
                var go = stack.Pop();
                foreach (var c in go.Children) stack.Push(c);

                for (int i = 0; i < go.Behaviors.Count; i++)
                {
                    if (go.Behaviors[i] is not MissingBehavior missing) continue;
                    var type = ResolveType(missing.MissingTypeName);
                    if (type == null || !typeof(Behavior).IsAssignableFrom(type) || typeof(Component.Transform).IsAssignableFrom(type))
                        continue;

                    go.RemoveBehavior(missing);
                    var restored = RestoreBehavior(go, missing.OriginalDto);
                    if (restored == null)
                    {
                        go.Behaviors.Insert(i, missing);
                        missing.gameObject = go;
                        continue;
                    }
                    int at = go.Behaviors.IndexOf(restored);
                    if (at >= 0 && at != i) go.Behaviors.Move(at, i);
                    if (restored is not MissingBehavior)
                    {
                        restoredCount++;
                        if (go.PrefabOverrides.Count > 0) Prefab.ApplyOverrides(go);
                    }
                }
            }

            if (restoredCount > 0)
            {
                lock (s_warnedMissingTypes) s_warnedMissingTypes.Clear();
                Log.Info($"[SceneSerialization] Restored {restoredCount} component(s) whose scripts were missing.");
                SceneService.NotifyChanged();
            }
            return restoredCount;
        }

        static Behavior? RestoreBehavior(GameObject go, BehaviorDTO dto)
        {
            if (string.IsNullOrWhiteSpace(dto.Type)) return null;

            var type = ResolveType(dto.Type);
            if (type == null)
                return AddMissingPlaceholder(go, dto, ProjectTrust.IsRestricted ? "Restricted Mode: project scripts are not loaded" : "type not found");
            if (!typeof(Behavior).IsAssignableFrom(type))
                return AddMissingPlaceholder(go, dto, $"'{type.FullName}' is no longer a component");
            if (typeof(Component.Transform).IsAssignableFrom(type)) return null;

            Behavior instance = null;
            string? createError = null;
            try { instance = Activator.CreateInstance(type) as Behavior; }
            catch (Exception ex)
            {
                createError = (ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message;
                Log.Warning($"[SceneSerialization] Failed to instantiate behavior '{type.FullName}' on '{go.Name}': {createError}");
            }
            if (instance == null)
                return AddMissingPlaceholder(go, dto, "constructor failed" + (createError != null ? ": " + createError : ""));

            // Do not use AddBehavior(): it calls OnEnable() before persisted properties exist.
            go.AddBehaviorForDeserialization(instance);

            // ---------- Apply persisted [Persist] properties ----------
            // OrdinalIgnoreCase: JSON may use different casing for keys than C# property names.
            var persistable = GetPersistableProps(type).ToList();
            var props = persistable.ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);
            var formerNames = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in persistable)
                foreach (var a in p.GetCustomAttributes<FormerlySerializedAsAttribute>(true))
                    if (!string.IsNullOrWhiteSpace(a.OldName) && !props.ContainsKey(a.OldName))
                        formerNames.TryAdd(a.OldName, p);
            if (dto.Properties != null)
            {
                foreach (var kv in dto.Properties)
                {
                    if (!props.TryGetValue(kv.Key, out var pi))
                    {
                        if (!formerNames.TryGetValue(kv.Key, out pi))
                        {
                            NoteUnknownKey(type, kv.Key);
                            continue;
                        }
                        if (dto.Properties.Keys.Any(k => string.Equals(k, pi.Name, StringComparison.OrdinalIgnoreCase)))
                            continue;
                    }
                    try
                    {
                        var converted = ConvertPersisted(kv.Value, pi.PropertyType);
                        // Apply Enabled without firing OnEnable/OnDisable until all props + PostDeserialize run.
                        if (pi.Name == nameof(Behavior.Enabled) && pi.PropertyType == typeof(bool) && converted is bool eb)
                            instance.SetEnabledSilent(eb);
                        else
                            pi.SetValue(instance, converted);
                        if (converted is Events.EngineEvent ev) ev.Owner = go;
                    }
                    catch (Exception ex)
                    {
                        // A single bad property must not stop the rest from loading.
                        WarnOnce("bad|" + type.FullName + "." + pi.Name,
                            $"[SceneSerialization] Could not restore '{type.Name}.{pi.Name}' (first seen on '{go.Name}'): {ex.Message}");
                    }
                }
            }

            // ---------- Texture2D post-pass via "*Path" siblings ----------
            {
                var allProps = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                for (int i = 0; i < allProps.Length; i++)
                {
                    var texProp = allProps[i];
                    if (texProp.PropertyType != typeof(Texture2D)) continue;
                    if (!texProp.CanRead || !texProp.CanWrite) continue;

                    var pathProp = type.GetProperty(texProp.Name + "Path",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (pathProp == null || pathProp.PropertyType != typeof(string) || !pathProp.CanRead) continue;

                    string rel = null;
                    try { rel = (string)pathProp.GetValue(instance); } catch { rel = null; }

                    // fallback to raw dto map if property itself wasn't marked
                    if (string.IsNullOrWhiteSpace(rel) && dto.Properties != null &&
                        dto.Properties.TryGetValue(texProp.Name + "Path", out var raw))
                    {
                        try
                        {
                            if (raw is string sRaw) rel = sRaw;
                            else if (raw is JsonElement je && je.ValueKind == JsonValueKind.String) rel = je.GetString();
                        }
                        catch { rel = null; }
                    }

                    if (string.IsNullOrWhiteSpace(rel)) continue;

                    var abs = TryResolveTextureFile(rel);
                    if (string.IsNullOrWhiteSpace(abs)) abs = ResolveAssetPath(rel);
                    if (string.IsNullOrWhiteSpace(abs) || !File.Exists(abs)) continue;

                    try
                    {
                        var texFromFile = Texture2D.FromFile(abs);
                        if (texFromFile != null) texProp.SetValue(instance, texFromFile);
                    }
                    catch { /* keep whatever ConvertPersisted set */ }
                }
            }

            // ---------- MeshFilter post-pass: rebuild from ModelPath (robust, no empty fallback) ----------
            {
                var modelPathPI = type.GetProperty("ModelPath",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var partIndexPI = type.GetProperty("ModelPartIndex",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var meshPI = type.GetProperty("Mesh",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                if (modelPathPI != null && modelPathPI.PropertyType == typeof(string) &&
                    meshPI != null && meshPI.PropertyType == typeof(Mesh) && meshPI.CanWrite)
                {
                    string relModel = null;
                    try { relModel = (string)modelPathPI.GetValue(instance); } catch { relModel = null; }

                    // If ModelPath didn't come through as [Persist], pull from DTO and push to instance
                    if (string.IsNullOrWhiteSpace(relModel) && dto.Properties != null &&
                        dto.Properties.TryGetValue("ModelPath", out var rawModel))
                    {
                        try
                        {
                            if (rawModel is string sRaw) relModel = sRaw;
                            else if (rawModel is JsonElement jem && jem.ValueKind == JsonValueKind.String) relModel = jem.GetString();
                        }
                        catch { relModel = null; }

                        // Normalize and store back so next save includes it
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(relModel))
                            {
                                // Make project-relative if needed
                                var normalized = MakeAssetRelative(ResolveAssetPath(relModel) ?? relModel);
                                modelPathPI.SetValue(instance, normalized ?? relModel);
                                relModel = normalized ?? relModel;
                            }
                        }
                        catch { }
                    }

                    // Pull ModelPartIndex robustly (handles both int and string property types)
                    int partIdx = 0;
                    if (partIndexPI != null && partIndexPI.CanRead)
                    {
                        try
                        {
                            var raw = partIndexPI.GetValue(instance);
                            if (raw is int ii) partIdx = ii;
                            else if (raw is string ss && int.TryParse(ss, out var pp)) partIdx = pp;
                        }
                        catch { partIdx = 0; }
                    }
                    // Fallback: read from DTO if instance value was 0 and DTO has a non-zero value
                    if (partIdx == 0 && dto.Properties != null && dto.Properties.TryGetValue("ModelPartIndex", out var rawIdx))
                    {
                        try
                        {
                            if (rawIdx is JsonElement je)
                            {
                                if (je.ValueKind == JsonValueKind.Number) partIdx = je.GetInt32();
                                else if (je.ValueKind == JsonValueKind.String)
                                {
                                    int parsed;
                                    if (int.TryParse(je.GetString(), out parsed)) partIdx = parsed;
                                }
                            }
                            else if (rawIdx is int i) partIdx = i;
                            else if (rawIdx is string s)
                            {
                                int parsed;
                                if (int.TryParse(s, out parsed)) partIdx = parsed;
                            }
                        }
                        catch { partIdx = 0; }
                    }

                    if (!string.IsNullOrWhiteSpace(relModel))
                    {
                        // Resolve as stored
                        string absModel = ResolveAssetPath(relModel);
                        bool exists = !string.IsNullOrWhiteSpace(absModel) && File.Exists(absModel);

                        // If missing, try to guess by file name anywhere under Assets and update ModelPath if found
                        if (!exists)
                        {
                            try
                            {
                                var guessedRel = GuessAssetPathByName(Path.GetFileName(relModel));
                                if (!string.IsNullOrWhiteSpace(guessedRel))
                                {
                                    absModel = ResolveAssetPath(guessedRel);
                                    exists = !string.IsNullOrWhiteSpace(absModel) && File.Exists(absModel);
                                    if (exists)
                                    {
                                        try { modelPathPI.SetValue(instance, guessedRel); } catch { }
                                        relModel = guessedRel;
                                    }
                                }
                            }
                            catch { }
                        }

                        // If exists, (multi-mesh preferred) rebuild the mesh
                        if (exists)
                        {
                            try
                            {
                                bool resolved = false;

                                if (ResolveMeshesFromModelPath != null)
                                {
                                    var list = ResolveMeshesFromModelPath(absModel);
                                    if (list != null && list.Count > 0)
                                    {
                                        if (partIdx < 0) partIdx = 0;
                                        if (partIdx >= list.Count) partIdx = list.Count - 1;
                                        var picked = list[partIdx];
                                        if (picked != null) { meshPI.SetValue(instance, picked); resolved = true; }
                                    }
                                }
                                if (!resolved && ResolveMeshFromModelPath != null)
                                {
                                    var m = ResolveMeshFromModelPath(absModel);
                                    if (m != null) { meshPI.SetValue(instance, m); resolved = true; }
                                }

                                // NOTE: If not resolved, we intentionally keep the current mesh (likely the default cube).
                                // We no longer clear to an empty mesh to avoid “mesh removes after restore”.
                            }
                            catch (Exception ex)
                            {
                                // keep current mesh on failure
                                Log.Warning($"[SceneSerialization] Failed to resolve mesh '{absModel}' on '{go.Name}': {ex.Message}");
                            }
                        }
                        // else: still missing — do nothing, keep current mesh (no removal).
                    }
                }
            }

            // Allow components to reconcile scene-file data with external assets
            // (e.g., Terrain reloading heights from .terrain.json that were overwritten
            //  by stale [Persist] properties from the scene file).
            try { instance.PostDeserialize(); }
            catch (Exception ex)
            {
                Log.Warning($"[SceneSerialization] PostDeserialize failed for '{type.Name}' on '{go.Name}': {ex.Message}");
            }

            // Single OnEnable for enabled components (skipped during AddBehaviorForDeserialization).
            if (instance.Enabled)
            {
                try { instance.__RefreshEnableState(); }
                catch (Exception ex)
                {
                    Log.Warning($"[SceneSerialization] OnEnable failed for '{type.Name}' on '{go.Name}': {ex.Message}");
                }
            }
            return instance;
        }

        /// <summary>
        /// A saved key that no [Persist] property (or [FormerlySerializedAs] name) claims. Read through the
        /// raw DTO by the texture/model post-passes when it ends in "Path" or is ModelPartIndex.
        /// </summary>
        static void NoteUnknownKey(Type type, string key)
        {
            if (key.EndsWith("Path", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "ModelPartIndex", StringComparison.OrdinalIgnoreCase)
                || key is "gameObject" or "Parent" or "Children" or "Transform")
                return;
            WarnOnce("key|" + type.FullName + "." + key,
                $"[SceneSerialization] Saved field '{key}' has no matching [Persist] property on '{type.Name}'; its value is ignored "
                + "and will be dropped on the next save. If it was renamed, add [FormerlySerializedAs(\"" + key + "\")] to the new property.");
        }

        static void WarnOnce(string key, string message)
        {
            bool first;
            lock (s_warnedUnknownKeys) first = s_warnedUnknownKeys.Add(key);
            if (first) Log.Warning(message);
        }



        // ---------- Persist rules ----------
        sealed class Skip { public static readonly Skip Value = new(); }
        sealed class KeepNull { public static readonly KeepNull Value = new(); }

        static object? PersistValue(PropertyInfo p, object? value, object declaringInstance)
        {
            if (value is null) return KeepNull.Value;

            var t = p.PropertyType;

            // Normalize any "*Path"/ModelPath strings to project-relative for stable scenes.
            if (t == typeof(string))
            {
                if (p.Name.EndsWith("Path", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.Name, "ModelPath", StringComparison.OrdinalIgnoreCase))
                {
                    return MakeAssetRelative((string)value);
                }
                return value;
            }

            // Inspector-wired events: listeners as JSON, targets as hierarchy paths
            if (typeof(Events.EngineEvent).IsAssignableFrom(t))
                return ((Events.EngineEvent)value).ToJson((declaringInstance as Behavior)?.gameObject);

            // Data assets are stored by path and loaded (cached) on restore.
            if (typeof(Data.DataAsset).IsAssignableFrom(t))
                return string.IsNullOrEmpty(((Data.DataAsset)value).AssetPath) ? Skip.Value : ((Data.DataAsset)value).AssetPath;

            // Block engine refs
            if (typeof(GameObject).IsAssignableFrom(t)
             || typeof(Behavior).IsAssignableFrom(t)
             || typeof(Component.Transform).IsAssignableFrom(t))
                return Skip.Value;

            // Simple types
            if (t.IsPrimitive || t.IsEnum ||
                t == typeof(double) || t == typeof(float) || t == typeof(decimal) ||
                t == typeof(Vector3) || IsNumericsVector(t))
                return value;

            // Avalonia.Color -> hex
            if (t == typeof(Color))
                return ColorToHex((Color)value);

            // Material -> DTO
            if (t == typeof(Material))
                return ToDto((Material)value);

            // Texture2D: skip if sibling "<Name>Path" exists; rely on path reload.
            if (t == typeof(Texture2D))
            {
                var decl = p.DeclaringType;
                if (decl != null)
                {
                    var pathProp = decl.GetProperty(p.Name + "Path",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (pathProp != null && pathProp.PropertyType == typeof(string))
                        return Skip.Value; // use *Path; don’t embed pixels
                }
                // no sibling path -> embed to round-trip
                return ToDto((Texture2D)value);
            }

            // Mesh:
            //   * If this component has a ModelPath AND it's non-empty on THIS INSTANCE,
            //     we rebuild from disk on load -> SKIP persisting geometry.
            //   * Otherwise (primitives, custom meshes, or empty ModelPath), we DO persist
            //     preset/kind/geometry so primitives keep their shape.
            if (t == typeof(Mesh))
            {
                var decl = p.DeclaringType;
                if (decl != null)
                {
                    var modelPathProp = decl.GetProperty("ModelPath",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                    if (modelPathProp != null && modelPathProp.PropertyType == typeof(string))
                    {
                        try
                        {
                            var mp = (string?)modelPathProp.GetValue(declaringInstance);
                            if (!string.IsNullOrWhiteSpace(mp))
                                return Skip.Value; // rebuild from ModelPath at load
                        }
                        catch
                        {
                            // if reading ModelPath fails, fall through and persist mesh
                        }
                    }
                }
                // No (usable) ModelPath on this instance -> persist mesh data.
                return ToDto((Mesh)value);
            }

            // Timeline asset (nested tracks/clips; clip paths normalized like other asset paths)
            if (t == typeof(TimelineAsset))
                return PersistTimelineAssetForScene((TimelineAsset)value);

            // Arrays / Lists of simple types or Vector3
            if (t.IsArray)
            {
                var et = t.GetElementType()!;
                return IsSimpleOrVec3(et) ? value : Skip.Value;
            }

            if (t.IsGenericType)
            {
                var genDef = t.GetGenericTypeDefinition();
                var args = t.GetGenericArguments();

                if ((genDef == typeof(List<>) || genDef == typeof(ICollection<>) || genDef == typeof(IEnumerable<>))
                    && args.Length == 1)
                {
                    if (IsSimpleOrVec3(args[0]))
                        return value;
                    if (IsPersistableDto(args[0]))
                        return JsonSerializer.SerializeToElement(value, _json);
                }

                if (genDef == typeof(Dictionary<,>) && args.Length == 2 && args[0] == typeof(string) && IsSimpleOrVec3(args[1]))
                    return value;
            }

            return Skip.Value;
        }

        static JsonElement PersistTimelineAssetForScene(TimelineAsset src)
        {
            var copy = CloneTimelineAssetWithRelativePaths(src);
            return JsonSerializer.SerializeToElement(copy, _json);
        }

        static TimelineAsset CloneTimelineAssetWithRelativePaths(TimelineAsset src)
        {
            var dst = new TimelineAsset
            {
                Name = src.Name,
                Duration = src.Duration,
                Loop = src.Loop,
                Tracks = new List<TimelineTrack>()
            };
            foreach (var tr in src.Tracks)
            {
                var ntr = new TimelineTrack
                {
                    Name = tr.Name,
                    Type = tr.Type,
                    Muted = tr.Muted,
                    Clips = new List<TimelineClip>()
                };
                foreach (var c in tr.Clips)
                {
                    ntr.Clips.Add(new TimelineClip
                    {
                        StartTime = c.StartTime,
                        Duration = c.Duration,
                        BlendIn = c.BlendIn,
                        BlendOut = c.BlendOut,
                        Speed = c.Speed,
                        AssetPath = NormalizeTimelineClipAssetPath(c.AssetPath),
                        TargetName = c.TargetName,
                        EventName = c.EventName,
                        EventData = c.EventData
                    });
                }
                dst.Tracks.Add(ntr);
            }
            return dst;
        }

        static string NormalizeTimelineClipAssetPath(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return "";
            try
            {
                var resolved = ResolveAssetPath(p);
                if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                    return MakeAssetRelative(resolved) ?? p.Replace('\\', '/');
                return MakeAssetRelative(p) ?? p.Replace('\\', '/');
            }
            catch { return p; }
        }


        static bool IsSimpleOrVec3(Type t)
        {
            return t.IsPrimitive || t.IsEnum || t == typeof(string) ||
                   t == typeof(double) || t == typeof(float) || t == typeof(decimal) ||
                   t == typeof(Vector3) || IsNumericsVector(t);
        }

        static bool IsNumericsVector(Type t)
            => t == typeof(SN.Vector2) || t == typeof(SN.Vector3) || t == typeof(SN.Vector4) || t == typeof(SN.Quaternion);

        static bool IsPersistableDto(Type t)
        {
            return t == typeof(Animator.AnimStateDTO)
                || t == typeof(Animator.AnimTransitionDTO);
        }

        static object? ConvertPersisted(object? jsonValue, Type targetType)
        {
            if (jsonValue == null) return null;

            if (typeof(Events.EngineEvent).IsAssignableFrom(targetType))
                return Events.EngineEvent.FromPersisted(jsonValue, targetType);

            if (typeof(Data.DataAsset).IsAssignableFrom(targetType))
            {
                var assetPath = jsonValue is JsonElement dje ? (dje.ValueKind == JsonValueKind.String ? dje.GetString() : null) : jsonValue as string;
                if (string.IsNullOrWhiteSpace(assetPath)) return null;
                var loaded = Data.DataAsset.Load(assetPath);
                return targetType.IsInstanceOfType(loaded) ? loaded : null;
            }

            if (targetType == typeof(Color))
            {
                string? s = null;
                if (jsonValue is string str) s = str;
                else if (jsonValue is JsonElement je && je.ValueKind == JsonValueKind.String) s = je.GetString();
                return HexToColor(s ?? "#FFFFFFFF");
            }

            if (targetType == typeof(Material))
            {
                MaterialDTO? dto = null;
                try
                {
                    if (jsonValue is MaterialDTO dd) dto = dd;
                    else if (jsonValue is JsonElement je) dto = JsonSerializer.Deserialize<MaterialDTO>(je.GetRawText(), _json);
                    else dto = JsonSerializer.Deserialize<MaterialDTO>(JsonSerializer.Serialize(jsonValue, _json), _json);
                }
                catch { }
                return dto == null ? null : FromDto(dto);
            }

            if (targetType == typeof(Texture2D))
            {
                Texture2DDTO? dto = null;
                try
                {
                    if (jsonValue is Texture2DDTO dd) dto = dd;
                    else if (jsonValue is JsonElement je) dto = JsonSerializer.Deserialize<Texture2DDTO>(je.GetRawText(), _json);
                    else dto = JsonSerializer.Deserialize<Texture2DDTO>(JsonSerializer.Serialize(jsonValue, _json), _json);
                }
                catch { }
                return dto == null ? null : FromDto(dto);
            }

            if (targetType == typeof(Mesh))
            {
                MeshDTO? dto = null;
                try
                {
                    if (jsonValue is MeshDTO dd) dto = dd;
                    else if (jsonValue is JsonElement je) dto = JsonSerializer.Deserialize<MeshDTO>(je.GetRawText(), _json);
                    else dto = JsonSerializer.Deserialize<MeshDTO>(JsonSerializer.Serialize(jsonValue, _json), _json);
                }
                catch { }
                return dto == null ? null : FromDto(dto);
            }

            if (targetType == typeof(Vector3))
            {
                if (jsonValue is Vector3 v3) return v3;
                if (jsonValue is JsonElement je && je.ValueKind == JsonValueKind.Array)
                    return JsonSerializer.Deserialize<Vector3>(je.GetRawText(), _json);
            }

            if (IsNumericsVector(targetType))
            {
                if (targetType.IsInstanceOfType(jsonValue)) return jsonValue;
                if (jsonValue is JsonElement je)
                    return JsonSerializer.Deserialize(je.GetRawText(), targetType, _json);
            }

            if (targetType == typeof(TimelineAsset))
            {
                try
                {
                    if (jsonValue is TimelineAsset ta) return ta;
                    if (jsonValue is JsonElement je)
                        return JsonSerializer.Deserialize<TimelineAsset>(je.GetRawText(), _json);
                    var json = JsonSerializer.Serialize(jsonValue, _json);
                    return JsonSerializer.Deserialize<TimelineAsset>(json, _json);
                }
                catch { return null; }
            }

            try
            {
                var t = Nullable.GetUnderlyingType(targetType) ?? targetType;

                // System.Text.Json often surfaces values as JsonElement. Convert.ChangeType(JsonElement, …)
                // throws InvalidCastException (caught below) — spawning many deserialized trees spammed exceptions
                // and stalled the UI / debugger.
                if (jsonValue is JsonElement jeRoot)
                {
                    if (t == typeof(bool))
                    {
                        if (jeRoot.ValueKind == JsonValueKind.True) return true;
                        if (jeRoot.ValueKind == JsonValueKind.False) return false;
                        if (jeRoot.ValueKind == JsonValueKind.String && bool.TryParse(jeRoot.GetString(), out var vb))
                            return vb;
                        if (jeRoot.ValueKind == JsonValueKind.Number && jeRoot.TryGetInt32(out var bi))
                            return bi != 0;
                    }

                    if (t == typeof(string))
                    {
                        return jeRoot.ValueKind switch
                        {
                            JsonValueKind.String => jeRoot.GetString(),
                            JsonValueKind.Number => jeRoot.GetRawText(),
                            JsonValueKind.True => "true",
                            JsonValueKind.False => "false",
                            JsonValueKind.Null => null,
                            _ => jeRoot.ToString()
                        };
                    }

                    if (t.IsArray || (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>)))
                    {
                        try
                        {
                            return JsonSerializer.Deserialize(jeRoot.GetRawText(), targetType, _json);
                        }
                        catch
                        {
                            /* fall through */
                        }
                    }
                }

                if (t.IsEnum)
                {
                    if (jsonValue is string es) return Enum.Parse(t, es, true);
                    if (jsonValue is JsonElement je)
                    {
                        if (je.ValueKind == JsonValueKind.String) return Enum.Parse(t, je.GetString()!, true);
                        if (je.ValueKind == JsonValueKind.Number)
                        {
                            try { return Enum.ToObject(t, je.GetInt64()); }
                            catch { return Enum.ToObject(t, je.GetInt32()); }
                        }
                    }
                }

                if (jsonValue is JsonElement numJe && numJe.ValueKind == JsonValueKind.Number)
                {
                    if (t == typeof(double)) return numJe.GetDouble();
                    if (t == typeof(float)) return (float)numJe.GetDouble();
                    if (t == typeof(int)) return numJe.GetInt32();
                    if (t == typeof(long)) return numJe.GetInt64();
                    if (t == typeof(decimal)) return numJe.GetDecimal();
                    if (t == typeof(byte)) return (byte)numJe.GetInt32();
                    if (t == typeof(short)) return (short)numJe.GetInt32();
                }

                if (jsonValue is JsonElement)
                {
                    try
                    {
                        return JsonSerializer.Deserialize(((JsonElement)jsonValue).GetRawText(), targetType, _json);
                    }
                    catch
                    {
                        /* last resort below */
                    }
                }

                return Convert.ChangeType(jsonValue, t);
            }
            catch
            {
                var json = JsonSerializer.Serialize(jsonValue, _json);
                return JsonSerializer.Deserialize(json, targetType, _json);
            }
        }

        static IEnumerable<PropertyInfo> GetPersistableProps(Type t)
        {
            // DeclaredOnly + walk base types: Type.GetProperties(Public|Instance) without DeclaredOnly is
            // inconsistent for inherited members across runtimes; Behavior.Enabled must always be found
            // so CapsuleCollider, MeshRenderer, etc. round-trip Enabled in scene snapshots.
            //
            // Walk derived → base and skip duplicate property names (e.g. PlanetAtmosphere re-declares
            // [Persist] Enabled alongside Behavior.Enabled) so ToDictionary in RestoreBehavior does not throw.
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var cur = t; cur != null && typeof(Behavior).IsAssignableFrom(cur); cur = cur.BaseType)
            {
                foreach (var p in cur.GetProperties(flags))
                {
                    if (!p.CanRead || !p.CanWrite) continue;
                    if (p.GetIndexParameters().Length > 0) continue;

                    var hasPersist = p.GetCustomAttributes(true).Any(a => a.GetType().Name == "PersistAttribute");
                    var hasDoNot = p.GetCustomAttributes(true).Any(a => a.GetType().Name == "DoNotPersistAttribute");
                    if (hasDoNot) continue;

                    if (hasPersist)
                    {
                        if (!seen.Add(p.Name)) continue;
                        yield return p;
                        continue;
                    }

                    // ---- Back-compat / safety for MeshFilter ----
                    if (t.FullName == "Game_Engine.Core.Component.MeshFilter")
                    {
                        if (p.Name == "Mesh" && p.PropertyType == typeof(Mesh))
                        {
                            if (!seen.Add(p.Name)) continue;
                            yield return p;
                            continue;
                        }

                        if (p.Name == "ModelPath" && p.PropertyType == typeof(string))
                        {
                            if (!seen.Add(p.Name)) continue;
                            yield return p;
                            continue;
                        }
                        if (p.Name == "ModelPartIndex" && (p.PropertyType == typeof(int) || p.PropertyType == typeof(string)))
                        {
                            if (!seen.Add(p.Name)) continue;
                            yield return p;
                            continue;
                        }
                    }
                }
            }
        }


        // ---------------- Color & paths ----------------
        static string ColorToHex(Color c) => string.Format("#{0:X2}{1:X2}{2:X2}{3:X2}", c.A, c.R, c.G, c.B);

        static Color HexToColor(string s)
        {
            s = (s ?? "").Trim();
            if (s.StartsWith("#")) s = s[1..];
            if (s.Length == 6) s = "FF" + s;
            byte a = byte.Parse(s[..2], System.Globalization.NumberStyles.HexNumber);
            byte r = byte.Parse(s.Substring(2, 2), System.Globalization.NumberStyles.HexNumber);
            byte g = byte.Parse(s.Substring(4, 2), System.Globalization.NumberStyles.HexNumber);
            byte b = byte.Parse(s.Substring(6, 2), System.Globalization.NumberStyles.HexNumber);
            return Color.FromArgb(a, r, g, b);
        }

        static string? MakeAssetRelative(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                var full = Path.GetFullPath(path);
                var proj = ProjectService.Current;
                if (proj != null)
                {
                    var root = Path.GetFullPath(proj.RootPath);
                    if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
                        return rel;
                    }
                }

                // Outside the current project: keep the absolute path.
                // Do NOT strip to "Assets/..." — that silently remaps paths from another
                // tree (e.g. a different engine bin/Assets) onto this project's Assets and
                // can load the wrong .terrain.json / texture after play-snapshot restore.
                var norm = full.Replace('\\', '/');

                // Already relative and includes Assets prefix (defensive path normalization).
                var relNorm = path.Replace('\\', '/');
                if (relNorm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                    return relNorm;

                return norm;
            }
            catch { return path; }
        }

        static string? ResolveAssetPath(string? stored)
        {
            if (string.IsNullOrWhiteSpace(stored)) return null;
            try
            {
                if (Path.IsPathRooted(stored))
                {
#if PLAYER
                    // Absolute path from the authoring machine: use the copy packed under Assets.
                    if (!File.Exists(stored))
                        return AssetPathRemap.FindExisting(stored) ?? stored;
#endif
                    return stored;
                }
                var proj = ProjectService.Current;
                if (proj == null) return stored;
                return Path.Combine(proj.RootPath, stored);
            }
            catch { return stored; }
        }

        static string? GuessAssetPathByName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            var proj = ProjectService.Current;
            if (proj == null) return null;
            var assets = proj.AssetsPath;
            if (string.IsNullOrWhiteSpace(assets) || !Directory.Exists(assets)) return null;
            try
            {
                var match = Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), fileName, StringComparison.OrdinalIgnoreCase));
                return match != null ? MakeAssetRelative(match) : null;
            }
            catch { return null; }
        }

        static string? TryResolveTextureFile(string stored)
        {
            if (string.IsNullOrWhiteSpace(stored)) return null;

            var candidates = new List<string?>();
            candidates.Add(ResolveAssetPath(stored));

            if (!Path.IsPathRooted(stored))
            {
                var proj = ProjectService.Current;
                if (proj != null)
                {
                    if (!string.IsNullOrWhiteSpace(proj.AssetsPath))
                        candidates.Add(Path.Combine(proj.AssetsPath, stored));
                    candidates.Add(Path.Combine(proj.RootPath, stored));
                }
            }

            var byName = GuessAssetPathByName(Path.GetFileName(stored));
            if (!string.IsNullOrWhiteSpace(byName))
                candidates.Add(ResolveAssetPath(byName));

            foreach (var c in candidates)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                        return c;
                }
                catch { }
            }
            return null;
        }

        // ---------------- Texture2D DTO ----------------
        sealed class Texture2DDTO
        {
            public string? path { get; set; } // optional project-relative
            public int w { get; set; }
            public int h { get; set; }
            public string? rgba { get; set; } // base64 raw RGBA
        }

        static Texture2DDTO ToDto(Texture2D tex)
        {
            return new Texture2DDTO
            {
                w = tex.Width,
                h = tex.Height,
                rgba = Convert.ToBase64String(tex.Rgba ?? Array.Empty<byte>())
                // path stays null unless Texture2D starts carrying a source path 
            };
        }

        static Texture2D? FromDto(Texture2DDTO d)
        {
            if (!string.IsNullOrWhiteSpace(d.path))
            {
                var abs = ResolveAssetPath(d.path);
                if (!string.IsNullOrWhiteSpace(abs) && File.Exists(abs))
                {
                    try { return Texture2D.FromFile(abs); } catch { }
                }
            }

            try
            {
                var raw = string.IsNullOrWhiteSpace(d.rgba) ? null : Convert.FromBase64String(d.rgba);
                if (raw == null || raw.Length != d.w * d.h * 4) return null;
                return new Texture2D(d.w, d.h, raw);
            }
            catch { return null; }
        }

        // ---------------- Material DTO (asset-ref) ----------------

        // Allow the app to tell us how to load a .material and how to find a material's asset path when saving.
        public static Func<string, Material> ResolveMaterialFromPath;         // abs path -> Material (runtime)
        public static Func<Material, string> GetMaterialAssetPath;            // Material -> abs or rel path
        private const BindingFlags BF =
             BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        sealed class MaterialDTO
        {
            public string? tint { get; set; }           // "#AARRGGBB"
            public float metallic { get; set; }
            public float smoothness { get; set; }
            public bool transparent { get; set; }

            // Path to the .material file (project-relative)
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? texturePath { get; set; }

            // Texture slot paths — only emitted when no .material file is found.
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public List<MatSlotDTO>? textures { get; set; }
        }


        sealed class MatSlotDTO
        {
            public string? name { get; set; }
            public string? usage { get; set; }
            public int faceMask { get; set; }
            public string? path { get; set; }
            public Texture2DDTO? inline { get; set; }
        }

        static string? FindMaterialAssetPath(Material m)
        {
            // Try common property names on Material (AssetPath/MaterialPath/SourcePath/Path)
            const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            try
            {
                var t = m.GetType();
                foreach (var n in new[] { "AssetPath", "MaterialPath", "SourcePath", "Path" })
                {
                    var p = t.GetProperty(n, BF);
                    if (p != null && p.PropertyType == typeof(string))
                    {
                        var v = p.GetValue(m) as string;
                        if (!string.IsNullOrWhiteSpace(v)) return MakeAssetRelative(ResolveAssetPath(v) ?? v);
                    }
                }
            }
            catch { }

            // Guess by name: <Name>.material anywhere under Assets
            try
            {
                var nm = m.Name;
                if (!string.IsNullOrWhiteSpace(nm))
                {
                    var guess = GuessAssetPathByName(nm.EndsWith(".material", StringComparison.OrdinalIgnoreCase)
                                                     ? nm
                                                     : (nm + ".material"));
                    if (!string.IsNullOrWhiteSpace(guess)) return guess;
                }
            }
            catch { }

            return null;
        }


        static MaterialDTO ToDto(Material m)
        {
            var dto = new MaterialDTO
            {
                // keep these lightweight scalars for convenience/back-compat
                tint = ColorToHex(m.Tint),
                metallic = m.Metallic,
                smoothness = m.Smoothness,
                textures = null
            };

            // Persist the Transparent flag
            dto.transparent = m.Transparent;

            // point to the .material file if we can find it
            var matRel = FindMaterialAssetPath(m);
            if (!string.IsNullOrWhiteSpace(matRel))
                dto.texturePath = matRel;
            else
                dto.texturePath = null;

            // If no .material file, save texture slot paths so they survive save/load
            if (string.IsNullOrWhiteSpace(dto.texturePath) && m.Textures != null && m.Textures.Count > 0)
            {
                var slots = new List<MatSlotDTO>();
                foreach (var raw in m.Textures)
                {
                    string? path = null;
                    string? usage = null;
                    int faceMask = -1;

                    if (raw is RuntimeTexSlot rts)
                    {
                        path = rts.SourcePath;
                        usage = rts.Usage;
                        faceMask = rts.FaceMask;
                    }
                    else if (raw is MaterialTexture mtex)
                    {
                        path = mtex.SourcePath;
                        usage = mtex.Usage.ToString();
                        faceMask = (int)mtex.FaceMask;
                    }

                    if (!string.IsNullOrWhiteSpace(path))
                        slots.Add(new MatSlotDTO { usage = usage, path = path, faceMask = faceMask });
                }
                if (slots.Count > 0) dto.textures = slots;
            }

            return dto;
        }


        static Material FromDto(MaterialDTO d)
        {
            // Try to load from the saved .material path (source of truth)
            if (!string.IsNullOrWhiteSpace(d.texturePath))
            {
                try
                {
                    var abs = ResolveAssetPath(d.texturePath) ?? d.texturePath;
                    if (!string.IsNullOrWhiteSpace(abs) && File.Exists(abs))
                    {
                        // Host-provided loader first (recommended; prints your MatTrace logs, etc.)
                        if (ResolveMaterialFromPath != null)
                        {
                            try
                            {
                                var loaded = ResolveMaterialFromPath(abs);
                                if (loaded != null) return loaded;
                            }
                            catch { /* fall through */ }
                        }

                        // Try MaterialRuntimeBuilder.* via reflection (Load/FromFile/Build/TryLoad)
                        try
                        {
                            var asm = typeof(Material).Assembly;
                            var t = asm.GetType("Game_Engine.Core.MaterialRuntimeBuilder")
                                 ?? asm.GetTypes().FirstOrDefault(tt =>
                                        string.Equals(tt.Name, "MaterialRuntimeBuilder", StringComparison.Ordinal));

                            if (t != null)
                            {
                                var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

                                // Prefer a (string)->Material
                                var mLoad = t.GetMethod("Load", flags, null, new[] { typeof(string) }, null)
                                         ?? t.GetMethod("FromFile", flags, null, new[] { typeof(string) }, null);

                                if (mLoad != null)
                                {
                                    var res = mLoad.Invoke(null, new object[] { abs });
                                    if (res is Material mRet) return mRet;
                                }

                                // Accept a (Material,string) builder that fills in-place
                                var mBuild = t.GetMethod("Build", flags, null, new[] { typeof(Material), typeof(string) }, null)
                                           ?? t.GetMethod("TryLoad", flags, null, new[] { typeof(Material), typeof(string) }, null);
                                if (mBuild != null)
                                {
                                    var baseMat = new Material();
                                    mBuild.Invoke(null, new object[] { baseMat, abs });
                                    return baseMat;
                                }
                            }
                        }
                        catch { /* fall through */ }

                        // Minimal JSON fallback — recognizes your current .material schema.
                        try
                        {
                            return MinimalLoadMaterialAsset(abs);
                        }
                        catch { /* fall through */ }
                    }
                }
                catch { /* fall through */ }
            }

            // Scalar-only fallback (if no path or load failed)
            var col = string.IsNullOrWhiteSpace(d.tint) ? Colors.White : HexToColor(d.tint);
            var mat = new Material { Metallic = d.metallic, Smoothness = d.smoothness, Transparent = d.transparent };
            try
            {
                var pBase = mat.GetType().GetProperty("BaseColor", BF);
                if (pBase != null && pBase.PropertyType == typeof(Color)) pBase.SetValue(mat, col, null);
                else
                {
                    var pTint = mat.GetType().GetProperty("Tint", BF);
                    if (pTint != null && pTint.PropertyType == typeof(Color)) pTint.SetValue(mat, col, null);
                }
            }
            catch { }

            // Reload texture slots from saved paths (when no .material file).
            //    Always add the slot even when the texture file can't be loaded right now —
            //    preserving SourcePath lets MaterialRebind retry on later frames.
            if (d.textures != null)
            {
                foreach (var slotDto in d.textures)
                {
                    if (string.IsNullOrWhiteSpace(slotDto.path)) continue;

                    Texture2D t2 = null;
                    try
                    {
                        var absT = ResolveAssetPath(slotDto.path) ?? slotDto.path;
                        if (!string.IsNullOrWhiteSpace(absT) && File.Exists(absT))
                            t2 = Texture2D.FromFile(absT);
                    }
                    catch { /* deferred retry via MaterialRebind */ }

                    mat.Textures.Add(new RuntimeTexSlot
                    {
                        Texture = t2,
                        Usage = slotDto.usage ?? "Albedo",
                        FaceMask = slotDto.faceMask,
                        SourcePath = slotDto.path
                    });
                }
            }

            if (ProjectService.Current != null)
            {
                MaterialUtil.TryBindColAlphaSiblingMaps(mat, ProjectService.Current.RootPath);
                MaterialUtil.EnsureOpaqueFoliageCutout(mat);
            }

            return mat;

            // ---- local helpers (C# 7.3-friendly) ---------------------------------
            Material MinimalLoadMaterialAsset(string absPath)
            {
                var json = File.ReadAllText(absPath);
                using (var doc = JsonDocument.Parse(json))
                {
                    var root = doc.RootElement;
                    var m = new Material();

                    // param.{Tint | Tint(hex) | Metallic | Roughness | Transparent | AlphaCutoff}
                    JsonElement param;
                    if (root.TryGetProperty("param", out param) && param.ValueKind == JsonValueKind.Object)
                    {
                        string tintHex = null;
                        JsonElement je;
                        if (param.TryGetProperty("Tint", out je) && je.ValueKind == JsonValueKind.String) tintHex = je.GetString();
                        else if (param.TryGetProperty("Tint(hex)", out je) && je.ValueKind == JsonValueKind.String) tintHex = je.GetString();

                        if (!string.IsNullOrWhiteSpace(tintHex))
                        {
                            try
                            {
                                var c = HexToColor(tintHex);
                                var pBase = m.GetType().GetProperty("BaseColor", BF);
                                if (pBase != null && pBase.PropertyType == typeof(Color)) pBase.SetValue(m, c, null);
                            }
                            catch { }
                        }

                        if (param.TryGetProperty("Metallic", out je) && je.ValueKind == JsonValueKind.Number)
                            m.Metallic = (float)je.GetDouble();
                        if (param.TryGetProperty("Roughness", out je) && je.ValueKind == JsonValueKind.Number)
                            m.Roughness = (float)je.GetDouble();
                        if (param.TryGetProperty("Transparent", out je) && je.ValueKind == JsonValueKind.True)
                            m.Transparent = true;
                        if (param.TryGetProperty("AlphaCutoff", out je) && je.ValueKind == JsonValueKind.Number)
                            m.AlphaCutoff = (float)je.GetDouble();
                        if (param.TryGetProperty("LumaClip", out je) && je.ValueKind == JsonValueKind.Number)
                            m.LumaClip = (float)je.GetDouble();
                    }

                    // textures (flat) or textures.obj { Albedo/Roughness/Metallic/AmbientOcclusion/Emissive/Opacity/Normal/Specular: "path" }
                    JsonElement tex;
                    if ((root.TryGetProperty("textures", out tex) || root.TryGetProperty("Textures", out tex)) && tex.ValueKind == JsonValueKind.Object)
                    {
                        var obj = tex;
                        JsonElement inner;
                        if (tex.TryGetProperty("obj", out inner) && inner.ValueKind == JsonValueKind.Object) obj = inner;

                        foreach (var kv in obj.EnumerateObject())
                        {
                            if (kv.Value.ValueKind != JsonValueKind.String) continue;
                            var rel = kv.Value.GetString();
                            var absT = ResolveAssetPath(rel) ?? rel;
                            if (string.IsNullOrWhiteSpace(absT) || !File.Exists(absT)) continue;

                            Texture2D t2 = null;
                            try { t2 = Texture2D.FromFile(absT); }
                            catch (Exception ex) { Log.Warning($"[SceneSerialization] Failed to load texture '{absT}': {ex.Message}"); }
                            if (t2 == null) continue;

                            m.Textures.Add(new RuntimeTexSlot
                            {
                                Texture = t2,
                                Usage = kv.Name,
                                FaceMask = -1,
                                SourcePath = rel   // preserve for scene re-serialization
                            });
                        }
                    }

                    if (string.IsNullOrWhiteSpace(m.Name))
                        m.Name = Path.GetFileNameWithoutExtension(absPath);

                    if (ProjectService.Current != null)
                        MaterialUtil.TryBindColAlphaSiblingMaps(m, ProjectService.Current.RootPath);
                    MaterialUtil.EnsureOpaqueFoliageCutout(m);
                    return m;
                }
            }
        }



        // ---------------- Mesh DTO ----------------
        sealed class MeshDTO
        {
            // metadata (for readability)
            public string? preset { get; set; }   // "Cube" | "Quad" | "Plane"
            public string? kind { get; set; }     // "Generic" | "Sphere" | "Cylinder" | "Cone"
            public int tessA { get; set; }
            public int tessB { get; set; }

            // geometry (present for generic/explicit meshes)
            public float[]? v { get; set; }   // x,y,z,...
            public float[]? n { get; set; }   // x,y,z,...
            public float[]? uv { get; set; }  // u,v,...
            public int[]? tri { get; set; }
            public int[]? line { get; set; }
        }

        struct Prim
        {
            public Prim(string name, Func<Mesh> f) { Name = name; Factory = f; }
            public string Name;
            public Func<Mesh> Factory;
        }

        static readonly Prim[] _prims = new Prim[]
        {
            new Prim("Cube",     () => Mesh.CreateCube(1f)),
            new Prim("Quad",     () => Mesh.CreateQuad(1f, 1f)),
            new Prim("Plane",    () => Mesh.CreatePlane(2f, 2f, 16, 16)),
            new Prim("Sphere",   () => Mesh.CreateUvSphere(24, 16, 0.5f)),
            new Prim("Cylinder", () => Mesh.CreateCylinder(24, 0.5f, 1f, true)),
            new Prim("Cone",     () => Mesh.CreateCone(24, 0.5f, 1f, true)),
        };

        static string? RecognizePreset(Mesh m)
        {
            for (int i = 0; i < _prims.Length; i++)
            {
                var s = _prims[i].Factory();
                if (s == null) continue;
                bool match = s.Vertices.Length == m.Vertices.Length
                             && s.TriIndices.Length == m.TriIndices.Length
                             && s.LineIndices.Length == m.LineIndices.Length;
                if (match && (_prims[i].Name == "Cube" || _prims[i].Name == "Quad" || _prims[i].Name == "Plane"))
                    return _prims[i].Name;
            }
            return null;
        }

        static MeshDTO ToDto(Mesh m)
        {
            var preset = RecognizePreset(m);
            if (!string.IsNullOrWhiteSpace(preset))
            {
                return new MeshDTO
                {
                    preset = preset,
                    kind = MeshKind.Generic.ToString()
                };
            }

            if (m.Kind != MeshKind.Generic)
            {
                return new MeshDTO
                {
                    kind = m.Kind.ToString(),
                    tessA = m.TessA,
                    tessB = m.TessB
                };
            }

            var flatV = new float[m.Vertices.Length * 3];
            for (int i = 0, j = 0; i < m.Vertices.Length; i++)
            {
                var p = m.Vertices[i];
                flatV[j++] = p.X; flatV[j++] = p.Y; flatV[j++] = p.Z;
            }

            float[]? flatN = null;
            if (m.Normals != null && m.Normals.Length > 0)
            {
                flatN = new float[m.Normals.Length * 3];
                for (int i = 0, j = 0; i < m.Normals.Length; i++)
                {
                    var n = m.Normals[i];
                    flatN[j++] = n.X; flatN[j++] = n.Y; flatN[j++] = n.Z;
                }
            }

            float[]? flatUv = null;
            if (m.UVs != null && m.UVs.Length > 0)
            {
                flatUv = new float[m.UVs.Length * 2];
                for (int i = 0, j = 0; i < m.UVs.Length; i++)
                {
                    var uv = m.UVs[i];
                    flatUv[j++] = uv.X;
                    flatUv[j++] = uv.Y;
                }
            }

            return new MeshDTO
            {
                kind = MeshKind.Generic.ToString(),
                v = flatV,
                n = flatN,
                uv = flatUv,
                tri = m.TriIndices ?? Array.Empty<int>(),
                line = m.LineIndices ?? Array.Empty<int>()
            };
        }

        static Mesh FromDto(MeshDTO d)
        {
            if (!string.IsNullOrWhiteSpace(d.preset))
            {
                switch (d.preset)
                {
                    case "Cube": return Mesh.CreateCube(1f);
                    case "Quad": return Mesh.CreateQuad(1f, 1f);
                    case "Plane": return Mesh.CreatePlane(2f, 2f, 16, 16);
                }
            }

            if (!string.IsNullOrWhiteSpace(d.kind) &&
                Enum.TryParse<MeshKind>(d.kind, true, out var mk) &&
                mk != MeshKind.Generic)
            {
                switch (mk)
                {
                    case MeshKind.Sphere: return Mesh.CreateUvSphere(Math.Max(3, d.tessA), Math.Max(2, d.tessB), 0.5f);
                    case MeshKind.Cylinder: return Mesh.CreateCylinder(Math.Max(3, d.tessA), 0.5f, 1f, true);
                    case MeshKind.Cone: return Mesh.CreateCone(Math.Max(3, d.tessA), 0.5f, 1f, true);
                }
            }

            if (d.v == null || d.tri == null)
                throw new InvalidDataException("Mesh DTO missing vertices or triangles.");

            var verts = new SN.Vector3[d.v.Length / 3];
            for (int i = 0, j = 0; i < verts.Length; i++)
                verts[i] = new SN.Vector3(d.v[j++], d.v[j++], d.v[j++]);

            SN.Vector3[]? norms = null;
            if (d.n != null && d.n.Length > 0)
            {
                norms = new SN.Vector3[d.n.Length / 3];
                for (int i = 0, j = 0; i < norms.Length; i++)
                    norms[i] = new SN.Vector3(d.n[j++], d.n[j++], d.n[j++]);
            }

            SN.Vector2[]? uvs = null;
            if (d.uv != null && d.uv.Length >= 2)
            {
                uvs = new SN.Vector2[d.uv.Length / 2];
                for (int i = 0, j = 0; i < uvs.Length; i++)
                    uvs[i] = new SN.Vector2(d.uv[j++], d.uv[j++]);
            }

            var mesh = new Mesh(verts, d.line ?? Array.Empty<int>(), d.tri)
            {
                Kind = MeshKind.Generic,
                Normals = norms,
                UVs = uvs
            };
            return mesh;
        }
    }

    // ---------------- Converters & root DTOs ----------------
    public sealed class CoreVector3Converter : JsonConverter<Vector3>
    {
        public override Vector3 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
                throw new JsonException("Vector3 must be [x,y,z].");

            reader.Read(); double x = reader.GetDouble();
            reader.Read(); double y = reader.GetDouble();
            reader.Read(); double z = reader.GetDouble();
            reader.Read(); // EndArray
            return new Vector3(x, y, z);
        }

        public override void Write(Utf8JsonWriter writer, Vector3 value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(value.X);
            writer.WriteNumberValue(value.Y);
            writer.WriteNumberValue(value.Z);
            writer.WriteEndArray();
        }
    }

    /// <summary>
    /// System.Numerics vectors as <c>[x,y,...]</c>. Reading also accepts <c>{"x":..,"y":..}</c> objects
    /// (any casing, missing members = 0) and <c>{}</c>/<c>null</c>, which older engine versions wrote.
    /// </summary>
    public abstract class NumericsVectorConverter<T> : JsonConverter<T> where T : struct
    {
        static readonly string[] s_names = { "x", "y", "z", "w" };

        protected abstract int Count { get; }
        protected abstract T Create(ReadOnlySpan<float> c);
        protected abstract void Components(T value, Span<float> c);

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            Span<float> c = stackalloc float[4];
            c.Clear();
            switch (reader.TokenType)
            {
                case JsonTokenType.Null:
                    return default;
                case JsonTokenType.StartArray:
                    for (int i = 0; reader.Read() && reader.TokenType != JsonTokenType.EndArray; i++)
                    {
                        float v = ReadFloat(ref reader);
                        if (i < Count) c[i] = v;
                    }
                    return Create(c[..Count]);
                case JsonTokenType.StartObject:
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
                        var name = reader.GetString();
                        reader.Read();
                        int idx = Array.FindIndex(s_names, n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0 && idx < Count && reader.TokenType is JsonTokenType.Number or JsonTokenType.String)
                            c[idx] = ReadFloat(ref reader);
                        else
                            reader.Skip();
                    }
                    return Create(c[..Count]);
                default:
                    throw new JsonException($"{typeof(T).Name} must be an array of {Count} numbers.");
            }
        }

        static float ReadFloat(ref Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.Number) return reader.GetSingle();
            if (reader.TokenType == JsonTokenType.String
                && float.TryParse(reader.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f))
                return f;
            throw new JsonException($"{typeof(T).Name} components must be numbers.");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            Span<float> c = stackalloc float[4];
            Components(value, c);
            writer.WriteStartArray();
            for (int i = 0; i < Count; i++) writer.WriteNumberValue(c[i]);
            writer.WriteEndArray();
        }
    }

    public sealed class NumericsVector2Converter : NumericsVectorConverter<SN.Vector2>
    {
        protected override int Count => 2;
        protected override SN.Vector2 Create(ReadOnlySpan<float> c) => new(c[0], c[1]);
        protected override void Components(SN.Vector2 v, Span<float> c) { c[0] = v.X; c[1] = v.Y; }
    }

    public sealed class NumericsVector3Converter : NumericsVectorConverter<SN.Vector3>
    {
        protected override int Count => 3;
        protected override SN.Vector3 Create(ReadOnlySpan<float> c) => new(c[0], c[1], c[2]);
        protected override void Components(SN.Vector3 v, Span<float> c) { c[0] = v.X; c[1] = v.Y; c[2] = v.Z; }
    }

    public sealed class NumericsVector4Converter : NumericsVectorConverter<SN.Vector4>
    {
        protected override int Count => 4;
        protected override SN.Vector4 Create(ReadOnlySpan<float> c) => new(c[0], c[1], c[2], c[3]);
        protected override void Components(SN.Vector4 v, Span<float> c) { c[0] = v.X; c[1] = v.Y; c[2] = v.Z; c[3] = v.W; }
    }

    public sealed class NumericsQuaternionConverter : NumericsVectorConverter<SN.Quaternion>
    {
        protected override int Count => 4;
        protected override SN.Quaternion Create(ReadOnlySpan<float> c) => new(c[0], c[1], c[2], c[3]);
        protected override void Components(SN.Quaternion q, Span<float> c) { c[0] = q.X; c[1] = q.Y; c[2] = q.Z; c[3] = q.W; }
    }

    public sealed class TypeNameHandlingConverter : JsonConverter<Type>
    {
        public override Type? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var name = reader.GetString();
            return SceneSerialization.ResolveType(name);
        }

        public override void Write(Utf8JsonWriter writer, Type value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.AssemblyQualifiedName);
        }
    }

    public class SceneDTO
    {
        public int Version { get; set; }
        public List<GameObjectDTO> Root { get; set; } = new();
    }

    public class GameObjectDTO
    {
        public string? Name { get; set; }
        public bool? Enabled { get; set; }
        public string? Tag { get; set; }
        public int? Layer { get; set; }
        public TransformDTO? Transform { get; set; }
        public List<BehaviorDTO>? Behaviors { get; set; }
        public List<GameObjectDTO>? Children { get; set; }
        public string? PrefabId { get; set; }
        public string? PrefabPath { get; set; }
        public Dictionary<string, string>? PrefabOverrides { get; set; }
    }

    public class TransformDTO
    {
        public Vector3 LocalPosition { get; set; }
        public Vector3 LocalRotationEuler { get; set; }
        public Vector3 LocalScale { get; set; }
    }

    public class BehaviorDTO
    {
        public string? Type { get; set; }
        public Dictionary<string, object?>? Properties { get; set; }
    }
}