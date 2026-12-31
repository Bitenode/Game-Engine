#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Game_Engine.Core.Component;
using SN = System.Numerics;
using AvColor = Avalonia.Media.Color;
using AvColors = Avalonia.Media.Colors;

namespace Game_Engine.Core;

/// <summary>
/// After a script compile, scene objects still hold the previous EditorScripts type.
/// Play then runs the old Start()/HUD. Prefer the newest EditorScripts assembly and
/// preserve inspector state across hot reloads.
/// </summary>
public static class ScriptTypeReload
{
    public static Assembly? LatestEditorScripts { get; private set; }

    static readonly List<Assembly> s_playerScripts = new();

    static readonly JsonSerializerOptions s_stateJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        // One NaN/Infinity value must not discard the whole snapshot; custom structs often use fields.
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        IncludeFields = true,
        Converters =
        {
            new CoreVector3Converter(),
            new NumericsVector2Converter(),
            new NumericsVector3Converter(),
            new NumericsVector4Converter(),
            new NumericsQuaternionConverter()
        }
    };

    /// <summary>Player builds compile scripts into GameScripts.dll, while scenes still name EditorScripts_*.</summary>
    public static void NotePlayerScripts(Assembly asm)
    {
        if (asm == null) return;
        if (!s_playerScripts.Contains(asm))
            s_playerScripts.Add(asm);
    }

    public static IReadOnlyList<Assembly> PlayerScriptAssemblies => s_playerScripts;

    public static Type? FindPlayerScriptType(string fullName)
    {
        foreach (var asm in s_playerScripts)
        {
            var hit = FindType(asm, fullName);
            if (hit != null) return hit;
        }
        return null;
    }

    public static void NoteCompiled(Assembly asm)
    {
        if (asm == null) return;
        var n = asm.GetName().Name;
        if (n != null && n.StartsWith("EditorScripts_", StringComparison.OrdinalIgnoreCase))
            LatestEditorScripts = asm;
    }

    static Type? FindType(Assembly? asm, string fullName)
    {
        if (asm == null) return null;
        try
        {
            var t = asm.GetType(fullName, throwOnError: false, ignoreCase: false);
            if (t != null) return t;
        }
        catch { }
        try
        {
            foreach (var t in asm.GetTypes())
                if (t != null && t.FullName == fullName) return t;
        }
        catch { }
        return null;
    }

    public static Type? TryResolveLatestType(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return null;
        EnsureLatestLoaded();

        var hit = FindType(LatestEditorScripts, fullName);
        if (hit != null) return hit;

        var newestName = NewestEditorScriptsName();
        if (newestName == null) return null;

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var asmName = asm.GetName().Name;
            if (asmName == null || !asmName.Equals(newestName, StringComparison.OrdinalIgnoreCase))
                continue;
            hit = FindType(asm, fullName);
            if (hit == null) continue;
            LatestEditorScripts = asm;
            return hit;
        }

        return null;
    }

    static AssemblyLoadContext? s_diskAlc;

    static string? NewestEditorScriptsPath()
    {
        try
        {
            var proj = ProjectService.Current;
            var root = string.IsNullOrWhiteSpace(proj?.BuildsPath) ? proj?.RootPath : proj!.BuildsPath;
            if (string.IsNullOrWhiteSpace(root)) return null;
            var dir = Path.Combine(root, "EditorScripts");
            if (!Directory.Exists(dir)) return null;
            return Directory.EnumerateFiles(dir, "EditorScripts_*.dll")
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => f.FullName)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    static string? NewestEditorScriptsName()
    {
        var path = NewestEditorScriptsPath();
        return path == null ? null : Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>
    /// Prefer the newest on-disk EditorScripts DLL, not a stale in-memory compile.
    /// Stop→Play was keeping the previous assembly when Latest still resolved.
    /// </summary>
    public static void EnsureLatestLoaded()
    {
        if (ProjectTrust.IsRestricted) return;
        var path = NewestEditorScriptsPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        var want = Path.GetFileNameWithoutExtension(path);
        var have = LatestEditorScripts?.GetName().Name;
        if (have != null && have.Equals(want, StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = asm.GetName().Name;
            if (name == null || !name.Equals(want, StringComparison.OrdinalIgnoreCase))
                continue;
            LatestEditorScripts = asm;
            return;
        }

        try
        {
            var alc = new AssemblyLoadContext(want, isCollectible: true);
            var asm = alc.LoadFromAssemblyPath(Path.GetFullPath(path));
            if (s_diskAlc != null)
                RetireLoadContext(s_diskAlc);
            s_diskAlc = alc;
            NoteCompiled(asm);
        }
        catch { }
    }

    // ── Hot-Reload Inspector State Capture & Restore ──────────────────────────

    /// <summary>Build a deterministic hierarchy path for <paramref name="go"/> with sibling indices.</summary>
    public static string GetGameObjectPath(GameObject go)
    {
        if (go == null) return "";
        var parts = new List<string>();
        for (var cur = go; cur != null; cur = cur.Parent)
        {
            int siblingIdx = 0;
            if (cur.Parent != null)
            {
                siblingIdx = cur.Parent.Children.IndexOf(cur);
                if (siblingIdx < 0) siblingIdx = 0;
            }
            else if (SceneService.Root != null)
            {
                siblingIdx = SceneService.Root.IndexOf(cur);
                if (siblingIdx < 0) siblingIdx = 0;
            }
            parts.Add($"{cur.Name}[{siblingIdx}]");
        }
        parts.Reverse();
        return string.Join("/", parts);
    }

    /// <summary>Build the state dictionary key for a behavior instance: <c>(GameObjectPath, BehaviorFullName, index)</c>.</summary>
    public static string MakeStateKey(GameObject go, string behaviorFullName, int componentIndex)
        => $"{GetGameObjectPath(go)}|{behaviorFullName}|{componentIndex}";

    /// <summary>
    /// Capture <c>[Persist]</c> and public readable/writable value-type/string/Vector3/enum/list
    /// fields and properties for all behaviors under <paramref name="roots"/> into a JSON dictionary
    /// keyed by <c>(GameObject path, Behavior FullName, component index)</c>.
    /// </summary>
    public static Dictionary<string, string> CaptureBehaviorStates(IEnumerable<GameObject>? roots)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (roots == null) return result;

        var stack = new Stack<GameObject>();
        foreach (var r in roots)
            if (r != null) stack.Push(r);

        while (stack.Count > 0)
        {
            var go = stack.Pop();
            for (int i = go.Children.Count - 1; i >= 0; i--)
                stack.Push(go.Children[i]);

            var typeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var b in go.Behaviors)
            {
                if (b == null || b is Transform || b is MissingBehavior) continue;
                var fullName = b.GetType().FullName ?? b.GetType().Name;
                typeCounts.TryGetValue(fullName, out int idx);
                typeCounts[fullName] = idx + 1;

                var key = MakeStateKey(go, fullName, idx);
                var json = CaptureBehaviorStateJson(b);
                result[key] = json;
            }
        }

        return result;
    }

    /// <summary>
    /// Restore previously captured JSON behavior states onto matching behaviors under <paramref name="roots"/>.
    /// Added, removed, or renamed properties/fields are handled gracefully without throwing.
    /// Returns the number of behavior instances that had at least one member restored.
    /// </summary>
    public static int RestoreBehaviorStates(
        IEnumerable<GameObject>? roots,
        IReadOnlyDictionary<string, string>? capturedStates,
        ISet<Behavior>? onlyInstances = null)
    {
        if (roots == null || capturedStates == null || capturedStates.Count == 0)
            return 0;

        int restoredBehaviors = 0;
        var stack = new Stack<GameObject>();
        foreach (var r in roots)
            if (r != null) stack.Push(r);

        while (stack.Count > 0)
        {
            var go = stack.Pop();
            for (int i = go.Children.Count - 1; i >= 0; i--)
                stack.Push(go.Children[i]);

            var typeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var b in go.Behaviors)
            {
                if (b == null || b is Transform || b is MissingBehavior) continue;
                var fullName = b.GetType().FullName ?? b.GetType().Name;
                typeCounts.TryGetValue(fullName, out int idx);
                typeCounts[fullName] = idx + 1;

                if (onlyInstances != null && !onlyInstances.Contains(b))
                    continue;

                var key = MakeStateKey(go, fullName, idx);
                if (!capturedStates.TryGetValue(key, out var json))
                {
                    // Also check [MovedFrom] old type names for renamed scripts.
                    foreach (var moved in b.GetType().GetCustomAttributes<MovedFromAttribute>(false))
                    {
                        if (string.IsNullOrWhiteSpace(moved.OldFullName)) continue;
                        var oldKey = MakeStateKey(go, moved.OldFullName.Trim(), idx);
                        if (capturedStates.TryGetValue(oldKey, out json))
                            break;
                    }
                }

                if (string.IsNullOrWhiteSpace(json)) continue;
                if (RestoreBehaviorStateJson(b, json) > 0)
                    restoredBehaviors++;
            }
        }

        return restoredBehaviors;
    }

    /// <summary>Serialize one behavior's preservable properties and fields to a JSON object string.</summary>
    public static string CaptureBehaviorStateJson(Behavior behavior)
    {
        if (behavior == null) return "{}";
        var bag = new Dictionary<string, object?>(StringComparer.Ordinal);
        var type = behavior.GetType();

        // Capture properties (derived -> base, skipping duplicates)
        var seenProps = new HashSet<string>(StringComparer.Ordinal);
        const BindingFlags propFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (var cur = type; cur != null && typeof(Behavior).IsAssignableFrom(cur); cur = cur.BaseType)
        {
            foreach (var p in cur.GetProperties(propFlags))
            {
                if (!p.CanRead || !p.CanWrite || p.GetIndexParameters().Length != 0) continue;
                if (p.Name is "gameObject" or "Parent" or "Children" or "Transform") continue;
                if (!seenProps.Add(p.Name)) continue;
                if (HasAttributeByName(p, "DoNotPersistAttribute")) continue;

                bool isPublic = p.GetMethod?.IsPublic == true && p.SetMethod?.IsPublic == true;
                bool hasPersist = HasAttributeByName(p, "PersistAttribute");
                if (!isPublic && !hasPersist) continue;
                if (!IsHotReloadPreservableType(p.PropertyType)) continue;

                try
                {
                    var val = p.GetValue(behavior);
                    bag[p.Name] = PrepareValueForJson(p.PropertyType, val);
                }
                catch { }
            }
        }

        // Capture fields (public or [Persist], skipping compiler-generated backing fields)
        var seenFields = new HashSet<string>(StringComparer.Ordinal);
        const BindingFlags fieldFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (var cur = type; cur != null && typeof(Behavior).IsAssignableFrom(cur); cur = cur.BaseType)
        {
            foreach (var f in cur.GetFields(fieldFlags))
            {
                if (f.IsStatic || f.IsInitOnly || f.IsLiteral) continue;
                if (f.Name.IndexOf('<') >= 0) continue; // compiler backing field
                if (seenProps.Contains(f.Name) || !seenFields.Add(f.Name)) continue;
                if (HasAttributeByName(f, "DoNotPersistAttribute")) continue;

                bool hasPersist = HasAttributeByName(f, "PersistAttribute");
                if (!f.IsPublic && !hasPersist) continue;
                if (!IsHotReloadPreservableType(f.FieldType)) continue;

                try
                {
                    var val = f.GetValue(behavior);
                    bag[f.Name] = PrepareValueForJson(f.FieldType, val);
                }
                catch { }
            }
        }

        try
        {
            return JsonSerializer.Serialize(bag, s_stateJsonOptions);
        }
        catch
        {
            // Drop only the members that cannot be serialized.
            foreach (var key in bag.Keys.ToList())
            {
                try { JsonSerializer.Serialize(bag[key], s_stateJsonOptions); }
                catch { bag.Remove(key); }
            }
            try { return JsonSerializer.Serialize(bag, s_stateJsonOptions); }
            catch { return "{}"; }
        }
    }

    /// <summary>
    /// Restore captured JSON state onto <paramref name="behavior"/>.
    /// Missing, removed, added, or type-mismatched members are skipped gracefully without throwing.
    /// Returns the number of members successfully restored.
    /// </summary>
    public static int RestoreBehaviorStateJson(Behavior behavior, string stateJson)
        => RestoreBehaviorStateJsonCore(behavior, stateJson, null);

    static int RestoreBehaviorStateJsonCore(Behavior behavior, string stateJson, HashSet<string>? skip)
    {
        if (behavior == null || string.IsNullOrWhiteSpace(stateJson)) return 0;

        Dictionary<string, JsonElement>? bag;
        try
        {
            bag = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(stateJson, s_stateJsonOptions);
        }
        catch
        {
            return 0;
        }
        if (bag == null || bag.Count == 0) return 0;

        var type = behavior.GetType();
        var propsByName = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        var propsByFormer = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        const BindingFlags propFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (var cur = type; cur != null && typeof(Behavior).IsAssignableFrom(cur); cur = cur.BaseType)
        {
            foreach (var p in cur.GetProperties(propFlags))
            {
                if (!p.CanWrite || p.GetIndexParameters().Length != 0) continue;
                if (p.Name is "gameObject" or "Parent" or "Children" or "Transform") continue;
                if (HasAttributeByName(p, "DoNotPersistAttribute")) continue;
                bool isPublic = p.SetMethod?.IsPublic == true;
                bool hasPersist = HasAttributeByName(p, "PersistAttribute");
                if (!isPublic && !hasPersist) continue;
                propsByName.TryAdd(p.Name, p);

                foreach (var attr in p.GetCustomAttributes<FormerlySerializedAsAttribute>(true))
                    if (!string.IsNullOrWhiteSpace(attr.OldName))
                        propsByFormer.TryAdd(attr.OldName, p);
            }
        }

        var fieldsByName = new Dictionary<string, FieldInfo>(StringComparer.OrdinalIgnoreCase);
        var fieldsByFormer = new Dictionary<string, FieldInfo>(StringComparer.OrdinalIgnoreCase);
        const BindingFlags fieldFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (var cur = type; cur != null && typeof(Behavior).IsAssignableFrom(cur); cur = cur.BaseType)
        {
            foreach (var f in cur.GetFields(fieldFlags))
            {
                if (f.IsStatic || f.IsInitOnly || f.IsLiteral || f.Name.IndexOf('<') >= 0) continue;
                if (HasAttributeByName(f, "DoNotPersistAttribute")) continue;
                bool hasPersist = HasAttributeByName(f, "PersistAttribute");
                if (!f.IsPublic && !hasPersist) continue;
                fieldsByName.TryAdd(f.Name, f);

                foreach (var attr in f.GetCustomAttributes<FormerlySerializedAsAttribute>(true))
                    if (!string.IsNullOrWhiteSpace(attr.OldName))
                        fieldsByFormer.TryAdd(attr.OldName, f);
            }
        }

        int restored = 0;
        foreach (var kv in bag)
        {
            if (skip != null && skip.Contains(kv.Key)) continue;
            PropertyInfo? pi = null;
            if (!propsByName.TryGetValue(kv.Key, out pi))
            {
                if (propsByFormer.TryGetValue(kv.Key, out var formerProp) && !bag.ContainsKey(formerProp.Name))
                    pi = formerProp;
            }

            if (pi != null)
            {
                if (TryConvertFromJson(kv.Value, pi.PropertyType, out var converted))
                {
                    try
                    {
                        if (pi.Name == nameof(Behavior.Enabled) && pi.PropertyType == typeof(bool) && converted is bool eb)
                            behavior.SetEnabledSilent(eb);
                        else
                            pi.SetValue(behavior, converted);
                        restored++;
                    }
                    catch { }
                }
                continue;
            }

            FieldInfo? fi = null;
            if (!fieldsByName.TryGetValue(kv.Key, out fi))
            {
                if (fieldsByFormer.TryGetValue(kv.Key, out var formerField) && !bag.ContainsKey(formerField.Name))
                    fi = formerField;
            }

            if (fi != null)
            {
                if (TryConvertFromJson(kv.Value, fi.FieldType, out var converted))
                {
                    try
                    {
                        fi.SetValue(behavior, converted);
                        restored++;
                    }
                    catch { }
                }
            }
        }

        return restored;
    }

    static bool HasAttributeByName(MemberInfo m, string attrName)
        => m.GetCustomAttributes(true).Any(a => a.GetType().Name == attrName);

    static bool IsHotReloadPreservableType(Type t)
    {
        var u = Nullable.GetUnderlyingType(t) ?? t;
        if (IsScalarOrVector(u)) return true;

        if (u.IsArray)
        {
            if (u.GetArrayRank() != 1) return false;
            var et = u.GetElementType();
            return et != null && IsScalarOrVector(Nullable.GetUnderlyingType(et) ?? et);
        }

        if (u.IsGenericType)
        {
            var def = u.GetGenericTypeDefinition();
            var args = u.GetGenericArguments();
            if (def == typeof(List<>) && args.Length == 1)
                return IsScalarOrVector(Nullable.GetUnderlyingType(args[0]) ?? args[0]);
            if (def == typeof(Dictionary<,>) && args.Length == 2 && args[0] == typeof(string))
                return IsScalarOrVector(Nullable.GetUnderlyingType(args[1]) ?? args[1]);
        }

        // Plain value-type structs (excluding engine references)
        if (u.IsValueType && !u.IsPointer && !u.IsByRefLike)
            return true;

        return false;
    }

    static bool IsScalarOrVector(Type t)
    {
        return t.IsPrimitive
            || t.IsEnum
            || t == typeof(string)
            || t == typeof(decimal)
            || t == typeof(Vector3)
            || t == typeof(SN.Vector2)
            || t == typeof(SN.Vector3)
            || t == typeof(SN.Vector4)
            || t == typeof(SN.Quaternion)
            || t == typeof(AvColor);
    }

    static object? PrepareValueForJson(Type declaredType, object? value)
    {
        if (value == null) return null;
        var t = Nullable.GetUnderlyingType(declaredType) ?? declaredType;

        if (t.IsEnum)
            return value.ToString();

        if (t == typeof(AvColor) && value is AvColor c)
            return string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}{3:X2}", c.A, c.R, c.G, c.B);

        // Lists/arrays containing enums or Colors need per-element normalization
        if (t.IsArray)
        {
            var et = t.GetElementType()!;
            if (et.IsEnum || et == typeof(AvColor))
            {
                var arr = (Array)value;
                var list = new List<object?>(arr.Length);
                for (int i = 0; i < arr.Length; i++)
                    list.Add(PrepareValueForJson(et, arr.GetValue(i)));
                return list;
            }
        }
        else if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
        {
            var et = t.GetGenericArguments()[0];
            if (et.IsEnum || et == typeof(AvColor))
            {
                var list = new List<object?>();
                foreach (var item in (IEnumerable)value)
                    list.Add(PrepareValueForJson(et, item));
                return list;
            }
        }

        return value;
    }

    static bool TryConvertFromJson(JsonElement el, Type targetType, out object? value)
    {
        value = null;
        var underlying = Nullable.GetUnderlyingType(targetType);
        var t = underlying ?? targetType;

        if (el.ValueKind == JsonValueKind.Null)
        {
            if (!targetType.IsValueType || underlying != null)
            {
                value = null;
                return true;
            }
            return false;
        }

        try
        {
            if (t == typeof(string))
            {
                value = el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText();
                return true;
            }

            if (t == typeof(bool))
            {
                if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
                if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
                if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out var b)) { value = b; return true; }
                return false;
            }

            if (t.IsEnum)
            {
                if (el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (!string.IsNullOrEmpty(s) && Enum.TryParse(t, s, ignoreCase: true, out var parsed))
                    {
                        value = parsed;
                        return true;
                    }
                    return false;
                }
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var num))
                {
                    value = Enum.ToObject(t, num);
                    return true;
                }
                return false;
            }

            if (t == typeof(AvColor))
            {
                if (el.ValueKind == JsonValueKind.String && TryParseHexColor(el.GetString(), out var col))
                {
                    value = col;
                    return true;
                }
                return false;
            }

            if (t == typeof(Vector3))
            {
                if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 3)
                {
                    value = new Vector3(el[0].GetDouble(), el[1].GetDouble(), el[2].GetDouble());
                    return true;
                }
                if (el.ValueKind == JsonValueKind.Object)
                {
                    double x = 0, y = 0, z = 0;
                    foreach (var prop in el.EnumerateObject())
                    {
                        if (prop.Name.Equals("x", StringComparison.OrdinalIgnoreCase)) x = prop.Value.GetDouble();
                        else if (prop.Name.Equals("y", StringComparison.OrdinalIgnoreCase)) y = prop.Value.GetDouble();
                        else if (prop.Name.Equals("z", StringComparison.OrdinalIgnoreCase)) z = prop.Value.GetDouble();
                    }
                    value = new Vector3(x, y, z);
                    return true;
                }
                return false;
            }

            if (t == typeof(SN.Vector2) || t == typeof(SN.Vector3) || t == typeof(SN.Vector4) || t == typeof(SN.Quaternion))
            {
                value = JsonSerializer.Deserialize(el.GetRawText(), t, s_stateJsonOptions);
                return value != null;
            }

            if (el.ValueKind == JsonValueKind.String && (t == typeof(float) || t == typeof(double))
                && el.GetString() is "NaN" or "Infinity" or "-Infinity")
            {
                double special = double.Parse(el.GetString()!, CultureInfo.InvariantCulture);
                value = t == typeof(float) ? (object)(float)special : special;
                return true;
            }

            if (el.ValueKind == JsonValueKind.Number)
            {
                if (t == typeof(int) && el.TryGetInt32(out var i32)) { value = i32; return true; }
                if (t == typeof(long) && el.TryGetInt64(out var i64)) { value = i64; return true; }
                if (t == typeof(float)) { value = (float)el.GetDouble(); return true; }
                if (t == typeof(double)) { value = el.GetDouble(); return true; }
                if (t == typeof(decimal) && el.TryGetDecimal(out var dec)) { value = dec; return true; }
                if (t == typeof(byte) && el.TryGetByte(out var b8)) { value = b8; return true; }
                if (t == typeof(sbyte) && el.TryGetSByte(out var sb8)) { value = sb8; return true; }
                if (t == typeof(short) && el.TryGetInt16(out var i16)) { value = i16; return true; }
                if (t == typeof(ushort) && el.TryGetUInt16(out var u16)) { value = u16; return true; }
                if (t == typeof(uint) && el.TryGetUInt32(out var u32)) { value = u32; return true; }
                if (t == typeof(ulong) && el.TryGetUInt64(out var u64)) { value = u64; return true; }
            }

            if (t == typeof(char) && el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString();
                if (!string.IsNullOrEmpty(s)) { value = s[0]; return true; }
                return false;
            }

            if (t.IsArray && el.ValueKind == JsonValueKind.Array)
            {
                var et = t.GetElementType()!;
                var arr = Array.CreateInstance(et, el.GetArrayLength());
                int idx = 0;
                foreach (var item in el.EnumerateArray())
                {
                    if (TryConvertFromJson(item, et, out var convertedItem))
                        arr.SetValue(convertedItem, idx);
                    idx++;
                }
                value = arr;
                return true;
            }

            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>) && el.ValueKind == JsonValueKind.Array)
            {
                var et = t.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(t)!;
                foreach (var item in el.EnumerateArray())
                {
                    if (TryConvertFromJson(item, et, out var convertedItem))
                        list.Add(convertedItem);
                }
                value = list;
                return true;
            }

            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>)
                && t.GetGenericArguments()[0] == typeof(string)
                && el.ValueKind == JsonValueKind.Object)
            {
                var vt = t.GetGenericArguments()[1];
                var dict = (IDictionary)Activator.CreateInstance(t)!;
                foreach (var prop in el.EnumerateObject())
                {
                    if (TryConvertFromJson(prop.Value, vt, out var convertedVal))
                        dict[prop.Name] = convertedVal;
                }
                value = dict;
                return true;
            }

            // Fallback for custom value-type structs
            if (t.IsValueType && !t.IsPrimitive && !t.IsEnum && t != typeof(decimal))
            {
                value = JsonSerializer.Deserialize(el.GetRawText(), t, s_stateJsonOptions);
                return value != null;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    static bool TryParseHexColor(string? s, out AvColor color)
    {
        color = AvColors.White;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var hex = s.Trim();
        if (hex.StartsWith('#')) hex = hex[1..];
        if (hex.Length == 6) hex = "FF" + hex;
        if (hex.Length != 8) return false;
        if (byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a)
            && byte.TryParse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            && byte.TryParse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            && byte.TryParse(hex.Substring(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            color = AvColor.FromArgb(a, r, g, b);
            return true;
        }
        return false;
    }

    // ── Instance migration ────────────────────────────────────────────────────

    public static bool TryMigrate(GameObject owner, ref Behavior b, bool forceNewInstance = false)
    {
        if (owner == null || b == null) return false;
        if (b is Transform) return false;

        var fromType = b.GetType();
        var asmName = fromType.Assembly.GetName().Name;
        if (asmName == null || !asmName.StartsWith("EditorScripts_", StringComparison.OrdinalIgnoreCase))
            return false;

        var latest = TryResolveLatestType(fromType.FullName) ?? (forceNewInstance ? fromType : null);
        if (latest == null) return false;
        var latestAsm = latest.Assembly.GetName().Name;
        bool sameAssembly = latest == fromType
            || (latestAsm != null && latestAsm.Equals(asmName, StringComparison.OrdinalIgnoreCase));
        if (sameAssembly && !forceNewInstance) return false;

        return TryMigrateToType(owner, ref b, latest);
    }

    /// <summary>
    /// Swap <paramref name="b"/> on <paramref name="owner"/> for a new instance of <paramref name="targetType"/>,
    /// preserving component order and transferring both direct reference properties and JSON-serialized
    /// value-type/string/Vector3/enum/list inspector state.
    /// </summary>
    public static bool TryMigrateToType(GameObject owner, ref Behavior b, Type targetType)
    {
        if (owner == null || b == null || targetType == null) return false;
        if (b is Transform || !typeof(Behavior).IsAssignableFrom(targetType) || targetType.IsAbstract)
            return false;

        var fromType = b.GetType();
        string capturedJson = CaptureBehaviorStateJson(b);

        Behavior? nb;
        try { nb = (Behavior)Activator.CreateInstance(targetType)!; }
        catch { return false; }

        // First copy assignable reference types (GameObject, Material, Texture2D, etc.),
        // then apply JSON snapshot so recompiled enums/structs/lists and [FormerlySerializedAs] transfer cleanly.
        var copied = CopyBehaviorState(fromType, b, targetType, nb);
        // Members copied directly keep their exact value (and collection identity/comparer).
        RestoreBehaviorStateJsonCore(nb, capturedJson, copied);

        int index = owner.Behaviors.IndexOf(b);
        try { b.__OnDestroy(); } catch { }
        owner.RemoveBehavior(b);
        if (index >= 0)
            owner.InsertBehavior(index, nb);
        else
            owner.AddBehavior(nb);
        b = nb;
        return true;
    }

    static HashSet<string> CopyBehaviorState(Type fromType, Behavior src, Type latest, Behavior dst)
    {
        var copied = new HashSet<string>(StringComparer.Ordinal);
        var dstProps = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
        foreach (var p in latest.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            if (p.SetMethod != null && p.GetIndexParameters().Length == 0)
                dstProps.TryAdd(p.Name, p);

        foreach (var sp in fromType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (!sp.CanRead || sp.GetIndexParameters().Length != 0) continue;
            if (sp.Name is "gameObject" or "Parent" or "Children" or "Transform") continue;
            if (!dstProps.TryGetValue(sp.Name, out var dp)) continue;
            if (!dp.PropertyType.IsAssignableFrom(sp.PropertyType)) continue;
            try
            {
                var val = sp.GetValue(src);
                if (dp.Name == nameof(Behavior.Enabled) && val is bool eb)
                    dst.SetEnabledSilent(eb);
                else
                    dp.SetValue(dst, val);
                copied.Add(sp.Name);
            }
            catch { }
        }

        const BindingFlags fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var sf in fromType.GetFields(fields))
        {
            if (sf.IsStatic || sf.IsInitOnly || sf.IsLiteral) continue;
            if (sf.Name.IndexOf('<') >= 0) continue;
            if (!sf.IsPublic && sf.GetCustomAttribute<PersistAttribute>() == null) continue;
            var df = latest.GetField(sf.Name, fields);
            if (df == null || df.IsInitOnly || !df.FieldType.IsAssignableFrom(sf.FieldType)) continue;
            try { df.SetValue(dst, sf.GetValue(src)); copied.Add(sf.Name); } catch { }
        }
        return copied;
    }

    public static int MigrateScene(bool forceNewInstance = false)
    {
        int n = 0;
        var roots = SceneService.Root;
        if (roots == null) return 0;
        // TryMigrate captures and restores each script's state around its own swap.
        var stack = new Stack<GameObject>();
        foreach (var r in roots) stack.Push(r);
        while (stack.Count > 0)
        {
            var go = stack.Pop();
            foreach (var child in go.Children)
                stack.Push(child);
            foreach (var cur in go.Behaviors.ToList())
            {
                var b = cur;
                if (TryMigrate(go, ref b, forceNewInstance)) n++;
            }
        }
        n += SceneSerialization.RebindMissingBehaviors(roots);

        if (n > 0)
            Log.Info($"Script types remapped ({n}) — using the latest EditorScripts.");
        return n;
    }

    /// <summary>Set when scripts compile so the next Play rebuilds instances.</summary>
    public static bool NeedsFreshPlay { get; set; }

    static readonly List<AssemblyLoadContext> s_retiredAlcs = new();

    /// <summary>
    /// Keep the previous compile loaded until the scene is rematerialized.
    /// Unloading immediately leaves Game views holding dead types.
    /// </summary>
    public static void RetireLoadContext(AssemblyLoadContext? alc)
    {
        if (alc == null) return;
        lock (s_retiredAlcs)
            s_retiredAlcs.Add(alc);
    }

    public static void UnloadRetiredLoadContexts()
    {
        List<AssemblyLoadContext> list;
        lock (s_retiredAlcs)
        {
            if (s_retiredAlcs.Count == 0) return;
            list = s_retiredAlcs.ToList();
            s_retiredAlcs.Clear();
        }
        foreach (var alc in list)
        {
            try { alc.Unload(); } catch { }
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// Drop previous EditorScripts instances and attach fresh copies of the latest types.
    /// Does not reload the scene file — a full save/load was tearing planets and UI apart.
    /// </summary>
    public static void RematerializeScene()
    {
        EnsureLatestLoaded();
        int n = MigrateScene(forceNewInstance: true);
        UnloadRetiredLoadContexts();
        if (n > 0)
            Log.Info($"Play scripts rebuilt ({n}) from the latest EditorScripts compile.");
        else
            Log.Info("Play scripts already on the latest EditorScripts compile.");
    }
}
