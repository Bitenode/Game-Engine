using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Game_Engine.Core.Component;
using System.Linq;

namespace Game_Engine.Core;

public class GameObject : INotifyPropertyChanged
{
    string _name;
    GameObject? _parent;
    bool _enabled = true;
    bool _hideInHierarchy = false;
    string _tag = "Untagged";
    int _layer;

    public string Name
    {
        get => _name;
        set
        {
            if (_name != value)
            {
                _name = value;
                OnChanged(nameof(Name));
                OnChanged(nameof(HierarchyLabel));
            }
        }
    }

    /// <summary>Additive scene this object was loaded from, or null for the primary scene.</summary>
    public string? LoadedFromScene
    {
        get => _loadedFromScene;
        set
        {
            if (_loadedFromScene == value) return;
            _loadedFromScene = value;
            OnChanged(nameof(LoadedFromScene));
            OnChanged(nameof(HierarchyLabel));
        }
    }
    string? _loadedFromScene;

    /// <summary>Hierarchy row label, including additive scene suffix when present.</summary>
    public string HierarchyLabel =>
        string.IsNullOrEmpty(LoadedFromScene) ? Name : $"{Name}  [{LoadedFromScene}]";

    /// <summary>
    /// Enable or disable this GameObject. Disabled GameObjects (and all their children)
    /// are skipped during Update/Render. The Hierarchy shows them in red.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled != value)
            {
                _enabled = value;
                OnChanged(nameof(Enabled));
                OnChanged(nameof(IsActiveInHierarchy));
                PropagateActiveChanged();
                RefreshActiveState();
                SceneService.NotifyChanged();
            }
        }
    }

    /// <summary>Unity-style alias for <see cref="Enabled"/>.</summary>
    public void SetActive(bool active) => Enabled = active;
    public bool ActiveSelf => _enabled;

    /// <summary>
    /// True only when this GameObject AND every ancestor is enabled.
    /// </summary>
    public bool IsActiveInHierarchy
    {
        get
        {
            if (!_enabled) return false;
            return _parent?.IsActiveInHierarchy ?? true;
        }
    }

    public bool HideInHierarchy
    {
        get => _hideInHierarchy;
        set
        {
            if (_hideInHierarchy == value) return;
            _hideInHierarchy = value;
            OnChanged(nameof(HideInHierarchy));
            Parent?.OnChanged(nameof(HierarchyChildren));
            SceneService.NotifyChanged();
        }
    }

    /// <summary>
    /// Marks transient runtime-generated objects (e.g., grass chunks, planet water, vegetation batches)
    /// that are regenerated at runtime and should be excluded when saving scenes.
    /// </summary>
    public bool IsRuntimeGenerated { get; set; }

    /// <summary>String tag for filtering (e.g. Player). Used by trigger volumes and gameplay queries.</summary>
    public string Tag
    {
        get => _tag;
        set
        {
            var v = value ?? "Untagged";
            if (_tag == v) return;
            _tag = v;
            OnChanged(nameof(Tag));
            SceneService.NotifyChanged();
        }
    }

    /// <summary>Scene layer index 0–31. Used with bitmasks on <c>Physics.Raycast</c> / <c>OverlapSphere</c> and on <c>Rigidbody</c> / <c>CharacterController</c> collision filtering.</summary>
    public int Layer
    {
        get => _layer;
        set
        {
            var v = value < 0 ? 0 : (value > 31 ? 31 : value);
            if (_layer == v) return;
            _layer = v;
            OnChanged(nameof(Layer));
            SceneService.NotifyChanged();
        }
    }

    /// Notify this object and all descendants that the effective active state may have changed.
    void PropagateActiveChanged()
    {
        foreach (var child in Children)
        {
            child.OnChanged(nameof(IsActiveInHierarchy));
            child.PropagateActiveChanged();
        }
    }

    /// <summary>
    /// Fire OnEnable/OnDisable on every behavior in this subtree whose effective state changed
    /// (activating or deactivating this object or an ancestor, or reparenting).
    /// </summary>
    void RefreshActiveState()
    {
        bool live = RuntimeLifecycle.IsPlaying && RuntimeLifecycle.IsLive(this);
        RefreshActiveStateRecursive(_parent?.IsActiveInHierarchy ?? true, live);
    }

    void RefreshActiveStateRecursive(bool parentActive, bool live)
    {
        bool active = parentActive && _enabled;
        var behaviors = Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            var b = behaviors[i];
            if (b is Transform) continue;
            b.RefreshEnableState(live, active);
        }
        var children = Children;
        for (int i = 0; i < children.Count; i++)
        {
            var c = children[i];
            c.RefreshActiveStateRecursive(active, live && !c._hideInHierarchy);
        }
    }

    /// <summary>True when the root of this object is in <see cref="SceneService.Root"/>.</summary>
    public bool IsInScene
    {
        get
        {
            var root = this;
            while (root._parent != null) root = root._parent;
            return SceneService.Root.Contains(root);
        }
    }

    internal bool IsHiddenInChain
    {
        get
        {
            for (var g = this; g != null; g = g._parent)
                if (g._hideInHierarchy) return true;
            return false;
        }
    }

    public GameObject? Parent
    {
        get => _parent;
        private set
        {
            if (_parent != value)
            {
                _parent = value;
                Transform.InvalidateWorld();
                OnChanged(nameof(Parent));
                OnChanged(nameof(IsActiveInHierarchy));
                PropagateActiveChanged();
                RefreshActiveState();
            }
        }
    }

    public ObservableCollection<GameObject> Children { get; } = new();
    public IEnumerable<GameObject> HierarchyChildren => Children.Where(c => !c.HideInHierarchy);
    public ObservableCollection<Behavior> Behaviors { get; } = new();

    // Prefab tracking
    string? _prefabId;
    string? _prefabPath;

    public string? PrefabId
    {
        get => _prefabId;
        set { if (_prefabId != value) { _prefabId = value; OnChanged(nameof(PrefabId)); } }
    }

    public string? PrefabPath
    {
        get => _prefabPath;
        set { if (_prefabPath != value) { _prefabPath = value; OnChanged(nameof(PrefabPath)); } }
    }

    /// <summary>Instance property overrides keyed as "BehaviorType.Property" or "Transform.Position".</summary>
    public Dictionary<string, string> PrefabOverrides { get; } = new(StringComparer.Ordinal);

    // Mandatory component
    public Transform Transform { get; } = new();

    /// <summary>Bumped whenever <see cref="Behaviors"/> changes, so components can cache sibling lookups.</summary>
    internal int BehaviorVersion { get; private set; }

    public GameObject(string name)
    {
        _name = name;
        Transform.gameObject = this;
        Behaviors.CollectionChanged += (_, __) => BehaviorVersion++;
    }

    public void AddChild(GameObject child)
    {
        if (child == this) return;
        if (child.IsAncestorOf(this)) return;
        child.Parent?.Children.Remove(child);
        child.Parent?.OnChanged(nameof(HierarchyChildren));
        child.Parent = this;
        Children.Add(child);
        OnChanged(nameof(HierarchyChildren));
        RuntimeLifecycle.OnAttached(child);
    }

    public void InsertChild(int index, GameObject child)
    {
        if (child == this) return;
        if (child.IsAncestorOf(this)) return;
        child.Parent?.Children.Remove(child);
        child.Parent?.OnChanged(nameof(HierarchyChildren));
        child.Parent = this;
        int clamped = System.Math.Clamp(index, 0, Children.Count);
        Children.Insert(clamped, child);
        OnChanged(nameof(HierarchyChildren));
        RuntimeLifecycle.OnAttached(child);
    }

    /// <summary>
    /// Reparent. <paramref name="parent"/> null moves the object to the scene root.
    /// With <paramref name="worldPositionStays"/> the world pose is kept (local transform recomputed).
    /// </summary>
    public void SetParent(GameObject? parent, bool worldPositionStays = false)
    {
        if (parent == _parent) return;
        if (parent != null && (parent == this || IsAncestorOf(parent))) return;
        System.Numerics.Vector3 wp = default;
        System.Numerics.Quaternion wr = default;
        if (worldPositionStays) { wp = Transform.WorldPosition; wr = Transform.WorldRotation; }

        bool wasRoot = _parent == null && SceneService.Root.Contains(this);
        if (parent != null)
        {
            if (wasRoot) SceneService.Root.Remove(this);
            parent.AddChild(this);
        }
        else
        {
            RemoveFromParent();
            if (!SceneService.Root.Contains(this)) SceneService.Root.Add(this);
        }

        if (worldPositionStays) { Transform.WorldRotation = wr; Transform.WorldPosition = wp; }
    }

    public void RemoveFromParent()
    {
        Parent?.Children.Remove(this);
        Parent?.OnChanged(nameof(HierarchyChildren));
        Parent = null;
    }

    public bool IsAncestorOf(GameObject node)
    {
        var p = node.Parent;
        while (p is not null) { if (p == this) return true; p = p.Parent; }
        return false;
    }

    public T AddBehavior<T>() where T : Behavior, new()
        => (T)AddBehavior(new T());

    /// <summary>
    /// Attach a component. OnEnable runs when the component is enabled and this object is active in the hierarchy;
    /// during Play on an object in the scene the component also gets Awake now and Start before its first Update.
    /// </summary>
    public Behavior AddBehavior(Behavior b)
    {
        b.__ReviveIfDestroyed();
        b.gameObject = this;
        Behaviors.Add(b);
        b.__RefreshEnableState();
        return b;
    }

    public Behavior InsertBehavior(int index, Behavior b)
    {
        b.__ReviveIfDestroyed();
        b.gameObject = this;
        int clamped = System.Math.Clamp(index, 0, Behaviors.Count);
        Behaviors.Insert(clamped, b);
        b.__RefreshEnableState();
        return b;
    }

    public T AddComponent<T>() where T : Behavior, new() => (T)AddBehavior(new T());

    public Behavior? AddComponent(System.Type type)
    {
        if (type == null || !typeof(Behavior).IsAssignableFrom(type) || type.IsAbstract) return null;
        return AddBehavior((Behavior)System.Activator.CreateInstance(type)!);
    }

    // ── Component queries (no LINQ: called from per-frame scripts) ─────────

    public T? GetComponent<T>() where T : class
    {
        var behaviors = Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
            if (behaviors[i] is T t) return t;
        return null;
    }

    public Behavior? GetComponent(System.Type type)
    {
        var behaviors = Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
            if (type.IsInstanceOfType(behaviors[i])) return behaviors[i];
        return null;
    }

    public bool TryGetComponent<T>(out T? component) where T : class
    {
        component = GetComponent<T>();
        return component != null;
    }

    public List<T> GetComponents<T>() where T : class
    {
        var list = new List<T>();
        GetComponents(list);
        return list;
    }

    /// <summary>Non-allocating: appends matches to <paramref name="results"/>.</summary>
    public void GetComponents<T>(List<T> results) where T : class
    {
        var behaviors = Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
            if (behaviors[i] is T t) results.Add(t);
    }

    /// <summary>Depth-first search of this object and its descendants. Inactive objects are skipped unless <paramref name="includeInactive"/>.</summary>
    public T? GetComponentInChildren<T>(bool includeInactive = false) where T : class
    {
        if (!includeInactive && !IsActiveInHierarchy) return null;
        return FindInSubtree<T>(this, includeInactive);
    }

    static T? FindInSubtree<T>(GameObject go, bool includeInactive) where T : class
    {
        if (!includeInactive && !go._enabled) return null;
        var hit = go.GetComponent<T>();
        if (hit != null) return hit;
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
        {
            var found = FindInSubtree<T>(children[i], includeInactive);
            if (found != null) return found;
        }
        return null;
    }

    public List<T> GetComponentsInChildren<T>(bool includeInactive = false) where T : class
    {
        var list = new List<T>();
        GetComponentsInChildren(list, includeInactive);
        return list;
    }

    public void GetComponentsInChildren<T>(List<T> results, bool includeInactive = false) where T : class
    {
        if (!includeInactive && !IsActiveInHierarchy) return;
        CollectInSubtree(this, results, includeInactive);
    }

    static void CollectInSubtree<T>(GameObject go, List<T> results, bool includeInactive) where T : class
    {
        if (!includeInactive && !go._enabled) return;
        go.GetComponents(results);
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
            CollectInSubtree(children[i], results, includeInactive);
    }

    /// <summary>This object first, then each ancestor.</summary>
    public T? GetComponentInParent<T>() where T : class
    {
        for (var g = this; g != null; g = g._parent)
        {
            var hit = g.GetComponent<T>();
            if (hit != null) return hit;
        }
        return null;
    }

    public bool CompareTag(string tag) => string.Equals(_tag, tag, System.StringComparison.Ordinal);

    // ── Scene-wide lookup ─────────────────────────────────────────────────

    /// <summary>
    /// Find an active object by name, or by hierarchy path when <paramref name="nameOrPath"/> contains '/'
    /// (a leading '/' anchors the path at a root object).
    /// </summary>
    public static GameObject? Find(string nameOrPath)
    {
        if (string.IsNullOrEmpty(nameOrPath)) return null;
        if (nameOrPath.IndexOf('/') >= 0)
        {
            var parts = nameOrPath.Split('/', System.StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return null;
            bool anchored = nameOrPath[0] == '/';
            var roots = SceneService.Root;
            for (int r = 0; r < roots.Count; r++)
            {
                var hit = anchored ? MatchPath(roots[r], parts, 0) : FindPathAnywhere(roots[r], parts);
                if (hit != null) return hit;
            }
            return null;
        }
        var rs = SceneService.Root;
        for (int r = 0; r < rs.Count; r++)
        {
            var hit = FindByName(rs[r], nameOrPath);
            if (hit != null) return hit;
        }
        return null;
    }

    static GameObject? MatchPath(GameObject go, string[] parts, int index)
    {
        if (!go._enabled || !string.Equals(go._name, parts[index], System.StringComparison.Ordinal)) return null;
        if (index == parts.Length - 1) return go;
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
        {
            var hit = MatchPath(children[i], parts, index + 1);
            if (hit != null) return hit;
        }
        return null;
    }

    static GameObject? FindPathAnywhere(GameObject go, string[] parts)
    {
        if (!go._enabled) return null;
        var hit = MatchPath(go, parts, 0);
        if (hit != null) return hit;
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
        {
            hit = FindPathAnywhere(children[i], parts);
            if (hit != null) return hit;
        }
        return null;
    }

    static GameObject? FindByName(GameObject go, string name)
    {
        if (!go._enabled) return null;
        if (string.Equals(go._name, name, System.StringComparison.Ordinal)) return go;
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
        {
            var hit = FindByName(children[i], name);
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>First active object with <paramref name="tag"/>, or null.</summary>
    public static GameObject? FindWithTag(string tag)
    {
        var roots = SceneService.Root;
        for (int r = 0; r < roots.Count; r++)
        {
            var hit = FindTag(roots[r], tag);
            if (hit != null) return hit;
        }
        return null;
    }

    static GameObject? FindTag(GameObject go, string tag)
    {
        if (!go._enabled) return null;
        if (go.CompareTag(tag)) return go;
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
        {
            var hit = FindTag(children[i], tag);
            if (hit != null) return hit;
        }
        return null;
    }

    public static GameObject[] FindGameObjectsWithTag(string tag)
    {
        var list = new List<GameObject>();
        var roots = SceneService.Root;
        for (int r = 0; r < roots.Count; r++)
            CollectTag(roots[r], tag, list);
        return list.ToArray();
    }

    static void CollectTag(GameObject go, string tag, List<GameObject> into)
    {
        if (!go._enabled) return;
        if (go.CompareTag(tag)) into.Add(go);
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
            CollectTag(children[i], tag, into);
    }

    /// <summary>First component of type <typeparamref name="T"/> in the scene (active and enabled unless <paramref name="includeInactive"/>).</summary>
    public static T? FindObjectOfType<T>(bool includeInactive = false) where T : class
    {
        var roots = SceneService.Root;
        for (int r = 0; r < roots.Count; r++)
        {
            var hit = FindTypeInScene<T>(roots[r], includeInactive);
            if (hit != null) return hit;
        }
        return null;
    }

    static T? FindTypeInScene<T>(GameObject go, bool includeInactive) where T : class
    {
        if (!includeInactive && !go._enabled) return null;
        var behaviors = go.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            var b = behaviors[i];
            if (b is T t && (includeInactive || b.Enabled)) return t;
        }
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
        {
            var hit = FindTypeInScene<T>(children[i], includeInactive);
            if (hit != null) return hit;
        }
        return null;
    }

    public static List<T> FindObjectsOfType<T>(bool includeInactive = false) where T : class
    {
        var list = new List<T>();
        var roots = SceneService.Root;
        for (int r = 0; r < roots.Count; r++)
            CollectTypeInScene(roots[r], list, includeInactive);
        return list;
    }

    static void CollectTypeInScene<T>(GameObject go, List<T> into, bool includeInactive) where T : class
    {
        if (!includeInactive && !go._enabled) return;
        var behaviors = go.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            var b = behaviors[i];
            if (b is T t && (includeInactive || b.Enabled)) into.Add(t);
        }
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
            CollectTypeInScene(children[i], into, includeInactive);
    }

    // ── Create / destroy ──────────────────────────────────────────────────

    /// <summary>
    /// Deep-copy <paramref name="original"/> (components, children, persisted fields) and add it to the scene.
    /// Without a parent the clone keeps the original's world pose; with a parent it keeps the original's local values.
    /// </summary>
    public static GameObject? Instantiate(GameObject original, GameObject? parent = null)
    {
        var copy = Clone(original);
        if (copy == null) return null;
        if (parent != null) parent.AddChild(copy);
        else PlaceAndAttach(copy, original.Transform.WorldPosition, original.Transform.WorldRotation, null);
        return copy;
    }

    /// <summary>Clone at a world pose.</summary>
    public static GameObject? Instantiate(GameObject original, System.Numerics.Vector3 position, System.Numerics.Quaternion rotation, GameObject? parent = null)
    {
        var copy = Clone(original);
        if (copy == null) return null;
        PlaceAndAttach(copy, position, rotation, parent);
        return copy;
    }

    static GameObject? Clone(GameObject? original)
    {
        if (original == null) return null;
        var copy = SceneSerialization.DeserializeGameObjectFromJson(
            SceneSerialization.SerializeGameObjectToJson(original, includeAll: true));
        if (copy == null) return null;
        copy.Name = original.Name + "(Clone)";
        return copy;
    }

    /// <summary>Set the world pose before attaching so Awake/OnEnable already see the final position.</summary>
    internal static void PlaceAndAttach(GameObject go, System.Numerics.Vector3 position, System.Numerics.Quaternion rotation, GameObject? parent)
    {
        if (parent != null)
        {
            var pt = parent.Transform;
            go.Transform.LocalPosition = pt.InverseTransformPoint(position);
            go.Transform.LocalRotation = System.Numerics.Quaternion.Concatenate(rotation, System.Numerics.Quaternion.Inverse(pt.WorldRotation));
            parent.AddChild(go);
        }
        else
        {
            go.Transform.LocalPosition = position;
            go.Transform.LocalRotation = rotation;
            SceneService.Add(go);
        }
    }

    /// <summary>Destroy <paramref name="go"/> and its children: OnDisable + OnDestroy run on every component, then it leaves the scene.</summary>
    public static void Destroy(GameObject? go)
    {
        if (go == null) return;
        if (!SceneService.Destroy(go))
            SceneService.DestroyDetached(go);
    }

    /// <summary>Destroy after <paramref name="delaySeconds"/> of scaled game time (immediately when not playing).</summary>
    public static void Destroy(GameObject? go, float delaySeconds)
    {
        if (go == null) return;
        if (delaySeconds <= 0f || !RuntimeLifecycle.IsPlaying) { Destroy(go); return; }
        RuntimeLifecycle.DestroyLater(go, delaySeconds);
    }

    /// <summary>Remove a component (OnDisable then OnDestroy). The Transform cannot be removed.</summary>
    public static void Destroy(Behavior? component)
    {
        if (component == null || component is Transform) return;
        var owner = component.gameObject;
        if (owner != null) owner.RemoveBehavior(component);
        else component.__OnDestroy();
    }

    /// <summary>
    /// Wire a component during scene deserialization: same as <see cref="AddBehavior"/> but does not
    /// call <see cref="Behavior.OnEnable"/> until persisted fields (including <c>Enabled</c>) are applied.
    /// </summary>
    internal Behavior AddBehaviorForDeserialization(Behavior b)
    {
        b.gameObject = this;
        Behaviors.Add(b);
        return b;
    }

    /// <summary>Detach and destroy a component: OnDisable (if it was enabled) then OnDestroy, exceptions logged.</summary>
    public void RemoveBehavior(Behavior b)
    {
        if (b is Transform) return; // never remove
        if (Behaviors.Remove(b))
        {
            b.__OnDestroy();
            b.gameObject = null;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    /// <summary>Raise <see cref="PropertyChanged"/> after reflection writes (undo) so inspector bindings update in place.</summary>
    public void NotifyPropertyChanged(string name) => OnChanged(name);
}
