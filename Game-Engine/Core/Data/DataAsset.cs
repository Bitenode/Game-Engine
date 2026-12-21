#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Avalonia.Media;

namespace Game_Engine.Core.Data
{
    /// <summary>
    /// Base class for project data files (ScriptableObject-style). Subclass it in a script, add public
    /// properties or fields, then create instances from Project panel → <b>+</b> → <i>New Data Asset…</i>.
    /// Saved as JSON <c>.asset</c>: <c>{"$type": "Namespace.Type", "Field": value, ...}</c>.
    /// Load at runtime with <see cref="Load{T}(string)"/> using a project-relative path such as
    /// <c>Assets/Data/Sword.asset</c>; instances are cached per file.
    /// Members marked <see cref="DoNotPersistAttribute"/> or <see cref="JsonIgnoreAttribute"/> are not saved.
    /// </summary>
    public abstract class DataAsset
    {
        public const string Extension = ".asset";
        public const string TypeKey = "$type";

        /// <summary>Project-relative path (<c>/</c> separators) this instance was loaded from or saved to.</summary>
        [JsonIgnore, DoNotPersist, HideInInspector]
        public string? AssetPath { get; internal set; }

        /// <summary>File name without extension.</summary>
        [JsonIgnore, DoNotPersist, HideInInspector]
        public string AssetName => string.IsNullOrEmpty(AssetPath) ? GetType().Name : Path.GetFileNameWithoutExtension(AssetPath);

        /// <summary>Called after the fields were read from disk (also after an in-place reload).</summary>
        protected virtual void OnLoaded() { }

        // ---------------------------------------------------------------- members

        /// <summary>A serialized property or field of a data asset type.</summary>
        public sealed class Member
        {
            public MemberInfo Info { get; }
            public string Name => Info.Name;
            public Type Type { get; }
            public Member(MemberInfo info)
            {
                Info = info;
                Type = info is PropertyInfo p ? p.PropertyType : ((FieldInfo)info).FieldType;
            }
            public object? Get(object target) => Info is PropertyInfo p ? p.GetValue(target) : ((FieldInfo)Info).GetValue(target);
            public void Set(object target, object? value)
            {
                if (Info is PropertyInfo p) p.SetValue(target, value);
                else ((FieldInfo)Info).SetValue(target, value);
            }
            public T? Attribute<T>() where T : Attribute => Info.GetCustomAttribute<T>(true);
        }

        static readonly Dictionary<Type, List<Member>> s_members = new();

        /// <summary>Public read/write properties and public fields that are saved, base-class members first.</summary>
        public static IReadOnlyList<Member> GetMembers(Type type)
        {
            lock (s_members)
            {
                if (s_members.TryGetValue(type, out var cached)) return cached;
                var chain = new List<Type>();
                for (var t = type; t != null && t != typeof(DataAsset) && t != typeof(object); t = t.BaseType)
                    chain.Insert(0, t);

                var list = new List<Member>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
                foreach (var t in chain)
                {
                    foreach (var m in t.GetMembers(flags).OrderBy(m => m.MetadataToken))
                    {
                        if (m is PropertyInfo p)
                        {
                            if (!p.CanRead || !p.CanWrite || p.GetIndexParameters().Length > 0) continue;
                            if (p.SetMethod == null || !p.SetMethod.IsPublic) continue;
                        }
                        else if (m is FieldInfo f)
                        {
                            if (f.IsInitOnly || f.IsLiteral) continue;
                        }
                        else continue;
                        if (m.IsDefined(typeof(DoNotPersistAttribute), true) || m.IsDefined(typeof(JsonIgnoreAttribute), true)) continue;
                        if (!seen.Add(m.Name)) continue;
                        list.Add(new Member(m));
                    }
                }
                s_members[type] = list;
                return list;
            }
        }

        // ---------------------------------------------------------------- JSON

        static JsonSerializerOptions? s_options;

        /// <summary>Options used for member values (indented, enums as names, colors as <c>#AARRGGBB</c>, fields included).</summary>
        public static JsonSerializerOptions JsonOptions => s_options ??= new JsonSerializerOptions
        {
            WriteIndented = true,
            IncludeFields = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters =
            {
                new JsonStringEnumConverter(),
                new ColorHexConverter(),
                new CoreVector3Converter()
            }
        };

        /// <summary>JSON text for <paramref name="asset"/>, starting with <c>"$type"</c>.</summary>
        public static string Serialize(DataAsset asset)
        {
            var obj = new JsonObject { [TypeKey] = asset.GetType().FullName };
            foreach (var m in GetMembers(asset.GetType()))
            {
                try { obj[m.Name] = JsonSerializer.SerializeToNode(m.Get(asset), m.Type, JsonOptions); }
                catch (Exception ex) { Log.Warning($"[DataAsset] Skipped '{m.Name}' on {asset.GetType().Name}: {ex.Message}"); }
            }
            return obj.ToJsonString(JsonOptions);
        }

        /// <summary>Create an instance from JSON text. Null when the <c>$type</c> cannot be resolved.</summary>
        public static DataAsset? Deserialize(string json, Type? expected = null)
        {
            var node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            if (node == null) return null;
            var typeName = node[TypeKey]?.GetValue<string>();
            var type = ResolveType(typeName) ?? expected;
            if (type == null || type.IsAbstract || !typeof(DataAsset).IsAssignableFrom(type))
            {
                Log.Warning($"[DataAsset] Unknown data asset type '{typeName}'. Compile the script that defines it.");
                return null;
            }
            var asset = (DataAsset)Activator.CreateInstance(type, nonPublic: true)!;
            Populate(asset, node);
            return asset;
        }

        /// <summary>Overwrite <paramref name="asset"/>'s members from JSON (unknown keys ignored).</summary>
        public static void Populate(DataAsset asset, string json)
        {
            if (JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is JsonObject node)
                Populate(asset, node);
        }

        static void Populate(DataAsset asset, JsonObject node)
        {
            var byName = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in node) byName[kv.Key] = kv.Value;
            foreach (var m in GetMembers(asset.GetType()))
            {
                if (!byName.TryGetValue(m.Name, out var valueNode)) continue;
                try { m.Set(asset, valueNode == null ? null : valueNode.Deserialize(m.Type, JsonOptions)); }
                catch (Exception ex) { Log.Warning($"[DataAsset] Could not read '{m.Name}' of {asset.GetType().Name}: {ex.Message}"); }
            }
            try { asset.OnLoaded(); }
            catch (Exception ex) { Log.Warning($"[DataAsset] OnLoaded failed for {asset.GetType().Name}: {ex.Message}"); }
        }

        // ---------------------------------------------------------------- load / save

        sealed class CacheEntry
        {
            public DataAsset Asset = null!;
            public DateTime WriteUtc;
        }

        static readonly Dictionary<string, CacheEntry> s_cache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Load (cached) a data asset. <paramref name="path"/> may be project-relative (<c>Assets/Data/x.asset</c>),
        /// Assets-relative or absolute. Returns null when the file is missing or is not a <typeparamref name="T"/>.
        /// A file changed on disk is re-read into the same instance.
        /// </summary>
        public static T? Load<T>(string path) where T : DataAsset => Load(path, typeof(T)) as T;

        /// <summary>Untyped <see cref="Load{T}(string)"/>.</summary>
        public static DataAsset? Load(string path) => Load(path, null);

        static DataAsset? Load(string path, Type? expected)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var abs = ResolvePath(path);
            if (abs == null)
            {
                Log.Warning($"[DataAsset] '{path}' was not found.");
                return null;
            }

            lock (s_cache)
            {
                DateTime stamp;
                try { stamp = File.GetLastWriteTimeUtc(abs); } catch { stamp = DateTime.MinValue; }

                if (s_cache.TryGetValue(abs, out var entry))
                {
                    if (entry.WriteUtc != stamp)
                    {
                        try
                        {
                            Populate(entry.Asset, File.ReadAllText(abs));
                            entry.WriteUtc = stamp;
                        }
                        catch (Exception ex) { Log.Warning($"[DataAsset] Reload of '{path}' failed: {ex.Message}"); }
                    }
                    return expected == null || expected.IsInstanceOfType(entry.Asset) ? entry.Asset : null;
                }

                DataAsset? asset;
                try { asset = Deserialize(File.ReadAllText(abs), expected); }
                catch (Exception ex)
                {
                    Log.Warning($"[DataAsset] Could not read '{path}': {ex.Message}");
                    return null;
                }
                if (asset == null) return null;
                asset.AssetPath = ToProjectRelative(abs);
                s_cache[abs] = new CacheEntry { Asset = asset, WriteUtc = stamp };
                return expected == null || expected.IsInstanceOfType(asset) ? asset : null;
            }
        }

        /// <summary>
        /// Write <paramref name="asset"/> to <paramref name="path"/> (or its <see cref="AssetPath"/>) and make it the
        /// cached instance for that file.
        /// </summary>
        public static void Save(DataAsset asset, string? path = null)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            var target = path ?? asset.AssetPath ?? throw new InvalidOperationException("Data asset has no path.");
            var abs = Path.IsPathRooted(target) ? Path.GetFullPath(target) : ResolveForWrite(target);
            IO.AtomicFile.WriteAllTextAtomic(abs, Serialize(asset), keepBackup: false);
            asset.AssetPath = ToProjectRelative(abs);
            lock (s_cache)
            {
                DateTime stamp;
                try { stamp = File.GetLastWriteTimeUtc(abs); } catch { stamp = DateTime.MinValue; }
                s_cache[abs] = new CacheEntry { Asset = asset, WriteUtc = stamp };
            }
        }

        /// <summary>Create a new asset file of <paramref name="type"/> with default values.</summary>
        public static DataAsset CreateAsset(Type type, string path)
        {
            if (type == null || type.IsAbstract || !typeof(DataAsset).IsAssignableFrom(type))
                throw new ArgumentException("Not a concrete DataAsset type.", nameof(type));
            var asset = (DataAsset)Activator.CreateInstance(type, nonPublic: true)!;
            Save(asset, path);
            return asset;
        }

        /// <summary>Forget every cached instance.</summary>
        public static void ClearCache()
        {
            lock (s_cache) s_cache.Clear();
        }

        /// <summary>Forget the cached instance for one file (next load re-reads it).</summary>
        public static void Invalidate(string path)
        {
            var abs = ResolvePath(path) ?? (Path.IsPathRooted(path) ? Path.GetFullPath(path) : null);
            if (abs == null) return;
            lock (s_cache) s_cache.Remove(abs);
        }

        internal static void OnAssetMoved(string srcAbs, string dstAbs)
        {
            lock (s_cache)
            {
                var forms = Assets.AssetReferenceRewriter.BuildForms(srcAbs, dstAbs, null);
                foreach (var key in s_cache.Keys.ToList())
                {
                    if (!Assets.AssetReferenceRewriter.TryRemap(key, forms, out var moved)) continue;
                    var entry = s_cache[key];
                    s_cache.Remove(key);
                    entry.Asset.AssetPath = ToProjectRelative(moved);
                    s_cache[Path.GetFullPath(moved)] = entry;
                }
            }
        }

        // ---------------------------------------------------------------- types

        /// <summary>
        /// Concrete <see cref="DataAsset"/> types in loaded assemblies, including compiled project scripts
        /// (the newest script compile wins over older ones with the same full name).
        /// </summary>
        public static List<Type> FindDataAssetTypes()
        {
            var byName = new Dictionary<string, Type>(StringComparer.Ordinal);
            var latest = ScriptTypeReload.LatestEditorScripts;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }
                catch { continue; }
                bool isScripts = (asm.GetName().Name ?? "").StartsWith("EditorScripts_", StringComparison.OrdinalIgnoreCase);
                if (isScripts && latest != null && asm != latest) continue;
                foreach (var t in types)
                {
                    if (t == null || !t.IsClass || t.IsAbstract || t.IsGenericTypeDefinition) continue;
                    if (!typeof(DataAsset).IsAssignableFrom(t)) continue;
                    if (t.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes) == null) continue;
                    var key = t.FullName ?? t.Name;
                    if (!byName.ContainsKey(key) || isScripts) byName[key] = t;
                }
            }
            return byName.Values.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Resolve a saved <c>$type</c> name, preferring the newest compiled scripts.</summary>
        public static Type? ResolveType(string? fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return null;
            Type? t = null;
            try { t = ScriptTypeReload.TryResolveLatestType(fullName); } catch { }
            t ??= ScriptTypeReload.FindPlayerScriptType(fullName);
            if (t != null) return t;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var hit = asm.GetType(fullName, throwOnError: false);
                    if (hit != null) return hit;
                }
                catch { }
            }
            return null;
        }

        /// <summary>The <c>$type</c> stored in an asset file without creating it (Inspector headers).</summary>
        public static string? PeekTypeName(string absPath)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(absPath));
                return doc.RootElement.TryGetProperty(TypeKey, out var t) ? t.GetString() : null;
            }
            catch { return null; }
        }

        // ---------------------------------------------------------------- paths

        static string? ResolvePath(string path)
        {
            var p = path.Trim();
            var proj = ProjectService.Current;
            if (Path.IsPathRooted(p))
                return File.Exists(p) ? Path.GetFullPath(p) : AssetPathRemap.FindExisting(p);
            if (proj != null)
            {
                var fromRoot = Path.GetFullPath(Path.Combine(proj.RootPath, p));
                if (File.Exists(fromRoot)) return fromRoot;
                var fromAssets = Path.GetFullPath(Path.Combine(proj.AssetsPath, p));
                if (File.Exists(fromAssets)) return fromAssets;
            }
            return AssetPathRemap.FindExisting(p);
        }

        static string ResolveForWrite(string relative)
        {
            var proj = ProjectService.Current ?? throw new InvalidOperationException("No project is open.");
            return Path.GetFullPath(Path.Combine(proj.RootPath, relative));
        }

        static string ToProjectRelative(string abs)
        {
            var root = ProjectService.Current?.RootPath;
            if (string.IsNullOrWhiteSpace(root)) return abs.Replace('\\', '/');
            var full = Path.GetFullPath(abs);
            var prefix = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? full.Substring(prefix.Length).Replace('\\', '/')
                : full.Replace('\\', '/');
        }

        sealed class ColorHexConverter : JsonConverter<Color>
        {
            public override Color Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                var s = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                return !string.IsNullOrWhiteSpace(s) && Color.TryParse(s, out var c) ? c : Colors.White;
            }

            public override void Write(Utf8JsonWriter writer, Color value, JsonSerializerOptions options)
                => writer.WriteStringValue($"#{value.A:X2}{value.R:X2}{value.G:X2}{value.B:X2}");
        }
    }
}
