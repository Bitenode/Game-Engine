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
                SceneService.NotifyChanged();
            }
        }
    }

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

    public GameObject? Parent
    {
        get => _parent;
        private set
        {
            if (_parent != value)
            {
                _parent = value;
                OnChanged(nameof(Parent));
                OnChanged(nameof(IsActiveInHierarchy));
                PropagateActiveChanged();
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

    public GameObject(string name)
    {
        _name = name;
        Transform.gameObject = this;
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

    public Behavior AddBehavior(Behavior b)
    {
        b.gameObject = this;
        Behaviors.Add(b);
        b.OnEnable();
        return b;
    }

    public Behavior InsertBehavior(int index, Behavior b)
    {
        b.gameObject = this;
        int clamped = System.Math.Clamp(index, 0, Behaviors.Count);
        Behaviors.Insert(clamped, b);
        if (b.Enabled) b.OnEnable();
        return b;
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

    public void RemoveBehavior(Behavior b)
    {
        if (b is Transform) return; // never remove
        if (Behaviors.Remove(b)) { b.OnDisable(); b.gameObject = null; }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    /// <summary>Raise <see cref="PropertyChanged"/> after reflection writes (undo) so inspector bindings update in place.</summary>
    public void NotifyPropertyChanged(string name) => OnChanged(name);
}
