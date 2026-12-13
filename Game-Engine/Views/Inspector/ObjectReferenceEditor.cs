using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Game_Engine.Core;
using Game_Engine.Core.Importers;

namespace Game_Engine.Views.Inspector;

/// <summary>
/// Shared drag-drop / combo editors for scene and asset references
/// (GameObject, Behavior/component, Mesh assets).
/// </summary>
public static class ObjectReferenceEditor
{
    static readonly HashSet<string> ModelExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".fbx", ".obj", ".gltf", ".glb", ".dae", ".3ds", ".blend", ".stl", ".ply"
    };

    static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".tga", ".bmp", ".tiff", ".tif", ".gif", ".webp", ".dds", ".psd", ".psb"
    };

    static readonly HashSet<string> MaterialExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".material"
    };

    static readonly HashSet<string> PrefabExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".prefab"
    };

    static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".ogg", ".mp3", ".flac", ".aiff", ".aif", ".wma", ".m4a"
    };

    /// <summary>
    /// Infer an <see cref="AssetPathEditorOptions"/> for string *Path fields that lack
    /// an explicit <see cref="AssetPathAttribute"/>.
    /// </summary>
    public static AssetPathEditorOptions? InferPathOptions(string propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName)) return null;
        if (!propertyName.EndsWith("Path", StringComparison.OrdinalIgnoreCase) &&
            !propertyName.EndsWith("File", StringComparison.OrdinalIgnoreCase) &&
            !propertyName.EndsWith("Asset", StringComparison.OrdinalIgnoreCase))
            return null;

        var n = propertyName;
        if (ContainsAny(n, "Texture", "Image", "Albedo", "Diffuse", "Normal", "Mask", "Specular",
                "Emission", "Emissive", "AO", "Occlusion", "Height", "Bump", "Icon", "Sprite", "Cubemap", "Skybox"))
        {
            return WithLabel(AssetPathEditor.Image, n);
        }

        // Prefer specific anim / graph tokens before generic "Clip" (BoneClipPath, etc.).
        if (ContainsAny(n, "BoneAnim", "BoneClip") ||
            (ContainsAny(n, "Anim") && !ContainsAny(n, "Texture", "Image")))
        {
            return new AssetPathEditorOptions
            {
                Label = n,
                Watermark = "(none — import or drop .boneanim)",
                DropHint = "Drop .boneanim here",
                DialogTitle = "Import Bone Animation",
                Filters = new List<FileDialogFilter>
                {
                    new() { Name = "Bone Animation", Extensions = { "boneanim" } },
                    new() { Name = "All Files", Extensions = { "*" } }
                },
                AcceptedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".boneanim" }
            };
        }

        if (ContainsAny(n, "BiomeGraph"))
        {
            return new AssetPathEditorOptions
            {
                Label = n,
                Watermark = "(none — import or drop .biomegraph)",
                DropHint = "Drop .biomegraph here",
                DialogTitle = "Import Biome Graph",
                Filters = new List<FileDialogFilter>
                {
                    new() { Name = "Biome Graph", Extensions = { "biomegraph" } },
                    new() { Name = "All Files", Extensions = { "*" } }
                },
                AcceptedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".biomegraph" }
            };
        }

        if (ContainsAny(n, "Blueprint"))
        {
            return new AssetPathEditorOptions
            {
                Label = n,
                Watermark = "(none — import or drop .blueprint)",
                DropHint = "Drop .blueprint here",
                DialogTitle = "Import Blueprint",
                Filters = new List<FileDialogFilter>
                {
                    new() { Name = "Blueprint", Extensions = { "blueprint" } },
                    new() { Name = "All Files", Extensions = { "*" } }
                },
                AcceptedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".blueprint" }
            };
        }

        if (ContainsAny(n, "Shader"))
        {
            return new AssetPathEditorOptions
            {
                Label = n,
                Watermark = "(none — import or drop .shader)",
                DropHint = "Drop .shader / .shadergraph here",
                DialogTitle = "Import Shader",
                Filters = new List<FileDialogFilter>
                {
                    new() { Name = "Shaders", Extensions = { "shader", "shadergraph" } },
                    new() { Name = "All Files", Extensions = { "*" } }
                },
                AcceptedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { ".shader", ".shadergraph" }
            };
        }

        if (ContainsAny(n, "Audio", "Sound", "Music", "Sfx", "Voice") ||
            (ContainsAny(n, "Clip") && !ContainsAny(n, "Bone", "Anim")))
            return WithLabel(AssetPathEditor.AudioClip, n);

        if (ContainsAny(n, "Prefab", "SceneAsset"))
        {
            return new AssetPathEditorOptions
            {
                Label = n,
                Watermark = "(none — import or drop .prefab)",
                DropHint = "Drop .prefab here",
                DialogTitle = "Import Prefab",
                Filters = new List<FileDialogFilter>
                {
                    new() { Name = "Prefabs", Extensions = { "prefab" } },
                    new() { Name = "All Files", Extensions = { "*" } }
                },
                AcceptedExtensions = PrefabExtensions
            };
        }

        if (ContainsAny(n, "Model", "Mesh", "Fbx", "Geometry"))
            return WithLabel(AssetPathEditor.VegetationMesh, n);

        if (ContainsAny(n, "Material", "Mat"))
        {
            return new AssetPathEditorOptions
            {
                Label = n,
                Watermark = "(none — import or drop .material)",
                DropHint = "Drop .material here",
                DialogTitle = "Import Material",
                Filters = new List<FileDialogFilter>
                {
                    new() { Name = "Materials", Extensions = { "material", "mat" } },
                    new() { Name = "All Files", Extensions = { "*" } }
                },
                AcceptedExtensions = new HashSet<string>(
                    MaterialExtensions.Concat(new[] { ".mat" }), StringComparer.OrdinalIgnoreCase)
            };
        }

        // Unknown *Path strings stay as plain text (avoid hijacking bone/node name fields).
        return null;
    }

    static AssetPathEditorOptions WithLabel(AssetPathEditorOptions preset, string label) => new()
    {
        Label = label,
        Watermark = preset.Watermark,
        DropHint = preset.DropHint,
        DialogTitle = preset.DialogTitle,
        Filters = preset.Filters,
        AcceptedExtensions = preset.AcceptedExtensions
    };

    static bool ContainsAny(string name, params string[] tokens)
    {
        foreach (var t in tokens)
        {
            if (name.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    /// <summary>GameObject reference: scene combo + hierarchy / .prefab drop.</summary>
    public static Control CreateGameObjectField(
        object target,
        PropertyInfo prop,
        Action<object, PropertyInfo>? beginEdit,
        Action<object, PropertyInfo>? commitEdit)
    {
        return CreateGameObjectField(
            () => prop.GetValue(target) as GameObject,
            go => prop.SetValue(target, go),
            () => beginEdit?.Invoke(target, prop),
            () => commitEdit?.Invoke(target, prop),
            acceptPrefabInstantiate: true);
    }

    /// <summary>GameObject list slot / unbound setter variant.</summary>
    public static Control CreateGameObjectField(
        Func<GameObject?> getValue,
        Action<GameObject?> setValue,
        Action? beginEdit = null,
        Action? commitEdit = null,
        bool acceptPrefabInstantiate = true)
    {
        var container = new StackPanel { Spacing = 4 };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var goList = BuildSceneGoList();
        var combo = new ComboBox
        {
            Width = 220,
            ItemsSource = goList,
            DisplayMemberBinding = new Binding(nameof(RefItem.Label))
        };

        void SyncCombo(GameObject? current)
        {
            if (current == null) { combo.SelectedIndex = 0; return; }
            var items = combo.ItemsSource as List<RefItem> ?? goList;
            var idx = items.FindIndex(i => ReferenceEquals(i.GO, current));
            combo.SelectedIndex = idx >= 0 ? idx : 0;
        }

        SyncCombo(getValue());

        var refLabel = new TextBlock
        {
            Opacity = 0.6,
            FontSize = 11,
            Margin = new Thickness(2, 0, 0, 0)
        };
        void UpdateRefLabel()
        {
            var cur = getValue();
            refLabel.Text = cur != null ? $"→ {cur.Name}" : "(no reference)";
        }
        UpdateRefLabel();

        combo.DropDownOpened += (_, _) =>
        {
            var fresh = BuildSceneGoList();
            combo.ItemsSource = fresh;
            SyncCombo(getValue());
            beginEdit?.Invoke();
        };

        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not RefItem sel) return;
            setValue(sel.GO);
            SceneService.NotifyChanged();
            commitEdit?.Invoke();
            UpdateRefLabel();
        };

        var btnClear = new Button { Content = "Clear", Padding = new Thickness(6, 2) };
        btnClear.Click += (_, _) =>
        {
            beginEdit?.Invoke();
            setValue(null);
            combo.SelectedIndex = 0;
            SceneService.NotifyChanged();
            commitEdit?.Invoke();
            UpdateRefLabel();
        };

        row.Children.Add(combo);
        row.Children.Add(btnClear);
        container.Children.Add(row);
        container.Children.Add(refLabel);

        var dropHint = acceptPrefabInstantiate
            ? "Drop GameObject or .prefab here"
            : "Drop GameObject here";
        var dropZone = MakeDropZone(dropHint);
        DragDrop.SetAllowDrop(dropZone, true);

        dropZone.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (e.Payload().GetGameObject() != null)
            {
                e.DragEffects = DragDropEffects.Link;
                e.Handled = true;
                return;
            }

            if (acceptPrefabInstantiate && IsPrefabDrop(e))
            {
                e.DragEffects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }

            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        dropZone.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var go = e.Payload().GetGameObject();
            if (go != null)
            {
                beginEdit?.Invoke();
                setValue(go);
                SyncCombo(go);
                SceneService.NotifyChanged();
                commitEdit?.Invoke();
                UpdateRefLabel();
                e.Handled = true;
                return;
            }

            if (!acceptPrefabInstantiate) return;

            var prefabPath = TryGetDroppedPathWithExt(e, PrefabExtensions);
            if (prefabPath == null) return;

            var rel = AssetPathEditor.ToProjectRelative(prefabPath);
            var prefab = Prefab.Load(rel);
            var instance = prefab?.Instantiate();
            if (instance == null) return;

            beginEdit?.Invoke();
            setValue(instance);
            SyncCombo(instance);
            SceneService.NotifyChanged();
            commitEdit?.Invoke();
            UpdateRefLabel();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        container.Children.Add(dropZone);
        return container;
    }

    /// <summary>
    /// Behavior / component reference: pick a scene GameObject that has T,
    /// or drop a GameObject and resolve the component.
    /// </summary>
    public static Control CreateBehaviorField(
        object target,
        PropertyInfo prop,
        Type behaviorType,
        Action<object, PropertyInfo>? beginEdit,
        Action<object, PropertyInfo>? commitEdit)
    {
        if (!typeof(Behavior).IsAssignableFrom(behaviorType))
            return new TextBlock { Text = behaviorType.Name, Opacity = 0.6 };

        var container = new StackPanel { Spacing = 4 };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var items = BuildBehaviorList(behaviorType);
        var combo = new ComboBox
        {
            Width = 240,
            ItemsSource = items,
            DisplayMemberBinding = new Binding(nameof(BehaviorRefItem.Label))
        };

        void SyncCombo(Behavior? current)
        {
            var list = combo.ItemsSource as List<BehaviorRefItem> ?? items;
            if (current == null) { combo.SelectedIndex = 0; return; }
            var idx = list.FindIndex(i => ReferenceEquals(i.Behavior, current));
            combo.SelectedIndex = idx >= 0 ? idx : 0;
        }

        SyncCombo(prop.GetValue(target) as Behavior);

        var refLabel = new TextBlock { Opacity = 0.6, FontSize = 11 };
        void UpdateLabel()
        {
            var cur = prop.GetValue(target) as Behavior;
            refLabel.Text = cur?.gameObject != null
                ? $"→ {cur.gameObject.Name}.{behaviorType.Name}"
                : "(no reference)";
        }
        UpdateLabel();

        combo.DropDownOpened += (_, _) =>
        {
            var fresh = BuildBehaviorList(behaviorType);
            combo.ItemsSource = fresh;
            SyncCombo(prop.GetValue(target) as Behavior);
            beginEdit?.Invoke(target, prop);
        };

        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not BehaviorRefItem sel) return;
            prop.SetValue(target, sel.Behavior);
            SceneService.NotifyChanged();
            commitEdit?.Invoke(target, prop);
            UpdateLabel();
        };

        var btnClear = new Button { Content = "Clear", Padding = new Thickness(6, 2) };
        btnClear.Click += (_, _) =>
        {
            beginEdit?.Invoke(target, prop);
            prop.SetValue(target, null);
            combo.SelectedIndex = 0;
            SceneService.NotifyChanged();
            commitEdit?.Invoke(target, prop);
            UpdateLabel();
        };

        row.Children.Add(combo);
        row.Children.Add(btnClear);
        container.Children.Add(row);
        container.Children.Add(refLabel);

        var dropZone = MakeDropZone($"Drop GameObject with {behaviorType.Name}");
        DragDrop.SetAllowDrop(dropZone, true);

        dropZone.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var go = e.Payload().GetGameObject();
            if (go != null && FindBehavior(go, behaviorType) != null)
            {
                e.DragEffects = DragDropEffects.Link;
                e.Handled = true;
                return;
            }
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        dropZone.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var go = e.Payload().GetGameObject();
            var beh = go != null ? FindBehavior(go, behaviorType) : null;
            if (beh == null) return;

            beginEdit?.Invoke(target, prop);
            prop.SetValue(target, beh);
            SyncCombo(beh);
            SceneService.NotifyChanged();
            commitEdit?.Invoke(target, prop);
            UpdateLabel();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        container.Children.Add(dropZone);
        return container;
    }

    /// <summary>Wraps a Mesh primitive combo with a model-asset drop zone.</summary>
    public static Control WrapMeshField(
        Control primitiveCombo,
        object target,
        PropertyInfo prop,
        Action<object, PropertyInfo>? beginEdit,
        Action<object, PropertyInfo>? commitEdit)
    {
        var container = new StackPanel { Spacing = 4 };
        container.Children.Add(primitiveCombo);

        var status = new TextBlock
        {
            Text = DescribeMesh(prop.GetValue(target) as Mesh),
            Opacity = 0.6,
            FontSize = 11
        };
        container.Children.Add(status);

        var dropZone = MakeDropZone("Drop model (.fbx/.obj/.glb…) here");
        DragDrop.SetAllowDrop(dropZone, true);

        dropZone.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (TryGetDroppedPathWithExt(e, ModelExtensions) != null)
            {
                e.DragEffects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        dropZone.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var path = TryGetDroppedPathWithExt(e, ModelExtensions);
            if (path == null) return;

            try
            {
                var parts = ModelImporter.LoadModelMeshParts(path);
                var mesh = parts?.FirstOrDefault();
                if (mesh == null)
                {
                    status.Text = "Could not load mesh from model";
                    e.Handled = true;
                    return;
                }

                beginEdit?.Invoke(target, prop);
                prop.SetValue(target, mesh);

                var rel = AssetPathEditor.ToProjectRelative(path);
                TrySetSiblingString(target, prop.Name + "Path", rel);
                TrySetSiblingString(target, "ModelPath", rel);

                status.Text = $"→ {Path.GetFileName(path)} ({mesh.Vertices.Length} verts)";
                SceneService.NotifyChanged();
                commitEdit?.Invoke(target, prop);
            }
            catch (Exception ex)
            {
                status.Text = $"Load failed: {ex.Message}";
                Log.Warning($"Mesh drop failed: {ex.Message}");
            }

            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        container.Children.Add(dropZone);
        return container;
    }

    /// <summary>Adds project/OS image drop support beside an existing texture row.</summary>
    public static void AttachTextureDrop(
        Border dropHost,
        TextBlock hint,
        object owner,
        PropertyInfo prop,
        Action<string> applyAbsolutePath,
        Action clear)
    {
        hint.Text = "Drop texture here (.png/.jpg/.tga…)";
        DragDrop.SetAllowDrop(dropHost, true);

        dropHost.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (TryGetDroppedPathWithExt(e, ImageExtensions) != null)
            {
                e.DragEffects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        dropHost.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var path = TryGetDroppedPathWithExt(e, ImageExtensions);
            if (path == null) return;
            applyAbsolutePath(path);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        // Right-click clear is already on Clear button; keep host clickable for drop only.
        _ = clear;
        _ = owner;
        _ = prop;
    }

    public static bool IsModelPath(string? path)
        => !string.IsNullOrWhiteSpace(path) && ModelExtensions.Contains(Path.GetExtension(path));

    public static bool IsImagePath(string? path)
        => !string.IsNullOrWhiteSpace(path) && ImageExtensions.Contains(Path.GetExtension(path));

    // ── helpers ──────────────────────────────────────────────────────────────

    sealed class RefItem
    {
        public string Label { get; init; } = "";
        public GameObject? GO { get; init; }
    }

    sealed class BehaviorRefItem
    {
        public string Label { get; init; } = "";
        public Behavior? Behavior { get; init; }
    }

    static List<RefItem> BuildSceneGoList()
    {
        var list = new List<RefItem> { new() { Label = "(None)", GO = null } };
        foreach (var root in SceneService.Root)
            CollectGos(root, "", list);
        return list;
    }

    static void CollectGos(GameObject go, string prefix, List<RefItem> list)
    {
        var label = string.IsNullOrEmpty(prefix) ? go.Name : $"{prefix}/{go.Name}";
        list.Add(new RefItem { Label = label, GO = go });
        foreach (var child in go.Children)
            CollectGos(child, label, list);
    }

    static List<BehaviorRefItem> BuildBehaviorList(Type behaviorType)
    {
        var list = new List<BehaviorRefItem> { new() { Label = "(None)", Behavior = null } };
        foreach (var root in SceneService.Root)
            CollectBehaviors(root, "", behaviorType, list);
        return list;
    }

    static void CollectBehaviors(GameObject go, string prefix, Type behaviorType, List<BehaviorRefItem> list)
    {
        var label = string.IsNullOrEmpty(prefix) ? go.Name : $"{prefix}/{go.Name}";
        var beh = FindBehavior(go, behaviorType);
        if (beh != null)
            list.Add(new BehaviorRefItem { Label = $"{label} ({behaviorType.Name})", Behavior = beh });

        foreach (var child in go.Children)
            CollectBehaviors(child, label, behaviorType, list);
    }

    static Behavior? FindBehavior(GameObject go, Type behaviorType)
    {
        var behaviors = go.Behaviors;
        if (behaviors == null) return null;
        for (int i = 0; i < behaviors.Count; i++)
        {
            var b = behaviors[i];
            if (b != null && behaviorType.IsInstanceOfType(b))
                return b;
        }
        return null;
    }

    static Border MakeDropZone(string hint) => new()
    {
        Padding = new Thickness(8, 4),
        BorderBrush = Brushes.Gray,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Background = Brushes.Transparent,
        MinWidth = 240,
        MinHeight = 28,
        Child = new TextBlock
        {
            Text = hint,
            Opacity = 0.5,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        }
    };

    static bool IsPrefabDrop(DragEventArgs e)
        => TryGetDroppedPathWithExt(e, PrefabExtensions) != null;

    public static string? TryGetDroppedPathWithExt(DragEventArgs e, ISet<string> extensions)
    {
        foreach (var candidate in EnumerateDropPaths(e))
        {
            if (extensions.Contains(Path.GetExtension(candidate)))
                return candidate;
        }
        return null;
    }

    public static IEnumerable<string> EnumerateDropPaths(DragEventArgs e)
    {
        var projectPath = e.Payload().GetProjectNodePath();
        if (!string.IsNullOrWhiteSpace(projectPath))
            yield return projectPath!;

        if (e.Payload().HasFiles)
        {
            var files = e.Payload().GetFilePaths();
            if (files != null)
            {
                foreach (var f in files)
                {
                    if (!string.IsNullOrWhiteSpace(f))
                        yield return f;
                }
            }
        }
    }

    static void TrySetSiblingString(object target, string propName, string value)
    {
        try
        {
            var sp = target.GetType().GetProperty(propName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (sp != null && sp.CanWrite && sp.PropertyType == typeof(string))
                sp.SetValue(target, value);
        }
        catch { }
    }

    static string DescribeMesh(Mesh? mesh)
    {
        if (mesh == null) return "(no mesh)";
        return $"{mesh.Vertices.Length} verts / {mesh.TriIndices.Length / 3} tris";
    }
}
