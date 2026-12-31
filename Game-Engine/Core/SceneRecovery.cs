#nullable enable
#if !PLAYER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Game_Engine.Core.IO;

namespace Game_Engine.Core
{
    /// <summary>
    /// Recovery copies of the open scene in <c>&lt;project&gt;/Temp/Recovery</c>. Autosave and the crash
    /// handlers write here; the real scene file is only written by an explicit save.
    /// On the next project open, a recovery copy newer than its scene is offered for restore.
    /// </summary>
    public static class SceneRecovery
    {
        public sealed record Entry(string RecoveryPath, string? ScenePath, DateTime SavedUtc, string Reason);

        sealed class Meta
        {
            public string? ScenePath { get; set; }
            public DateTime SavedUtc { get; set; }
            public string Reason { get; set; } = "";
        }

        const string SceneSuffix = ".recovery.scene";
        const string MetaSuffix = ".recovery.json";
        static readonly object s_gate = new();

        /// <summary>UTC time of the last successful recovery write (autosave interval bookkeeping).</summary>
        public static DateTime LastWriteUtc { get; private set; } = DateTime.MinValue;

        public static string? RecoveryDirectory(Project? project = null)
        {
            project ??= ProjectService.Current;
            return project == null ? null : Path.Combine(project.TempPath, "Recovery");
        }

        internal static Func<(string? Path, string Json, bool Dirty)?>? HeldSceneProvider;

        /// <summary>Serialize the open scene into the recovery folder. Main thread; returns the file written or null.</summary>
        public static string? WriteRecovery(string reason)
        {
            var dir = RecoveryDirectory();
            if (dir == null) return null;
            // During isolated editing the user's scene is the snapshot held aside, not the live roots.
            if (HeldSceneProvider?.Invoke() is { } held)
                return WriteFiles(dir, held.Path, held.Json, reason);
            var roots = CollectSceneRoots();
            string json = SceneSerialization.SerializeSceneJson(roots);
            return WriteFiles(dir, SceneService.CurrentScenePath, json, reason);
        }

        /// <summary>
        /// Best-effort write from a crash handler (any thread). Never throws; the scene may be mid-mutation,
        /// so a failure here is logged and ignored.
        /// </summary>
        public static string? TryWriteEmergency(string reason)
        {
            try
            {
                bool dirty = HeldSceneProvider?.Invoke() is { } held ? held.Dirty : SceneService.IsDirty;
                if (!dirty && LastWriteUtc != DateTime.MinValue) return null;
                var path = WriteRecovery(reason);
                if (path != null) Log.Warning($"[Recovery] Emergency copy of the open scene written to {path}");
                return path;
            }
            catch (Exception ex)
            {
                try { Log.Error("[Recovery] Emergency scene copy failed: " + ex.Message); } catch { }
                return null;
            }
        }

        internal static string? WriteFiles(string dir, string? scenePath, string json, string reason)
        {
            lock (s_gate)
            {
                Directory.CreateDirectory(dir);
                string stem = StemFor(scenePath);
                string scene = Path.Combine(dir, stem + SceneSuffix);
                AtomicFile.WriteAllTextAtomic(scene, json);
                var meta = new Meta { ScenePath = scenePath, SavedUtc = DateTime.UtcNow, Reason = reason };
                AtomicFile.WriteAllTextAtomic(Path.Combine(dir, stem + MetaSuffix), JsonSerializer.Serialize(meta));
                LastWriteUtc = meta.SavedUtc;
                return scene;
            }
        }

        /// <summary>Recovery copies that are newer than their scene file (or whose scene is untitled / missing).</summary>
        public static List<Entry> FindPending(Project? project = null)
        {
            var dir = RecoveryDirectory(project);
            return dir == null ? new List<Entry>() : FindPendingIn(dir);
        }

        internal static List<Entry> FindPendingIn(string dir)
        {
            var list = new List<Entry>();
            if (!Directory.Exists(dir)) return list;
            foreach (var metaPath in Directory.EnumerateFiles(dir, "*" + MetaSuffix))
            {
                try
                {
                    var meta = JsonSerializer.Deserialize<Meta>(File.ReadAllText(metaPath));
                    if (meta == null) continue;
                    var scene = metaPath[..^MetaSuffix.Length] + SceneSuffix;
                    if (!File.Exists(scene) || new FileInfo(scene).Length == 0) continue;
                    if (!string.IsNullOrEmpty(meta.ScenePath) && File.Exists(meta.ScenePath)
                        && File.GetLastWriteTimeUtc(meta.ScenePath) >= meta.SavedUtc)
                        continue;
                    list.Add(new Entry(scene, meta.ScenePath, meta.SavedUtc, meta.Reason));
                }
                catch (Exception ex)
                {
                    Log.Warning($"[Recovery] Ignoring unreadable recovery metadata {Path.GetFileName(metaPath)}: {ex.Message}");
                }
            }
            return list.OrderByDescending(e => e.SavedUtc).ToList();
        }

        /// <summary>Load a recovery copy into the editor. The scene keeps its original path and is marked dirty.</summary>
        public static void Restore(Entry entry)
        {
            var dto = SceneSerialization.ReadAndParseScene(entry.RecoveryPath);
            SceneService.LoadFromParsedDto(dto, entry.ScenePath ?? "");
            if (string.IsNullOrEmpty(entry.ScenePath))
                SceneService.SetCurrentScenePath(null);
            SceneService.SetDirty(true);
            Log.Warning($"[Recovery] Restored recovery copy from {entry.SavedUtc.ToLocalTime():g}. Save the scene to keep it.");
        }

        public static void Discard(Entry entry) => DeleteFiles(entry.RecoveryPath);

        /// <summary>Remove the recovery copy for <paramref name="scenePath"/> (after an explicit save).</summary>
        public static void DeleteFor(string? scenePath)
        {
            var dir = RecoveryDirectory();
            if (dir == null) return;
            DeleteFiles(Path.Combine(dir, StemFor(scenePath) + SceneSuffix));
        }

        static void DeleteFiles(string recoveryScenePath)
        {
            lock (s_gate)
            {
                var meta = recoveryScenePath.EndsWith(SceneSuffix, StringComparison.OrdinalIgnoreCase)
                    ? recoveryScenePath[..^SceneSuffix.Length] + MetaSuffix
                    : null;
                foreach (var p in new[] { recoveryScenePath, meta, recoveryScenePath + ".bak", meta + ".bak" })
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
            }
        }

        internal static string StemFor(string? scenePath)
        {
            if (string.IsNullOrWhiteSpace(scenePath)) return "Untitled";
            string full;
            try { full = Path.GetFullPath(scenePath); } catch { full = scenePath; }
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(full.ToUpperInvariant()));
            var name = Path.GetFileNameWithoutExtension(full);
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return $"{name}.{Convert.ToHexString(hash, 0, 4).ToLowerInvariant()}";
        }

        static List<GameObject> CollectSceneRoots()
        {
            var additive = SceneManager.GetAdditiveRootSet();
            var roots = new List<GameObject>();
            foreach (var go in SceneService.Root.ToArray())
            {
                if (go == null || go.IsRuntimeGenerated || additive.Contains(go)) continue;
                roots.Add(go);
            }
            return roots;
        }
    }
}
#endif
