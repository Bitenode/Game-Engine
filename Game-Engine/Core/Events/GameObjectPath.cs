#nullable enable
using System;
using System.Collections.Generic;
using System.Text;

namespace Game_Engine.Core.Events
{
    /// <summary>
    /// Stable text references to scene objects. Segments are object names joined by '/', with
    /// <c>[n]</c> appended for the n-th sibling sharing a name. A leading <c>~</c> means
    /// "relative to the owner's top-level ancestor", which keeps references inside prefabs valid.
    /// </summary>
    public static class GameObjectPath
    {
        /// <summary>Absolute path from the scene roots, e.g. <c>Canvas/Panel/Label</c>.</summary>
        public static string Get(GameObject go) => Get(go, null);

        /// <summary>
        /// Path to <paramref name="go"/>. When <paramref name="owner"/> shares the same top-level
        /// ancestor the result is owner-relative (<c>~/Panel/Label</c>); otherwise absolute.
        /// </summary>
        public static string Get(GameObject go, GameObject? owner)
        {
            if (go == null) return "";
            var chain = new List<GameObject>();
            for (var cur = go; cur != null; cur = cur.Parent)
                chain.Add(cur);
            chain.Reverse();

            bool relative = owner != null && ReferenceEquals(Top(owner), chain[0]);
            var sb = new StringBuilder();
            if (relative) sb.Append('~');
            for (int i = relative ? 1 : 0; i < chain.Count; i++)
            {
                if (sb.Length > 0) sb.Append('/');
                sb.Append(Segment(chain[i]));
            }
            return sb.ToString();
        }

        /// <summary>Resolve a path produced by <see cref="Get(GameObject, GameObject?)"/>.</summary>
        public static GameObject? Resolve(string? path, GameObject? owner = null)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return null;

            if (parts[0] == "~")
            {
                if (owner != null)
                    return Walk(Top(owner), parts, 1);
                foreach (var root in SceneService.Root)
                {
                    var hit = Walk(root, parts, 1);
                    if (hit != null) return hit;
                }
                return null;
            }

            var first = FindChild(SceneService.Root, parts[0]);
            return first == null ? null : Walk(first, parts, 1);
        }

        /// <summary>True when <paramref name="go"/> is still attached to the open scene.</summary>
        public static bool IsInScene(GameObject? go)
        {
            if (go == null) return false;
            return SceneService.Root.Contains(Top(go));
        }

        static GameObject Top(GameObject go)
        {
            var cur = go;
            while (cur.Parent != null) cur = cur.Parent;
            return cur;
        }

        static GameObject? Walk(GameObject start, string[] parts, int index)
        {
            var cur = start;
            for (int i = index; i < parts.Length && cur != null; i++)
                cur = FindChild(cur.Children, parts[i]);
            return cur;
        }

        static string Segment(GameObject go)
        {
            IList<GameObject> siblings = go.Parent != null ? go.Parent.Children : SceneService.Root;
            int ordinal = 0;
            for (int i = 0; i < siblings.Count; i++)
            {
                var s = siblings[i];
                if (ReferenceEquals(s, go)) break;
                if (string.Equals(s.Name, go.Name, StringComparison.Ordinal)) ordinal++;
            }
            var name = Escape(go.Name ?? "");
            return ordinal > 0 ? $"{name}[{ordinal}]" : name;
        }

        static GameObject? FindChild(IList<GameObject> list, string segment)
        {
            string name = segment;
            int ordinal = 0;
            if (segment.EndsWith(']'))
            {
                int open = segment.LastIndexOf('[');
                if (open > 0 && int.TryParse(segment.AsSpan(open + 1, segment.Length - open - 2), out var n) && n >= 0)
                {
                    name = segment[..open];
                    ordinal = n;
                }
            }
            name = Unescape(name);
            int seen = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (!string.Equals(list[i].Name, name, StringComparison.Ordinal)) continue;
                if (seen == ordinal) return list[i];
                seen++;
            }
            return null;
        }

        static string Escape(string name)
            => name.Replace("%", "%25").Replace("/", "%2F").Replace("[", "%5B").Replace("]", "%5D").Replace("~", "%7E");

        static string Unescape(string s)
            => s.Replace("%7E", "~").Replace("%5D", "]").Replace("%5B", "[").Replace("%2F", "/").Replace("%25", "%");
    }
}
