#nullable enable
using System;
using System.Collections.Generic;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Path → decoded <see cref="Texture2D"/> cache shared by runtime-spawned effects (decals, particles).
    /// <c>Decal.Spawn</c> runs per bullet hit, so each path is resolved (including the recursive Assets
    /// search) and decoded once; misses are retried after a few seconds in case the file is imported later.
    /// </summary>
    public static class TexturePathCache
    {
        static readonly Dictionary<string, (Texture2D? Tex, long Tick)> s_cache = new(StringComparer.OrdinalIgnoreCase);
        const long MissRetryMs = 5000;

        /// <summary>Texture for a project-relative, Assets-relative, bare file name or absolute path; null if not found.</summary>
        public static Texture2D? Get(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string key = (ProjectService.Current?.RootPath ?? "") + "|" + path;
            long now = Environment.TickCount64;
            lock (s_cache)
            {
                if (s_cache.TryGetValue(key, out var hit) && (hit.Tex != null || now - hit.Tick < MissRetryMs))
                    return hit.Tex;
            }

            Texture2D? tex = null;
            try
            {
                string? absPath = ResolvePath(path);
                if (absPath != null && System.IO.File.Exists(absPath))
                    tex = Texture2D.FromFile(absPath);
            }
            catch (Exception ex) { Log.Warning($"[TexturePathCache] Failed to load '{path}': {ex.Message}"); }

            lock (s_cache)
                s_cache[key] = (tex, now);
            return tex;
        }

        /// <summary>Number of cached entries (hits and remembered misses).</summary>
        public static int Count { get { lock (s_cache) return s_cache.Count; } }

        public static void Clear()
        {
            lock (s_cache) s_cache.Clear();
        }

        /// <summary>Resolve a texture path the same way other importers do.</summary>
        public static string? ResolvePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            if (System.IO.Path.IsPathRooted(path) && System.IO.File.Exists(path)) return path;

            var root = ProjectService.Current?.RootPath;
            if (!string.IsNullOrEmpty(root))
            {
                var candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, path));
                if (System.IO.File.Exists(candidate)) return candidate;

                candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, "Assets", path));
                if (System.IO.File.Exists(candidate)) return candidate;

                var assetsDir = System.IO.Path.Combine(root, "Assets");
                if (System.IO.Directory.Exists(assetsDir))
                {
                    try
                    {
                        var found = System.IO.Directory.GetFiles(assetsDir, System.IO.Path.GetFileName(path), System.IO.SearchOption.AllDirectories);
                        if (found.Length > 0) return found[0];
                    }
                    catch { }
                }
            }

            if (System.IO.File.Exists(path)) return System.IO.Path.GetFullPath(path);
            return null;
        }
    }
}
