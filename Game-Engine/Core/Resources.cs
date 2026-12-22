#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using Game_Engine.Core.Component;
using Game_Engine.Core.Data;
using Game_Engine.Core.Rendering;

namespace Game_Engine.Core
{
    /// <summary>
    /// Load project assets by path from scripts. A path may be project-relative (<c>Assets/Enemies/Orc.prefab</c>),
    /// absolute, or relative to a <c>Resources</c> folder (<c>Assets/Resources</c> or <c>Resources</c>) with or without
    /// its extension (<c>Resources.Load&lt;Prefab&gt;("Enemies/Orc")</c>).
    /// Supported types: <see cref="Prefab"/>, <see cref="Texture2D"/>, <see cref="MaterialAsset"/>, <see cref="DataAsset"/> (and subclasses),
    /// <see cref="AnimationClip"/>, <c>string</c> (text) and <c>byte[]</c>. Loaders cache, so repeated loads are cheap.
    /// </summary>
    public static class Resources
    {
        static readonly string[] PrefabExt = { ".prefab" };
        static readonly string[] TextureExt = { ".png", ".jpg", ".jpeg", ".tga", ".bmp", ".dds", ".ktx2" };
        static readonly string[] MaterialExt = { ".mat", ".material", ".mat.json" };
        static readonly string[] DataExt = { ".asset", ".data", ".json" };
        static readonly string[] ClipExt = { ".anim", ".anim.json" };
        static readonly string[] TextExt = { ".txt", ".json", ".csv", ".xml", ".md", ".bytes" };

        /// <summary>Load an asset, or null when it is missing or the type is not supported.</summary>
        public static T? Load<T>(string path) where T : class
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                return (T?)LoadUntyped(typeof(T), path);
            }
            catch (Exception ex)
            {
                Log.Warning($"[Resources] Load<{typeof(T).Name}>('{path}') failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>Load on a worker thread. Prefab / text / data parsing is off the main thread; GPU uploads still happen when first rendered.</summary>
        public static Task<T?> LoadAsync<T>(string path) where T : class
            => Task.Run(() => Load<T>(path));

        /// <summary>Resolve a load path to an existing absolute file, or null.</summary>
        public static string? ResolvePath(string path, params string[] extensions)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            path = path.Replace('\\', '/').Trim();
            var root = ProjectService.Current?.RootPath;

            foreach (var basePath in Candidates(path, root))
            {
                if (File.Exists(basePath)) return Path.GetFullPath(basePath);
                if (extensions == null) continue;
                foreach (var ext in extensions)
                {
                    var withExt = basePath + ext;
                    if (File.Exists(withExt)) return Path.GetFullPath(withExt);
                }
            }
            return null;
        }

        static System.Collections.Generic.IEnumerable<string> Candidates(string path, string? root)
        {
            if (Path.IsPathRooted(path)) { yield return path; yield break; }
            if (root == null) { yield return path; yield break; }
            yield return Path.Combine(root, path);
            yield return Path.Combine(root, "Assets", "Resources", path);
            yield return Path.Combine(root, "Resources", path);
            yield return Path.Combine(root, "Assets", path);
        }

        static object? LoadUntyped(Type t, string path)
        {
            if (t == typeof(Prefab))
            {
                var abs = ResolvePath(path, PrefabExt);
                return abs == null ? null : Prefab.Load(abs);
            }
            if (t == typeof(Texture2D))
            {
                var abs = ResolvePath(path, TextureExt);
                return abs == null ? null : Texture2D.FromFile(abs);
            }
            if (t == typeof(MaterialAsset))
            {
                var abs = ResolvePath(path, MaterialExt);
                return abs == null ? null : MaterialAsset.Load(abs);
            }
            if (typeof(DataAsset).IsAssignableFrom(t))
            {
                var abs = ResolvePath(path, DataExt);
                var asset = abs == null ? null : DataAsset.Load(abs);
                return asset != null && t.IsInstanceOfType(asset) ? asset : null;
            }
            if (t == typeof(AnimationClip))
            {
                var abs = ResolvePath(path, ClipExt);
                return abs == null ? null : AnimationClipAsset.Load(ToProjectRelative(abs));
            }
            if (t == typeof(string))
            {
                var abs = ResolvePath(path, TextExt);
                return abs == null ? null : File.ReadAllText(abs);
            }
            if (t == typeof(byte[]))
            {
                var abs = ResolvePath(path, TextExt);
                return abs == null ? null : File.ReadAllBytes(abs);
            }
            Log.Warning($"[Resources] Load<{t.Name}> is not supported.");
            return null;
        }

        static string ToProjectRelative(string abs)
        {
            var root = ProjectService.Current?.RootPath;
            if (string.IsNullOrEmpty(root)) return abs;
            var rel = Path.GetRelativePath(root, abs);
            return rel.StartsWith("..", StringComparison.Ordinal) ? abs : rel.Replace('\\', '/');
        }
    }
}
