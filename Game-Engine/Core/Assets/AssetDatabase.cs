#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Game_Engine.Core.IO;

namespace Game_Engine.Core.Assets
{
    /// <summary>
    /// Project asset registry in <c>ProjectSettings/AssetDatabase.json</c>: a stable GUID per file under
    /// <c>Assets/</c> and <c>Scenes/</c>, with its size and a content fingerprint. <see cref="Refresh"/> compares
    /// the registry with the disk; a file that disappeared and reappeared elsewhere with the same size and
    /// fingerprint is treated as moved (e.g. in Explorer or by git) and its references are rewritten.
    /// </summary>
    public static class AssetDatabase
    {
        public const string FileName = "AssetDatabase.json";

        /// <summary>Stop fingerprinting new files past this count (huge projects stay responsive).</summary>
        public static int MaxTrackedFiles { get; set; } = 40000;

        public sealed class Entry
        {
            public string Guid { get; set; } = "";
            /// <summary>Project-relative path with <c>/</c> separators.</summary>
            public string Path { get; set; } = "";
            public long Size { get; set; }
            public long Modified { get; set; }
            public string Hash { get; set; } = "";
        }

        sealed class Doc
        {
            public int Version { get; set; } = 1;
            public List<Entry> Assets { get; set; } = new();
        }

        /// <summary>What <see cref="Refresh"/> found.</summary>
        public sealed class RefreshResult
        {
            public List<(string From, string To)> Moves { get; } = new();
            public int Added { get; set; }
            public int Removed { get; set; }
            public int Tracked { get; set; }
            public int ReferencesUpdated { get; set; }
        }

        static readonly object s_lock = new();
        static Doc? s_doc;
        static string? s_root;

        static readonly JsonSerializerOptions s_json = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        static readonly string[] TrackedFolders = { "Assets", "Scenes" };

        public static string SettingsPath(string projectRoot)
            => System.IO.Path.Combine(projectRoot, "ProjectSettings", FileName);

        /// <summary>Forget the loaded registry (tests, project switch).</summary>
        public static void Reset()
        {
            lock (s_lock)
            {
                s_doc = null;
                s_root = null;
            }
        }

        /// <summary>GUID recorded for a project file, or null when it is not tracked yet.</summary>
        public static string? GetGuid(string path)
        {
            var root = ProjectService.Current?.RootPath;
            if (string.IsNullOrWhiteSpace(root)) return null;
            lock (s_lock)
            {
                var doc = EnsureLoaded(root);
                var rel = ToRel(root, path);
                return doc.Assets.FirstOrDefault(e => string.Equals(e.Path, rel, StringComparison.OrdinalIgnoreCase))?.Guid;
            }
        }

        /// <summary>Project-relative path currently registered for <paramref name="guid"/>.</summary>
        public static string? GetPath(string guid)
        {
            var root = ProjectService.Current?.RootPath;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(guid)) return null;
            lock (s_lock)
            {
                var doc = EnsureLoaded(root);
                return doc.Assets.FirstOrDefault(e => string.Equals(e.Guid, guid, StringComparison.OrdinalIgnoreCase))?.Path;
            }
        }

        /// <summary>Update registry paths after an editor move of a file or folder.</summary>
        public static void NotifyMoved(string srcAbs, string dstAbs)
        {
            var root = ProjectService.Current?.RootPath;
            if (string.IsNullOrWhiteSpace(root)) return;
            lock (s_lock)
            {
                if (!File.Exists(SettingsPath(root)) && s_doc == null) return;
                var doc = EnsureLoaded(root);
                var from = ToRel(root, srcAbs);
                var to = ToRel(root, dstAbs);
                bool changed = false;
                foreach (var e in doc.Assets)
                {
                    if (string.Equals(e.Path, from, StringComparison.OrdinalIgnoreCase))
                    {
                        e.Path = to;
                        changed = true;
                    }
                    else if (e.Path.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        e.Path = to + e.Path.Substring(from.Length);
                        changed = true;
                    }
                }
                if (changed) Save(root, doc);
            }
        }

        /// <summary>
        /// Sync the registry with the disk. Moved files (same size + fingerprint, new path) get their references
        /// rewritten in project files and, when given, in <paramref name="sceneRoots"/>.
        /// </summary>
        public static RefreshResult Refresh(string projectRoot, bool rewriteReferences = true, IEnumerable<GameObject>? sceneRoots = null)
        {
            var result = new RefreshResult();
            if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot)) return result;

            List<(string From, string To)> moves;
            lock (s_lock)
            {
                var doc = EnsureLoaded(projectRoot, forceReload: true);
                var onDisk = ScanFiles(projectRoot);

                var byPath = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in doc.Assets)
                    byPath[e.Path] = e;

                var newFiles = new List<(string Rel, FileInfo Info)>();
                foreach (var (rel, info) in onDisk)
                {
                    if (byPath.TryGetValue(rel, out var e))
                    {
                        if (e.Size != info.Length || e.Modified != info.LastWriteTimeUtc.Ticks || string.IsNullOrEmpty(e.Hash))
                        {
                            e.Size = info.Length;
                            e.Modified = info.LastWriteTimeUtc.Ticks;
                            e.Hash = Fingerprint(info.FullName);
                        }
                    }
                    else
                    {
                        newFiles.Add((rel, info));
                    }
                }

                var diskSet = new HashSet<string>(onDisk.Select(d => d.Rel), StringComparer.OrdinalIgnoreCase);
                var missing = doc.Assets.Where(e => !diskSet.Contains(e.Path)).ToList();

                var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var hashCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string HashOf((string Rel, FileInfo Info) f)
                {
                    if (!hashCache.TryGetValue(f.Rel, out var h))
                        hashCache[f.Rel] = h = Fingerprint(f.Info.FullName);
                    return h;
                }

                moves = new List<(string From, string To)>();
                if (missing.Count > 0 && newFiles.Count > 0)
                {
                    var bySize = newFiles.GroupBy(f => f.Info.Length).ToDictionary(g => g.Key, g => g.ToList());
                    foreach (var e in missing)
                    {
                        if (string.IsNullOrEmpty(e.Hash) || !bySize.TryGetValue(e.Size, out var sameSize)) continue;
                        var matches = sameSize.Where(f => !claimed.Contains(f.Rel) && HashOf(f) == e.Hash).ToList();
                        if (matches.Count == 0) continue;

                        var name = System.IO.Path.GetFileName(e.Path);
                        var sameName = matches.Where(m => string.Equals(System.IO.Path.GetFileName(m.Rel), name, StringComparison.OrdinalIgnoreCase)).ToList();
                        var pool = sameName.Count > 0 ? sameName : matches;
                        var pick = pool.Count == 1
                            ? pool[0].Rel
                            : AssetPathRemap.ChooseBestCandidate(e.Path, pool.Select(p => p.Rel).ToList(), warn: false)!;
                        var info = pool.First(p => p.Rel == pick).Info;

                        claimed.Add(pick);
                        moves.Add((e.Path, pick));
                        e.Path = pick;
                        e.Modified = info.LastWriteTimeUtc.Ticks;
                    }
                }

                foreach (var e in missing.Where(m => !moves.Any(mv => string.Equals(mv.To, m.Path, StringComparison.OrdinalIgnoreCase))))
                {
                    doc.Assets.Remove(e);
                    result.Removed++;
                }

                foreach (var f in newFiles)
                {
                    if (claimed.Contains(f.Rel)) continue;
                    if (doc.Assets.Count >= MaxTrackedFiles) break;
                    doc.Assets.Add(new Entry
                    {
                        Guid = System.Guid.NewGuid().ToString("N"),
                        Path = f.Rel,
                        Size = f.Info.Length,
                        Modified = f.Info.LastWriteTimeUtc.Ticks,
                        Hash = HashOf(f)
                    });
                    result.Added++;
                }

                result.Tracked = doc.Assets.Count;
                Save(projectRoot, doc);
            }

            foreach (var mv in moves)
            {
                result.Moves.Add(mv);
                if (!rewriteReferences) continue;
                var oldAbs = System.IO.Path.Combine(projectRoot, mv.From.Replace('/', System.IO.Path.DirectorySeparatorChar));
                var newAbs = System.IO.Path.Combine(projectRoot, mv.To.Replace('/', System.IO.Path.DirectorySeparatorChar));
                var r = AssetReferenceRewriter.RewriteReferences(projectRoot, oldAbs, newAbs, sceneRoots);
                result.ReferencesUpdated += r.FileReferences + r.ObjectReferences;
                Log.Info($"[Assets] Detected move '{mv.From}' → '{mv.To}'; updated {r}.");
            }
            if (moves.Count > 0)
            {
                AssetPathRemap.InvalidateIndex();
                Prefab.ClearCache();
            }
            return result;
        }

        // ---------------------------------------------------------------- internals

        static Doc EnsureLoaded(string root, bool forceReload = false)
        {
            if (!forceReload && s_doc != null && string.Equals(s_root, root, StringComparison.OrdinalIgnoreCase))
                return s_doc;

            Doc? doc = null;
            var path = SettingsPath(root);
            try
            {
                if (File.Exists(path))
                    doc = JsonSerializer.Deserialize<Doc>(File.ReadAllText(path), s_json);
            }
            catch (Exception ex)
            {
                Log.Warning($"[Assets] {FileName} is unreadable, rebuilding: {ex.Message}");
            }
            s_doc = doc ?? new Doc();
            s_doc.Assets ??= new List<Entry>();
            s_root = root;
            return s_doc;
        }

        static void Save(string root, Doc doc)
        {
            try
            {
                var path = SettingsPath(root);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                AtomicFile.WriteAllTextAtomic(path, JsonSerializer.Serialize(doc, s_json), keepBackup: false);
            }
            catch (Exception ex)
            {
                Log.Warning($"[Assets] Could not save {FileName}: {ex.Message}");
            }
        }

        static List<(string Rel, FileInfo Info)> ScanFiles(string root)
        {
            var list = new List<(string, FileInfo)>();
            foreach (var folder in TrackedFolders)
            {
                var dir = System.IO.Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories); }
                catch { continue; }
                foreach (var f in files)
                {
                    if (IsSidecarOrTemp(f)) continue;
                    try { list.Add((ToRel(root, f), new FileInfo(f))); }
                    catch { }
                    if (list.Count >= MaxTrackedFiles * 2) return list;
                }
            }
            return list;
        }

        static bool IsSidecarOrTemp(string f)
        {
            var name = System.IO.Path.GetFileName(f);
            return name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".import.json", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
                || name.Contains(".tmp.", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Size-qualified SHA-1 of the first and last 8 KB; cheap enough to run over a whole project.</summary>
        internal static string Fingerprint(string absPath)
        {
            try
            {
                using var fs = new FileStream(absPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                const int chunk = 8192;
                long len = fs.Length;
                var buf = new byte[len <= chunk * 2 ? len : chunk * 2];
                if (len <= chunk * 2)
                {
                    ReadFully(fs, buf, 0, buf.Length);
                }
                else
                {
                    ReadFully(fs, buf, 0, chunk);
                    fs.Seek(-chunk, SeekOrigin.End);
                    ReadFully(fs, buf, chunk, chunk);
                }
                var hash = SHA1.HashData(buf);
                return len.ToString("x") + ":" + Convert.ToHexString(hash);
            }
            catch
            {
                return "";
            }
        }

        static void ReadFully(Stream s, byte[] buf, int offset, int count)
        {
            while (count > 0)
            {
                int n = s.Read(buf, offset, count);
                if (n <= 0) break;
                offset += n;
                count -= n;
            }
        }

        static string ToRel(string root, string path)
        {
            try
            {
                var full = System.IO.Path.IsPathRooted(path) ? System.IO.Path.GetFullPath(path) : System.IO.Path.GetFullPath(System.IO.Path.Combine(root, path));
                return System.IO.Path.GetRelativePath(System.IO.Path.GetFullPath(root), full).Replace('\\', '/');
            }
            catch
            {
                return path.Replace('\\', '/');
            }
        }
    }
}
