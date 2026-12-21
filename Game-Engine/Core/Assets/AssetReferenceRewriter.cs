#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Game_Engine.Core.IO;

namespace Game_Engine.Core.Assets
{
    /// <summary>
    /// Keeps path-based asset references valid when a file or folder is renamed or moved.
    /// Rewrites the open scene in memory and every JSON text asset under the project
    /// (<c>.scene</c>, <c>.prefab</c>, <c>.material</c>, <c>.asset</c>, <c>.json</c>, ...).
    /// A reference matches when a string value equals the old path, or starts with the old folder
    /// followed by a separator, in any stored form: project-relative, Assets-relative or absolute,
    /// with <c>/</c> or <c>\</c> separators. <c>Textures/A</c> never matches <c>Textures/A2</c>.
    /// </summary>
    public static class AssetReferenceRewriter
    {
        /// <summary>What a rewrite touched.</summary>
        public sealed class Result
        {
            public List<string> ChangedFiles { get; } = new();
            public int FileReferences { get; set; }
            public int ObjectReferences { get; set; }
            public override string ToString()
                => $"{FileReferences} reference(s) in {ChangedFiles.Count} file(s), {ObjectReferences} in the open scene";
        }

        /// <summary>One stored form of the old path and the matching form of the new path.</summary>
        public readonly record struct PathForm(string From, string To);

        /// <summary>Text assets whose JSON may hold asset paths. Any <c>*.json</c> file is scanned too.</summary>
        public static readonly HashSet<string> TextAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".scene", ".prefab", ".material", ".mat", ".asset", ".anim", ".json", ".boneanim",
            ".blueprint", ".biomegraph", ".shadergraph", ".timeline", ".dialogue", ".animator",
            ".controller", ".terrain", ".btree", ".behaviortree"
        };

        static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Builds", "Temp", "Library", "Logs", "obj", "bin", ".git", ".vs", ".idea"
        };

        const long MaxScannedFileBytes = 64L * 1024 * 1024;

        // ---------------------------------------------------------------- forms

        /// <summary>
        /// Every stored form of <paramref name="oldAbs"/> paired with the same form of <paramref name="newAbs"/>,
        /// longest first.
        /// </summary>
        public static List<PathForm> BuildForms(string oldAbs, string newAbs, string? projectRoot)
        {
            var oldFull = TrimSep(Path.GetFullPath(oldAbs));
            var newFull = TrimSep(Path.GetFullPath(newAbs));
            var forms = new List<PathForm>();

            void Add(string from, string to)
            {
                if (from.Length == 0) return;
                if (forms.Any(f => string.Equals(f.From, from, StringComparison.OrdinalIgnoreCase))) return;
                forms.Add(new PathForm(from, to));
            }

            Add(oldFull.Replace('/', '\\'), newFull.Replace('/', '\\'));
            Add(oldFull.Replace('\\', '/'), newFull.Replace('\\', '/'));

            if (!string.IsNullOrWhiteSpace(projectRoot))
            {
                var root = TrimSep(Path.GetFullPath(projectRoot));
                var assets = Path.Combine(root, "Assets");
                if (IsUnder(oldFull, root))
                {
                    var relOld = Path.GetRelativePath(root, oldFull);
                    var relNew = IsUnder(newFull, root) ? Path.GetRelativePath(root, newFull) : newFull;
                    Add(relOld.Replace('\\', '/'), relNew.Replace('\\', '/'));
                    Add(relOld.Replace('/', '\\'), relNew.Replace('/', '\\'));
                }
                if (IsUnder(oldFull, assets))
                {
                    var aOld = Path.GetRelativePath(assets, oldFull);
                    string aNew = IsUnder(newFull, assets)
                        ? Path.GetRelativePath(assets, newFull)
                        : IsUnder(newFull, root) ? Path.GetRelativePath(root, newFull) : newFull;
                    Add(aOld.Replace('\\', '/'), aNew.Replace('\\', '/'));
                    Add(aOld.Replace('/', '\\'), aNew.Replace('/', '\\'));
                }
            }

            forms.Sort((a, b) => b.From.Length.CompareTo(a.From.Length));
            return forms;
        }

        /// <summary>
        /// Map one stored path string. True when <paramref name="value"/> is the old path, or lies under the
        /// old folder; <paramref name="result"/> keeps the value's form (relative/absolute, separators).
        /// </summary>
        public static bool TryRemap(string? value, IReadOnlyList<PathForm> forms, out string result)
        {
            result = value ?? "";
            if (string.IsNullOrEmpty(value)) return false;
            foreach (var f in forms)
            {
                if (value.Length < f.From.Length) continue;
                if (!value.StartsWith(f.From, StringComparison.OrdinalIgnoreCase)) continue;
                if (value.Length > f.From.Length && value[f.From.Length] != '/' && value[f.From.Length] != '\\') continue;
                result = f.To + value.Substring(f.From.Length);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Rewrite quoted JSON string values that start with one of the forms. Backslashes in the forms are
        /// matched JSON-escaped (<c>\\</c>). Returns the new text; <paramref name="count"/> is the number of hits.
        /// </summary>
        public static string RewriteJsonText(string text, IReadOnlyList<PathForm> forms, out int count)
        {
            count = 0;
            if (string.IsNullOrEmpty(text) || forms.Count == 0) return text;

            var escaped = forms.Select(f => (From: f.From.Replace("\\", "\\\\"), To: f.To.Replace("\\", "\\\\"))).ToList();
            StringBuilder? sb = null;
            int copied = 0;
            int i = text.IndexOf('"');
            while (i >= 0 && i < text.Length - 1)
            {
                bool hit = false;
                foreach (var (from, to) in escaped)
                {
                    int start = i + 1;
                    if (start + from.Length > text.Length) continue;
                    if (string.Compare(text, start, from, 0, from.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                    int end = start + from.Length;
                    if (end >= text.Length) continue;
                    char next = text[end];
                    bool boundary = next == '"' || next == '/'
                                    || (next == '\\' && end + 1 < text.Length && text[end + 1] == '\\');
                    if (!boundary) continue;

                    sb ??= new StringBuilder(text.Length + 64);
                    sb.Append(text, copied, start - copied);
                    sb.Append(to);
                    copied = end;
                    count++;
                    hit = true;
                    i = text.IndexOf('"', end);
                    break;
                }
                if (!hit) i = text.IndexOf('"', i + 1);
            }

            if (sb == null) return text;
            sb.Append(text, copied, text.Length - copied);
            return sb.ToString();
        }

        // ---------------------------------------------------------------- files

        /// <summary>JSON text assets under <paramref name="projectRoot"/> that may hold references.</summary>
        public static IEnumerable<string> EnumerateReferenceFiles(string projectRoot)
        {
            if (!Directory.Exists(projectRoot)) yield break;
            var stack = new Stack<string>();
            stack.Push(projectRoot);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                string[] files, dirs;
                try
                {
                    files = Directory.GetFiles(dir);
                    dirs = Directory.GetDirectories(dir);
                }
                catch { continue; }

                foreach (var f in files)
                {
                    var ext = Path.GetExtension(f);
                    if (TextAssetExtensions.Contains(ext) || f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        yield return f;
                }
                foreach (var d in dirs)
                {
                    if (SkippedFolders.Contains(Path.GetFileName(d))) continue;
                    stack.Push(d);
                }
            }
        }

        /// <summary>Rewrite references in every JSON text asset under the project; changes are added to <paramref name="result"/>.</summary>
        public static void RewriteFiles(string projectRoot, IReadOnlyList<PathForm> forms, Result result)
        {
            foreach (var file in EnumerateReferenceFiles(projectRoot))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (!fi.Exists || fi.Length == 0 || fi.Length > MaxScannedFileBytes) continue;
                    var text = File.ReadAllText(file);
                    if (!LooksLikeJson(text)) continue;
                    var updated = RewriteJsonText(text, forms, out int n);
                    if (n == 0) continue;
                    AtomicFile.WriteAllTextAtomic(file, updated, keepBackup: false);
                    result.ChangedFiles.Add(file);
                    result.FileReferences += n;
                }
                catch (Exception ex)
                {
                    Log.Warning($"[Assets] Could not update references in '{file}': {ex.Message}");
                }
            }
        }

        static bool LooksLikeJson(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\uFEFF' || char.IsWhiteSpace(c)) continue;
                return c == '{' || c == '[';
            }
            return false;
        }

        // ---------------------------------------------------------------- objects

        static readonly ConcurrentDictionary<Type, MemberInfo[]> s_members = new();

        /// <summary>
        /// Rewrite path strings held by the scene objects: <see cref="GameObject.PrefabPath"/>, component string
        /// properties and string lists, and nested engine objects such as materials and their texture slots.
        /// </summary>
        public static int RewriteObjects(IEnumerable<GameObject> roots, IReadOnlyList<PathForm> forms)
        {
            int count = 0;
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<GameObject>();
            foreach (var r in roots) if (r != null) stack.Push(r);
            while (stack.Count > 0)
            {
                var go = stack.Pop();
                if (!visited.Add(go)) continue;
                foreach (var c in go.Children) stack.Push(c);

                if (TryRemap(go.PrefabPath, forms, out var prefab))
                {
                    go.PrefabPath = prefab;
                    count++;
                }
                foreach (var b in go.Behaviors.ToList())
                    count += RewriteObject(b, forms, visited, depth: 0);
            }
            return count;
        }

        /// <summary>Rewrite path strings on one object graph (depth-limited).</summary>
        public static int RewriteObject(object target, IReadOnlyList<PathForm> forms)
            => RewriteObject(target, forms, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);

        static int RewriteObject(object target, IReadOnlyList<PathForm> forms, HashSet<object> visited, int depth)
        {
            if (target == null || depth > 3 || !visited.Add(target)) return 0;
            int count = 0;
            foreach (var m in MembersOf(target.GetType()))
            {
                try
                {
                    Type mt;
                    object? value;
                    bool writable;
                    switch (m)
                    {
                        case PropertyInfo p:
                            mt = p.PropertyType;
                            writable = p.CanWrite && p.SetMethod != null && p.SetMethod.IsPublic;
                            if (mt == typeof(string) && !writable) continue;
                            value = p.GetValue(target);
                            break;
                        case FieldInfo f:
                            mt = f.FieldType;
                            writable = !f.IsInitOnly;
                            value = f.GetValue(target);
                            break;
                        default: continue;
                    }
                    if (value == null) continue;

                    if (value is string s)
                    {
                        if (!writable || !TryRemap(s, forms, out var ns)) continue;
                        if (m is PropertyInfo pp) pp.SetValue(target, ns);
                        else ((FieldInfo)m).SetValue(target, ns);
                        count++;
                        continue;
                    }

                    if (value is string[] arr)
                    {
                        for (int i = 0; i < arr.Length; i++)
                            if (TryRemap(arr[i], forms, out var na)) { arr[i] = na; count++; }
                        continue;
                    }

                    if (value is IList<string> list && !list.IsReadOnly)
                    {
                        for (int i = 0; i < list.Count; i++)
                            if (TryRemap(list[i], forms, out var nl)) { list[i] = nl; count++; }
                        continue;
                    }

                    if (value is IDictionary dict && !dict.IsReadOnly)
                    {
                        var keys = new List<object>();
                        foreach (DictionaryEntry e in dict)
                            if (e.Value is string) keys.Add(e.Key);
                        foreach (var k in keys)
                            if (TryRemap(dict[k] as string, forms, out var nd)) { dict[k] = nd; count++; }
                        continue;
                    }

                    if (value is IEnumerable seq && value is not string)
                    {
                        int n = 0;
                        foreach (var item in seq)
                        {
                            if (++n > 4096) break;
                            if (item != null && IsWalkable(item.GetType()))
                                count += RewriteObject(item, forms, visited, depth + 1);
                        }
                        continue;
                    }

                    if (IsWalkable(value.GetType()))
                        count += RewriteObject(value, forms, visited, depth + 1);
                }
                catch
                {
                    // getters with side effects or invalid state: skip the member
                }
            }
            return count;
        }

        static MemberInfo[] MembersOf(Type t) => s_members.GetOrAdd(t, static type =>
        {
            var list = new List<MemberInfo>();
            foreach (var p in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
                if (p.GetMethod == null || !p.GetMethod.IsPublic) continue;
                if (p.IsDefined(typeof(DoNotPersistAttribute), true)) continue;
                var pt = p.PropertyType;
                if (pt == typeof(string) || IsCollectionCandidate(pt) || IsWalkable(pt) || pt == typeof(object))
                    list.Add(p);
            }
            foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                var ft = f.FieldType;
                if (ft == typeof(string) || IsCollectionCandidate(ft) || IsWalkable(ft))
                    list.Add(f);
            }
            return list.ToArray();
        });

        static bool IsCollectionCandidate(Type t)
        {
            if (t == typeof(string)) return false;
            if (t.IsArray) return t.GetElementType() == typeof(string) || IsWalkable(t.GetElementType()!);
            if (!typeof(IEnumerable).IsAssignableFrom(t)) return false;
            if (t.IsGenericType)
            {
                foreach (var a in t.GetGenericArguments())
                    if (a == typeof(string) || a == typeof(object) || IsWalkable(a)) return true;
                return false;
            }
            return true;
        }

        /// <summary>Engine data classes worth descending into (materials, texture slots, timeline assets, ...).</summary>
        static bool IsWalkable(Type t)
        {
            if (t.IsPrimitive || t.IsEnum || t.IsPointer || t == typeof(string)) return false;
            if (typeof(GameObject).IsAssignableFrom(t) || typeof(Behavior).IsAssignableFrom(t)) return false;
            if (typeof(Delegate).IsAssignableFrom(t) || typeof(Type).IsAssignableFrom(t)) return false;
            if (t == typeof(Mesh) || t == typeof(Texture2D) || t == typeof(Vector3)) return false;
            if (typeof(Component.Transform).IsAssignableFrom(t)) return false;
            var ns = t.Namespace ?? "";
            if (!ns.StartsWith("Game_Engine", StringComparison.Ordinal)) return false;
            return t.IsClass;
        }

        // ---------------------------------------------------------------- move

        /// <summary>
        /// Rewrite every reference from <paramref name="oldAbs"/> to <paramref name="newAbs"/>: project JSON files and,
        /// when given, the objects under <paramref name="sceneRoots"/>. The file system move must already be done.
        /// </summary>
        public static Result RewriteReferences(string projectRoot, string oldAbs, string newAbs,
            IEnumerable<GameObject>? sceneRoots = null, bool includeFiles = true)
        {
            var result = new Result();
            var forms = BuildForms(oldAbs, newAbs, projectRoot);
            if (includeFiles)
                RewriteFiles(projectRoot, forms, result);
            if (sceneRoots != null)
                result.ObjectReferences = RewriteObjects(sceneRoots, forms);
            return result;
        }

        /// <summary>
        /// Move (or rename) a project file or folder together with its <c>.import.json</c> / <c>.meta</c> sidecars,
        /// then rewrite every reference to it. <paramref name="sceneRoots"/> defaults to the open scene.
        /// </summary>
        public static Result MoveAsset(string srcAbs, string dstAbs, IEnumerable<GameObject>? sceneRoots = null)
        {
            var src = TrimSep(Path.GetFullPath(srcAbs));
            var dst = TrimSep(Path.GetFullPath(dstAbs));
            bool isFolder = Directory.Exists(src);
            if (!isFolder && !File.Exists(src))
                throw new FileNotFoundException("Asset to move was not found.", src);
            if (string.Equals(src, dst, StringComparison.Ordinal))
                return new Result();

            var parent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            bool caseOnly = string.Equals(src, dst, StringComparison.OrdinalIgnoreCase);
            if (isFolder)
            {
                if (caseOnly)
                {
                    var tmp = src + ".__mv" + Guid.NewGuid().ToString("N")[..6];
                    Directory.Move(src, tmp);
                    Directory.Move(tmp, dst);
                }
                else
                {
                    try { Directory.Move(src, dst); }
                    catch (IOException)
                    {
                        CopyDirectory(src, dst);
                        Directory.Delete(src, recursive: true);
                    }
                }
            }
            else
            {
                File.Move(src, dst);
            }

            foreach (var suffix in SidecarSuffixes(isFolder))
            {
                var s = src + suffix;
                var d = dst + suffix;
                try
                {
                    if (File.Exists(s) && !File.Exists(d)) File.Move(s, d);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[Assets] Could not move sidecar '{Path.GetFileName(s)}': {ex.Message}");
                }
            }

            var proj = ProjectService.Current;
            var root = proj?.RootPath;
            IEnumerable<GameObject>? roots = sceneRoots ?? SceneService.Root?.ToList();
            var result = string.IsNullOrWhiteSpace(root)
                ? new Result { ObjectReferences = roots == null ? 0 : RewriteObjects(roots, BuildForms(src, dst, null)) }
                : RewriteReferences(root!, src, dst, roots);

            AfterMove(src, dst, result);
            return result;
        }

        /// <summary>
        /// <see cref="MoveAsset"/> recorded as one undo step: undo moves the asset back and rewrites the references
        /// again (redo repeats the move). <paramref name="verb"/> labels the step ("Rename", "Move").
        /// </summary>
        public static Result MoveAssetUndoable(string srcAbs, string dstAbs, string verb = "Move")
        {
            var src = TrimSep(Path.GetFullPath(srcAbs));
            var dst = TrimSep(Path.GetFullPath(dstAbs));
            var result = MoveAsset(src, dst);
            ProjectService.TouchModified();

            UndoService.RecordAction($"{verb} '{Path.GetFileName(src)}' → '{Path.GetFileName(dst)}'",
                undo: () => MoveBackForUndo(dst, src),
                redo: () => MoveBackForUndo(src, dst));
            return result;
        }

        static void MoveBackForUndo(string from, string to)
        {
            try
            {
                if (!File.Exists(from) && !Directory.Exists(from))
                {
                    Log.Warning($"[Assets] Cannot move '{from}' back: it no longer exists.");
                    return;
                }
                if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase) && (File.Exists(to) || Directory.Exists(to)))
                {
                    Log.Warning($"[Assets] Cannot move '{Path.GetFileName(from)}' back: '{to}' already exists.");
                    return;
                }
                MoveAsset(from, to);
                ProjectService.TouchModified();
            }
            catch (Exception ex)
            {
                Log.Error($"[Assets] Undo/redo of asset move failed: {ex.Message}");
            }
        }

        /// <summary>Sidecars that travel with an asset: texture import settings and meta files.</summary>
        public static IEnumerable<string> SidecarSuffixes(bool isFolder)
            => isFolder ? new[] { ".meta" } : new[] { ".import.json", ".meta" };

        static void AfterMove(string src, string dst, Result result)
        {
            try
            {
                AssetPathRemap.InvalidateIndex();
                Prefab.ClearCache();
                Data.DataAsset.OnAssetMoved(src, dst);
                AssetDatabase.NotifyMoved(src, dst);

                var forms = BuildForms(src, dst, ProjectService.Current?.RootPath);
                var cur = SceneService.CurrentScenePath;
                if (!string.IsNullOrEmpty(cur) && TryRemap(Path.GetFullPath(cur), forms, out var movedScene))
                    SceneService.SetCurrentScenePath(movedScene);

                var proj = ProjectService.Current;
                if (proj != null && result.ChangedFiles.Any(f =>
                        string.Equals(Path.GetFullPath(f), Path.GetFullPath(proj.ManifestPath), StringComparison.OrdinalIgnoreCase)))
                    ProjectService.ReloadCurrentFromManifest();

                if (result.ObjectReferences > 0)
                    SceneService.NotifyChanged(markDirty: false);

                ProjectService.RaiseAssetMoved(src, dst);
            }
            catch (Exception ex)
            {
                Log.Warning("[Assets] Post-move refresh failed: " + ex.Message);
            }

            if (result.FileReferences > 0 || result.ObjectReferences > 0)
                Log.Info($"[Assets] Moved '{Path.GetFileName(src)}' → '{dst}'. Updated {result}.");
        }

        static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.GetFiles(sourceDir))
                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: false);
            foreach (var dir in Directory.GetDirectories(sourceDir))
                CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
        }

        // ---------------------------------------------------------------- helpers

        static string TrimSep(string p) => p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        internal static bool IsUnder(string path, string root)
        {
            try
            {
                var full = Path.GetFullPath(path);
                var prefix = TrimSep(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
                return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }
}
