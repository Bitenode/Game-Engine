#nullable enable
using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.Loader;
using System.Text.Json;
using Game_Engine.Core.Audio;
using Game_Engine.Core.Physics;

namespace Game_Engine.Core
{
    /// <summary>
    /// Loads build.json, scripts, and the startup scene. Desktop applies window size itself;
    /// Xbox calls <see cref="Load"/> on the GL thread.
    /// </summary>
    public static class PlayerBootstrap
    {
        public sealed class BuildConfig
        {
            public string ProductName = "Game";
            public string CompanyName = GameIdentity.DefaultCompany;
            public string Version = "1.0.0";
            public int Width = 1280, Height = 720;
            public bool Fullscreen;
            public string? StartupScene;
            public string DataDir = "";
            /// <summary>File name (relative to <see cref="DataDir"/>) → SHA-256 hex written by the build. Empty for older builds.</summary>
            public System.Collections.Generic.Dictionary<string, string> Hashes = new(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Thrown when a packaged file does not match the hash recorded in build.json.</summary>
        public sealed class IntegrityException : Exception
        {
            public IntegrityException(string message) : base(message) { }
        }

        public static string? TempRoot { get; private set; }
        public static string? LastScriptError { get; private set; }

        public static BuildConfig ReadConfig(string buildJsonPath)
        {
            if (string.IsNullOrEmpty(buildJsonPath) || !File.Exists(buildJsonPath))
                throw new FileNotFoundException("build.json not found.", buildJsonPath);

            var cfg = new BuildConfig { DataDir = Path.GetFullPath(Path.GetDirectoryName(buildJsonPath)!) };
            using var doc = JsonDocument.Parse(File.ReadAllText(buildJsonPath));
            var root = doc.RootElement;
            if (root.TryGetProperty("product", out var prod))
                cfg.ProductName = prod.GetString() ?? "Game";
            if (root.TryGetProperty("company", out var comp) && comp.ValueKind == JsonValueKind.String)
                cfg.CompanyName = comp.GetString() ?? GameIdentity.DefaultCompany;
            if (root.TryGetProperty("version", out var ver) && ver.ValueKind == JsonValueKind.String)
                cfg.Version = ver.GetString() ?? "1.0.0";
            if (root.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Object)
            {
                foreach (var h in hashes.EnumerateObject())
                    if (h.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(h.Value.GetString()))
                        cfg.Hashes[h.Name] = h.Value.GetString()!;
            }
            if (root.TryGetProperty("resolution", out var res))
            {
                if (res.TryGetProperty("width", out var w)) cfg.Width = w.GetInt32();
                if (res.TryGetProperty("height", out var h)) cfg.Height = h.GetInt32();
                if (res.TryGetProperty("fullscreen", out var fs)) cfg.Fullscreen = fs.GetBoolean();
            }
            if (root.TryGetProperty("startupScene", out var ss))
                cfg.StartupScene = ss.GetString();
            return cfg;
        }

        static bool s_sceneSerializationWired;

        /// <summary>
        /// Gives the scene loader its model and material loaders. Without these a MeshFilter that names a
        /// model keeps its placeholder cube, and a <c>.material</c> file loads without its texture slots.
        /// Every player host must call this before the first scene is loaded.
        /// </summary>
        public static void WireSceneSerialization()
        {
            if (s_sceneSerializationWired) return;
            s_sceneSerializationWired = true;

            SceneSerialization.ResolveMeshesFromModelPath = absPath =>
            {
                try { return Importers.ModelImporter.LoadModelMeshParts(absPath); }
                catch (Exception ex)
                {
                    Log.Warning($"[Player] Model import failed for '{Path.GetFileName(absPath)}': {ex.Message}");
                    return new System.Collections.Generic.List<Mesh>();
                }
            };

            SceneSerialization.ResolveMeshFromModelPath = absPath =>
            {
                try
                {
                    var list = Importers.ModelImporter.LoadModelMeshParts(absPath);
                    return list.Count > 0 ? list[0] : null;
                }
                catch (Exception ex)
                {
                    Log.Warning($"[Player] Model import failed for '{Path.GetFileName(absPath)}': {ex.Message}");
                    return null;
                }
            };

            SceneSerialization.ResolveMaterialFromPath = absPath =>
            {
                try { return ProjectService.MaterialsLoad(absPath); }
                catch { return null; }
            };
        }

        static System.Collections.Generic.List<Mesh> CollectMeshes(GameObject go)
        {
            var result = new System.Collections.Generic.List<Mesh>();
            void Walk(GameObject n)
            {
                foreach (var b in n.Behaviors)
                {
                    if (b is Component.MeshFilter mf && mf.Mesh != null)
                        result.Add(mf.Mesh);
                }
                foreach (var c in n.Children)
                    Walk(c);
            }
            Walk(go);
            return result;
        }

        /// <summary>Extract or reuse Assets.dll, set the runtime project, load scripts and the startup scene.</summary>
        public static BuildConfig Load(string buildJsonPath)
        {
            WireSceneSerialization();
            var cfg = ReadConfig(buildJsonPath);
            VerifyIntegrity(cfg);
            var extractedRoot = ExtractAssetDll(cfg.DataDir);
            LoadPrepared(cfg, extractedRoot);
            return cfg;
        }

        /// <summary>
        /// Finish player startup using an already-read <see cref="BuildConfig"/> and an already-extracted
        /// asset root (e.g. extracted on a background thread by the desktop host to keep the UI responsive).
        /// </summary>
        public static void LoadPrepared(BuildConfig cfg, string extractedRoot)
        {
            WireSceneSerialization();
            VerifyIntegrity(cfg);
            GameIdentity.Set(cfg.CompanyName, cfg.ProductName);
            AssetPathRemap.AllowCookedTextureFallback = true;
            TempRoot = extractedRoot;
            SetupProject(TempRoot, cfg.ProductName);
            Importers.CookedAssets.Load(cfg.DataDir, TempRoot);
            TryInstallInputBindings(cfg.DataDir, TempRoot);
            TryInstallRenderingSettings(cfg.DataDir, TempRoot);
            TryInstallPhysicsLayers(cfg.DataDir, TempRoot);
            TryInstallPhysicsSettings(cfg.DataDir, TempRoot);
            TryInstallAudioMixer(cfg.DataDir, TempRoot);

            LastScriptError = null;
            var scriptsDll = Path.Combine(cfg.DataDir, "GameScripts.dll");
            if (File.Exists(scriptsDll))
            {
                try
                {
                    RedirectEditorAssemblyToHost();
                    var alc = new AssemblyLoadContext("PlayerScripts", isCollectible: false);
                    alc.Resolving += (_, name) =>
                    {
                        // Resolving may only return an assembly with the requested simple name.
                        foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                        {
                            if (string.Equals(loaded.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase))
                                return loaded;
                        }
                        return null;
                    };
                    var scripts = alc.LoadFromAssemblyPath(scriptsDll);
                    ScriptTypeReload.NotePlayerScripts(scripts);

                    // Bind every script type now. A failed bind otherwise only shows up as components silently missing.
                    int typeCount;
                    try { typeCount = scripts.GetTypes().Length; }
                    catch (System.Reflection.ReflectionTypeLoadException rtle)
                    {
                        typeCount = 0;
                        foreach (var t in rtle.Types)
                            if (t != null) typeCount++;
                        var first = rtle.LoaderExceptions is { Length: > 0 } ? rtle.LoaderExceptions[0]?.Message : rtle.Message;
                        LastScriptError = "Some script types did not load: " + first;
                        Log.Warning("[Player] " + LastScriptError);
                    }
                    Log.Info($"[Player] Loaded GameScripts.dll ({typeCount} types)");
                }
                catch (Exception ex)
                {
                    LastScriptError = ex.Message;
                    Log.Warning($"[Player] Failed to load GameScripts.dll: {ex.Message}");
                }
            }
            else
                LastScriptError = "GameScripts.dll was not in the package.";

            if (!string.IsNullOrEmpty(cfg.StartupScene))
            {
                var scenePath = Path.Combine(cfg.DataDir, "Scenes", cfg.StartupScene);
                if (File.Exists(scenePath))
                {
                    Log.Info($"[Player] Loading startup scene: {cfg.StartupScene}");
                    SceneService.LoadFromFile(scenePath);
                }
                else
                    Log.Warning($"[Player] Startup scene not found: {scenePath}");
            }
        }

        /// <summary>
        /// Compare packaged files with the SHA-256 hashes in build.json. A build without hashes (older engine)
        /// is accepted; a mismatch or a missing hashed file throws <see cref="IntegrityException"/>.
        /// </summary>
        public static void VerifyIntegrity(BuildConfig cfg)
        {
            if (cfg.Hashes.Count == 0) return;
            if (string.Equals(s_verifiedDataDir, cfg.DataDir, StringComparison.OrdinalIgnoreCase)) return;
            var problems = new System.Collections.Generic.List<string>();
            foreach (var (file, expected) in cfg.Hashes)
            {
                var path = Path.Combine(cfg.DataDir, file);
                if (!File.Exists(path))
                {
                    problems.Add($"{file} is missing");
                    continue;
                }
                var actual = ComputeSha256(path);
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    problems.Add($"{file} was modified (hash mismatch)");
            }
            if (problems.Count > 0)
            {
                var msg = "The game files are damaged or were modified: " + string.Join("; ", problems) + ". Reinstall the game.";
                Log.Error("[Player] " + msg);
                throw new IntegrityException(msg);
            }
            s_verifiedDataDir = cfg.DataDir;
            Log.Info($"[Player] Verified {cfg.Hashes.Count} packaged file hash(es).");
        }

        static string? s_verifiedDataDir;

        public static string ComputeSha256(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
        }

        static bool s_redirectInstalled;

        /// <summary>
        /// GameScripts.dll is compiled against the editor assembly <c>Game_Engine</c>. A host that compiles
        /// Core into its own assembly (Xbox) has no assembly by that name, so every script type fails to bind.
        /// <see cref="AssemblyLoadContext.Resolving"/> rejects an assembly whose name differs from the request;
        /// <see cref="AppDomain.AssemblyResolve"/> does not, so the redirect lives there.
        /// </summary>
        public static void RedirectEditorAssemblyToHost()
        {
            if (s_redirectInstalled) return;
            s_redirectInstalled = true;
            var host = typeof(PlayerBootstrap).Assembly;
            if (string.Equals(host.GetName().Name, "Game_Engine", StringComparison.OrdinalIgnoreCase))
                return;
            AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
            {
                string requested;
                try { requested = new System.Reflection.AssemblyName(args.Name).Name ?? ""; }
                catch { return null; }
                return string.Equals(requested, "Game_Engine", StringComparison.OrdinalIgnoreCase) ? host : null;
            };
        }

        /// <summary>
        /// Asset root for <paramref name="dataDir"/>: <c>Data</c> itself for loose builds (<c>Data/Assets</c>),
        /// otherwise Assets.dll unpacked once into a temp cache. <paramref name="progress"/> gets 0..1 while unpacking.
        /// </summary>
        public static string ExtractAssetDll(string dataDir, Action<float>? progress = null)
        {
            var dllPath = Path.Combine(dataDir, "Assets.dll");
            if (!File.Exists(dllPath))
            {
                // Loose layout: Data/Assets is already the project Assets folder.
                var loose = Path.Combine(dataDir, "Assets");
                if (Directory.Exists(loose))
                    return dataDir;
                var empty = Path.Combine(Path.GetTempPath(), "EnginePlayerCache", "empty");
                Directory.CreateDirectory(Path.Combine(empty, "Assets"));
                return empty;
            }

            var fi = new FileInfo(dllPath);
            var cacheKey = $"{fi.Length:X}_{fi.LastWriteTimeUtc.Ticks:X}";
            var cacheRoot = Path.Combine(Path.GetTempPath(), "EnginePlayerCache", cacheKey);
            var assetsDir = Path.Combine(cacheRoot, "Assets");
            var marker = Path.Combine(cacheRoot, ".extract-ok");
            RemoveAbandonedCaches(Path.GetDirectoryName(cacheRoot)!, cacheRoot);
            if (File.Exists(marker) && Directory.Exists(assetsDir))
            {
                try { File.SetLastWriteTimeUtc(marker, DateTime.UtcNow); } catch { }
                return cacheRoot;
            }

            try { if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, recursive: true); } catch { }
            Directory.CreateDirectory(assetsDir);
            try
            {
                Log.Info($"[Player] Unpacking Assets.dll ({new FileInfo(dllPath).Length / (1024.0 * 1024.0):F0} MB)...");
                var started = DateTime.UtcNow;
                ExtractWithProgress(dllPath, assetsDir, progress);
                File.WriteAllText(marker, DateTime.UtcNow.ToString("o"));
                Log.Info($"[Player] Assets.dll unpacked in {(DateTime.UtcNow - started).TotalSeconds:F0} s.");
            }
            catch (Exception ex)
            {
                Log.Warning($"[Player] Failed to extract Assets.dll: {ex.Message}");
            }
            return cacheRoot;
        }

        static void ExtractWithProgress(string zipPath, string destDir, Action<float>? progress)
        {
            using var zip = ZipFile.OpenRead(zipPath);
            long total = 0;
            foreach (var e in zip.Entries) total += e.Length;
            var root = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            long done = 0;
            var lastReport = DateTime.MinValue;
            foreach (var entry in zip.Entries)
            {
                var dest = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(dest);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
                done += entry.Length;
                var now = DateTime.UtcNow;
                if (progress != null && (now - lastReport).TotalMilliseconds >= 200)
                {
                    lastReport = now;
                    progress(total > 0 ? (float)done / total : 1f);
                }
            }
            progress?.Invoke(1f);
        }

        /// <summary>
        /// Delete unpack caches nobody finishes or uses: half-extracted folders (no marker) older than an hour,
        /// and complete ones not launched for 30 days. Each new build of a packed game gets a new cache folder.
        /// </summary>
        static void RemoveAbandonedCaches(string cacheParent, string current)
        {
            try
            {
                if (!Directory.Exists(cacheParent)) return;
                var now = DateTime.UtcNow;
                foreach (var dir in Directory.EnumerateDirectories(cacheParent))
                {
                    if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(Path.GetFileName(dir), "empty", StringComparison.OrdinalIgnoreCase)) continue;
                    var marker = Path.Combine(dir, ".extract-ok");
                    bool stale = File.Exists(marker)
                        ? now - File.GetLastWriteTimeUtc(marker) > TimeSpan.FromDays(30)
                        : now - Directory.GetCreationTimeUtc(dir) > TimeSpan.FromHours(1);
                    if (!stale) continue;
                    try { Directory.Delete(dir, recursive: true); } catch { /* in use by another running build */ }
                }
            }
            catch { }
        }

        public static void SetupProject(string rootPath, string productName)
        {
            Directory.CreateDirectory(Path.Combine(rootPath, "Scenes"));
            Directory.CreateDirectory(Path.Combine(rootPath, "Assets"));
            var proj = new Project
            {
                Id = Guid.NewGuid(),
                Name = productName,
                RootPath = rootPath,
                Version = 1,
                EngineVersion = ProjectService.EngineVersion,
                CreatedUtc = DateTime.UtcNow,
                ModifiedUtc = DateTime.UtcNow
            };
            ProjectService.SetRuntime(proj);
            Input.Input.ResetToEngineDefaults();
        }

        public static void TryInstallInputBindings(string dataDir, string? projectRoot)
        {
            if (string.IsNullOrEmpty(projectRoot)) return;
            var src = Path.Combine(dataDir, "ProjectSettings", "input.bindings.json");
            if (!File.Exists(src)) return;
            try
            {
                var dstDir = Path.Combine(projectRoot, "ProjectSettings");
                var dst = Path.Combine(dstDir, "input.bindings.json");
                // Loose layout: Data is the project root, so the file is already in place.
                // Copying it onto itself fails in a read-only package and the bindings were never loaded.
                if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(dstDir);
                    File.Copy(src, dst, overwrite: true);
                }
                Input.Input.ResetToEngineDefaults();
                Input.Input.TryLoadBindingsFromProject();
            }
            catch (Exception ex)
            {
                Log.Warning($"[Player] Could not load input bindings: {ex.Message}");
            }
        }

        public static void TryInstallRenderingSettings(string dataDir, string? projectRoot)
        {
            if (string.IsNullOrEmpty(projectRoot)) return;
            var src = Path.Combine(dataDir, "ProjectSettings", "rendering.json");
            if (!File.Exists(src)) return;
            try
            {
                var dstDir = Path.Combine(projectRoot, "ProjectSettings");
                var dst = Path.Combine(dstDir, "rendering.json");
                if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(dstDir);
                    File.Copy(src, dst, overwrite: true);
                }
                Rendering.ProjectRenderingSettings.Load(ProjectService.Current);
            }
            catch (Exception ex)
            {
                Log.Warning($"[Player] Could not load rendering settings: {ex.Message}");
            }
        }

        public static void TryInstallPhysicsLayers(string dataDir, string? projectRoot)
        {
            if (string.IsNullOrEmpty(projectRoot)) return;
            var src = Path.Combine(dataDir, "ProjectSettings", PhysicsLayers.SettingsFileName);
            if (!File.Exists(src)) return;
            try
            {
                var dstDir = Path.Combine(projectRoot, "ProjectSettings");
                var dst = Path.Combine(dstDir, PhysicsLayers.SettingsFileName);
                if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(dstDir);
                    File.Copy(src, dst, overwrite: true);
                }
                PhysicsLayers.EnsureProjectHooks();
                PhysicsLayers.TryLoadFromProject();
            }
            catch (Exception ex)
            {
                Log.Warning($"[Player] Could not load physics layers: {ex.Message}");
            }
        }

        public static void TryInstallPhysicsSettings(string dataDir, string? projectRoot)
        {
            if (string.IsNullOrEmpty(projectRoot)) return;
            var src = Path.Combine(dataDir, "ProjectSettings", PhysicsSettings.SettingsFileName);
            if (!File.Exists(src)) return;
            try
            {
                var dstDir = Path.Combine(projectRoot, "ProjectSettings");
                var dst = Path.Combine(dstDir, PhysicsSettings.SettingsFileName);
                if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(dstDir);
                    File.Copy(src, dst, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[Player] Could not install physics settings: {ex.Message}");
            }
        }

        public static void TryInstallAudioMixer(string dataDir, string? projectRoot)
        {
            if (string.IsNullOrEmpty(projectRoot)) return;
            var src = Path.Combine(dataDir, "ProjectSettings", AudioMixer.SettingsFileName);
            try
            {
                if (File.Exists(src))
                {
                    var dstDir = Path.Combine(projectRoot, "ProjectSettings");
                    var dst = Path.Combine(dstDir, AudioMixer.SettingsFileName);
                    if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.CreateDirectory(dstDir);
                        File.Copy(src, dst, overwrite: true);
                    }
                }
                AudioMixer.EnsureProjectHooks();
                AudioMixer.TryLoadFromProject();
            }
            catch (Exception ex)
            {
                Log.Warning($"[Player] Could not load audio mixer: {ex.Message}");
            }
        }
    }
}
