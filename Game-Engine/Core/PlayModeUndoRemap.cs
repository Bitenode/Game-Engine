#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Game_Engine.Core.Component;

namespace Game_Engine.Core
{
    /// <summary>
    /// Keeps edit-mode undo history valid across Play/Stop. Stop reloads the pre-Play snapshot, which
    /// creates new GameObject/Behavior instances; this captures the hierarchy at Play start, pairs the
    /// captured objects with the restored ones, and rewrites references held by recorded undo commands.
    /// </summary>
    public static class PlayModeUndoRemap
    {
        /// <summary>Hierarchy shape recorded at Play start (Play may add/remove children and components).</summary>
        public sealed class Node
        {
            public GameObject Object = null!;
            public Behavior[] Behaviors = Array.Empty<Behavior>();
            public List<Node> Children = new();
        }

        public static List<Node> Capture(IEnumerable<GameObject> roots)
        {
            var list = new List<Node>();
            foreach (var go in roots)
                if (go != null && !go.IsRuntimeGenerated) list.Add(CaptureNode(go));
            return list;
        }

        static Node CaptureNode(GameObject go)
        {
            var n = new Node { Object = go, Behaviors = new Behavior[go.Behaviors.Count] };
            go.Behaviors.CopyTo(n.Behaviors, 0);
            foreach (var c in go.Children)
                if (!c.IsRuntimeGenerated) n.Children.Add(CaptureNode(c));
            return n;
        }

        /// <summary>Pair captured objects with restored ones by hierarchy position (name-checked).</summary>
        public static Dictionary<object, object> BuildMap(List<Node> captured, IEnumerable<GameObject> restoredRoots)
        {
            var map = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
            var restored = new List<GameObject>();
            foreach (var go in restoredRoots)
                if (go != null && !go.IsRuntimeGenerated) restored.Add(go);
            MatchLists(captured, restored, map);
            return map;
        }

        static void MatchLists(List<Node> before, List<GameObject> after, Dictionary<object, object> map)
        {
            var used = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < before.Count; i++)
            {
                var node = before[i];
                GameObject? match = null;
                if (i < after.Count && !used.Contains(after[i]) && after[i].Name == node.Object.Name)
                    match = after[i];
                else
                {
                    foreach (var cand in after)
                        if (!used.Contains(cand) && cand.Name == node.Object.Name) { match = cand; break; }
                }
                if (match == null) continue;
                used.Add(match);
                MatchNode(node, match, map);
            }
        }

        static void MatchNode(Node node, GameObject restored, Dictionary<object, object> map)
        {
            if (ReferenceEquals(node.Object, restored)) return;
            map[node.Object] = restored;
            map[node.Object.Transform] = restored.Transform;

            var typeCounts = new Dictionary<Type, int>();
            foreach (var b in node.Behaviors)
            {
                if (b == null || b is Transform) continue;
                var t = b.GetType();
                typeCounts.TryGetValue(t, out int k);
                typeCounts[t] = k + 1;
                int seen = 0;
                foreach (var nb in restored.Behaviors)
                {
                    if (nb.GetType() != t) continue;
                    if (seen++ == k) { map[b] = nb; break; }
                }
            }

            var kids = new List<GameObject>();
            foreach (var c in restored.Children)
                if (!c.IsRuntimeGenerated) kids.Add(c);
            MatchLists(node.Children, kids, map);
        }

        // ---- reference rewriting ---------------------------------------------------------

        static readonly ConcurrentDictionary<Type, FieldInfo[]> s_fields = new();
        static readonly ConcurrentDictionary<Type, bool> s_structHasRefs = new();

        /// <summary>Rewrite every reference to a mapped object reachable from <paramref name="root"/>.</summary>
        public static void Remap(object? root, IReadOnlyDictionary<object, object> map)
        {
            if (root == null || map.Count == 0) return;
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            Visit(root, map, visited, 0);
        }

        static void Visit(object obj, IReadOnlyDictionary<object, object> map, HashSet<object> visited, int depth)
        {
            if (depth > 32 || !visited.Add(obj)) return;
            var type = obj.GetType();

            if (obj is Array arr)
            {
                if (type.GetElementType() is { IsValueType: true }) return;
                for (int i = 0; i < arr.Length; i++)
                {
                    var v = arr.GetValue(i);
                    if (TryReplace(v, map, out var nv)) arr.SetValue(nv, i);
                    else if (v != null && ShouldDescend(v)) Visit(v, map, visited, depth + 1);
                }
                return;
            }

            if (obj is IDictionary dict)
            {
                var entries = new List<(object key, object? value)>();
                bool changed = false;
                foreach (DictionaryEntry e in dict)
                {
                    object key = e.Key;
                    object? value = e.Value;
                    if (TryReplace(key, map, out var nk)) { key = nk!; changed = true; }
                    if (TryReplace(value, map, out var nv)) { value = nv; changed = true; }
                    else if (value != null && ShouldDescend(value)) Visit(value, map, visited, depth + 1);
                    entries.Add((key, value));
                }
                if (changed && !dict.IsReadOnly)
                {
                    dict.Clear();
                    foreach (var (k, v) in entries) dict[k] = v;
                }
                return;
            }

            if (obj is IList list && !type.IsArray)
            {
                if (list.IsReadOnly) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var v = list[i];
                    if (TryReplace(v, map, out var nv)) list[i] = nv;
                    else if (v != null && ShouldDescend(v)) Visit(v, map, visited, depth + 1);
                }
                return;
            }

            if (obj is Delegate del)
            {
                foreach (var inv in del.GetInvocationList())
                    if (inv.Target != null && ShouldDescend(inv.Target)) Visit(inv.Target, map, visited, depth + 1);
                return;
            }

            RemapFields(obj, type, map, visited, depth);
        }

        static void RemapFields(object obj, Type type, IReadOnlyDictionary<object, object> map, HashSet<object> visited, int depth)
        {
            foreach (var f in FieldsOf(type))
            {
                var ft = f.FieldType;
                if (ft.IsPrimitive || ft.IsEnum || ft == typeof(string) || ft.IsPointer) continue;

                object? v;
                try { v = f.GetValue(obj); } catch { continue; }
                if (v == null) continue;

                if (ft.IsValueType)
                {
                    if (!StructHasRefs(ft)) continue;
                    // Boxed copy: rewrite its fields, then store it back.
                    RemapFields(v, ft, map, visited, depth + 1);
                    try { f.SetValue(obj, v); } catch { }
                    continue;
                }

                if (TryReplace(v, map, out var nv))
                {
                    try { f.SetValue(obj, nv); } catch { }
                    continue;
                }

                if (v is Delegate d && d.Target != null && map.TryGetValue(d.Target, out var newTarget)
                    && d.GetInvocationList().Length == 1 && !d.Method.IsStatic)
                {
                    try { f.SetValue(obj, Delegate.CreateDelegate(d.GetType(), newTarget, d.Method)); } catch { }
                    continue;
                }

                if (ShouldDescend(v)) Visit(v, map, visited, depth + 1);
            }
        }

        static bool TryReplace(object? v, IReadOnlyDictionary<object, object> map, out object? replacement)
        {
            replacement = null;
            if (v == null) return false;
            if (map.TryGetValue(v, out var nv)) { replacement = nv; return true; }
            return false;
        }

        /// <summary>
        /// Only walk containers the undo system owns: commands, delegates, closure classes and collections.
        /// Scene objects, editor controls and other arbitrary objects are left untouched.
        /// </summary>
        static bool ShouldDescend(object v)
        {
            if (v is ICmd || v is Delegate || v is Array || v is IList || v is IDictionary) return true;
            var t = v.GetType();
            return t.IsDefined(typeof(CompilerGeneratedAttribute), false) || t.Name.StartsWith("<", StringComparison.Ordinal);
        }

        static FieldInfo[] FieldsOf(Type type) => s_fields.GetOrAdd(type, static t =>
        {
            var list = new List<FieldInfo>();
            for (var cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
                list.AddRange(cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
            return list.ToArray();
        });

        static bool StructHasRefs(Type t) => s_structHasRefs.GetOrAdd(t, static st =>
        {
            if (st.IsPrimitive || st.IsEnum) return false;
            if (st.Namespace != null && st.Namespace.StartsWith("System.Numerics", StringComparison.Ordinal)) return false;
            foreach (var f in st.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var ft = f.FieldType;
                if (!ft.IsValueType && ft != typeof(string)) return true;
                if (ft.IsValueType && ft != st && !ft.IsPrimitive && !ft.IsEnum && StructHasRefs(ft)) return true;
            }
            return false;
        });
    }
}
