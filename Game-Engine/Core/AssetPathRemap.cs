#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Game_Engine.Core
{
    /// <summary>
    /// Finds the project copy of an asset whose stored path does not exist on this machine.
    /// Scenes saved from another checkout hold absolute paths such as
    /// <c>C:/Users/.../OtherCheckout/Assets/Terrain/Land.terrain.json</c>. A built player
    /// only has the files under its own Assets folder, so those paths must be mapped back.
    /// </summary>
    public static class AssetPathRemap
    {
        static readonly object s_lock = new();
        static Dictionary<string, List<string>>? s_byName;
        static string? s_indexRoot;
        static DateTime s_indexBuiltUtc;

        /// <summary>
        /// The existing file for <paramref name="stored"/>: as given, relative to the project,
        /// or the same asset found under the project Assets folder. Null when nothing matches.
        /// </summary>
        public static string? FindExisting(string? stored)
        {
            var found = FindExistingCore(stored);
            if (found != null || !AllowCookedTextureFallback || !IsCookableImage(stored)) return found;
            return FindExistingCore(Path.ChangeExtension(stored!.Trim(), ".dds"))
                   ?? FindExistingCore(Rendering.MobileTextureCompression.GetEtc2SidecarPath(stored.Trim()));
        }

        /// <summary>
        /// Builds may ship only the cooked <c>.dds</c> (desktop) or <c>.etc2.ktx2</c> (Android) of a large material
        /// image. When set (by the player), a missing image resolves to that file, which <see cref="Texture2D"/> decodes.
        /// </summary>
        public static bool AllowCookedTextureFallback { get; set; }

        static bool IsCookableImage(string? path)
            => !string.IsNullOrWhiteSpace(path)
               && Path.GetExtension(path.Trim()).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".tif" or ".tiff";

        static string? FindExistingCore(string? stored)
        {
            if (string.IsNullOrWhiteSpace(stored)) return null;
            try
            {
                string p = stored.Trim();
                var proj = ProjectService.Current;
                if (Path.IsPathRooted(p))
                {
                    if (File.Exists(p)) return Path.GetFullPath(p);
                }
                else if (proj != null)
                {
                    var fromRoot = Path.GetFullPath(Path.Combine(proj.RootPath, p));
                    if (File.Exists(fromRoot)) return fromRoot;
                    var fromAssets = Path.GetFullPath(Path.Combine(proj.AssetsPath, p));
                    if (File.Exists(fromAssets)) return fromAssets;
                }

                return proj == null ? null : FindUnderAssets(p, proj.AssetsPath);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Maps a foreign path into <paramref name="assetsRoot"/>. Tries the part after the last
        /// <c>Assets</c> folder first, then the file name, preferring the hit whose parent folders
        /// match the stored path best.
        /// </summary>
        public static string? FindUnderAssets(string stored, string assetsRoot)
        {
            if (string.IsNullOrWhiteSpace(stored) || string.IsNullOrWhiteSpace(assetsRoot)) return null;
            if (!Directory.Exists(assetsRoot)) return null;

            var parts = stored.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return null;

            for (int i = parts.Length - 2; i >= 0; i--)
            {
                if (!parts[i].Equals("Assets", StringComparison.OrdinalIgnoreCase)) continue;
                var tail = Path.Combine(assetsRoot, Path.Combine(parts[(i + 1)..]));
                if (File.Exists(tail)) return Path.GetFullPath(tail);
                break;
            }

            string name = parts[^1];
            var hits = Lookup(assetsRoot, name);
            if (hits == null || hits.Count == 0) return null;
            if (hits.Count == 1) return hits[0];
            return ChooseBestCandidate(stored, hits, warn: true);
        }

        static readonly HashSet<string> s_warnedAmbiguous = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Pick the file among same-named <paramref name="candidates"/> whose path shares the longest
        /// trailing run of folders with <paramref name="stored"/>. Ties go to the candidate that shares the
        /// most folder names anywhere, then the shortest path. Logs the candidates once per stored path.
        /// </summary>
        public static string? ChooseBestCandidate(string stored, IReadOnlyList<string> candidates, bool warn = true)
        {
            if (candidates == null || candidates.Count == 0) return null;
            if (candidates.Count == 1) return candidates[0];

            var parts = stored.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            var storedFolders = new HashSet<string>(parts.Take(Math.Max(0, parts.Length - 1)), StringComparer.OrdinalIgnoreCase);

            var scored = candidates.Select(hit =>
            {
                var hp = hit.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
                int suffix = 0;
                while (suffix < hp.Length - 1 && suffix < parts.Length - 1
                       && hp[hp.Length - 2 - suffix].Equals(parts[parts.Length - 2 - suffix], StringComparison.OrdinalIgnoreCase))
                    suffix++;
                int shared = 0;
                for (int i = 0; i < hp.Length - 1; i++)
                    if (storedFolders.Contains(hp[i])) shared++;
                return (Hit: hit, Suffix: suffix, Shared: shared);
            })
            .OrderByDescending(s => s.Suffix)
            .ThenByDescending(s => s.Shared)
            .ThenBy(s => s.Hit.Length)
            .ThenBy(s => s.Hit, StringComparer.OrdinalIgnoreCase)
            .ToList();

            var top = scored[0];
            string best = top.Hit;
            int bestSuffix = top.Suffix;
            int tiesAtBest = scored.Count(s => s.Suffix == top.Suffix && s.Shared == top.Shared) - 1;

            if (warn)
            {
                bool first;
                lock (s_lock) first = s_warnedAmbiguous.Add(stored);
                if (first)
                {
                    var list = string.Join(", ", candidates.Select(c => "'" + c + "'"));
                    var why = tiesAtBest > 0 ? "several match equally well" : $"{bestSuffix} parent folder(s) match";
                    Log.Warning($"[Assets] '{stored}' is missing; {candidates.Count} files share its name ({why}). Using '{best}'. Candidates: {list}");
                }
            }
            return best;
        }

        /// <summary>Drop the file-name index (call after files are moved or renamed in the editor).</summary>
        public static void InvalidateIndex()
        {
            lock (s_lock)
            {
                s_byName = null;
                s_indexRoot = null;
                s_indexBuiltUtc = DateTime.MinValue;
            }
        }

        static List<string>? Lookup(string assetsRoot, string fileName)
        {
            lock (s_lock)
            {
                bool sameRoot = s_byName != null
                    && string.Equals(s_indexRoot, assetsRoot, StringComparison.OrdinalIgnoreCase);
                if (sameRoot && s_byName!.TryGetValue(fileName, out var cached))
                    return cached;

                // A miss may mean the file was added after the index was built (editor). Rebuild, but not per lookup.
                if (sameRoot && (DateTime.UtcNow - s_indexBuiltUtc).TotalSeconds < 10)
                    return null;

                var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in Directory.EnumerateFiles(assetsRoot, "*", SearchOption.AllDirectories))
                {
                    var key = Path.GetFileName(file);
                    if (!index.TryGetValue(key, out var list))
                        index[key] = list = new List<string>(1);
                    list.Add(file);
                }
                s_byName = index;
                s_indexRoot = assetsRoot;
                s_indexBuiltUtc = DateTime.UtcNow;
                return index.TryGetValue(fileName, out var found) ? found : null;
            }
        }
    }
}
