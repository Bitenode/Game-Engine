#nullable enable
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// <summary>
    /// Static convenience wrapper for physics queries — mirrors the Unity-style API
    /// so game scripts can call Physics.Raycast(), Physics.RaycastAll(), etc.
    /// Delegates to CollisionWorld internally.
    /// </summary>
    public static class Physics
    {
        /// <summary>
        /// Recommended raycast mask: all layers except <c>Ignore Raycast</c> (layer 2).
        /// Pass explicitly — the <c>layerMask: -1</c> default still means every layer.
        /// </summary>
        public static int DefaultRaycastLayers { get; set; } = unchecked((int)~(1 << 2));

        /// <summary>
        /// Cast a ray and return true if any collider is hit.
        /// </summary>
        public static bool Raycast(SN.Vector3 origin, SN.Vector3 direction, float maxDistance = 1000f, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            return CollisionWorld.Raycast(origin, direction, maxDistance, out _, layerMask, queryTriggers);
        }

        /// <summary>
        /// Cast a ray and return hit information for the closest collider.
        /// </summary>
        public static bool Raycast(SN.Vector3 origin, SN.Vector3 direction, out CollisionWorld.RaycastHit hit, float maxDistance = 1000f, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            return CollisionWorld.Raycast(origin, direction, maxDistance, out hit, layerMask, queryTriggers);
        }

        /// <summary>
        /// Cast a ray and return all hits along the ray, sorted by distance (allocates a new list).
        /// </summary>
        public static List<CollisionWorld.RaycastHit> RaycastAll(SN.Vector3 origin, SN.Vector3 direction, float maxDistance = 1000f, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
        {
            return CollisionWorld.RaycastAll(origin, direction, maxDistance, layerMask, queryTriggers);
        }

        /// <summary>Write the closest hits (sorted by distance) into <paramref name="results"/>; returns how many were written.</summary>
        public static int RaycastNonAlloc(SN.Vector3 origin, SN.Vector3 direction, CollisionWorld.RaycastHit[] results, float maxDistance = 1000f,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.RaycastNonAlloc(origin, direction, results, maxDistance, layerMask, queryTriggers);

        /// <summary>Clear and fill <paramref name="results"/> with every hit (sorted by distance); returns the count.</summary>
        public static int RaycastNonAlloc(SN.Vector3 origin, SN.Vector3 direction, List<CollisionWorld.RaycastHit> results, float maxDistance = 1000f,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.RaycastNonAlloc(origin, direction, results, maxDistance, layerMask, queryTriggers);

        public static bool SphereCast(SN.Vector3 origin, SN.Vector3 direction, float radius,
            out CollisionWorld.RaycastHit hit, float maxDistance = 1000f, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            return CollisionWorld.SphereCast(origin, direction, radius, maxDistance, out hit, layerMask, queryTriggers);
        }

        public static bool CapsuleCast(SN.Vector3 point1, SN.Vector3 point2, float radius, SN.Vector3 direction,
            out CollisionWorld.RaycastHit hit, float maxDistance = 1000f, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            return CollisionWorld.CapsuleCast(point1, point2, radius, direction, maxDistance, out hit, layerMask, queryTriggers);
        }

        /// <summary>Sweep an oriented box (<paramref name="halfExtents"/>, <paramref name="rotation"/>) along <paramref name="direction"/>.</summary>
        public static bool BoxCast(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation, SN.Vector3 direction,
            out CollisionWorld.RaycastHit hit, float maxDistance = 1000f, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
            => CollisionWorld.BoxCast(center, halfExtents, rotation, direction, maxDistance, out hit, layerMask, queryTriggers);

        /// <summary>
        /// Find all colliders touching a sphere centered at <paramref name="center"/> (exact shape test; triggers included).
        /// </summary>
        public static List<Component.Collider> OverlapSphere(SN.Vector3 center, float radius, int layerMask = -1)
        {
            return CollisionWorld.OverlapSphere(center, radius, layerMask);
        }

        public static List<Component.Collider> OverlapSphere(SN.Vector3 center, float radius, int layerMask, QueryTriggerInteraction queryTriggers)
            => CollisionWorld.OverlapSphere(center, radius, layerMask, queryTriggers);

        public static int OverlapSphereNonAlloc(SN.Vector3 center, float radius, Component.Collider[] results, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.OverlapSphereNonAlloc(center, radius, results, layerMask, queryTriggers);

        public static int OverlapSphereNonAlloc(SN.Vector3 center, float radius, List<Component.Collider> results, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.OverlapSphereNonAlloc(center, radius, results, layerMask, queryTriggers);

        public static List<Component.Collider> OverlapBox(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.OverlapBox(center, halfExtents, rotation, layerMask, queryTriggers);

        public static int OverlapBoxNonAlloc(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation, Component.Collider[] results,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.OverlapBoxNonAlloc(center, halfExtents, rotation, results, layerMask, queryTriggers);

        public static int OverlapBoxNonAlloc(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation, List<Component.Collider> results,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.OverlapBoxNonAlloc(center, halfExtents, rotation, results, layerMask, queryTriggers);

        public static List<Component.Collider> OverlapCapsule(SN.Vector3 point1, SN.Vector3 point2, float radius, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.OverlapCapsule(point1, point2, radius, layerMask, queryTriggers);

        public static int OverlapCapsuleNonAlloc(SN.Vector3 point1, SN.Vector3 point2, float radius, Component.Collider[] results,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.OverlapCapsuleNonAlloc(point1, point2, radius, results, layerMask, queryTriggers);

        public static int OverlapCapsuleNonAlloc(SN.Vector3 point1, SN.Vector3 point2, float radius, List<Component.Collider> results,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.OverlapCapsuleNonAlloc(point1, point2, radius, results, layerMask, queryTriggers);

        public static bool CheckSphere(SN.Vector3 center, float radius, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.CheckSphere(center, radius, layerMask, queryTriggers);

        public static bool CheckBox(SN.Vector3 center, SN.Vector3 halfExtents, SN.Quaternion rotation, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.CheckBox(center, halfExtents, rotation, layerMask, queryTriggers);

        public static bool CheckCapsule(SN.Vector3 point1, SN.Vector3 point2, float radius, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Collide)
            => CollisionWorld.CheckCapsule(point1, point2, radius, layerMask, queryTriggers);

        /// <summary>Closest point on <paramref name="collider"/> to <paramref name="point"/> (the point itself when inside a solid shape).</summary>
        public static SN.Vector3 ClosestPoint(Component.Collider collider, SN.Vector3 point)
            => CollisionWorld.ClosestPoint(collider, point);

        /// <summary>Gravity vector used by the default physics simulation.</summary>
        public static SN.Vector3 Gravity { get; set; } = new SN.Vector3(0, -9.81f, 0);
    }
}
