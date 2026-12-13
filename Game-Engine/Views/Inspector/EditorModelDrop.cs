#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Input;
using Game_Engine.Core;
using Game_Engine.Core.Editor;
using Game_Engine.Core.Importers;

namespace Game_Engine.Views.Inspector;

/// <summary>Shared helpers for dropping / importing 3D model assets into the scene.</summary>
public static class EditorModelDrop
{
    static readonly string[] ModelExtensions =
    {
        ".fbx", ".obj", ".gltf", ".glb", ".dae", ".3ds", ".blend", ".stl", ".ply"
    };

    public static bool IsModelExtension(string? pathOrExt)
    {
        if (string.IsNullOrWhiteSpace(pathOrExt)) return false;
        var ext = pathOrExt.StartsWith('.') && pathOrExt.IndexOf('/', StringComparison.Ordinal) < 0
                  && pathOrExt.IndexOf('\\') < 0
            ? pathOrExt
            : Path.GetExtension(pathOrExt);
        foreach (var e in ModelExtensions)
            if (ext.Equals(e, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    public static string? TryGetDroppedModelPath(DragEventArgs e)
    {
        foreach (var candidate in ObjectReferenceEditor.EnumerateDropPaths(e))
        {
            if (IsModelExtension(candidate))
                return candidate;
        }
        return null;
    }

    public static string? TryGetDroppedPrefabPath(DragEventArgs e)
    {
        foreach (var candidate in ObjectReferenceEditor.EnumerateDropPaths(e))
        {
            if (candidate.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                return candidate;
        }
        return null;
    }

    public static string ToProjectRelative(string path)
    {
        try
        {
            var proj = ProjectService.Current;
            if (proj == null) return path.Replace('\\', '/');
            var abs = Path.GetFullPath(path);
            var root = Path.GetFullPath(proj.RootPath);
            if (abs.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return Path.GetRelativePath(root, abs).Replace('\\', '/');
            return abs.Replace('\\', '/');
        }
        catch { return path.Replace('\\', '/'); }
    }

    /// <summary>
    /// Import a model file as a new hierarchy root (or child of <paramref name="parent"/>).
    /// Runs Assimp on a background job and attaches on the UI thread.
    /// </summary>
    public static async Task<GameObject?> ImportModelIntoSceneAsync(string path, GameObject? parent)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Log.Warning($"[ModelDrop] File not found: {path}");
            return null;
        }

        try
        {
            var go = await EditorJobScheduler.RunAsync(_ => ModelImporter.ImportModel(path));
            await EditorJobScheduler.InvokeOnUiAsync(() =>
            {
                if (parent != null)
                    parent.AddChild(go);
                else
                    SceneService.Add(go);

                SelectionService.Set(go);
                SceneService.NotifyChanged();
                Log.Success($"Imported model: {Path.GetFileName(path)}");
            });
            return go;
        }
        catch (Exception ex)
        {
            await EditorJobScheduler.InvokeOnUiAsync(() => Log.Error(ex, "Model import failed"));
            return null;
        }
    }
}
