#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Game_Engine.Core.Events
{
    /// <summary>Argument passed by a persistent <see cref="EngineEvent"/> listener.</summary>
    public enum EngineEventArgKind
    {
        /// <summary>Method takes no parameters.</summary>
        None,
        Bool,
        Int,
        Float,
        String,
        /// <summary>A GameObject reference picked in the Inspector.</summary>
        Object,
        /// <summary>The value the event was invoked with (toggle state, slider value, …).</summary>
        Dynamic
    }

    /// <summary>One Inspector-wired call: target object, component, method and argument.</summary>
    public sealed class EngineEventListener
    {
        /// <summary>Live target. Resolved from <see cref="TargetPath"/> after a scene load.</summary>
        public GameObject? Target { get; set; }

        /// <summary>Persisted hierarchy path (see <see cref="GameObjectPath"/>).</summary>
        public string TargetPath { get; set; } = "";

        /// <summary>Component type full name, or <see cref="EngineEvent.GameObjectComponent"/> for GameObject members.</summary>
        public string ComponentType { get; set; } = "";

        /// <summary>Public method name. Property setters use <c>set_Name</c>.</summary>
        public string MethodName { get; set; } = "";

        public EngineEventArgKind ArgKind { get; set; }
        public bool BoolArg { get; set; }
        public int IntArg { get; set; }
        public float FloatArg { get; set; }
        public string StringArg { get; set; } = "";
        public GameObject? ObjectArg { get; set; }
        public string ObjectArgPath { get; set; } = "";

        /// <summary>True when a method has been chosen.</summary>
        public bool HasMethod => !string.IsNullOrEmpty(MethodName) && !string.IsNullOrEmpty(ComponentType);

        public EngineEventListener Clone() => (EngineEventListener)MemberwiseClone();

        /// <summary>Live target, resolving (and caching) the persisted path when needed.</summary>
        public GameObject? ResolveTarget(GameObject? owner)
        {
            if (Target != null && (string.IsNullOrEmpty(TargetPath) || GameObjectPath.IsInScene(Target)))
                return Target;
            var resolved = GameObjectPath.Resolve(TargetPath, owner);
            if (resolved != null) Target = resolved;
            return resolved ?? Target;
        }

        /// <summary>Live object argument, resolving the persisted path when needed.</summary>
        public GameObject? ResolveObjectArg(GameObject? owner)
        {
            if (ObjectArg != null && (string.IsNullOrEmpty(ObjectArgPath) || GameObjectPath.IsInScene(ObjectArg)))
                return ObjectArg;
            var resolved = GameObjectPath.Resolve(ObjectArgPath, owner);
            if (resolved != null) ObjectArg = resolved;
            return resolved ?? ObjectArg;
        }

        /// <summary>Short label for logs and the Inspector.</summary>
        public string Describe()
        {
            if (!HasMethod) return "(no function)";
            string comp = ComponentType;
            int dot = comp.LastIndexOf('.');
            if (dot >= 0) comp = comp[(dot + 1)..];
            string method = MethodName.StartsWith("set_", StringComparison.Ordinal) ? MethodName[4..] : MethodName;
            return comp + "." + method;
        }
    }

    /// <summary>A method an <see cref="EngineEventListener"/> can call (listed in the Inspector).</summary>
    public sealed class EngineEventMethod
    {
        public string ComponentType { get; init; } = "";
        public string ComponentName { get; init; } = "";
        public string MethodName { get; init; } = "";
        public EngineEventArgKind ArgKind { get; init; }
        public Type? ParameterType { get; init; }
        public bool IsProperty => MethodName.StartsWith("set_", StringComparison.Ordinal);

        public string DisplayName
        {
            get
            {
                string member = IsProperty ? MethodName[4..] : MethodName + "()";
                string arg = ArgKind switch
                {
                    EngineEventArgKind.None => "",
                    EngineEventArgKind.Dynamic => $" ← value ({FriendlyTypeName(ParameterType)})",
                    _ => $" ({FriendlyTypeName(ParameterType)})"
                };
                return $"{ComponentName}.{member}{arg}";
            }
        }

        internal static string FriendlyTypeName(Type? t)
        {
            if (t == null) return "";
            if (t == typeof(bool)) return "bool";
            if (t == typeof(int)) return "int";
            if (t == typeof(float)) return "float";
            if (t == typeof(double)) return "double";
            if (t == typeof(string)) return "string";
            return t.Name;
        }
    }

    /// <summary>
    /// Serializable event whose listeners are wired in the Inspector (like UnityEvent).
    /// Declare <c>[Persist] public EngineEvent OnSomething { get; set; } = new();</c> on any Behavior;
    /// scenes and prefabs store the listeners and the Inspector shows an editor for them.
    /// Code can still subscribe with <see cref="AddListener(Action)"/>.
    /// </summary>
    public class EngineEvent
    {
        /// <summary><see cref="EngineEventListener.ComponentType"/> value for GameObject members.</summary>
        public const string GameObjectComponent = "GameObject";

        Action? _runtime;

        /// <summary>Persistent (Inspector-wired) listeners.</summary>
        public List<EngineEventListener> Listeners { get; } = new();

        /// <summary>Object that declares the event; owner-relative paths (<c>~/…</c>) resolve against it.</summary>
        public GameObject? Owner { get; set; }

        /// <summary>Type of the value passed to <see cref="EngineEventArgKind.Dynamic"/> listeners (null for plain events).</summary>
        public virtual Type? DynamicType => null;

        public int PersistentListenerCount => Listeners.Count;

        /// <summary>Add a code listener (not saved with the scene).</summary>
        public void AddListener(Action listener) => _runtime += listener;
        public void RemoveListener(Action listener) => _runtime -= listener;

        /// <summary>Remove code listeners. Persistent listeners are kept.</summary>
        public virtual void RemoveAllListeners() => _runtime = null;

        /// <summary>Add a persistent listener from code.</summary>
        public EngineEventListener AddPersistentListener(GameObject target, string componentType, string methodName,
            EngineEventArgKind argKind = EngineEventArgKind.None)
        {
            var l = new EngineEventListener
            {
                Target = target,
                TargetPath = target != null ? GameObjectPath.Get(target, Owner) : "",
                ComponentType = componentType,
                MethodName = methodName,
                ArgKind = argKind
            };
            Listeners.Add(l);
            return l;
        }

        /// <summary>Call every listener with no value.</summary>
        public void Invoke() => InvokeCore(null, false);

        /// <summary>Call every listener; <see cref="EngineEventArgKind.Dynamic"/> listeners receive <paramref name="arg"/>.</summary>
        public void Invoke<TArg>(TArg arg) => InvokeCore(arg, true);

        /// <summary>Untyped variant of <see cref="Invoke{TArg}(TArg)"/>.</summary>
        public void InvokeDynamic(object? arg) => InvokeCore(arg, true);

        protected virtual void InvokeRuntime(object? arg, bool hasArg)
        {
            try { _runtime?.Invoke(); }
            catch (Exception ex) { Log.Error(ex, "EngineEvent listener"); }
        }

        void InvokeCore(object? arg, bool hasArg)
        {
            InvokeRuntime(arg, hasArg);
            if (Listeners.Count == 0) return;
            // Copy: a listener may edit this event (e.g. remove itself).
            var snapshot = Listeners.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
                InvokeListener(snapshot[i], arg, hasArg);
        }

        void InvokeListener(EngineEventListener l, object? dyn, bool hasDyn)
        {
            if (!l.HasMethod) return;
            var go = l.ResolveTarget(Owner);
            if (go == null) return;

            object? receiver = string.Equals(l.ComponentType, GameObjectComponent, StringComparison.Ordinal)
                ? go
                : FindComponent(go, l.ComponentType);
            if (receiver == null) return;

            Type? dynType = l.ArgKind == EngineEventArgKind.Dynamic ? (dyn?.GetType() ?? DynamicType) : null;
            var method = FindMethod(receiver.GetType(), l.MethodName, l.ArgKind, dynType);
            if (method == null)
            {
                WarnOnce($"{receiver.GetType().Name}.{l.MethodName}", $"[EngineEvent] Method '{l.MethodName}' not found on {receiver.GetType().Name} ({go.Name}).");
                return;
            }

            object?[] args;
            var ps = method.GetParameters();
            switch (l.ArgKind)
            {
                case EngineEventArgKind.None: args = Array.Empty<object?>(); break;
                case EngineEventArgKind.Bool: args = new object?[] { l.BoolArg }; break;
                case EngineEventArgKind.Int: args = new object?[] { l.IntArg }; break;
                case EngineEventArgKind.Float: args = new object?[] { l.FloatArg }; break;
                case EngineEventArgKind.String: args = new object?[] { l.StringArg ?? "" }; break;
                case EngineEventArgKind.Object: args = new object?[] { l.ResolveObjectArg(Owner) }; break;
                case EngineEventArgKind.Dynamic:
                    args = new object?[] { ConvertArg(hasDyn ? dyn : null, ps[0].ParameterType) };
                    break;
                default: return;
            }

            try { method.Invoke(receiver, args); }
            catch (TargetInvocationException tie) { Log.Error(tie.InnerException ?? tie, $"EngineEvent → {l.Describe()}"); }
            catch (Exception ex) { Log.Error(ex, $"EngineEvent → {l.Describe()}"); }
        }

        static object? ConvertArg(object? value, Type paramType)
        {
            if (value == null)
                return paramType.IsValueType ? Activator.CreateInstance(paramType) : null;
            if (paramType.IsInstanceOfType(value)) return value;
            if (paramType == typeof(string)) return Convert.ToString(value, CultureInfo.InvariantCulture);
            try { return Convert.ChangeType(value, paramType, CultureInfo.InvariantCulture); }
            catch { return paramType.IsValueType ? Activator.CreateInstance(paramType) : null; }
        }

        internal static Behavior? FindComponent(GameObject go, string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return null;
            foreach (var b in go.Behaviors)
                if (b != null && string.Equals(b.GetType().FullName, typeName, StringComparison.Ordinal)) return b;
            // Scripts moved to another namespace keep working by simple name.
            int dot = typeName.LastIndexOf('.');
            string shortName = dot >= 0 ? typeName[(dot + 1)..] : typeName;
            foreach (var b in go.Behaviors)
                if (b != null && string.Equals(b.GetType().Name, shortName, StringComparison.Ordinal)) return b;
            return null;
        }

        // ── Method discovery ─────────────────────────────────────────────

        static readonly Dictionary<(Type, string, EngineEventArgKind, Type?), MethodInfo?> s_methodCache = new();
        static readonly HashSet<string> s_warned = new(StringComparer.Ordinal);

        static void WarnOnce(string key, string message)
        {
            lock (s_warned)
            {
                if (!s_warned.Add(key)) return;
            }
            Log.Warning(message);
        }

        static readonly HashSet<string> s_excludedNames = new(StringComparer.Ordinal)
        {
            "Awake", "Start", "Update", "FixedUpdate", "LateUpdate", "OnEnable", "OnDisable", "OnDestroy",
            "PostDeserialize", "OnTriggerEnter", "OnTriggerStay", "OnTriggerExit",
            "OnCollisionEnter", "OnCollisionStay", "OnCollisionExit",
            "OnTriggerEnter2D", "OnTriggerStay2D", "OnTriggerExit2D",
            "OnCollisionEnter2D", "OnCollisionStay2D", "OnCollisionExit2D",
            "OnPointerEnter", "OnPointerExit", "OnPointerDown", "OnPointerUp", "OnPointerClick", "OnDrag",
            "OnValidate", "OnDrawGizmos", "OnDrawGizmosSelected", "OnGUI", "Dispose", "Finalize",
            "set_gameObject", "set_LogLifecycle"
        };

        static readonly HashSet<string> s_gameObjectMembers = new(StringComparer.Ordinal)
        {
            "set_Enabled", "set_Name", "set_Tag", "set_Layer"
        };

        static EngineEventArgKind? KindFor(Type t)
        {
            if (t == typeof(bool)) return EngineEventArgKind.Bool;
            if (t == typeof(int)) return EngineEventArgKind.Int;
            if (t == typeof(float)) return EngineEventArgKind.Float;
            if (t == typeof(string)) return EngineEventArgKind.String;
            if (t == typeof(GameObject)) return EngineEventArgKind.Object;
            return null;
        }

        static bool IsNumeric(Type t) =>
            t == typeof(int) || t == typeof(float) || t == typeof(double) || t == typeof(long)
            || t == typeof(short) || t == typeof(byte) || t == typeof(decimal);

        static bool DynamicCompatible(Type param, Type? dynType)
        {
            if (dynType == null) return false;
            if (param.IsAssignableFrom(dynType)) return true;
            if (IsNumeric(param) && IsNumeric(dynType)) return true;
            if (param == typeof(string) && dynType != typeof(GameObject)) return true;
            return false;
        }

        static bool IsCandidate(MethodInfo m, Type ownerType)
        {
            if (m.ReturnType != typeof(void) || m.IsGenericMethodDefinition || m.IsStatic) return false;
            if (m.DeclaringType == typeof(object)) return false;
            if (s_excludedNames.Contains(m.Name)) return false;
            if (m.Name.StartsWith("add_", StringComparison.Ordinal) || m.Name.StartsWith("remove_", StringComparison.Ordinal))
                return false;
            if (m.GetCustomAttribute<ObsoleteAttribute>() != null) return false;
            if (ownerType == typeof(GameObject))
                return s_gameObjectMembers.Contains(m.Name);
            // Behavior base members are plumbing; keep only Enabled.
            if (m.DeclaringType == typeof(Behavior) && m.Name != "set_Enabled") return false;
            return true;
        }

        static MethodInfo? FindMethod(Type type, string name, EngineEventArgKind kind, Type? dynType)
        {
            var key = (type, name, kind, dynType);
            lock (s_methodCache)
            {
                if (s_methodCache.TryGetValue(key, out var cached)) return cached;
            }

            MethodInfo? found = null;
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!string.Equals(m.Name, name, StringComparison.Ordinal) || m.IsGenericMethodDefinition) continue;
                var ps = m.GetParameters();
                if (kind == EngineEventArgKind.None)
                {
                    if (ps.Length == 0) { found = m; break; }
                    continue;
                }
                if (ps.Length != 1 || ps[0].ParameterType.IsByRef) continue;
                var pt = ps[0].ParameterType;
                if (kind == EngineEventArgKind.Dynamic)
                {
                    if (dynType == null || DynamicCompatible(pt, dynType)) { found = m; if (dynType == null || pt == dynType) break; }
                    continue;
                }
                if (KindFor(pt) == kind) { found = m; break; }
            }

            lock (s_methodCache) s_methodCache[key] = found;
            return found;
        }

        /// <summary>
        /// Methods a listener on <paramref name="go"/> can call: public void members with zero or one
        /// bool/int/float/string/GameObject parameter on its components, plus GameObject Enabled/Name/Tag/Layer.
        /// When <paramref name="dynamicType"/> is set, compatible one-parameter members are also offered as
        /// <see cref="EngineEventArgKind.Dynamic"/> (listed first).
        /// </summary>
        public static List<EngineEventMethod> GetCandidateMethods(GameObject go, Type? dynamicType = null)
        {
            var dynamicList = new List<EngineEventMethod>();
            var staticList = new List<EngineEventMethod>();
            if (go == null) return staticList;

            Collect(typeof(GameObject), GameObjectComponent, "GameObject", dynamicType, dynamicList, staticList);
            var seen = new HashSet<Type>();
            foreach (var b in go.Behaviors)
            {
                if (b == null) continue;
                var t = b.GetType();
                if (!seen.Add(t)) continue;
                Collect(t, t.FullName ?? t.Name, t.Name, dynamicType, dynamicList, staticList);
            }
            dynamicList.AddRange(staticList);
            return dynamicList;
        }

        static void Collect(Type t, string typeKey, string typeName, Type? dynamicType,
            List<EngineEventMethod> dynamicList, List<EngineEventMethod> staticList)
        {
            var methods = t.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            Array.Sort(methods, (a, b) =>
            {
                int pa = a.IsSpecialName ? 0 : 1, pb = b.IsSpecialName ? 0 : 1;
                return pa != pb ? pa.CompareTo(pb) : string.CompareOrdinal(a.Name, b.Name);
            });
            var seen = new HashSet<(string, EngineEventArgKind, Type?)>();
            foreach (var m in methods)
            {
                if (!IsCandidate(m, t)) continue;
                var ps = m.GetParameters();
                if (ps.Length == 0)
                {
                    if (seen.Add((m.Name, EngineEventArgKind.None, null)))
                        staticList.Add(new EngineEventMethod { ComponentType = typeKey, ComponentName = typeName, MethodName = m.Name, ArgKind = EngineEventArgKind.None });
                    continue;
                }
                if (ps.Length != 1 || ps[0].ParameterType.IsByRef || ps[0].IsOut) continue;
                var pt = ps[0].ParameterType;
                if (dynamicType != null && DynamicCompatible(pt, dynamicType) && seen.Add((m.Name, EngineEventArgKind.Dynamic, pt)))
                    dynamicList.Add(new EngineEventMethod { ComponentType = typeKey, ComponentName = typeName, MethodName = m.Name, ArgKind = EngineEventArgKind.Dynamic, ParameterType = pt });
                var kind = KindFor(pt);
                if (kind != null && seen.Add((m.Name, kind.Value, pt)))
                    staticList.Add(new EngineEventMethod { ComponentType = typeKey, ComponentName = typeName, MethodName = m.Name, ArgKind = kind.Value, ParameterType = pt });
            }
        }

        // ── Copy / persistence ───────────────────────────────────────────

        protected virtual void CopyRuntimeTo(EngineEvent other) => other._runtime = _runtime;

        /// <summary>Deep copy of the persistent listeners (and code listeners).</summary>
        public EngineEvent Clone()
        {
            var copy = (EngineEvent)Activator.CreateInstance(GetType())!;
            copy.Owner = Owner;
            foreach (var l in Listeners) copy.Listeners.Add(l.Clone());
            CopyRuntimeTo(copy);
            return copy;
        }

        sealed class Dto
        {
            [JsonPropertyName("listeners")] public List<ListenerDto> Listeners { get; set; } = new();
        }

        sealed class ListenerDto
        {
            [JsonPropertyName("target")] public string? Target { get; set; }
            [JsonPropertyName("component")] public string? Component { get; set; }
            [JsonPropertyName("method")] public string? Method { get; set; }
            [JsonPropertyName("arg")] public string? Arg { get; set; }
            [JsonPropertyName("bool")] public bool Bool { get; set; }
            [JsonPropertyName("int")] public int Int { get; set; }
            [JsonPropertyName("float")] public float Float { get; set; }
            [JsonPropertyName("string")] public string? String { get; set; }
            [JsonPropertyName("object")] public string? Object { get; set; }
        }

        static readonly JsonSerializerOptions s_json = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
        };

        /// <summary>
        /// JSON for scene files. Live targets are written as hierarchy paths, owner-relative when they
        /// share <paramref name="owner"/>'s top-level object. Empty events serialize to "".
        /// </summary>
        public string ToJson(GameObject? owner = null)
        {
            owner ??= Owner;
            if (Listeners.Count == 0) return "";
            var dto = new Dto();
            foreach (var l in Listeners)
            {
                dto.Listeners.Add(new ListenerDto
                {
                    Target = l.Target != null ? GameObjectPath.Get(l.Target, owner) : NullIfEmpty(l.TargetPath),
                    Component = NullIfEmpty(l.ComponentType),
                    Method = NullIfEmpty(l.MethodName),
                    Arg = l.ArgKind == EngineEventArgKind.None ? null : l.ArgKind.ToString(),
                    Bool = l.BoolArg,
                    Int = l.IntArg,
                    Float = l.FloatArg,
                    String = NullIfEmpty(l.StringArg),
                    Object = l.ObjectArg != null ? GameObjectPath.Get(l.ObjectArg, owner) : NullIfEmpty(l.ObjectArgPath)
                });
            }
            return JsonSerializer.Serialize(dto, s_json);
        }

        static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

        /// <summary>Create an event of <paramref name="eventType"/> from <see cref="ToJson"/> output.</summary>
        public static EngineEvent FromJson(string? json, Type? eventType = null)
        {
            var type = eventType != null && typeof(EngineEvent).IsAssignableFrom(eventType) && !eventType.IsAbstract
                ? eventType
                : typeof(EngineEvent);
            var ev = (EngineEvent)Activator.CreateInstance(type)!;
            if (string.IsNullOrWhiteSpace(json)) return ev;
            try
            {
                var dto = JsonSerializer.Deserialize<Dto>(json, s_json);
                if (dto?.Listeners == null) return ev;
                foreach (var d in dto.Listeners)
                {
                    if (d == null) continue;
                    var kind = EngineEventArgKind.None;
                    if (!string.IsNullOrEmpty(d.Arg)) Enum.TryParse(d.Arg, true, out kind);
                    ev.Listeners.Add(new EngineEventListener
                    {
                        TargetPath = d.Target ?? "",
                        ComponentType = d.Component ?? "",
                        MethodName = d.Method ?? "",
                        ArgKind = kind,
                        BoolArg = d.Bool,
                        IntArg = d.Int,
                        FloatArg = d.Float,
                        StringArg = d.String ?? "",
                        ObjectArgPath = d.Object ?? ""
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[EngineEvent] Could not read listeners: {ex.Message}");
            }
            return ev;
        }

        /// <summary>Scene loader entry point: accepts a JSON string or a raw JSON element.</summary>
        internal static EngineEvent FromPersisted(object? raw, Type eventType)
        {
            string? json = raw switch
            {
                null => null,
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                JsonElement { ValueKind: JsonValueKind.Object } je => je.GetRawText(),
                _ => null
            };
            return FromJson(json, eventType);
        }

        public override string ToString() => ToJson();
    }

    /// <summary>Event that hands a value of type <typeparamref name="T"/> to Dynamic listeners.</summary>
    public sealed class EngineEvent<T> : EngineEvent
    {
        Action<T>? _runtimeTyped;

        public override Type? DynamicType => typeof(T);

        /// <summary>Call every listener; Dynamic listeners receive <paramref name="value"/>.</summary>
        public void Invoke(T value) => InvokeDynamic(value);

        public void AddListener(Action<T> listener) => _runtimeTyped += listener;
        public void RemoveListener(Action<T> listener) => _runtimeTyped -= listener;

        public override void RemoveAllListeners()
        {
            base.RemoveAllListeners();
            _runtimeTyped = null;
        }

        protected override void InvokeRuntime(object? arg, bool hasArg)
        {
            base.InvokeRuntime(arg, hasArg);
            if (_runtimeTyped == null) return;
            T value = arg is T t ? t : default!;
            try { _runtimeTyped(value); }
            catch (Exception ex) { Log.Error(ex, "EngineEvent listener"); }
        }

        protected override void CopyRuntimeTo(EngineEvent other)
        {
            base.CopyRuntimeTo(other);
            if (other is EngineEvent<T> typed) typed._runtimeTyped = _runtimeTyped;
        }
    }
}
