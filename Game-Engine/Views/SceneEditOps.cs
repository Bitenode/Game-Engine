#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using UI = Game_Engine.Core.Component.UI;
using SN = System.Numerics;

namespace Game_Engine.Views;

/// <summary>
/// Undoable scene-object edits shared by the Hierarchy, Scene View and main menus
/// (create, copy/paste, duplicate, delete, reparent).
/// </summary>
public static class SceneEditOps
{
    static List<(string Json, GameObject? Parent)>? s_clipboard;

    public static bool HasClipboard => s_clipboard is { Count: > 0 };

    // ── Selection helpers ──

    /// <summary>Drop objects whose ancestor is also in the set, keeping scene order of the input.</summary>
    public static List<GameObject> TopLevel(IEnumerable<GameObject> objects)
    {
        var raw = objects.Where(o => o != null).Distinct().ToList();
        var set = new HashSet<GameObject>(raw);
        var result = new List<GameObject>();
        foreach (var go in raw)
        {
            bool nested = false;
            for (var p = go.Parent; p != null; p = p.Parent)
                if (set.Contains(p)) { nested = true; break; }
            if (!nested) result.Add(go);
        }
        return result;
    }

    public static List<GameObject> SelectedTopLevel() => TopLevel(SelectionService.Selected);

    /// <summary>Every object shown in the Hierarchy (skips hidden and runtime-generated subtrees).</summary>
    public static List<GameObject> AllSelectable()
    {
        var list = new List<GameObject>();
        void Walk(GameObject go)
        {
            if (go.HideInHierarchy || go.IsRuntimeGenerated) return;
            list.Add(go);
            foreach (var c in go.Children) Walk(c);
        }
        foreach (var r in SceneService.Root) Walk(r);
        return list;
    }

    public static void SelectAll()
    {
        var all = AllSelectable();
        if (all.Count == 0) SelectionService.Clear();
        else SelectionService.SetMultiple(all);
    }

    public static bool IsInScene(GameObject? go)
    {
        if (go == null) return false;
        var root = go;
        while (root.Parent != null) root = root.Parent;
        return SceneService.Root.Contains(root);
    }

    static void RestoreSelection(IReadOnlyList<GameObject> sel)
    {
        if (sel.Count > 1) SelectionService.SetMultiple(sel);
        else if (sel.Count == 1) SelectionService.Set(sel[0]);
        else SelectionService.Clear();
    }

    static readonly Regex s_numberSuffix = new(@"^(.*?)\s\((\d+)\)$", RegexOptions.Compiled);

    /// <summary>"Cube" → "Cube (1)", "Cube (1)" → "Cube (2)" — first name not used by a sibling.</summary>
    public static string UniqueSiblingName(string? baseName, GameObject? parent)
    {
        var peers = parent == null ? (IEnumerable<GameObject>)SceneService.Root : parent.Children;
        var used = new HashSet<string>(peers.Select(x => x.Name ?? ""), StringComparer.OrdinalIgnoreCase);
        var name = string.IsNullOrWhiteSpace(baseName) ? "GameObject" : baseName!;
        if (!used.Contains(name)) return name;
        var m = s_numberSuffix.Match(name);
        if (m.Success) name = m.Groups[1].Value;
        int i = 1;
        while (used.Contains($"{name} ({i})")) i++;
        return $"{name} ({i})";
    }

    // ── Attach / detach ──

    public static int IndexInParent(GameObject go)
        => go.Parent == null ? SceneService.Root.IndexOf(go) : go.Parent.Children.IndexOf(go);

    public static void DetachWithoutDestroy(GameObject go)
    {
        if (go.Parent != null) go.RemoveFromParent();
        else SceneService.Root.Remove(go);
    }

    /// <summary>Move <paramref name="go"/> under <paramref name="parent"/> (null = scene root) at <paramref name="index"/> (&lt;0 = end).</summary>
    public static void AttachAt(GameObject go, GameObject? parent, int index)
    {
        DetachWithoutDestroy(go);
        if (parent == null)
        {
            var root = SceneService.Root;
            root.Insert(index < 0 ? root.Count : Math.Clamp(index, 0, root.Count), go);
        }
        else
            parent.InsertChild(index < 0 ? parent.Children.Count : index, go);
    }

    static List<(Behavior Behavior, bool WasEnabled)> CaptureBehaviorStates(GameObject root)
    {
        var states = new List<(Behavior, bool)>();
        Collect(root);
        return states;

        void Collect(GameObject go)
        {
            foreach (var b in go.Behaviors) states.Add((b, b.Enabled));
            foreach (var c in go.Children) Collect(c);
        }
    }

    static void RestoreBehaviorStates(List<(Behavior Behavior, bool WasEnabled)> states)
    {
        foreach (var (b, en) in states) b.__RestoreAfterUndoDelete(en);
    }

    // ── Create ──

    /// <summary>Record the creation of an already-attached object; Undo destroys it, Redo re-attaches the same instance.</summary>
    public static void RecordCreate(GameObject go, string label, IReadOnlyList<GameObject>? previousSelection = null)
    {
        var parent = go.Parent;
        int index = IndexInParent(go);
        var prevSel = (previousSelection ?? SelectionService.Selected).ToList();
        List<(Behavior, bool)>? saved = null;

        UndoService.RecordAction(
            label,
            undo: () =>
            {
                saved = CaptureBehaviorStates(go);
                SceneService.Destroy(go);
                RestoreSelection(prevSel);
            },
            redo: () =>
            {
                AttachAt(go, parent, index);
                if (saved != null) RestoreBehaviorStates(saved);
                SelectionService.Set(go);
            });
    }

    /// <summary>Attach a new object (root or child), select it and record undo.</summary>
    public static GameObject AddCreated(GameObject go, GameObject? parent, string? label = null)
    {
        var prevSel = SelectionService.Selected.ToList();
        go.Name = UniqueSiblingName(go.Name, parent);
        if (parent == null) SceneService.Add(go); else parent.AddChild(go);
        SelectionService.Set(go);
        RecordCreate(go, label ?? $"Create {go.Name}", prevSel);
        SceneService.NotifyChanged();
        return go;
    }

    public static readonly string[] CreateKinds =
    {
        "Empty", "Cube", "Sphere", "Plane", "Quad", "Cone", "Cylinder",
        "Directional Light", "Point Light", "Spot Light", "Camera", "Audio Source",
        "Sprite", "Canvas", "Text", "Button"
    };

    /// <summary>Build (but do not attach) a preset object. Returns null for unknown kinds.</summary>
    public static GameObject? BuildPreset(string kind)
    {
        GameObject MeshObj(string name, Core.Mesh mesh)
        {
            var g = new GameObject(name);
            g.AddBehavior(new MeshFilter { Mesh = mesh });
            g.AddBehavior(new MeshRenderer());
            return g;
        }
        GameObject WithLight(string name, LightType type, double rotX)
        {
            var g = new GameObject(name);
            g.AddBehavior(new Light { Type = type });
            g.Transform.Rotation = new Vector3(rotX, 0, 0);
            return g;
        }

        switch (kind)
        {
            case "Empty": return new GameObject("GameObject");
            case "Cube": return MeshObj("Cube", Core.Mesh.CreateCube(1f));
            case "Sphere": return MeshObj("Sphere", Core.Mesh.CreateUvSphere());
            case "Plane": return MeshObj("Plane", Core.Mesh.CreatePlane(10f, 10f, 10, 10));
            case "Quad": return MeshObj("Quad", Core.Mesh.CreateQuadXY(1f, 1f));
            case "Cone": return MeshObj("Cone", Core.Mesh.CreateCone());
            case "Cylinder": return MeshObj("Cylinder", Core.Mesh.CreateCylinder());
            case "Directional Light": return WithLight("Directional Light", LightType.Directional, 50);
            case "Point Light": return WithLight("Point Light", LightType.Point, 0);
            case "Spot Light": return WithLight("Spot Light", LightType.Spot, 90);
            case "Camera":
            {
                var g = new GameObject("Camera");
                g.AddBehavior(new Camera());
                return g;
            }
            case "Audio Source":
            {
                var g = new GameObject("Audio Source");
                g.AddBehavior(new AudioSource());
                return g;
            }
            case "Sprite":
            {
                var g = new GameObject("Sprite");
                g.AddBehavior(new SpriteRenderer());
                return g;
            }
            case "Canvas":
            {
                var g = new GameObject("Canvas");
                g.AddBehavior(new UI.Canvas());
                return g;
            }
            case "Text":
            {
                var g = new GameObject("Text");
                g.AddBehavior(new UI.UIText());
                return g;
            }
            case "Button":
            {
                var g = new GameObject("Button");
                g.AddBehavior(new UI.UIButton());
                return g;
            }
        }
        return null;
    }

    /// <summary>Create a preset object under <paramref name="parent"/> (UI elements get a Canvas when none is above them). Undoable.</summary>
    public static GameObject? CreatePreset(string kind, GameObject? parent)
    {
        var go = BuildPreset(kind);
        if (go == null) return null;

        if (kind is "Text" or "Button" && !HasCanvasAncestor(parent))
        {
            var canvas = BuildPreset("Canvas")!;
            canvas.AddChild(go);
            using (UndoService.Group($"Create {kind}"))
            {
                AddCreated(canvas, parent, $"Create {kind}");
            }
            SelectionService.Set(go);
            return go;
        }
        return AddCreated(go, parent, $"Create {go.Name}");
    }

    static bool HasCanvasAncestor(GameObject? go)
    {
        for (var p = go; p != null; p = p.Parent)
            foreach (var b in p.Behaviors)
                if (b is UI.Canvas) return true;
        return false;
    }

    // ── Delete ──

    public static void Delete(IEnumerable<GameObject> objects)
    {
        var targets = TopLevel(objects);
        if (targets.Count == 0) return;
        var prevSel = SelectionService.Selected.ToList();
        string label = targets.Count > 1 ? $"Delete {targets.Count} Objects" : $"Delete {targets[0].Name}";

        using (UndoService.Group(label))
        {
            foreach (var go in targets)
            {
                var parent = go.Parent;
                int index = IndexInParent(go);
                var states = CaptureBehaviorStates(go);
                SceneService.Destroy(go);
                UndoService.RecordAction(
                    $"Delete {go.Name}",
                    undo: () => { AttachAt(go, parent, index); RestoreBehaviorStates(states); },
                    redo: () => SceneService.Destroy(go));
            }
            UndoService.RecordAction("Selection",
                undo: () => RestoreSelection(prevSel),
                redo: () => SelectionService.Clear());
        }
        SelectionService.Clear();
    }

    // ── Duplicate / copy / paste ──

    static GameObject? CloneViaSerialization(GameObject src)
    {
        var json = SceneSerialization.SerializeGameObjectToJson(src, includeAll: true);
        return SceneSerialization.DeserializeGameObjectFromJson(json);
    }

    /// <summary>Duplicate each top-level object next to its source (same parent, following sibling). Undoable.</summary>
    public static List<GameObject> Duplicate(IEnumerable<GameObject> objects)
    {
        var targets = TopLevel(objects);
        var copies = new List<GameObject>();
        if (targets.Count == 0) return copies;
        var prevSel = SelectionService.Selected.ToList();
        string label = targets.Count > 1 ? $"Duplicate {targets.Count} Objects" : $"Duplicate {targets[0].Name}";

        using (UndoService.Group(label))
        {
            foreach (var src in targets)
            {
                GameObject? copy;
                try { copy = CloneViaSerialization(src); }
                catch (Exception ex) { Log.Error($"[Edit] Duplicate '{src.Name}' failed: {ex.Message}"); continue; }
                if (copy == null) continue;
                copy.Name = UniqueSiblingName(src.Name, src.Parent);
                AttachAt(copy, src.Parent, IndexInParent(src) + 1);
                copies.Add(copy);
                RecordCreate(copy, $"Duplicate {src.Name}", prevSel);
            }
            RecordSelectionChange(prevSel, copies);
        }
        SelectCopies(copies);
        SceneService.NotifyChanged();
        return copies;
    }

    public static int Copy(IEnumerable<GameObject> objects)
    {
        var targets = TopLevel(objects);
        if (targets.Count == 0) return 0;
        var list = new List<(string, GameObject?)>();
        foreach (var go in targets)
        {
            try { list.Add((SceneSerialization.SerializeGameObjectToJson(go, includeAll: true), go.Parent)); }
            catch (Exception ex) { Log.Error($"[Edit] Copy '{go.Name}' failed: {ex.Message}"); }
        }
        s_clipboard = list;
        return list.Count;
    }

    /// <summary>Cut = copy + undoable delete.</summary>
    public static int Cut(IEnumerable<GameObject> objects)
    {
        var targets = TopLevel(objects);
        int n = Copy(targets);
        if (n > 0) Delete(targets);
        return n;
    }

    /// <summary>
    /// Paste the clipboard. With <paramref name="parentOverride"/> null, each object returns to the parent it was
    /// copied from when that parent is still in the scene, otherwise the scene root. Undoable.
    /// </summary>
    public static List<GameObject> Paste(GameObject? parentOverride = null, bool useOverride = false)
    {
        var pasted = new List<GameObject>();
        if (s_clipboard == null || s_clipboard.Count == 0) return pasted;
        var prevSel = SelectionService.Selected.ToList();

        using (UndoService.Group(s_clipboard.Count > 1 ? $"Paste {s_clipboard.Count} Objects" : "Paste"))
        {
            foreach (var (json, srcParent) in s_clipboard)
            {
                GameObject? go;
                try { go = SceneSerialization.DeserializeGameObjectFromJson(json); }
                catch (Exception ex) { Log.Error($"[Edit] Paste failed: {ex.Message}"); continue; }
                if (go == null) continue;
                var parent = useOverride ? parentOverride : (IsInScene(srcParent) ? srcParent : null);
                go.Name = UniqueSiblingName(go.Name, parent);
                AttachAt(go, parent, -1);
                pasted.Add(go);
                RecordCreate(go, $"Paste {go.Name}", prevSel);
            }
            RecordSelectionChange(prevSel, pasted);
        }
        SelectCopies(pasted);
        SceneService.NotifyChanged();
        return pasted;
    }

    static void RecordSelectionChange(List<GameObject> prevSel, List<GameObject> next)
    {
        if (next.Count <= 1) return;
        UndoService.RecordAction("Selection",
            undo: () => RestoreSelection(prevSel),
            redo: () => SelectionService.SetMultiple(next));
    }

    static void SelectCopies(List<GameObject> copies)
    {
        if (copies.Count > 1) SelectionService.SetMultiple(copies);
        else if (copies.Count == 1) SelectionService.Set(copies[0]);
    }

    // ── Reparent / reorder ──

    sealed record LocalTrs(Vector3 Pos, Vector3 Rot, Vector3 Scale);

    static LocalTrs CaptureTrs(GameObject go)
    {
        var t = go.Transform;
        return new LocalTrs(new Vector3(t.Position.X, t.Position.Y, t.Position.Z),
                            new Vector3(t.Rotation.X, t.Rotation.Y, t.Rotation.Z),
                            new Vector3(t.Scale.X, t.Scale.Y, t.Scale.Z));
    }

    static void ApplyTrs(GameObject go, LocalTrs trs)
    {
        go.Transform.Position = new Vector3(trs.Pos.X, trs.Pos.Y, trs.Pos.Z);
        go.Transform.Rotation = new Vector3(trs.Rot.X, trs.Rot.Y, trs.Rot.Z);
        go.Transform.Scale = new Vector3(trs.Scale.X, trs.Scale.Y, trs.Scale.Z);
    }

    /// <summary>Rewrite local TRS so the object keeps <paramref name="world"/> under its current parent.</summary>
    public static void SetLocalFromWorld(GameObject go, SN.Matrix4x4 world)
    {
        var local = world;
        if (go.Parent != null && SN.Matrix4x4.Invert(go.Parent.Transform.LocalToWorldMatrix, out var inv))
            local = world * inv;
        if (!SN.Matrix4x4.Decompose(local, out var s, out var r, out var t)) return;
        go.Transform.LocalScale = Round(s);
        go.Transform.LocalRotation = r;
        go.Transform.LocalPosition = Round(t);
        var e = go.Transform.Rotation;
        go.Transform.Rotation = new Vector3(Math.Round(e.X, 4), Math.Round(e.Y, 4), Math.Round(e.Z, 4));

        static SN.Vector3 Round(SN.Vector3 v)
            => new((float)Math.Round(v.X, 5), (float)Math.Round(v.Y, 5), (float)Math.Round(v.Z, 5));
    }

    /// <summary>
    /// Move <paramref name="objects"/> under <paramref name="newParent"/> (null = root) starting at
    /// <paramref name="insertIndex"/> (&lt;0 = append). World transforms are kept when <paramref name="keepWorld"/>.
    /// Objects that would become their own descendant are skipped. One undo step.
    /// </summary>
    public static int Reparent(IEnumerable<GameObject> objects, GameObject? newParent, int insertIndex = -1, bool keepWorld = true)
    {
        var targets = TopLevel(objects)
            .Where(go => !ReferenceEquals(go, newParent) && (newParent == null || !go.IsAncestorOf(newParent)))
            .ToList();
        if (targets.Count == 0) return 0;

        var moves = new List<(GameObject Go, GameObject? OldParent, int OldIndex, LocalTrs OldTrs)>();
        foreach (var go in targets)
            moves.Add((go, go.Parent, IndexInParent(go), CaptureTrs(go)));

        int next = insertIndex;
        foreach (var go in targets)
        {
            var world = go.Transform.LocalToWorldMatrix;
            int idx = next;
            if (idx >= 0 && ReferenceEquals(go.Parent, newParent) && IndexInParent(go) < idx) idx--;
            AttachAt(go, newParent, idx);
            if (keepWorld) SetLocalFromWorld(go, world);
            if (next >= 0) next = IndexInParent(go) + 1;
        }

        var after = targets.Select(go => (Go: go, Index: IndexInParent(go), Trs: CaptureTrs(go))).ToList();
        int changed = moves.Count(m => !ReferenceEquals(m.OldParent, newParent)
                                      || m.OldIndex != after.First(a => a.Go == m.Go).Index);
        if (changed == 0) return 0;

        string label = targets.Count > 1 ? $"Reparent {targets.Count} Objects" : $"Reparent {targets[0].Name}";
        UndoService.RecordAction(label,
            undo: () =>
            {
                foreach (var m in moves.OrderBy(m => m.OldIndex))
                {
                    AttachAt(m.Go, m.OldParent, m.OldIndex);
                    ApplyTrs(m.Go, m.OldTrs);
                }
            },
            redo: () =>
            {
                foreach (var a in after.OrderBy(a => a.Index))
                {
                    AttachAt(a.Go, newParent, a.Index);
                    ApplyTrs(a.Go, a.Trs);
                }
            });
        SceneService.NotifyChanged();
        return changed;
    }
}
