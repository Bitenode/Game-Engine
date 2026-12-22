using System;
using System.Collections.Generic;
using System.Linq;
using Game_Engine.Core.Physics;
using SN = System.Numerics;


namespace Game_Engine.Core.Component
{
    [ComponentCategory("Physics")]
    public sealed class MeshCollider : Collider
    {
        // RUNTIME cache of resolved filters (not persisted)
        readonly List<MeshFilter> _targets = new List<MeshFilter>();
        public IReadOnlyList<MeshFilter> TargetFilters => _targets;

        // Persisted scene paths for each target filter
        [Persist, HideInInspector] public List<string> TargetPaths { get; private set; } = new List<string>();

        [Persist, HideInInspector] public bool BindToTargetTransform { get; set; } = true;

        // manual override (if set, we ignore TargetFilters/Paths)
        [Persist, HideInInspector] public Mesh Mesh { get; set; }

        // ---- public API used by Inspector ----
        public void ClearTargets()
        {
            _targets.Clear();
            TargetPaths.Clear();
            _resolvedFrame = int.MinValue;
        }

        public void AddTarget(MeshFilter mf)
        {
            if (mf == null) return;
            if (!_targets.Contains(mf)) _targets.Add(mf);

            var key = BuildKey(mf);
            if (IndexOfPath(key) < 0)
                TargetPaths.Add(key);
            _resolvedFrame = int.MinValue;
        }

        public void RemoveTarget(MeshFilter mf)
        {
            if (mf == null) return;
            _targets.Remove(mf);
            var key = BuildKey(mf);
            for (int i = TargetPaths.Count - 1; i >= 0; i--)
                if (string.Equals(TargetPaths[i], key, StringComparison.OrdinalIgnoreCase))
                    TargetPaths.RemoveAt(i);
            _resolvedFrame = int.MinValue;
        }

        int IndexOfPath(string key)
        {
            for (int i = 0; i < TargetPaths.Count; i++)
                if (string.Equals(TargetPaths[i], key, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        static string BuildKey(MeshFilter mf)
        {
            var path = BuildPath(mf.gameObject);
            var ord = GetOrdinalOnOwner(mf);
            return $"{path}#mf:{ord}";
        }

        static bool TryParseKey(string key, out string basePath, out int ordinal)
        {
            basePath = key;
            ordinal = 0;
            var i = key.LastIndexOf("#mf:", StringComparison.Ordinal);
            if (i < 0) return false;
            basePath = key.Substring(0, i);
            var tail = key.Substring(i + 4);
            return int.TryParse(tail, System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out ordinal);
        }

        static int GetOrdinalOnOwner(MeshFilter mf)
        {
            var behaviors = mf.gameObject?.Behaviors;
            if (behaviors == null) return 0;
            int ordinal = 0;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is not MeshFilter other) continue;
                if (ReferenceEquals(other, mf)) return ordinal;
                ordinal++;
            }
            return 0;
        }

        static MeshFilter NthMeshFilter(GameObject go, int ordinal, out int count)
        {
            count = 0;
            MeshFilter first = null, hit = null;
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is not MeshFilter mf) continue;
                first ??= mf;
                if (count == ordinal) hit = mf;
                count++;
            }
            return hit ?? first;
        }


        // ---- core logic ----

        /// <summary>
        /// Allocating enumeration of target meshes in world space. Prefer <see cref="TargetMeshesWorld"/> in hot paths.
        /// </summary>
        public IEnumerable<(Mesh mesh, SN.Matrix4x4 world)> EnumerateTargetMeshesWorld()
        {
            foreach (var entry in TargetMeshesWorld())
                yield return entry;
        }

        /// <summary>
        /// Non-allocating enumeration of target meshes in world space:
        /// <c>foreach (var (mesh, world) in collider.TargetMeshesWorld())</c>.
        /// Order of precedence: <see cref="Mesh"/> override, resolved targets, then every enabled MeshFilter on this GameObject.
        /// </summary>
        public TargetMeshEnumerable TargetMeshesWorld()
        {
            if (!HasMeshOverride) EnsureTargetsResolved();
            return new TargetMeshEnumerable(this);
        }

        bool HasMeshOverride => Mesh != null && Mesh.Vertices != null && Mesh.Vertices.Length > 0;

        public readonly struct TargetMeshEnumerable
        {
            readonly MeshCollider _owner;
            internal TargetMeshEnumerable(MeshCollider owner) => _owner = owner;
            public TargetMeshEnumerator GetEnumerator() => new TargetMeshEnumerator(_owner);
        }

        public struct TargetMeshEnumerator
        {
            readonly MeshCollider _owner;
            readonly int _mode; // 0 = override, 1 = targets, 2 = MeshFilters on this GameObject
            int _index;
            (Mesh mesh, SN.Matrix4x4 world) _current;

            internal TargetMeshEnumerator(MeshCollider owner)
            {
                _owner = owner;
                _index = -1;
                _current = default;
                _mode = owner.HasMeshOverride ? 0 : owner._targets.Count > 0 ? 1 : 2;
            }

            public (Mesh mesh, SN.Matrix4x4 world) Current => _current;

            public bool MoveNext()
            {
                var o = _owner;
                if (o == null) return false;
                switch (_mode)
                {
                    case 0:
                        if (++_index > 0) return false;
                        _current = (o.Mesh, SceneGraphUtil.AccumulateWorld(o.gameObject));
                        return true;
                    case 1:
                        while (++_index < o._targets.Count)
                        {
                            var mf = o._targets[_index];
                            if (mf == null || mf.Mesh == null || mf.Mesh.Vertices == null || mf.Mesh.Vertices.Length == 0)
                                continue;
                            var W = o.BindToTargetTransform && mf.gameObject != null
                                ? SceneGraphUtil.AccumulateWorld(mf.gameObject)
                                : SceneGraphUtil.AccumulateWorld(o.gameObject);
                            _current = (mf.Mesh, W);
                            return true;
                        }
                        return false;
                    default:
                        var behaviors = o.gameObject?.Behaviors;
                        if (behaviors == null) return false;
                        while (++_index < behaviors.Count)
                        {
                            if (behaviors[_index] is not MeshFilter here || !here.Enabled || here.Mesh == null)
                                continue;
                            var W = o.BindToTargetTransform
                                ? SceneGraphUtil.AccumulateWorld(here.gameObject)
                                : SceneGraphUtil.AccumulateWorld(o.gameObject);
                            _current = (here.Mesh, W);
                            return true;
                        }
                        return false;
                }
            }
        }

        /// <summary>Closest point on the mesh surface (not the interior) to <paramref name="worldPoint"/>.</summary>
        public override SN.Vector3 ClosestPoint(SN.Vector3 worldPoint)
            => ColliderQueries.ClosestPointOnMesh(this, worldPoint, out var p) ? p : base.ClosestPoint(worldPoint);

        int _aabbFrame = int.MinValue;
        AABB _cachedAabb;

        public override AABB GetWorldAABB()
        {
            int frame = Time.frameCount;
            if (_aabbFrame == frame)
                return _cachedAabb;

            _cachedAabb = ComputeWorldAABB();
            _aabbFrame = frame;
            return _cachedAabb;
        }

        AABB ComputeWorldAABB()
        {
            // 0) Manual override mesh = single AABB
            if (Mesh != null && Mesh.Vertices != null && Mesh.Vertices.Length > 0)
            {
                var W = SceneGraphUtil.AccumulateWorld(gameObject);
                return AABBForMesh(Mesh, W);
            }

            // Ensure runtime targets reflect persisted paths
            EnsureTargetsResolved();

            // If we have multiple targets, union their AABBs
            if (_targets.Count > 0)
            {
                SN.Vector3 min = new SN.Vector3(float.MaxValue);
                SN.Vector3 max = new SN.Vector3(float.MinValue);

                for (int i = 0; i < _targets.Count; i++)
                {
                    var mf = _targets[i];
                    if (mf == null || mf.Mesh == null || mf.Mesh.Vertices == null || mf.Mesh.Vertices.Length == 0) continue;

                    var W = BindToTargetTransform && mf.gameObject != null
                        ? SceneGraphUtil.AccumulateWorld(mf.gameObject)
                        : SceneGraphUtil.AccumulateWorld(gameObject);

                    var a = AABBForMesh(mf.Mesh, W);
                    Encapsulate(ref min, ref max, a.Min);
                    Encapsulate(ref min, ref max, a.Max);
                }

                if (min.X != float.MaxValue) // at least one valid
                    return new AABB(min, max);
            }

            //Fallback: ALL MeshFilters on THIS GameObject, or a point at origin
            {
                SN.Vector3 min = new SN.Vector3(float.MaxValue);
                SN.Vector3 max = new SN.Vector3(float.MinValue);
                bool any = false;
                var behaviors = gameObject.Behaviors;
                for (int i = 0; i < behaviors.Count; i++)
                {
                    if (behaviors[i] is not MeshFilter here || !here.Enabled || here.Mesh == null) continue;
                    var W = BindToTargetTransform
                        ? SceneGraphUtil.AccumulateWorld(here.gameObject)
                        : SceneGraphUtil.AccumulateWorld(gameObject);
                    var a = AABBForMesh(here.Mesh, W);
                    Encapsulate(ref min, ref max, a.Min);
                    Encapsulate(ref min, ref max, a.Max);
                    any = true;
                }
                if (any) return new AABB(min, max);
            }

            var W0 = SceneGraphUtil.AccumulateWorld(gameObject);
            var p0 = SN.Vector3.Transform(SN.Vector3.Zero, W0);
            return new AABB(p0, p0);
        }

        static AABB AABBForMesh(Mesh mesh, SN.Matrix4x4 W)
        {
            mesh.GetLocalBounds(out var localMin, out var localMax);
            GeometryQueries.TransformAabb(localMin, localMax, W, out var min, out var max);
            return new AABB(min, max);
        }

        int _resolvedFrame = int.MinValue;
        int _resolvedPathCount = -1;
        List<string> _resolvedPaths;
        readonly List<string> _targetKeyScratch = new List<string>();

        // Key strings walk the hierarchy, so resolution runs at most once per frame unless the path list changes.
        void EnsureTargetsResolved()
        {
            int frame = Time.frameCount;
            if (frame == _resolvedFrame && ReferenceEquals(_resolvedPaths, TargetPaths) && _resolvedPathCount == TargetPaths.Count)
                return;
            _resolvedFrame = frame;
            _resolvedPaths = TargetPaths;
            _resolvedPathCount = TargetPaths.Count;
            if (TargetPaths.Count == 0 && _targets.Count == 0)
                return;

            _targetKeyScratch.Clear();
            for (int i = 0; i < _targets.Count; i++)
                _targetKeyScratch.Add(_targets[i] != null ? BuildKey(_targets[i]) : null);

            for (int i = 0; i < TargetPaths.Count; i++)
            {
                var key = TargetPaths[i];
                bool present = false;
                for (int k = 0; k < _targetKeyScratch.Count; k++)
                {
                    if (string.Equals(_targetKeyScratch[k], key, StringComparison.OrdinalIgnoreCase)) { present = true; break; }
                }
                if (present) continue;

                // parse key
                string basePath; int ord;
                if (!TryParseKey(key, out basePath, out ord))
                {
                    // back-compat: key without #mf: — default to first filter
                    basePath = key;
                    ord = 0;
                }

                var go = FindByPath(basePath);
                if (go == null) continue;

                if (ord < 0) ord = 0;
                var mf = NthMeshFilter(go, ord, out int count);
                if (count == 0) continue;
                if (mf != null && mf.Mesh != null)
                {
                    _targets.Add(mf);
                    _targetKeyScratch.Add(BuildKey(mf));
                }
            }

            // drop stale
            for (int i = _targets.Count - 1; i >= 0; i--)
            {
                if (_targets[i] == null || IndexOfPath(_targetKeyScratch[i]) < 0)
                {
                    _targets.RemoveAt(i);
                    _targetKeyScratch.RemoveAt(i);
                }
            }

            // Paths that did not resolve yet (target spawned later this frame) must be retried.
            if (_targets.Count < TargetPaths.Count)
                _resolvedFrame = int.MinValue;
        }

        // -------- path helpers  --------
        static string BuildPath(GameObject go)
        {
            if (go == null) return string.Empty;
            var stack = new Stack<string>();
            var n = go;
            while (n != null) { stack.Push(n.Name ?? "GameObject"); n = n.Parent; }
            return string.Join("/", stack.ToArray());
        }

        static GameObject FindByPath(string path)
        {
            var parts = (path ?? "").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return null;

            foreach (var root in Core.SceneService.Root)
            {
                if (!string.Equals(root.Name ?? "", parts[0], StringComparison.OrdinalIgnoreCase))
                    continue;

                var found = Walk(root, parts, 1);
                if (found != null) return found;
            }
            foreach (var root in Core.SceneService.Root)
            {
                var found = Walk(root, parts, 0);
                if (found != null) return found;
            }
            return null;

            GameObject Walk(GameObject node, string[] tokens, int index)
            {
                if (index >= tokens.Length) return node;
                var next = tokens[index];
                for (int i = 0; i < node.Children.Count; i++)
                {
                    var child = node.Children[i];
                    if (string.Equals(child.Name ?? "", next, StringComparison.OrdinalIgnoreCase))
                        return Walk(child, tokens, index + 1);
                }
                return null;
            }
        }
    }
}
