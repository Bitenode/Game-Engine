using Avalonia;
using System;
using System.Collections.Generic;
using System.IO;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Importers;
using Game_Engine.Core.Rendering.GPU;

namespace Game_Engine
{
    internal static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            // Initialize file logging and global crash handlers under %LOCALAPPDATA%/GameEngine/Logs
            try
            {
                var logsDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GameEngine", "Logs");
                FileLogger.Start(logsDir, "editor");
                FileLogger.FatalCrash += _ => SceneRecovery.TryWriteEmergency("crash");
            }
            catch { }

            // Cache linked shader binaries on disk so ANGLE doesn't re-run HLSL compilation
            // on every launch or when opening additional Scene/Game views.
            try
            {
                ShaderProgram.BinaryCacheDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GameEngine", "ShaderCache");
            }
            catch { }

            WireSceneSerialization();           // set the delegates once at startup
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        static void WireSceneSerialization()
        {
            // Uses binary disk cache (MeshImportCache) when available; falls back to Assimp ImportModel + DFS mesh list.
            SceneSerialization.ResolveMeshesFromModelPath = absPath =>
            {
                try
                {
                    return ModelImporter.LoadModelMeshParts(absPath);
                }
                catch (Exception ex)
                {
                    WarnModelImportFailed(absPath, ex);
                    return new List<Mesh>();
                }
            };

            SceneSerialization.ResolveMeshFromModelPath = absPath =>
            {
                try
                {
                    var list = ModelImporter.LoadModelMeshParts(absPath);
                    return list.Count > 0 ? list[0] : null;
                }
                catch (Exception ex)
                {
                    WarnModelImportFailed(absPath, ex);
                    return null;
                }
            };

            // Wire up the material-from-path resolver so scene deserialization
            // can load .material files via ProjectService (same path the inspector uses).
            // Without this, FromDto falls through to a scalar-only fallback that has no textures.
            SceneSerialization.ResolveMaterialFromPath = absPath =>
            {
                try
                {
                    return ProjectService.MaterialsLoad(absPath);
                }
                catch
                {
                    return null;
                }
            };
        }

        static readonly HashSet<string> s_failedModelImports = new(StringComparer.OrdinalIgnoreCase);

        static void WarnModelImportFailed(string absPath, Exception ex)
        {
            lock (s_failedModelImports)
            {
                if (!s_failedModelImports.Add(absPath ?? "")) return;
            }
            Log.Warning($"[Import] Model '{absPath}' could not be loaded for the scene; its mesh stays empty. {ex.GetType().Name}: {ex.Message}");
        }

        /// <summary>Depth-first: every <see cref="MeshFilter.Mesh"/> in stable order (matches b09ed5c).</summary>
        static List<Mesh> CollectMeshes(GameObject go)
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

        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<App>()
                         .UsePlatformDetect()
                         .WithInterFont()
                         .LogToTrace();
    }
}
