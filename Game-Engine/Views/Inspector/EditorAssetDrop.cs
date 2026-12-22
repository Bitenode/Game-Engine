#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Input;
using Game_Engine.Core;
using Game_Engine.Core.Component;

namespace Game_Engine.Views.Inspector;

/// <summary>Drops that modify an existing object: material assets (assign) and behavior scripts (add component).</summary>
public static class EditorAssetDrop
{
    public static bool IsMaterialPath(string? path)
        => path != null && (path.EndsWith(".material", StringComparison.OrdinalIgnoreCase)
                            || path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase));

    public static bool IsScriptPath(string? path)
        => path != null && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    public static string? TryGetDroppedAssignablePath(DragEventArgs e)
    {
        foreach (var candidate in ObjectReferenceEditor.EnumerateDropPaths(e))
            if (IsMaterialPath(candidate) || IsScriptPath(candidate))
                return candidate;
        return null;
    }

    /// <summary>Assign a material or add a script component to <paramref name="go"/> (undoable). Returns false when nothing applied.</summary>
    public static bool ApplyToObject(string path, GameObject go)
    {
        if (IsMaterialPath(path)) return AssignMaterial(go, EditorModelDrop.ToProjectRelative(path));
        if (IsScriptPath(path)) return AddScript(go, path);
        return false;
    }

    public static bool AssignMaterial(GameObject go, string relPath)
    {
        var mr = go.Behaviors.OfType<MeshRenderer>().FirstOrDefault();
        if (mr == null)
        {
            Log.Warning($"[Drop] '{go.Name}' has no MeshRenderer to receive {Path.GetFileName(relPath)}.");
            return false;
        }

        var oldPaths = new List<string>(mr.MaterialPaths ?? new List<string>());
        var oldMat = mr.Material;
        var newPaths = new List<string> { relPath };
        if (oldPaths.Count > 1) newPaths.AddRange(oldPaths.Skip(1));

        void Apply(List<string> paths, Material? fallback)
        {
            mr.MaterialPaths = new List<string>(paths);
            mr.ResolveMaterials();
            if (paths.Count == 0) mr.Material = fallback;
            SceneService.NotifyChanged();
        }

        UndoService.RecordAction($"Assign Material {Path.GetFileNameWithoutExtension(relPath)}",
            undo: () => Apply(oldPaths, oldMat),
            redo: () => Apply(newPaths, oldMat),
            executeNow: true);
        Log.Info($"[Drop] Assigned {Path.GetFileName(relPath)} to {go.Name}");
        return true;
    }

    public static bool AddScript(GameObject go, string scriptPath)
    {
        var full = Path.GetFullPath(scriptPath);
        var (_, scripts) = ComponentCatalog.Get();
        var info = scripts.FirstOrDefault(s => string.Equals(Path.GetFullPath(s.FilePath), full, StringComparison.OrdinalIgnoreCase)
                                               && string.Equals(s.Name, Path.GetFileNameWithoutExtension(full), StringComparison.Ordinal))
                   ?? scripts.FirstOrDefault(s => string.Equals(Path.GetFullPath(s.FilePath), full, StringComparison.OrdinalIgnoreCase));
        if (info == null)
        {
            Log.Warning($"[Drop] {Path.GetFileName(scriptPath)} does not declare a Behavior class.");
            return false;
        }

        var type = ScriptTypeReload.TryResolveLatestType(info.FullName);
        if (type == null)
        {
            Log.Warning($"[Drop] {info.Name} is not compiled yet. Build scripts, then drop it again.");
            return false;
        }

        Behavior b;
        try { b = (Behavior)Activator.CreateInstance(type)!; }
        catch (Exception ex) { Log.Error($"[Drop] Could not create {info.Name}: {ex.Message}"); return false; }

        go.AddBehavior(b);
        UndoService.RecordAction($"Add {info.Name}",
            undo: () => go.RemoveBehavior(b),
            redo: () => go.AddBehavior(b));
        SelectionService.Set(go);
        SceneService.NotifyChanged();
        Log.Info($"[Drop] Added {info.Name} to {go.Name}");
        return true;
    }
}
