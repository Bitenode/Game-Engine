using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Avalonia.Media;
using Game_Engine.Core;
using CoreTransform = Game_Engine.Core.Component.Transform;
using CoreVector3 = Game_Engine.Core.Vector3;
using SN = System.Numerics;

namespace Game_Engine.Views.Inspector;

/// <summary>
/// Non-UI logic behind multi-object Inspector editing: which components all selected objects share,
/// whether a value is mixed, and applying one edit to every target as a single undo step.
/// </summary>
public static class MultiObjectEdit
{
    /// <summary>Shown in place of a value that differs between the selected objects.</summary>
    public const string MixedPlaceholder = "—";

    /// <summary>Component types present on every object (first object's order). Transform is handled separately.</summary>
    public static List<Type> CommonComponentTypes(IReadOnlyList<GameObject> objects)
    {
        var result = new List<Type>();
        if (objects == null || objects.Count == 0) return result;
        foreach (var b in objects[0].Behaviors)
        {
            var t = b.GetType();
            if (t == typeof(CoreTransform) || result.Contains(t)) continue;
            bool all = true;
            for (int i = 1; i < objects.Count && all; i++)
                all = objects[i].Behaviors.Any(x => x.GetType() == t);
            if (all) result.Add(t);
        }
        return result;
    }

    /// <summary>Number of distinct component types that are not on every object.</summary>
    public static int UncommonComponentTypeCount(IReadOnlyList<GameObject> objects)
    {
        var common = new HashSet<Type>(CommonComponentTypes(objects));
        return objects.SelectMany(o => o.Behaviors).Select(b => b.GetType())
            .Where(t => t != typeof(CoreTransform) && !common.Contains(t)).Distinct().Count();
    }

    /// <summary>The first component of <paramref name="type"/> on each object (same order as <paramref name="objects"/>).</summary>
    public static List<Behavior> ComponentsOfType(IReadOnlyList<GameObject> objects, Type type)
        => objects.Select(o => o.Behaviors.First(b => b.GetType() == type)).ToList();

    /// <summary>Types the multi-edit drawers handle.</summary>
    public static bool IsSupportedType(Type t)
    {
        if (t.IsEnum || t == typeof(string) || t == typeof(bool)) return true;
        if (IsNumeric(t)) return true;
        return t == typeof(CoreVector3) || t == typeof(SN.Vector2) || t == typeof(SN.Vector3)
               || t == typeof(SN.Vector4) || t == typeof(Color);
    }

    public static bool IsNumeric(Type t)
        => t == typeof(int) || t == typeof(float) || t == typeof(double) || t == typeof(long)
           || t == typeof(short) || t == typeof(byte) || t == typeof(uint) || t == typeof(decimal);

    /// <summary>Number of editable axes for vector types, 0 otherwise.</summary>
    public static int AxisCount(Type t)
        => t == typeof(CoreVector3) || t == typeof(SN.Vector3) ? 3
         : t == typeof(SN.Vector2) ? 2
         : t == typeof(SN.Vector4) ? 4
         : 0;

    static bool IsPersisted(PropertyInfo p)
        => p.GetCustomAttributes(true).Any(a => a.GetType().Name == "PersistAttribute")
           && !p.GetCustomAttributes(true).Any(a => a.GetType().Name == "DoNotPersistAttribute");

    static IEnumerable<PropertyInfo> InspectorProps(Type componentType)
        => componentType.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0 && p.SetMethod?.IsPublic == true)
            .Where(p => p.GetCustomAttribute<HideInInspectorAttribute>() == null)
            .Where(IsPersisted)
            .GroupBy(p => p.Name).Select(g => g.First());

    /// <summary>Saved, visible properties of <paramref name="componentType"/> the multi-edit drawers can edit.</summary>
    public static List<PropertyInfo> EditableProperties(Type componentType)
        => InspectorProps(componentType).Where(p => IsSupportedType(p.PropertyType)).ToList();

    /// <summary>Saved, visible properties too complex for multi-edit (lists, meshes, materials, ...).</summary>
    public static List<PropertyInfo> UnsupportedProperties(Type componentType)
        => InspectorProps(componentType).Where(p => !IsSupportedType(p.PropertyType)).ToList();

    // ---------------------------------------------------------------- values

    /// <summary>Value equality that compares <see cref="CoreVector3"/> by components.</summary>
    public static bool ValuesEqual(object? a, object? b)
    {
        if (a is CoreVector3 va && b is CoreVector3 vb)
            return va.X == vb.X && va.Y == vb.Y && va.Z == vb.Z;
        if (a is string sa && b is string sb) return string.Equals(sa, sb, StringComparison.Ordinal);
        if (a == null && b is string s2) return s2.Length == 0;
        if (b == null && a is string s1) return s1.Length == 0;
        return Equals(a, b);
    }

    /// <summary>True when every value equals the first; <paramref name="common"/> is that value.</summary>
    public static bool TryGetCommon(IReadOnlyList<object?> values, out object? common)
    {
        common = values.Count > 0 ? values[0] : null;
        for (int i = 1; i < values.Count; i++)
            if (!ValuesEqual(values[i], common)) { common = null; return false; }
        return true;
    }

    public static bool IsMixed(IReadOnlyList<object?> values) => !TryGetCommon(values, out _);

    public static List<object?> ReadValues(IReadOnlyList<object> targets, PropertyInfo p)
        => targets.Select(t => { try { return p.GetValue(t); } catch { return null; } }).ToList();

    /// <summary>Axis value of a vector, or NaN when the value is not a supported vector.</summary>
    public static double GetAxis(object? vector, int axis) => vector switch
    {
        CoreVector3 v => axis switch { 0 => v.X, 1 => v.Y, 2 => v.Z, _ => double.NaN },
        SN.Vector2 v => axis switch { 0 => v.X, 1 => v.Y, _ => double.NaN },
        SN.Vector3 v => axis switch { 0 => v.X, 1 => v.Y, 2 => v.Z, _ => double.NaN },
        SN.Vector4 v => axis switch { 0 => v.X, 1 => v.Y, 2 => v.Z, 3 => v.W, _ => double.NaN },
        _ => double.NaN
    };

    /// <summary>Copy of <paramref name="vector"/> with one axis replaced (a new instance for <see cref="CoreVector3"/>).</summary>
    public static object WithAxis(Type type, object? vector, int axis, double value)
    {
        if (type == typeof(CoreVector3))
        {
            var v = vector as CoreVector3 ?? new CoreVector3();
            return new CoreVector3(axis == 0 ? value : v.X, axis == 1 ? value : v.Y, axis == 2 ? value : v.Z);
        }
        float f = (float)value;
        if (type == typeof(SN.Vector2))
        {
            var v = vector is SN.Vector2 v2 ? v2 : default;
            if (axis == 0) v.X = f; else v.Y = f;
            return v;
        }
        if (type == typeof(SN.Vector3))
        {
            var v = vector is SN.Vector3 v3 ? v3 : default;
            if (axis == 0) v.X = f; else if (axis == 1) v.Y = f; else v.Z = f;
            return v;
        }
        if (type == typeof(SN.Vector4))
        {
            var v = vector is SN.Vector4 v4 ? v4 : default;
            if (axis == 0) v.X = f; else if (axis == 1) v.Y = f; else if (axis == 2) v.Z = f; else v.W = f;
            return v;
        }
        throw new ArgumentException("Not a vector type: " + type);
    }

    /// <summary>True when axis <paramref name="axis"/> differs across <paramref name="vectors"/>.</summary>
    public static bool IsAxisMixed(IReadOnlyList<object?> vectors, int axis, out double common)
    {
        common = vectors.Count > 0 ? GetAxis(vectors[0], axis) : 0;
        for (int i = 1; i < vectors.Count; i++)
        {
            var v = GetAxis(vectors[i], axis);
            if (!(v == common || (double.IsNaN(v) && double.IsNaN(common)))) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- formatting

    public static string Format(object? value)
    {
        switch (value)
        {
            case null: return "";
            case float f: return f.ToString("0.#####", CultureInfo.InvariantCulture);
            case double d: return d.ToString("0.#####", CultureInfo.InvariantCulture);
            case decimal m: return m.ToString(CultureInfo.InvariantCulture);
            case Color c: return $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
            case IFormattable fm: return fm.ToString(null, CultureInfo.InvariantCulture);
            default: return value.ToString() ?? "";
        }
    }

    /// <summary>Parse inspector text into <paramref name="type"/> (invariant culture). False on bad input.</summary>
    public static bool TryParse(Type type, string? text, out object? value)
    {
        value = null;
        text = (text ?? "").Trim();
        if (type == typeof(string)) { value = text; return true; }
        if (type == typeof(bool))
        {
            if (bool.TryParse(text, out var b)) { value = b; return true; }
            return false;
        }
        if (type.IsEnum)
        {
            if (Enum.TryParse(type, text, ignoreCase: true, out var e)) { value = e; return true; }
            return false;
        }
        if (type == typeof(Color))
        {
            if (Color.TryParse(text, out var c)) { value = c; return true; }
            return false;
        }
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return false;
        try
        {
            if (type == typeof(float)) value = (float)d;
            else if (type == typeof(double)) value = d;
            else if (type == typeof(int)) value = checked((int)Math.Round(d));
            else if (type == typeof(long)) value = checked((long)Math.Round(d));
            else if (type == typeof(short)) value = checked((short)Math.Round(d));
            else if (type == typeof(byte)) value = checked((byte)Math.Round(d));
            else if (type == typeof(uint)) value = checked((uint)Math.Round(d));
            else if (type == typeof(decimal)) value = (decimal)d;
            else return false;
            return true;
        }
        catch (OverflowException) { return false; }
    }

    // ---------------------------------------------------------------- apply

    static object? Snapshot(object? v) => v is CoreVector3 cv ? new CoreVector3(cv.X, cv.Y, cv.Z) : v;

    /// <summary>
    /// Set <paramref name="p"/> on every target to <paramref name="transform"/>(old value), recorded as one undo step
    /// labelled <paramref name="label"/>. Targets whose value does not change are skipped. Returns targets changed.
    /// </summary>
    public static int ApplyToAll(IReadOnlyList<object> targets, PropertyInfo p, Func<object?, object?> transform, string? label = null)
    {
        if (targets == null || targets.Count == 0 || UndoService.IsExecuting) return 0;
        int changed = 0;
        using (UndoService.Group(label ?? $"Edit {p.Name} ({targets.Count} objects)"))
        {
            foreach (var t in targets)
            {
                object? oldVal;
                try { oldVal = Snapshot(p.GetValue(t)); } catch { continue; }
                var newVal = transform(oldVal);
                if (ValuesEqual(oldVal, newVal)) continue;
                UndoService.RecordPropertyChange(t, p, oldVal, Snapshot(newVal));
                changed++;
            }
        }
        if (changed == 0) SceneService.NotifyChanged(markDirty: false);
        return changed;
    }

    /// <summary>Set the same value on every target (one undo step).</summary>
    public static int ApplyValue(IReadOnlyList<object> targets, PropertyInfo p, object? value, string? label = null)
        => ApplyToAll(targets, p, _ => value, label);

    /// <summary>Set one axis of a vector property on every target, keeping each target's other axes (one undo step).</summary>
    public static int ApplyAxis(IReadOnlyList<object> targets, PropertyInfo p, int axis, double value, string? label = null)
        => ApplyToAll(targets, p, old => WithAxis(p.PropertyType, old, axis, value),
            label ?? $"Edit {p.Name}.{"XYZW"[Math.Clamp(axis, 0, 3)]} ({targets.Count} objects)");
}
