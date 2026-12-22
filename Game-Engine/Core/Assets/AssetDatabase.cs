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
        static Dictionary<string, Entry>? s_byPath;
        static Dictionary<string, Entry>? s_byGuid;
        static int s_refreshesRunning;
        static readonly List<(string From, string To)> s_movesDuringRefresh = new();

        /// <summary>Raised (on the engine thread) after a background refresh finishes.</summary>
        public static event Action<RefreshResult>? BackgroundRefreshCompleted;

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
                s_byPath = null;
                s_byGuid = null;
            }
        }

        /// <summary>GUID recorded for a project file, or null when it is not tracked yet.</summary>
        public static string? GetGuid(string path)
        {
            var root = ProjectService.Current?.RootPath;
            if (string.IsNullOrWhiteSpace(root)) return null;
            lock (s_lock)
            {
                EnsureLoaded(root);
                EnsureIndex();
                return s_byPath!.TryGetValue(ToRel(root, path), out var e) ? e.Guid : null;
            }
        }

        /// <summary>Project-relative path currently registered for <paramref name="guid"/>.</summary>
        public static string? GetPath(string guid)
        {
            var root = ProjectService.Current?.RootPath;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(guid)) return null;
            lock (s_lock)
            {
                EnsureLoaded(root);
                EnsureIndex();
                return s_byGuid!.TryGetValue(guid, out var e) ? e.Path : null;
            }
        }

        static void EnsureIndex()
        {
            if (s_byPath != null && s_byGuid != null) return;
            s_byPath = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            s_byGuid = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            if (s_doc == null) return;
            foreach (var e in s_doc.Assets)
            {
                s_byPath.TryAdd(e.Path, e);
                if (!string.IsNullOrEmpty(e.Guid)) s_byGuid.TryAdd(e.Guid, e);
            }
        }

        static void InvalidateIndex()
        {
            s_byPath = null;
            s_byGuid = null;
        }

        /// <summary>
        /// Run <see cref="Refresh"/> on a worker thread so opening a large project does not freeze the UI.
        /// References of detected moves are rewritten afterwards on the engine thread (including the open scene).
        /// </summary>
        public static System.Threading.Tasks.Task RefreshInBackground(string projectRoot)
        {
            return System.Threading.Tasks.Task.Run(() =>
            {
                RefreshResult r;
                try { r = Refresh(projectRoot, rewriteReferences: false); }
                catch (Exception ex)
                {
                    Log.Warning("[Assets] Asset database refresh failed: " + ex.Message);
                    return;
                }
                EngineDispatcher.Post(() =>
                {
                    if (!string.Equals(ProjectService.Current?.RootPath, projectRoot, StringComparison.OrdinalIgnoreCase)) return;
                    foreach (var mv in r.Moves)
                    {
                        try
                        {
                            var oldAbs = System.IO.Path.Combine(projectRoot, mv.From.Replace('/', System.IO.Path.DirectorySeparatorChar));
                            var newAbs = System.IO.Path.Combine(projectRoot, mv.To.Replace('/', System.IO.Path.DirectorySeparatorChar));
                            var rw = AssetReferenceRewriter.RewriteReferences(projectRoot, oldAbs, newAbs, SceneService.Root);
                            r.ReferencesUpdated += rw.FileReferences + rw.ObjectReferences;
                            Log.Info($"[Assets] Detected move '{mv.From}' → '{mv.To}'; updated {rw}.");
                        }
                        catch (Exception ex)
                        {
                            Log.Warning($"[Assets] Could not update references for '{mv.From}' → '{mv.To}': {ex.Message}");
                        }
                    }
                    if (r.Moves.Count > 0)
                        Log.Info($"[Assets] {r.Moves.Count} file(s) moved outside the editor; {r.ReferencesUpdated} reference(s) updated.");
                    try { BackgroundRefreshCompleted?.Invoke(r); } catch { }
                });
            });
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
                if (s_refreshesRunning > 0) s_movesDuringRefresh.Add((from, to));
                if (ApplyMove(doc.Assets, from, to))
                {
                    InvalidateIndex();
                    Save(root, doc);
                }
            }
        }

        static bool ApplyMove(List<Entry> entries, string from, string to)
        {
            bool changed = false;
            foreach (var e in entries)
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
            return changed;
        }

        /// <summary>
        /// Sync the registry with the disk. Moved files (same size + fingerprint, new path) get their references
        /// rewritten in project files and, when given, in <paramref name="sceneRoots"/>.
        /// </summary>
        public static RefreshResult Refresh(string projectRoot, bool rewriteReferences = true, IEnumerable<GameObject>? sceneRoots = null)
        {
            var result = new RefreshResult();
            if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot)) return result;

            // Snapshot under the lock, scan and hash without it: GetGuid/GetPath on the UI thread must not wait
            // for a whole-project fingerprint pass.
            List<Entry> entries;
            lock (s_lock)
            {
                var loaded = EnsureLoaded(projectRoot, forceReload: true);
                entries = loaded.Assets.Select(e => new Entry { Guid = e.Guid, Path = e.Path, Size = e.Size, Modified = e.Modified, Hash = e.Hash }).ToList();
                s_refreshesRunning++;
            }

            var moves = new List<(string From, string To)>();
            try
            {
                var onDisk = ScanFiles(projectRoot);

                var byPath = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in entries)
                    byPath[e.Path] = e;

                var newFiles = new List<(string Rel, FileInfo Info)>();
                foreach (var (rel, info) in onDisk)
                {
                    if (byPath.TryGetValue(rel, out var e))
                    {
                        if (e.Size != info.Length || e.Modified != info.LastWriteTimeUtc.Ticks || !IsCurrentFingerprint(e.Hash))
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
                var missing = entries.Where(e => !diskSet.Contains(e.Path)).ToList();

                var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var hashCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string HashOf((string Rel, FileInfo Info) f)
                {
                    if (!hashCache.TryGetValue(f.Rel, out var h))
                        hashCache[f.Rel] = h = Fingerprint(f.Info.FullName);
                    return h;
                }
                // Entries written before fingerprints were versioned compare against the old scheme.
                bool SameContent(Entry e, (string Rel, FileInfo Info) f)
                    => IsCurrentFingerprint(e.Hash) ? HashOf(f) == e.Hash : LegacyFingerprint(f.Info.FullName) == e.Hash;

                var movedEntries = new HashSet<Entry>();
                if (missing.Count > 0 && newFiles.Count > 0)
                {
                    var bySize = newFiles.GroupBy(f => f.Info.Length).ToDictionary(g => g.Key, g => g.ToList());
                    foreach (var e in missing)
                    {
                        if (string.IsNullOrEmpty(e.Hash) || !bySize.TryGetValue(e.Size, out var sameSize)) continue;
                        var matches = sameSize.Where(f => !claimed.Contains(f.Rel) && SameContent(e, f)).ToList();
                        if (matches.Count == 0) continue;

                        var name = System.IO.Path.GetFileName(e.Path);
                        var sameName = matches.Where(m => string.Equals(System.IO.Path.GetFileName(m.Rel), name, StringComparison.OrdinalIgnoreCase)).ToList();
                        var pool = sameName.Count > 0 ? sameName : matches;
                        if (pool.Count > 1)
                        {
                            // Identical copies: guessing would rewrite references to the wrong file.
                            Log.Warning($"[Assets] '{e.Path}' disappeared and {pool.Count} identical files appeared "
                                        + $"({string.Join(", ", pool.Take(4).Select(p => p.Rel))}); references were not changed.");
                            continue;
                        }
                        var pick = pool[0];

                        claimed.Add(pick.Rel);
                        moves.Add((e.Path, pick.Rel));
                        movedEntries.Add(e);
                        e.Path = pick.Rel;
                        e.Modified = pick.Info.LastWriteTimeUtc.Ticks;
                        e.Hash = HashOf(pick);
                    }
                }

                foreach (var e in missing)
                {
                    if (movedEntries.Contains(e)) continue;
                    entries.Remove(e);
                    result.Removed++;
                }

                foreach (var f in newFiles)
                {
                    if (claimed.Contains(f.Rel)) continue;
                    if (entries.Count >= MaxTrackedFiles) break;
                    entries.Add(new Entry
                    {
                        Guid = System.Guid.NewGuid().ToString("N"),
                        Path = f.Rel,
                        Size = f.Info.Length,
                        Modified = f.Info.LastWriteTimeUtc.Ticks,
                        Hash = HashOf(f)
                    });
                    result.Added++;
                }
            }
            finally
            {
                lock (s_lock)
                {
                    s_refreshesRunning--;
                    if (string.Equals(s_root, projectRoot, StringComparison.OrdinalIgnoreCase) || s_root == null)
                    {
                        // Editor moves made while the scan ran were applied to the old list; replay them.
                        foreach (var (from, to) in s_movesDuringRefresh)
                            ApplyMove(entries, from, to);
                        s_doc = new Doc { Assets = entries };
                        s_root = projectRoot;
                        InvalidateIndex();
                        result.Tracked = entries.Count;
                        Save(projectRoot, s_doc);
                    }
                    if (s_refreshesRunning == 0) s_movesDuringRefresh.Clear();
                }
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
            InvalidateIndex();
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

        const string FingerprintPrefix = "v2:";
        const long FullHashLimit = 4L * 1024 * 1024;
        const int SampleChunk = 64 * 1024;

        static bool IsCurrentFingerprint(string? hash)
            => !string.IsNullOrEmpty(hash) && hash.StartsWith(FingerprintPrefix, StringComparison.Ordinal);

        /// <summary>
        /// Size-qualified SHA-256. Files up to 4 MB are hashed whole; larger ones by their first, middle and last 64 KB,
        /// so two big files that only differ in the middle are still told apart.
        /// </summary>
        internal static string Fingerprint(string absPath)
        {
            try
            {
                using var fs = new FileStream(absPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long len = fs.Length;
                byte[] hash;
                if (len <= FullHashLimit)
                {
                    hash = SHA256.HashData(fs);
                }
                else
                {
                    var buf = new byte[SampleChunk * 3];
                    ReadFully(fs, buf, 0, SampleChunk);
                    fs.Seek(len / 2 - SampleChunk / 2, SeekOrigin.Begin);
                    ReadFully(fs, buf, SampleChunk, SampleChunk);
                    fs.Seek(-SampleChunk, SeekOrigin.End);
                    ReadFully(fs, buf, SampleChunk * 2, SampleChunk);
                    hash = SHA256.HashData(buf);
                }
                return FingerprintPrefix + len.ToString("x") + ":" + Convert.ToHexString(hash);
            }
            catch
            {
                return "";
            }
        }

        /// <summary>Pre-v2 fingerprint (SHA-1 of the first and last 8 KB) for entries saved by older editors.</summary>
        internal static string LegacyFingerprint(string absPath)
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
