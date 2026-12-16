#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using SN = System.Numerics;

/// <summary>Tiny helpers shared by Standard Assets gameplay samples.</summary>
internal static class SampleHelpers
{
    public static SN.Vector3 WorldPosition(GameObject? go)
    {
        if (go == null) return SN.Vector3.Zero;
        var w = SceneGraphUtil.AccumulateWorld(go);
        return new SN.Vector3(w.M41, w.M42, w.M43);
    }

    public static void SetWorldPosition(GameObject go, SN.Vector3 world)
    {
        var parent = go.Parent;
        if (parent == null)
        {
            go.Transform.Position = new Vector3(world.X, world.Y, world.Z);
            return;
        }
        var pw = SceneGraphUtil.AccumulateWorld(parent);
        if (!SN.Matrix4x4.Invert(pw, out var inv))
        {
            go.Transform.Position = new Vector3(world.X, world.Y, world.Z);
            return;
        }
        var local = SN.Vector3.Transform(world, inv);
        go.Transform.Position = new Vector3(local.X, local.Y, local.Z);
    }

    public static GameObject? FindByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var key = name.Trim();
        foreach (var root in SceneService.Root)
        {
            var hit = FindFirstByName(root, key);
            if (hit != null) return hit;
        }
        return null;
    }

    static GameObject? FindFirstByName(GameObject node, string name)
    {
        if (string.Equals(node.Name, name, StringComparison.Ordinal)) return node;
        foreach (var c in node.Children)
        {
            var r = FindFirstByName(c, name);
            if (r != null) return r;
        }
        return null;
    }

    public static bool TagMatches(GameObject? go, string? tagFilter)
    {
        if (string.IsNullOrEmpty(tagFilter)) return true;
        return go != null && string.Equals(go.Tag, tagFilter, StringComparison.Ordinal);
    }

    public static T? FindBehaviorInParents<T>(GameObject? go) where T : class
    {
        for (var n = go; n != null; n = n.Parent)
        {
            foreach (var b in n.Behaviors)
            {
                if (b is T t) return t;
            }
        }
        return null;
    }
}
