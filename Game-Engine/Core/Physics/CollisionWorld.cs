
using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// Central registry + static/dynamic BVH broadphase with shape-accurate narrow phase.
    public static class CollisionWorld
    {
        private struct StaticEntry
        {
            public Component.Collider Collider;
            public SN.Vector3 Min;
            public SN.Vector3 Max;
        }

        private struct TerrainEntry
        {
            public Component.Terrain Terrain;
            public Component.MeshCollider Collider;
        }

        const float StaticAabbEpsilon = 1e-4f;

        static readonly List<Component.Collider> _colliders = new List<Component.Collider>();
        static readonly BVH _staticBvh = new();
        static readonly BVH _dynamicBvh = new();
        static readonly List<Component.Collider> _staticBuild = new(256);
        static readonly List<Component.Collider> _dynamicBuild = new(32);
        static readonly List<StaticEntry> _cachedStatic = new(256);
        static readonly List<Component.Collider> _queryScratch = new(64);
        static readonly List<TerrainEntry> _registeredTerrains = new(4);
        static readonly List<TerrainEntry> _terrainQuery = new(4);
        static readonly List<RaycastHit> _hitScratch = new(32);
        static readonly List<Component.Collider> _overlapScratch = new(32);
        static int _bvhFrame = -1;
        static bool _staticDirty = true;

        /// <summary>Number of static colliders in the broadphase after the most recent update.</summary>
        public static int LastStaticColliderCount { get; private set; }

        /// <summary>Number of dynamic colliders in the broadphase after the most recent update.</summary>
        public static int LastDynamicColliderCount { get; private set; }

        /// <summary>Total number of times the static BVH has been rebuilt.</summary>
        public static int StaticBvhRebuildCount { get; private set; }

        /// <summary>Force the static BVH to rebuild on the next broadphase update.</summary>
        public static void MarkStaticBroadphaseDirty() => _staticDirty = true;

        internal static void Register(Component.Collider c)
        {
            if (c == null || _colliders.Contains(c)) return;
            _colliders.Add(c);
            _bvhFrame = -1;
        }

        internal static void Unregister(Component.Collider c)
        {
            if (c != null && _colliders.Remove(c))
                _bvhFrame = -1;
        }

        /// Return all colliders whose world AABB overlaps the given AABB.
        public static IEnumerable<Component.Collider> QueryAABB(SN.Vector3 min, SN.Vector3 max, int layerMask = -1)
        {
            var results = new List<Component.Collider>();
            QueryAABB(min, max, results, layerMask);
            return results;
        }

        /// Populate <paramref name="results"/> with all colliders whose world AABB overlaps the given AABB.
        public static void QueryAABB(SN.Vector3 min, SN.Vector3 max, List<Component.Collider> results, int layerMask = -1)
        {
            RebuildBroadphaseIfNeeded();
            _queryScratch.Clear();
            _staticBvh.QueryAABB(min, max, _queryScratch);
            _dynamicBvh.QueryAABB(min, max, _queryScratch);
            for (int i = 0; i < _queryScratch.Count; i++)
            {
                var c = _queryScratch[i];
                if (!c.IsActiveAndEnabled) continue;
                if (!PhysicsLayerMask.Includes(layerMask, c.gameObject.Layer)) continue;
                var a = c.GetWorldAABB();
                if (Overlaps(a.Min, a.Max, min, max)) results.Add(c);
            }
        }

        /// <summary>First other collider whose shape touches <paramref name="col"/> (exact for box/sphere/capsule; mesh vs mesh uses AABBs).</summary>
        public static bool AnyOverlap(Component.Collider col, out Component.Collider other)
        {
            RebuildBroadphaseIfNeeded();
            var a = col.GetWorldAABB();
            _queryScratch.Clear();
            _staticBvh.QueryAABB(a.Min, a.Max, _queryScratch);
            _dynamicBvh.QueryAABB(a.Min, a.Max, _queryScratch);
            for (int i = 0; i < _queryScratch.Count; i++)
            {
                var c = _queryScratch[i];
                if (ReferenceEquals(c, col) || !c.IsActiveAndEnabled) continue;
                var b = c.GetWorldAABB();
                if (!Overlaps(a.Min, a.Max, b.Min, b.Max)) continue;
                if (!ColliderQueries.Overlap(col, c)) continue;
                other = c;
                return true;
            }
            other = null;
            return false;
        }

        static bool Overlaps(SN.Vector3 aMin, SN.Vector3 aMax, SN.Vector3 bMin, SN.Vector3 bMax)
            => (aMin.X <= bMax.X && aMax.X >= bMin.X) &&
               (aMin.Y <= bMax.Y && aMax.Y >= bMin.Y) &&
               (aMin.Z <= bMax.Z && aMax.Z >= bMin.Z);

        static bool IsDynamicCollider(Component.Collider c)
        {
            var go = c.gameObject;
            if (go == null) return false;
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
            {
                var b = behaviors[i];
                if (b is Component.Rigidbody rb && rb.IsActiveAndEnabled && !rb.IsKinematic)
                    return true;
                if (b is Component.CharacterController cc && cc.IsActiveAndEnabled)
                    return true;
            }
            return false;
        }

        static Component.Terrain TerrainOn(GameObject go)
        {
            if (go == null) return null;
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
                if (behaviors[i] is Component.Terrain t) return t;
            return null;
        }

        static bool AabbChanged(SN.Vector3 prevMin, SN.Vector3 prevMax, SN.Vector3 curMin, SN.Vector3 curMax)
            => MathF.Abs(prevMin.X - curMin.X) > StaticAabbEpsilon
            || MathF.Abs(prevMin.Y - curMin.Y) > StaticAabbEpsilon
            || MathF.Abs(prevMin.Z - curMin.Z) > StaticAabbEpsilon
            || MathF.Abs(prevMax.X - curMax.X) > StaticAabbEpsilon
            || MathF.Abs(prevMax.Y - curMax.Y) > StaticAabbEpsilon
            || MathF.Abs(prevMax.Z - curMax.Z) > StaticAabbEpsilon;

        public static IReadOnlyList<Component.Collider> All => _colliders;

        internal static void RebuildBroadphaseIfNeeded()
        {
            int frame = Time.frameCount;
            if (frame == _bvhFrame && !_staticDirty) return;
            _bvhFrame = frame;

            _staticBuild.Clear();
            _dynamicBuild.Clear();
            _registeredTerrains.Clear();

            bool staticNeedsRebuild = _staticDirty;
            int staticIndex = 0;

            for (int i = 0; i < _colliders.Count; i++)
            {
                var c = _colliders[i];
                if (!c.IsActiveAndEnabled) continue;
                if (c is Component.PlanetCollider) continue;
                if (c is Component.MeshCollider terrainMesh && TerrainOn(c.gameObject) is { } terrain)
                {
                    // Heightmap queries own the terrain surface; its mesh would only duplicate them.
                    _registeredTerrains.Add(new TerrainEntry { Terrain = terrain, Collider = terrainMesh });
                    continue;
                }
                if (c is Component.MeshCollider
                    && PhysicsCache.IsTerrainAssociated(c.gameObject)
                    && !Component.TreeTrunk.IsOn(c.gameObject)
                    && !PhysicsCache.IsPlanetFaunaAssociated(c.gameObject)
                    && !Component.LandmarkSolid.IsOn(c.gameObject))
                    continue;

                if (IsDynamicCollider(c))
                {
                    _dynamicBuild.Add(c);
                    continue;
                }

                _staticBuild.Add(c);

                if (!staticNeedsRebuild)
                {
                    if (staticIndex >= _cachedStatic.Count || !ReferenceEquals(_cachedStatic[staticIndex].Collider, c))
                    {
                        staticNeedsRebuild = true;
                    }
                    else
                    {
                        var aabb = c.GetWorldAABB();
                        var prev = _cachedStatic[staticIndex];
                        if (AabbChanged(prev.Min, prev.Max, aabb.Min, aabb.Max))
                            staticNeedsRebuild = true;
                    }
                }
                staticIndex++;
            }

            if (!staticNeedsRebuild && staticIndex != _cachedStatic.Count)
                staticNeedsRebuild = true;

            if (staticNeedsRebuild)
            {
                _staticDirty = false;
                _cachedStatic.Clear();
                for (int i = 0; i < _staticBuild.Count; i++)
                {
                    var c = _staticBuild[i];
                    var aabb = c.GetWorldAABB();
                    _cachedStatic.Add(new StaticEntry { Collider = c, Min = aabb.Min, Max = aabb.Max });
                }
                _staticBvh.Build(_staticBuild);
                StaticBvhRebuildCount++;
            }

            _dynamicBvh.Build(_dynamicBuild);

            LastStaticColliderCount = _staticBuild.Count;
            LastDynamicColliderCount = _dynamicBuild.Count;
        }

        static bool IncludeCollider(Component.Collider c, int layerMask, QueryTriggerInteraction triggers)
        {
            if (!c.IsActiveAndEnabled) return false;
            if (c is Component.PlanetCollider) return false;
            if (c.IsTrigger && triggers == QueryTriggerInteraction.Ignore) return false;
            if (!PhysicsLayerMask.Includes(layerMask, c.gameObject.Layer)) return false;
            return true;
        }

        /// Heightmap terrains for this query: registered terrain MeshColliders plus collider-less terrains from <see cref="PhysicsCache"/>.
        static List<TerrainEntry> GatherTerrains(int layerMask, QueryTriggerInteraction triggers)
        {
            _terrainQuery.Clear();
            for (int i = 0; i < _registeredTerrains.Count; i++)
            {
                var e = _registeredTerrains[i];
                if (IncludeTerrain(e, layerMask, triggers)) _terrainQuery.Add(e);
            }
            var cached = PhysicsCache.Terrains;
            for (int i = 0; i < cached.Count; i++)
            {
                var t = cached[i];
                if (t == null || t.gameObject == null || ContainsTerrain(t)) continue;
                Component.MeshCollider mc = null;
                var behaviors = t.gameObject.Behaviors;
                for (int b = 0; b < behaviors.Count; b++)
                    if (behaviors[b] is Component.MeshCollider m) { mc = m; break; }
                // A disabled terrain MeshCollider switches the terrain's collision off.
                if (mc != null && !mc.IsActiveAndEnabled) continue;
                var e = new TerrainEntry { Terrain = t, Collider = mc };
                if (IncludeTerrain(e, layerMask, triggers)) _terrainQuery.Add(e);
            }
            return _terrainQuery;
        }

        static bool ContainsTerrain(Component.Terrain t)
        {
            for (int i = 0; i < _terrainQuery.Count; i++)
                if (ReferenceEquals(_terrainQuery[i].Terrain, t)) return true;
            for (int i = 0; i < _registeredTerrains.Count; i++)
                if (ReferenceEquals(_registeredTerrains[i].Terrain, t)) return true;
            return false;
        }

        static bool IncludeTerrain(in TerrainEntry e, int layerMask, QueryTriggerInteraction triggers)
        {
            var t = e.Terrain;
            if (t == null || t.gameObject == null || !t.IsActiveAndEnabled) return false;
            if (e.Collider != null && e.Collider.IsTrigger && triggers == QueryTriggerInteraction.Ignore) return false;
            return PhysicsLayerMask.Includes(layerMask, t.gameObject.Layer);
        }

        static RaycastHit TerrainHit(in TerrainEntry e, SN.Vector3 point, SN.Vector3 normal, float distance)
            => new RaycastHit { Point = point, Normal = normal, Distance = distance, Collider = e.Collider, Terrain = e.Terrain };

        static void CollectRay(SN.Vector3 origin, SN.Vector3 direction, float maxDist, float radius)
        {
            RebuildBroadphaseIfNeeded();
            _queryScratch.Clear();
            float inflate = MathF.Max(1e-3f, radius);
            _staticBvh.QueryRay(origin, direction, maxDist, inflate, _queryScratch);
            _dynamicBvh.QueryRay(origin, direction, maxDist, inflate, _queryScratch);
        }

        static void CollectSwept(SN.Vector3 min, SN.Vector3 max, SN.Vector3 direction, float maxDist)
        {
            RebuildBroadphaseIfNeeded();
            _queryScratch.Clear();
            var delta = direction * maxDist;
            var qMin = min + SN.Vector3.Min(delta, SN.Vector3.Zero);
            var qMax = max + SN.Vector3.Max(delta, SN.Vector3.Zero);
            _staticBvh.QueryAABB(qMin, qMax, _queryScratch);
            _dynamicBvh.QueryAABB(qMin, qMax, _queryScratch);
        }

        static bool TryNormalize(ref SN.Vector3 direction)
        {
            float len2 = direction.LengthSquared();
            if (len2 < 1e-12f || !float.IsFinite(len2)) return false;
            direction /= MathF.Sqrt(len2);
            return true;
        }

        // ── Raycast API ──

        /// <summary>Result of a physics raycast or shape cast.</summary>
        public struct RaycastHit
        {
            /// <summary>Contact point on the hit surface.</summary>
            public SN.Vector3 Point;
            /// <summary>Surface normal at the contact, facing the ray/caster.</summary>
            public SN.Vector3 Normal;
            /// <summary>Distance travelled along the (normalized) direction. 0 when the query starts inside/overlapping.</summary>
            public float Distance;
            /// <summary>Hit collider. For heightmap terrain this is the terrain's MeshCollider, or null when it has none.</summary>
            public Component.Collider Collider;
            /// <summary>Heightmap terrain that was hit, or null for collider hits.</summary>
            public Component.Terrain Terrain;
            public GameObject? GameObject => Collider != null ? Collider.gameObject : Terrain?.gameObject;
        }

        sealed class HitDistanceComparer : IComparer<RaycastHit>
        {
            public static readonly HitDistanceComparer Instance = new();
            public int Compare(RaycastHit a, RaycastHit b) => a.Distance.CompareTo(b.Distance);
        }

        /// <summary>
        /// Cast a ray through the physics world and return the closest hit. Box, sphere and capsule colliders are
        /// exact, mesh colliders use their triangles, heightmap terrains are ray-marched.
        /// Planet colliders are skipped — use <see cref="Component.PlanetTerrain.RaycastDensityGameplay"/>.
        /// A ray starting inside a box/sphere/capsule hits it at distance 0.
        /// </summary>
        public static bool Raycast(SN.Vector3 origin, SN.Vector3 direction, float maxDist, out RaycastHit hit, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            hit = default;
            if (!TryNormalize(ref direction) || !(maxDist >= 0f)) return false;
            CollectRay(origin, direction, maxDist, 0f);
            float best = maxDist;
            bool found = false;
            for (int i = 0; i < _queryScratch.Count; i++)
            {
                var c = _queryScratch[i];
                if (!IncludeCollider(c, layerMask, queryTriggers)) continue;
                if (!ColliderQueries.Raycast(c, origin, direction, best, out var n)) continue;
                best = n.Distance;
                hit = n;
                found = true;
            }
            var terrains = GatherTerrains(layerMask, queryTriggers);
            for (int i = 0; i < terrains.Count; i++)
            {
                var e = terrains[i];
                if (!ColliderQueries.RaycastTerrain(e.Terrain, origin, direction, best, out float d, out var p, out var nrm)) continue;
                best = d;
                hit = TerrainHit(e, p, nrm, d);
                found = true;
            }
            return found;
        }

        /// <summary>Cast a ray and return ALL hits, sorted by distance (allocates a new list).</summary>
        public static List<RaycastHit> RaycastAll(SN.Vector3 origin, SN.Vector3 direction, float maxDist, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            var results = new List<RaycastHit>();
            RaycastNonAlloc(origin, direction, results, maxDist, layerMask, queryTriggers);
            return results;
        }

        /// <summary>Clear <paramref name="results"/> and fill it with every hit along the ray, sorted by distance. Returns the count.</summary>
        public static int RaycastNonAlloc(SN.Vector3 origin, SN.Vector3 direction, List<RaycastHit> results, float maxDist, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            results.Clear();
            if (!TryNormalize(ref direction) || !(maxDist >= 0f)) return 0;
            CollectRay(origin, direction, maxDist, 0f);
            for (int i = 0; i < _queryScratch.Count; i++)
            {
                var c = _queryScratch[i];
                if (!IncludeCollider(c, layerMask, queryTriggers)) continue;
                if (ColliderQueries.Raycast(c, origin, direction, maxDist, out var n))
                    results.Add(n);
            }
            var terrains = GatherTerrains(layerMask, queryTriggers);
            for (int i = 0; i < terrains.Count; i++)
            {
                var e = terrains[i];
                if (ColliderQueries.RaycastTerrain(e.Terrain, origin, direction, maxDist, out float d, out var p, out var nrm))
                    results.Add(TerrainHit(e, p, nrm, d));
            }
            if (results.Count > 1) results.Sort(HitDistanceComparer.Instance);
            return results.Count;
        }

        /// <summary>
        /// Fill <paramref name="results"/> with the closest hits along the ray (sorted by distance) without allocating.
        /// Returns how many entries were written; extra hits beyond the array length are dropped.
        /// </summary>
        public static int RaycastNonAlloc(SN.Vector3 origin, SN.Vector3 direction, RaycastHit[] results, float maxDist, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            if (results == null || results.Length == 0) return 0;
            int total = RaycastNonAlloc(origin, direction, _hitScratch, maxDist, layerMask, queryTriggers);
            int n = Math.Min(total, results.Length);
            _hitScratch.CopyTo(0, results, 0, n);
            _hitScratch.Clear();
            return n;
        }

        /// <summary>Sweep a sphere and return the closest hit. Exact for box/sphere/capsule colliders; includes heightmap terrain.</summary>
        public static bool SphereCast(SN.Vector3 origin, SN.Vector3 direction, float radius, float maxDist,
            out RaycastHit hit, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            hit = default;
            if (!TryNormalize(ref direction) || !(maxDist >= 0f)) return false;
            radius = MathF.Max(0f, radius);
            CollectRay(origin, direction, maxDist, radius);
            float best = maxDist;
            bool found = false;
            for (int i = 0; i < _queryScratch.Count; i++)
            {
                var c = _queryScratch[i];
                if (!IncludeCollider(c, layerMask, queryTriggers)) continue;
                if (!ColliderQueries.SphereCast(c, origin, direction, radius, best, out var n)) continue;
                best = n.Distance;
                hit = n;
                found = true;
            }
            var terrains = GatherTerrains(layerMask, queryTriggers);
            for (int i = 0; i < terrains.Count; i++)
            {
                var e = terrains[i];
                if (!ColliderQueries.SphereCastTerrain(e.Terrain, origin, direction, radius, best, out float d, out var p, out var nrm)) continue;
                best = d;
                hit = TerrainHit(e, p, nrm, d);
                found = true;
            }
            return found;
        }

        /// <summary>
        /// Sweep a capsule (segment <paramref name="point1"/>–<paramref name="point2"/> inflated by <paramref name="radius"/>).
        /// Exact for box/sphere/capsule colliders. Heightmap terrain is not included (character controllers snap to it separately).
        /// </summary>
        public static bool CapsuleCast(SN.Vector3 point1, SN.Vector3 point2, float radius, SN.Vector3 direction, float maxDist,
            out RaycastHit hit, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore,
            Component.Collider? ignore = null,
            Func<Component.Collider, bool>? skip = null,
            SN.Vector3 slopeUp = default,
            float walkableSlopeDot = 0f)
        {
            hit = default;
            if (!TryNormalize(ref direction) || !(maxDist >= 0f)) return false;
            var r = new SN.Vector3(MathF.Max(0.01f, radius));
            CollectSwept(SN.Vector3.Min(point1, point2) - r, SN.Vector3.Max(point1, point2) + r, direction, maxDist);
            float best = maxDist;
            bool found = false;
            for (int i = 0; i < _queryScratch.Count; i++)
            {
                var c = _queryScratch[i];
                if (ignore != null && (ReferenceEquals(c, ignore) || ReferenceEquals(c.gameObject, ignore.gameObject)))
                    continue;
                if (skip != null && skip(c))
                    continue;
                if (!IncludeCollider(c, layerMask, queryTriggers)) continue;
                if (!ColliderQueries.CapsuleCast(c, point1, point2, radius, direction, best, out var n, slopeUp, walkableSlopeDot))
                    continue;
                best = n.Distance;
                hit = n;
                found = true;
            }
            return found;
        }

        /// <summary>Sweep an oriented box and return the closest hit (swept SAT vs boxes/mesh triangles). Heightmap terrain is not included.</summary>
        public static bool BoxCast(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation, SN.Vector3 direction, float maxDist,
            out RaycastHit hit, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            hit = default;
            if (!TryNormalize(ref direction) || !(maxDist >= 0f)) return false;
            var box = new OrientedBox(center, halfExtents, rotation);
            box.GetAabb(out var bMin, out var bMax);
            CollectSwept(bMin, bMax, direction, maxDist);
            float best = maxDist;
            bool found = false;
            for (int i = 0; i < _queryScratch.Count; i++)
            {
                var c = _queryScratch[i];
                if (!IncludeCollider(c, layerMask, queryTriggers)) continue;
                if (!ColliderQueries.BoxCast(c, box, direction, best, out var n)) continue;
                best = n.Distance;
                hit = n;
                found = true;
            }
            return found;
        }

        // ── Overlap API ──

        /// <summary>
        /// Collect colliders touching <paramref name="shape"/>. Heightmap terrain is reported through its MeshCollider.
        /// Returns true early when <paramref name="results"/> is null and anything overlaps (including collider-less terrain).
        /// </summary>
        static bool OverlapCore(in ColliderQueries.Shape shape, int layerMask, QueryTriggerInteraction triggers, List<Component.Collider> results)
        {
            RebuildBroadphaseIfNeeded();
            shape.GetAabb(out var min, out var max);
            _queryScratch.Clear();
            _staticBvh.QueryAABB(min, max, _queryScratch);
            _dynamicBvh.QueryAABB(min, max, _queryScratch);
            bool any = false;
            for (int i = 0; i < _queryScratch.Count; i++)
            {
                var c = _queryScratch[i];
                if (!IncludeCollider(c, layerMask, triggers)) continue;
                var a = c.GetWorldAABB();
                if (!Overlaps(a.Min, a.Max, min, max)) continue;
                if (!ColliderQueries.Overlap(c, shape)) continue;
                if (results == null) return true;
                results.Add(c);
                any = true;
            }
            var terrains = GatherTerrains(layerMask, triggers);
            for (int i = 0; i < terrains.Count; i++)
            {
                var e = terrains[i];
                if (results != null && e.Collider == null) continue;
                if (!ColliderQueries.OverlapTerrain(e.Terrain, shape)) continue;
                if (results == null) return true;
                if (!results.Contains(e.Collider)) results.Add(e.Collider);
                any = true;
            }
            return any;
        }

        static int CopyOverlaps(Component.Collider[] results)
        {
            int n = Math.Min(_overlapScratch.Count, results.Length);
            _overlapScratch.CopyTo(0, results, 0, n);
            _overlapScratch.Clear();
            return n;
        }

        /// <summary>Colliders touching the sphere (exact shape test, triggers included — compatibility default).</summary>
        public static List<Component.Collider> OverlapSphere(SN.Vector3 center, float radius, int layerMask = -1)
            => OverlapSphere(center, radius, layerMask, QueryTriggerInteraction.Collide);

        public static List<Component.Collider> OverlapSphere(SN.Vector3 center, float radius, int layerMask, QueryTriggerInteraction queryTriggers)
        {
            var results = new List<Component.Collider>();
            OverlapSphereNonAlloc(center, radius, results, layerMask, queryTriggers);
            return results;
        }

        public static int OverlapSphereNonAlloc(SN.Vector3 center, float radius, List<Component.Collider> results, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            results.Clear();
            OverlapCore(ColliderQueries.Shape.Sphere(center, radius), layerMask, queryTriggers, results);
            return results.Count;
        }

        public static int OverlapSphereNonAlloc(SN.Vector3 center, float radius, Component.Collider[] results, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            if (results == null || results.Length == 0) return 0;
            OverlapSphereNonAlloc(center, radius, _overlapScratch, layerMask, queryTriggers);
            return CopyOverlaps(results);
        }

        public static List<Component.Collider> OverlapBox(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            var results = new List<Component.Collider>();
            OverlapBoxNonAlloc(center, halfExtents, rotation, results, layerMask, queryTriggers);
            return results;
        }

        public static int OverlapBoxNonAlloc(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation, List<Component.Collider> results,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            results.Clear();
            OverlapCore(ColliderQueries.Shape.FromBox(new OrientedBox(center, halfExtents, rotation)), layerMask, queryTriggers, results);
            return results.Count;
        }

        public static int OverlapBoxNonAlloc(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation, Component.Collider[] results,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            if (results == null || results.Length == 0) return 0;
            OverlapBoxNonAlloc(center, halfExtents, rotation, _overlapScratch, layerMask, queryTriggers);
            return CopyOverlaps(results);
        }

        public static List<Component.Collider> OverlapCapsule(SN.Vector3 point1, SN.Vector3 point2, float radius, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            var results = new List<Component.Collider>();
            OverlapCapsuleNonAlloc(point1, point2, radius, results, layerMask, queryTriggers);
            return results;
        }

        public static int OverlapCapsuleNonAlloc(SN.Vector3 point1, SN.Vector3 point2, float radius, List<Component.Collider> results,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            results.Clear();
            OverlapCore(ColliderQueries.Shape.Capsule(point1, point2, radius), layerMask, queryTriggers, results);
            return results.Count;
        }

        public static int OverlapCapsuleNonAlloc(SN.Vector3 point1, SN.Vector3 point2, float radius, Component.Collider[] results,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            if (results == null || results.Length == 0) return 0;
            OverlapCapsuleNonAlloc(point1, point2, radius, _overlapScratch, layerMask, queryTriggers);
            return CopyOverlaps(results);
        }

        /// <summary>True if anything (including collider-less heightmap terrain) touches the sphere.</summary>
        public static bool CheckSphere(SN.Vector3 center, float radius, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => OverlapCore(ColliderQueries.Shape.Sphere(center, radius), layerMask, queryTriggers, null);

        public static bool CheckBox(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => OverlapCore(ColliderQueries.Shape.FromBox(new OrientedBox(center, halfExtents, rotation)), layerMask, queryTriggers, null);

        public static bool CheckCapsule(SN.Vector3 point1, SN.Vector3 point2, float radius, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => OverlapCore(ColliderQueries.Shape.Capsule(point1, point2, radius), layerMask, queryTriggers, null);

        /// <summary>Closest point on <paramref name="collider"/> to <paramref name="point"/> (the point itself when inside a solid shape).</summary>
        public static SN.Vector3 ClosestPoint(Component.Collider collider, SN.Vector3 point)
            => collider != null ? collider.ClosestPoint(point) : point;
    }
}
