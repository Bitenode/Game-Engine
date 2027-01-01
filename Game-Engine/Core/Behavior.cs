using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game_Engine.Core.Component;
using Game_Engine.Core.Events;
using Collider = Game_Engine.Core.Component.Collider;

namespace Game_Engine.Core
{
    /// <summary>
    /// Decorate components with [Require(typeof(SomeBehavior), typeof(OtherBehavior))].
    /// When the owner GameObject awakens or the component enables, any missing required
    /// siblings are automatically added. Works in the editor and at runtime.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
    public sealed class RequireAttribute : Attribute
    {
        public Type[] Types { get; }
        public RequireAttribute(params Type[] types) { Types = types ?? Array.Empty<Type>(); }
    }

    /// <summary>
    /// Assigns a component to a named category for the Add Component dropdown in the Inspector.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class ComponentCategoryAttribute : Attribute
    {
        public string Category { get; }
        public ComponentCategoryAttribute(string category) => Category = category;
    }

    /// Base class for attachable scripts/components
    public abstract partial class Behavior : ObservableObject
    {
        // -- Persisted flags ---------------------------------------------------------
        [Persist] bool _enabled = true;

        /// Enable/disable this component. Triggers OnEnable/OnDisable and refreshes UI.
        [Persist]
        [HideInInspector]
        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (Set(ref _enabled, value))
                {
                    if (_enabled)
                        EnsureRequiredComponents();      // still enforced on enable
                    __RefreshEnableState();
                    SceneService.NotifyChanged();
                    EnabledChanged?.Invoke(this, _enabled);
                }
            }
        }

        /// <summary>True between OnEnable and the matching OnDisable.</summary>
        bool _enableNotified;
        bool _enabledBeforeDestroy = true;

        /// <summary>
        /// Bring OnEnable/OnDisable in line with <see cref="IsActiveAndEnabled"/>. During Play, a component that
        /// becomes active on a GameObject in the scene is also awoken (once) and queued for Start.
        /// </summary>
        internal void __RefreshEnableState() => RefreshEnableState(null);

        internal void RefreshEnableState(bool? liveInScene, bool? goActive = null)
        {
            bool want = !_destroyed && _enabled && (goActive ?? gameObject?.IsActiveInHierarchy ?? true);
            if (want == _enableNotified) return;

            if (want)
            {
                bool live = RuntimeLifecycle.IsPlaying && gameObject != null
                    && (liveInScene ?? RuntimeLifecycle.IsLive(gameObject));
                if (live && !_awoken)
                {
                    __Awake();
                    // Awake may disable or destroy this component.
                    if (_destroyed || !_enabled || _enableNotified) return;
                }
                // Built off-scene during Play (Instantiate, new GameObject): OnEnable waits for Awake on attach.
                else if (!live && !_awoken && RuntimeLifecycle.IsPlaying && gameObject != null && !gameObject.IsInScene)
                    return;
                _enableNotified = true;
                SafeCall(OnEnable, nameof(OnEnable));
                if (LogLifecycle) LogDebug("Enabled");
                if (live && !_started) RuntimeLifecycle.QueueStart(this);
            }
            else
            {
                _enableNotified = false;
                StopAllCoroutinesAndInvokes();
                SafeCall(OnDisable, nameof(OnDisable));
                if (LogLifecycle) LogDebug("Disabled");
            }
        }

        /// <summary>Re-attach after <see cref="__OnDestroy"/> (undo of a component removal re-inserts the same instance).</summary>
        internal void __ReviveIfDestroyed()
        {
            if (!_destroyed) return;
            _destroyed = false;
            _enabled = _enabledBeforeDestroy;
        }

        internal bool IsAwake => _awoken;
        internal bool HasStarted => _started;

        /// <summary>
        /// Set Enabled without firing OnEnable/OnDisable, SceneService.NotifyChanged, or EnabledChanged.
        /// Used by culling systems (e.g. VegetationPainter) that toggle visibility every frame.
        /// </summary>
        internal void SetEnabledSilent(bool value)
        {
            _enabled = value;
        }

        // ---- attach-time auto require (editor-time) --------------------------
        GameObject? _owner;
        [Persist]
        [HideInInspector]
        public GameObject? gameObject
        {
            get => _owner;
            internal set
            {
                if (ReferenceEquals(_owner, value)) return;
                _owner = value;

                // When a component is attached in the editor, add its required siblings immediately.
                if (_owner != null)
                {
                    EnsureRequiredComponents();

                    // if this is a MeshFilter and it has no mesh, default to Cube
                    var selfFilter = this as Game_Engine.Core.Component.MeshFilter;
                    if (selfFilter != null && selfFilter.Mesh == null)
                        selfFilter.Mesh = global::Game_Engine.Core.Mesh.CreateCube();

                    SceneService.NotifyChanged();
                }
            }
        }

        ///  write lifecycle events (Awake/Start/Enable/Disable/Destroy) to the console.
        [Persist] public bool LogLifecycle { get; set; } = false;

        public Transform Transform => gameObject?.Transform ?? new Transform();

        /// <summary>Enabled, not destroyed, and its GameObject plus every ancestor is enabled. Systems should gate on this.</summary>
        public bool IsActiveAndEnabled => _enabled && !_destroyed && (gameObject?.IsActiveInHierarchy ?? true);
        public event Action<Behavior, bool>? EnabledChanged;

        // -- Runtime lifecycle (engine drives these internal calls) ------------------
        bool _awoken, _started, _destroyed;

        internal void __Awake()
        {
            if (_awoken) return;
            _awoken = true;
            EnsureRequiredComponents(); // still enforced at runtime start
            SafeCall(Awake, nameof(Awake));
            if (LogLifecycle) LogDebug("Awake");
        }

        internal void __Start()
        {
            if (!_awoken) __Awake();
            if (_started) return;
            _started = true;
            SafeCall(Start, nameof(Start));
            if (LogLifecycle) LogDebug("Start");
        }

        internal void __Update() { if (IsActiveAndEnabled) SafeCall(Update, nameof(Update)); }
        internal void __FixedUpdate() { if (IsActiveAndEnabled) SafeCall(FixedUpdate, nameof(FixedUpdate)); }
        internal void __LateUpdate() { if (IsActiveAndEnabled) SafeCall(LateUpdate, nameof(LateUpdate)); }

        [Flags]
        enum ScriptTick : byte { None = 0, Update = 1, LateUpdate = 2, FixedUpdate = 4 }

        static readonly Dictionary<Type, ScriptTick> s_scriptTicks = new();

        static ScriptTick ScriptTicksFor(Type type)
        {
            if (s_scriptTicks.TryGetValue(type, out var flags))
                return flags;
            flags = ScriptTick.None;
            if (DeclaresTick(type, nameof(Update))) flags |= ScriptTick.Update;
            if (DeclaresTick(type, nameof(LateUpdate))) flags |= ScriptTick.LateUpdate;
            if (DeclaresTick(type, nameof(FixedUpdate))) flags |= ScriptTick.FixedUpdate;
            s_scriptTicks[type] = flags;
            return flags;
        }

        static bool DeclaresTick(Type type, string name)
        {
            var m = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public);
            return m != null && m.DeclaringType != typeof(Behavior);
        }

        internal bool WantsUpdate => (ScriptTicksFor(GetType()) & ScriptTick.Update) != 0;
        internal bool WantsLateUpdate => (ScriptTicksFor(GetType()) & ScriptTick.LateUpdate) != 0;
        internal bool WantsFixedUpdate => (ScriptTicksFor(GetType()) & ScriptTick.FixedUpdate) != 0;

        internal void __OnDestroy()
        {
            if (_destroyed) return;
            _destroyed = true;
            StopAllCoroutinesAndInvokes();
            // Ensure OnDisable runs before OnDestroy so that components
            // can clean up static registries (e.g., PostProcessVolume._volumes).
            if (_enableNotified)
            {
                _enableNotified = false;
                SafeCall(OnDisable, nameof(OnDisable));
                if (LogLifecycle) LogDebug("Disabled (via Destroy)");
            }
            _enabledBeforeDestroy = _enabled;
            _enabled = false;
            EventBus.UnsubscribeAll(this);
            SafeCall(OnDestroy, nameof(OnDestroy));
            if (LogLifecycle) LogDebug("OnDestroy");
        }

        internal void __RestoreAfterUndoDelete(bool wasEnabled)
        {
            _destroyed = false;
            if (wasEnabled) _enabled = true;
            __RefreshEnableState();
            if (LogLifecycle && _enableNotified) LogDebug("Restored (via Undo)");
        }

        // -- Overridable ------------------------------------------------------------

        public virtual void Awake() { }
        public virtual void Start() { }
        public virtual void Update() { }
        public virtual void FixedUpdate() { }
        public virtual void LateUpdate() { }
        // Bookkeeping here keeps direct OnEnable()/OnDisable() calls (deserializers, prefab code) in sync.
        public virtual void OnEnable() { _enableNotified = true; }
        public virtual void OnDisable() { _enableNotified = false; }
        public virtual void OnDestroy() { }

        /// <summary>
        /// Called by the scene deserializer AFTER all [Persist] properties have been applied.
        /// Override this when a component needs to reconcile scene-file data with external
        /// asset files (e.g., Terrain reloading from .terrain.json).
        /// During normal editor usage (adding a component manually), this is NOT called —
        /// OnEnable() handles that case.
        /// </summary>
        public virtual void PostDeserialize() { }

        /// <summary>Called when a trigger volume overlaps this object's collider (listener side), or when this object's trigger is overlapped.</summary>
        public virtual void OnTriggerEnter(Collider? other) { }

        /// <summary>Called each fixed step while the trigger overlap continues.</summary>
        public virtual void OnTriggerStay(Collider? other) { }

        /// <summary>Called when the overlap with a trigger ends.</summary>
        public virtual void OnTriggerExit(Collider? other) { }

        /// <summary>3D: first fixed step a <see cref="Rigidbody"/> touches something. Sent to both GameObjects; <see cref="Collision.collider"/> is null for terrain/ground.</summary>
        public virtual void OnCollisionEnter(Collision collision) { }

        /// <summary>3D: each fixed step the contact continues.</summary>
        public virtual void OnCollisionStay(Collision collision) { }

        /// <summary>3D: contact ended (separated, or a side was disabled/destroyed).</summary>
        public virtual void OnCollisionExit(Collision collision) { }

        /// <summary>2D: a collider started overlapping a <see cref="Collider2D.IsTrigger"/> collider (sent to both GameObjects).</summary>
        public virtual void OnTriggerEnter2D(Collider2D other) { }

        /// <summary>2D: each <see cref="Physics.Physics2D.Step"/> while the trigger overlap continues.</summary>
        public virtual void OnTriggerStay2D(Collider2D other) { }

        /// <summary>2D: trigger overlap ended (separated, or a side was disabled/destroyed).</summary>
        public virtual void OnTriggerExit2D(Collider2D other) { }

        /// <summary>2D: first step a <see cref="Rigidbody2D"/> touches a solid collider or tilemap tile. <see cref="Collision2D.collider"/> is null for tiles.</summary>
        public virtual void OnCollisionEnter2D(Collision2D collision) { }

        /// <summary>2D: each step the contact continues.</summary>
        public virtual void OnCollisionStay2D(Collision2D collision) { }

        /// <summary>2D: contact ended (separated, or a side was disabled/destroyed).</summary>
        public virtual void OnCollisionExit2D(Collision2D collision) { }

        // -------- Runtime helper you can call explicitly ----------------------
        public void EnsureDependenciesNow(bool notify = true)
        {
            EnsureRequiredComponents();
            if (notify) SceneService.NotifyChanged();
        }

        // -------- logging helpers ---------------------------------------------
        protected void LogInfo(string msg) => Log.Info(Tag(msg));
        protected void LogWarning(string msg) => Log.Warning(Tag(msg));
        protected void LogError(string msg) => Log.Error(Tag(msg));
        protected void LogError(Exception ex, string? where = null) => Log.Error(ex, Context(where));
        protected void LogSuccess(string msg) => Log.Success(Tag(msg));
        protected void LogDebug(string msg) => Log.Debug(Tag(msg));
        string Tag(string msg) => (gameObject?.Name is { Length: > 0 } go) ? $"[{GetType().Name}@{go}] {msg}" : $"[{GetType().Name}] {msg}";
        string Context(string? where)
        {
            var owner = gameObject?.Name is { Length: > 0 } go ? $"{GetType().Name}@{go}" : GetType().Name;
            return string.IsNullOrWhiteSpace(where) ? owner : $"{owner}::{where}";
        }
        static void SafeCall(Action call, string where) { try { call(); } catch (Exception ex) { Log.Error(ex, where); } }

        // -------- QoL ----------------------------------------------------------
        /// <summary>First component of type <typeparamref name="T"/> (class or interface) on this GameObject, or null.</summary>
        public T? GetComponent<T>() where T : class => gameObject?.GetComponent<T>();
        public bool TryGetComponent<T>(out T? component) where T : class
        {
            component = GetComponent<T>();
            return component != null;
        }
        public List<T> GetComponents<T>() where T : class => gameObject?.GetComponents<T>() ?? new List<T>();
        public T? GetComponentInChildren<T>(bool includeInactive = false) where T : class => gameObject?.GetComponentInChildren<T>(includeInactive);
        public List<T> GetComponentsInChildren<T>(bool includeInactive = false) where T : class
            => gameObject?.GetComponentsInChildren<T>(includeInactive) ?? new List<T>();
        public T? GetComponentInParent<T>() where T : class => gameObject?.GetComponentInParent<T>();

        /// <summary>Add a component to this GameObject. During Play it gets Awake + OnEnable now and Start before its first Update.</summary>
        public T AddComponent<T>() where T : Behavior, new()
            => gameObject?.AddComponent<T>() ?? throw new InvalidOperationException("Component is not attached to a GameObject.");

        public bool CompareTag(string tag) => gameObject?.CompareTag(tag) ?? false;

        protected T GetComponentRequired<T>() where T : Behavior => GetComponent<T>() ?? throw new InvalidOperationException($"{typeof(T).Name} not found on {gameObject?.Name ?? "<null>"}");
        protected bool HasComponent<T>() where T : Behavior => GetComponent<T>() != null;

        // -------- Object-style statics (callable unqualified from scripts) -----
        /// <summary>Destroy a GameObject and its children (OnDisable/OnDestroy run recursively).</summary>
        public static void Destroy(GameObject? go) => GameObject.Destroy(go);
        /// <summary>Destroy after <paramref name="delaySeconds"/> of scaled time.</summary>
        public static void Destroy(GameObject? go, float delaySeconds) => GameObject.Destroy(go, delaySeconds);
        /// <summary>Remove a component (OnDisable then OnDestroy).</summary>
        public static void Destroy(Behavior? component) => GameObject.Destroy(component);

        public static GameObject? Instantiate(GameObject original) => GameObject.Instantiate(original);
        public static GameObject? Instantiate(GameObject original, GameObject? parent) => GameObject.Instantiate(original, parent);
        public static GameObject? Instantiate(GameObject original, System.Numerics.Vector3 position, System.Numerics.Quaternion rotation, GameObject? parent = null)
            => GameObject.Instantiate(original, position, rotation, parent);
        public static GameObject? Instantiate(Prefab prefab, System.Numerics.Vector3 position, System.Numerics.Quaternion rotation, GameObject? parent = null)
            => prefab?.Instantiate(position, rotation, parent);

        public static T? FindObjectOfType<T>(bool includeInactive = false) where T : class => GameObject.FindObjectOfType<T>(includeInactive);
        public static List<T> FindObjectsOfType<T>(bool includeInactive = false) where T : class => GameObject.FindObjectsOfType<T>(includeInactive);

        /// <summary>Keep the root of <paramref name="go"/> alive across Single-mode scene loads.</summary>
        public static void DontDestroyOnLoad(GameObject? go) => SceneManager.DontDestroyOnLoad(go);

        protected T GetOrAddComponent<T>() where T : Behavior, new()
        {
            var c = GetComponent<T>();
            if (c != null) return c;

            c = new T();

            // if we just created a MeshFilter and it has no mesh, default to Cube
            var mf = c as Game_Engine.Core.Component.MeshFilter;
            if (mf != null && mf.Mesh == null)
                mf.Mesh = global::Game_Engine.Core.Mesh.CreateCube();

            gameObject?.AddBehavior(c);
            SceneService.NotifyChanged();
            if (gameObject?.IsRuntimeGenerated != true)
                LogInfo($"Added required component: {typeof(T).Name}");
            return c;
        }


        // -------- Require enforcement (guarded & idempotent) -------------------
        static readonly HashSet<string> s_guard = new(StringComparer.Ordinal);
        static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Type[]> s_requiredByType = new();

        /// <summary>
        /// [Require] types for a component type. Attributes are fixed per type, and reading
        /// them by reflection on every attach, enable and start was a cost on each spawn.
        /// </summary>
        static Type[] RequiredTypesFor(Type type)
            => s_requiredByType.GetOrAdd(type, static t =>
                t.GetCustomAttributes(typeof(RequireAttribute), inherit: true)
                 .OfType<RequireAttribute>()
                 .SelectMany(a => a.Types ?? Array.Empty<Type>())
                 .Where(req => req != null && typeof(Behavior).IsAssignableFrom(req))
                 .Distinct()
                 .ToArray());

        protected void EnsureRequiredComponents()
        {
            var go = gameObject;
            if (go == null) return;

            var meType = GetType();
            var reqs = RequiredTypesFor(meType);
            if (reqs.Length == 0) return;

            var guardKey = $"{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(go)}|{meType.FullName}";
            // Model imports attach components on worker threads too.
            lock (s_guard)
            {
                if (!s_guard.Add(guardKey)) return;
            }

            try
            {
                bool addedAny = false;
                foreach (var t in reqs)
                {
                    bool exists = go.Behaviors.Any(b => t.IsAssignableFrom(b.GetType()));
                    if (exists) continue;

                    Behavior inst;
                    try { inst = (Behavior)Activator.CreateInstance(t)!; }
                    catch (Exception ex) { LogWarning($"Require: failed to create {t.FullName}: {ex.Message}"); continue; }

                    go.AddBehavior(inst);

                    //  default any newly-required MeshFilter to a Cube mesh
                    var reqMf = inst as MeshFilter;
                    if (reqMf != null && reqMf.Mesh == null)
                    {
                        try { reqMf.Mesh = Mesh.CreateCube(); }
                        catch (Exception ex) { LogWarning($"Require: failed to assign Cube mesh to MeshFilter: {ex.Message}"); }
                    }

                    addedAny = true;
                    if (go.IsRuntimeGenerated != true)
                        LogInfo($"Added required component: {t.Name}");
                }

                if (addedAny) SceneService.NotifyChanged();
            }
            finally
            {
                lock (s_guard)
                    s_guard.Remove(guardKey);
            }
        }
    }
}
