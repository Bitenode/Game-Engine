#if !PLAYER
#nullable enable
using System;
using System.Collections.Generic;

namespace Game_Engine.Core.Editor;

/// <summary>
/// Three-way merge for refreshing a prefab instance. Anything on the instance that differs from the
/// prefab as it was before the edit is treated as a per-instance change and kept; everything else
/// takes the new prefab value. This covers edits the editor never recorded as explicit overrides.
/// </summary>
internal static class PrefabInstanceMerge
{
    /// <summary>Round-trip through live objects so all three inputs share one normalized form.</summary>
    public static GameObjectDTO? Normalize(string json)
    {
        var go = SceneSerialization.DeserializeGameObjectFromJson(json);
        if (go == null) return null;
        try { return Normalize(go); }
        finally { SceneService.DestroyDetached(go); }
    }

    public static GameObjectDTO Normalize(GameObject go)
        => SceneSerialization.ParseGameObjectJson(SceneSerialization.SerializeGameObjectToJson(go, includeAll: true))!;

    /// <summary>Merge into <paramref name="next"/> and return it.</summary>
    public static GameObjectDTO Merge(GameObjectDTO before, GameObjectDTO instance, GameObjectDTO next)
    {
        MergeNode(before, instance, next, instance.PrefabId);
        return next;
    }

    static void MergeNode(GameObjectDTO before, GameObjectDTO inst, GameObjectDTO next, string? instanceId)
    {
        if (!string.Equals(before.Name, inst.Name, StringComparison.Ordinal)) next.Name = inst.Name;
        if ((before.Enabled ?? true) != (inst.Enabled ?? true)) next.Enabled = inst.Enabled;
        if ((before.Tag ?? "Untagged") != (inst.Tag ?? "Untagged")) next.Tag = inst.Tag;
        if ((before.Layer ?? 0) != (inst.Layer ?? 0)) next.Layer = inst.Layer;

        if (before.Transform is { } b && inst.Transform is { } i && next.Transform is { } n)
        {
            if (!Same(b.LocalPosition, i.LocalPosition)) n.LocalPosition = i.LocalPosition;
            if (!Same(b.LocalRotationEuler, i.LocalRotationEuler)) n.LocalRotationEuler = i.LocalRotationEuler;
            if (!Same(b.LocalScale, i.LocalScale)) n.LocalScale = i.LocalScale;
        }

        if (inst.PrefabOverrides is { Count: > 0 })
        {
            next.PrefabOverrides ??= new Dictionary<string, string>();
            foreach (var kv in inst.PrefabOverrides) next.PrefabOverrides[kv.Key] = kv.Value;
        }

        next.Behaviors = MergeBehaviors(before.Behaviors, inst.Behaviors, next.Behaviors);
        next.Children = MergeChildren(before.Children, inst.Children, next.Children, instanceId);
    }

    static List<BehaviorDTO> MergeBehaviors(List<BehaviorDTO>? before, List<BehaviorDTO>? inst, List<BehaviorDTO>? next)
    {
        var b = Keyed(before, d => TypeKey(d.Type));
        var i = Keyed(inst, d => TypeKey(d.Type));
        var n = Keyed(next, d => TypeKey(d.Type));
        var result = new List<BehaviorDTO>();
        foreach (var (key, nb) in n)
        {
            if (b.TryGetValue(key, out var bb) && i.TryGetValue(key, out var ib))
            {
                if (ib.Properties != null && nb.Properties != null)
                {
                    foreach (var kv in ib.Properties)
                    {
                        if (!nb.Properties.ContainsKey(kv.Key)) continue;
                        if (bb.Properties != null && bb.Properties.TryGetValue(kv.Key, out var old)
                            && SceneSerialization.SerializeDtoValue(old) != SceneSerialization.SerializeDtoValue(kv.Value))
                            nb.Properties[kv.Key] = kv.Value;
                    }
                }
            }
            result.Add(nb);
        }
        foreach (var (key, ib) in i)
            if (!b.ContainsKey(key) && !n.ContainsKey(key)) result.Add(ib); // added on this instance
        return result;
    }

    static List<GameObjectDTO> MergeChildren(List<GameObjectDTO>? before, List<GameObjectDTO>? inst, List<GameObjectDTO>? next, string? instanceId)
    {
        var b = Keyed(before, d => d.Name ?? "");
        var i = Keyed(inst, d => d.Name ?? "");
        var n = Keyed(next, d => d.Name ?? "");
        var result = new List<GameObjectDTO>();
        foreach (var (key, nc) in n)
        {
            // Missing children are not treated as deletions: an instance that missed an earlier
            // prefab update looks the same, and dropping them would hide the new content.
            if (b.TryGetValue(key, out var bc) && i.TryGetValue(key, out var ic))
                MergeNode(bc, ic, nc, instanceId);
            result.Add(nc);
        }
        foreach (var (key, ic) in i)
            // Children added to an instance in the editor carry no link, or link to another prefab.
            // Stale members of this same prefab are left behind.
            if (!b.ContainsKey(key) && !n.ContainsKey(key)
                && (string.IsNullOrEmpty(ic.PrefabId) || !string.Equals(ic.PrefabId, instanceId, StringComparison.Ordinal)))
                result.Add(ic);
        return result;
    }

    static string TypeKey(string? type)
    {
        if (string.IsNullOrEmpty(type)) return "";
        int comma = type.IndexOf(',');
        return comma > 0 ? type[..comma] : type;
    }

    static Dictionary<string, T> Keyed<T>(List<T>? items, Func<T, string> name)
    {
        var map = new Dictionary<string, T>(StringComparer.Ordinal);
        if (items == null) return map;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            string k = name(item);
            seen.TryGetValue(k, out int c);
            seen[k] = c + 1;
            map[k + "\u0001" + c] = item;
        }
        return map;
    }

    static bool Same(Vector3? a, Vector3? b)
    {
        if (a == null || b == null) return a == null && b == null;
        return Math.Abs(a.X - b.X) < 1e-4 && Math.Abs(a.Y - b.Y) < 1e-4 && Math.Abs(a.Z - b.Z) < 1e-4;
    }
}
#endif
