#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// <summary>
    /// Simple XY-plane physics for <see cref="Rigidbody2D"/>, <see cref="BoxCollider2D"/>,
    /// <see cref="CircleCollider2D"/> and <see cref="Tilemap"/> collision tiles.
    /// <see cref="Step"/> is the single per-fixed-step entry point: integrate velocities → move and resolve
    /// each body → detect trigger overlaps → raise Enter/Stay/Exit callbacks on both GameObjects.
    /// Honors <see cref="Time.IsFrozen"/>, GameObject layers, body masks and the physics collision matrix.
    /// </summary>
    public static class Physics2D
    {
        public static SN.Vector2 Gravity { get; set; } = new SN.Vector2(0f, -18f);

        /// <summary>A contact from the previous step stays alive (OnCollisionStay2D) while the shapes are within this gap.</summary>
        const float ContactSkin = 0.01f;
        const int MaxTileIterations = 8;

        static readonly List<Rigidbody2D> s_bodies = new(16);
        static readonly List<Collider2D> s_colliders = new(32);
        static readonly List<Collider2D> s_triggers = new(8);
        static readonly List<Contact2D> s_contactScratch = new(8);

        static Dictionary<PairKey, ContactRecord> s_prevCollisions = new();
        static Dictionary<PairKey, ContactRecord> s_curCollisions = new();
        static Dictionary<PairKey, TriggerRecord> s_prevTriggers = new();
        static Dictionary<PairKey, TriggerRecord> s_curTriggers = new();
        static readonly List<KeyValuePair<PairKey, ContactRecord>> s_collisionSnapshot = new(16);
        static readonly List<KeyValuePair<PairKey, TriggerRecord>> s_triggerSnapshot = new(16);
        static readonly List<Collider2D> s_disabledDuringDispatch = new(4);
        static bool s_dispatching;

        static Physics2D()
        {
            SceneService.SceneReplaced += ResetContacts;
        }

        /// <summary>Forget every tracked contact/trigger pair without raising Exit (scene load/clear does this).</summary>
        public static void ResetContacts()
        {
            s_prevCollisions.Clear();
            s_curCollisions.Clear();
            s_prevTriggers.Clear();
            s_curTriggers.Clear();
            s_disabledDuringDispatch.Clear();
        }

        // ─────────────────────────────────────────────────────────────── Step

        public static void Step(float dt)
        {
            if (dt <= 0f || Game_Engine.Core.Time.IsFrozen) return;

            s_bodies.Clear();
            foreach (var b in Rigidbody2D.All)
            {
                if (b != null && b.IsActiveAndEnabled)
                    s_bodies.Add(b);
            }
            for (int i = 0; i < s_bodies.Count; i++)
                s_bodies[i].EnsureCollider();

            s_colliders.Clear();
            foreach (var c in Collider2D.All)
            {
                if (c != null && c.IsActiveAndEnabled && c.gameObject != null)
                    s_colliders.Add(c);
            }

            s_curCollisions.Clear();
            s_curTriggers.Clear();

            for (int i = 0; i < s_bodies.Count; i++)
                Simulate(s_bodies[i], dt);

            DetectTriggers();
            DispatchEvents();
        }

        /// <summary>Move a kinematic/transform-driven collider and resolve collisions. Returns the final world XY.</summary>
        public static SN.Vector2 MoveAndSlide(Collider2D self, SN.Vector2 delta, int collisionMask = -1)
        {
            if (self?.gameObject == null) return SN.Vector2.Zero;
            var p = self.gameObject.Transform.Position;
            float x = (float)p.X + delta.X;
            float y = (float)p.Y + delta.Y;
            ResolveBody(self, ref x, ref y, collisionMask, null);
            self.gameObject.Transform.Position = new Vector3(x, y, p.Z);
            return new SN.Vector2(x, y);
        }

        static void Simulate(Rigidbody2D body, float dt)
        {
            var go = body.gameObject;
            if (go == null) return;
            var col = body.Collider;
            if (col == null || !col.IsActiveAndEnabled) return;

            if (!body.IsKinematic)
            {
                float invMass = body.Mass > 1e-4f ? 1f / body.Mass : 1f;
                var v = body.Velocity;
                if (body.UseGravity)
                    v += Gravity * body.GravityScale * dt;
                v += body.PendingForce * invMass * dt;
                v += body.PendingImpulse * invMass;
                float drag = Math.Clamp(body.Drag, 0f, 1f);
                v *= 1f - drag * dt;
                body.Velocity = v;
            }
            body.PendingForce = SN.Vector2.Zero;
            body.PendingImpulse = SN.Vector2.Zero;

            var preVelocity = body.Velocity;
            var p = go.Transform.Position;
            float x = (float)p.X + body.VelocityX * dt;
            float y = (float)p.Y + body.VelocityY * dt;

            body.IsGrounded = false;
            body.IsTouchingCeiling = false;
            body.IsTouchingWall = false;

            if (!col.IsTrigger)
            {
                s_contactScratch.Clear();
                ResolveBody(col, ref x, ref y, body.CollisionLayerMask, s_contactScratch);
                KeepAlivePreviousContacts(col, x, y, body.CollisionLayerMask, s_contactScratch);

                var vel = body.Velocity;
                for (int i = 0; i < s_contactScratch.Count; i++)
                {
                    var n = s_contactScratch[i].Normal;
                    if (n.Y > 0.5f) body.IsGrounded = true;
                    else if (n.Y < -0.5f) body.IsTouchingCeiling = true;
                    if (MathF.Abs(n.X) > 0.5f) body.IsTouchingWall = true;
                    float vn = SN.Vector2.Dot(vel, n);
                    if (vn < 0f) vel -= vn * n;
                }
                body.Velocity = vel;

                for (int i = 0; i < s_contactScratch.Count; i++)
                    RecordCollision(col, go, preVelocity, s_contactScratch[i]);
            }

            go.Transform.Position = new Vector3(x, y, p.Z);
        }

        // ─────────────────────────────────────────────────────────────── Resolution

        struct Contact2D
        {
            public Collider2D? Other;
            public Tilemap? Map;
            public SN.Vector2 Normal;
            public SN.Vector2 Point;
        }

        static void ResolveBody(Collider2D self, ref float x, ref float y, int mask, List<Contact2D>? contacts)
        {
            var selfGo = self.gameObject;
            int myLayer = selfGo?.Layer ?? 0;
            var shape = self.GetShapeAt(x, y);

            foreach (var map in Tilemap.All)
            {
                if (map == null || !map.IsActiveAndEnabled) continue;
                int otherLayer = map.gameObject?.Layer ?? 0;
                if (!PhysicsLayerMask.PassesCollision(mask, myLayer, otherLayer)) continue;
                ResolveAgainstTilemap(self, map, ref x, ref y, ref shape, contacts);
            }

            foreach (var other in Collider2D.All)
            {
                if (other == null || ReferenceEquals(other, self) || !other.IsActiveAndEnabled || other.IsTrigger) continue;
                if (selfGo != null && ReferenceEquals(other.gameObject, selfGo)) continue;
                int otherLayer = other.gameObject?.Layer ?? 0;
                if (!PhysicsLayerMask.PassesCollision(mask, myLayer, otherLayer)) continue;

                var os = other.GetShape();
                if (!Shape2D.Penetration(shape, os, out var n, out float depth)) continue;
                x += n.X * depth;
                y += n.Y * depth;
                shape = self.GetShapeAt(x, y);
                contacts?.Add(new Contact2D { Other = other, Normal = n, Point = os.ClosestPoint(shape.Center) });
            }
        }

        /// <summary>Resolves the deepest overlapping tile first so boxes do not catch on seams between tiles.</summary>
        static void ResolveAgainstTilemap(Collider2D self, Tilemap map, ref float x, ref float y, ref Shape2D shape, List<Contact2D>? contacts)
        {
            for (int iter = 0; iter < MaxTileIterations; iter++)
            {
                if (!DeepestTile(map, shape, out var tile, out var n, out float depth)) return;
                x += n.X * depth;
                y += n.Y * depth;
                shape = self.GetShapeAt(x, y);
                contacts?.Add(new Contact2D { Map = map, Normal = n, Point = tile.ClosestPoint(shape.Center) });
            }
        }

        static bool DeepestTile(Tilemap map, in Shape2D shape, out Shape2D bestTile, out SN.Vector2 bestN, out float bestDepth)
        {
            bestTile = default;
            bestN = default;
            bestDepth = 0f;
            float bestScore = 0f;
            bool found = false;
            var origin = map.Transform.Position;
            float cell = map.CellSize <= 0.001f ? 1f : map.CellSize;
            var (gMinX, gMinY) = map.WorldToGrid(shape.MinX, shape.MinY);
            var (gMaxX, gMaxY) = map.WorldToGrid(shape.MaxX - 1e-4f, shape.MaxY - 1e-4f);

            for (int gy = gMinY; gy <= gMaxY; gy++)
            {
                for (int gx = gMinX; gx <= gMaxX; gx++)
                {
                    if (!map.HasCollisionAt(gx, gy)) continue;
                    float tMinX = (float)origin.X + gx * cell;
                    float tMinY = (float)origin.Y + gy * cell;
                    var tile = Shape2D.Box(tMinX, tMinY, tMinX + cell, tMinY + cell);
                    if (!Shape2D.Penetration(shape, tile, out var n, out float depth)) continue;

                    float score;
                    if (shape.IsCircle) score = depth;
                    else
                    {
                        float ox = MathF.Min(shape.MaxX, tile.MaxX) - MathF.Max(shape.MinX, tile.MinX);
                        float oy = MathF.Min(shape.MaxY, tile.MaxY) - MathF.Max(shape.MinY, tile.MinY);
                        score = ox * oy;
                    }
                    if (!found || score > bestScore)
                    {
                        found = true;
                        bestScore = score;
                        bestTile = tile;
                        bestN = n;
                        bestDepth = depth;
                    }
                }
            }
            return found;
        }

        static bool TouchesTilemap(Tilemap map, in Shape2D shape, out SN.Vector2 normal, out SN.Vector2 point)
        {
            normal = default;
            point = default;
            if (!DeepestTile(map, shape, out var tile, out normal, out _)) return false;
            point = tile.ClosestPoint(shape.Center);
            return true;
        }

        /// <summary>Contacts from the last step that are still touching (within <see cref="ContactSkin"/>) stay alive without penetration.</summary>
        static void KeepAlivePreviousContacts(Collider2D col, float x, float y, int mask, List<Contact2D> contacts)
        {
            if (s_prevCollisions.Count == 0) return;
            var inflated = col.GetShapeAt(x, y).Inflate(ContactSkin);
            int myLayer = col.gameObject?.Layer ?? 0;
            foreach (var kv in s_prevCollisions)
            {
                var rec = kv.Value;
                if (!ReferenceEquals(rec.A, col)) continue;
                if (AlreadyHas(contacts, rec.B, rec.Map)) continue;

                if (rec.Map != null)
                {
                    var map = rec.Map;
                    if (!map.IsActiveAndEnabled) continue;
                    if (!PhysicsLayerMask.PassesCollision(mask, myLayer, map.gameObject?.Layer ?? 0)) continue;
                    if (TouchesTilemap(map, inflated, out var n, out var pt))
                        contacts.Add(new Contact2D { Map = map, Normal = n, Point = pt });
                }
                else if (rec.B is { } other)
                {
                    if (!other.IsActiveAndEnabled || other.IsTrigger) continue;
                    if (!PhysicsLayerMask.PassesCollision(mask, myLayer, other.gameObject?.Layer ?? 0)) continue;
                    var os = other.GetShape();
                    if (Shape2D.Penetration(inflated, os, out var n, out _))
                        contacts.Add(new Contact2D { Other = other, Normal = n, Point = os.ClosestPoint(inflated.Center) });
                }
            }
        }

        static bool AlreadyHas(List<Contact2D> contacts, Collider2D? other, Tilemap? map)
        {
            for (int i = 0; i < contacts.Count; i++)
            {
                if (map != null ? ReferenceEquals(contacts[i].Map, map) : ReferenceEquals(contacts[i].Other, other))
                    return true;
            }
            return false;
        }

        // ─────────────────────────────────────────────────────────────── Contact tracking

        readonly struct PairKey : IEquatable<PairKey>
        {
            readonly object _a, _b;
            public PairKey(object a, object b) { _a = a; _b = b; }
            public bool Involves(object o) => ReferenceEquals(_a, o) || ReferenceEquals(_b, o);
            public bool Equals(PairKey o)
                => (ReferenceEquals(_a, o._a) && ReferenceEquals(_b, o._b))
                || (ReferenceEquals(_a, o._b) && ReferenceEquals(_b, o._a));
            public override bool Equals(object? obj) => obj is PairKey k && Equals(k);
            public override int GetHashCode() => RuntimeHelpers.GetHashCode(_a) ^ RuntimeHelpers.GetHashCode(_b);
        }

        sealed class ContactRecord
        {
            public Collider2D A = null!;
            public Collider2D? B;
            public Tilemap? Map;
            public GameObject GoA = null!;
            public GameObject? GoB;
            public SN.Vector2 Point;
            /// <summary>Points from the other side toward A.</summary>
            public SN.Vector2 Normal;
            public SN.Vector2 VelA, VelB;

            public Collision2D ForA() => new(B, A, GoB, B?.AttachedRigidbody, Map, Point, Normal, VelB - VelA);
            public Collision2D ForB() => new(A, B, GoA, A.AttachedRigidbody, null, Point, -Normal, VelA - VelB);
        }

        sealed class TriggerRecord
        {
            public Collider2D A = null!, B = null!;
        }

        static void RecordCollision(Collider2D col, GameObject go, SN.Vector2 velocity, in Contact2D c)
        {
            object otherKey = (object?)c.Map ?? c.Other!;
            var key = new PairKey(col, otherKey);
            if (s_curCollisions.ContainsKey(key)) return;
            var otherRb = c.Other?.AttachedRigidbody;
            s_curCollisions[key] = new ContactRecord
            {
                A = col,
                B = c.Other,
                Map = c.Map,
                GoA = go,
                GoB = c.Map != null ? c.Map.gameObject : c.Other?.gameObject,
                Point = c.Point,
                Normal = c.Normal,
                VelA = velocity,
                VelB = otherRb != null && otherRb.IsActiveAndEnabled ? otherRb.Velocity : SN.Vector2.Zero,
            };
        }

        static void DetectTriggers()
        {
            s_triggers.Clear();
            for (int i = 0; i < s_colliders.Count; i++)
                if (s_colliders[i].IsTrigger) s_triggers.Add(s_colliders[i]);
            if (s_triggers.Count == 0) return;

            for (int ti = 0; ti < s_triggers.Count; ti++)
            {
                var t = s_triggers[ti];
                var tGo = t.gameObject!;
                var tShape = t.GetShape();
                var tRb = t.AttachedRigidbody;
                for (int ci = 0; ci < s_colliders.Count; ci++)
                {
                    var c = s_colliders[ci];
                    if (ReferenceEquals(c, t) || ReferenceEquals(c.gameObject, tGo)) continue;
                    if (!PassesTriggerLayers(t, tRb, c)) continue;
                    var key = new PairKey(t, c);
                    if (s_curTriggers.ContainsKey(key)) continue;
                    if (!Shape2D.Overlaps(tShape, c.GetShape())) continue;
                    s_curTriggers[key] = new TriggerRecord { A = t, B = c };
                }
            }
        }

        static bool PassesTriggerLayers(Collider2D t, Rigidbody2D? tRb, Collider2D c)
        {
            int lt = t.gameObject?.Layer ?? 0;
            int lc = c.gameObject?.Layer ?? 0;
            if (!PhysicsLayers.GetCollide(lt, lc)) return false;
            if (tRb != null && !PhysicsLayerMask.Includes(tRb.CollisionLayerMask, lc)) return false;
            var cRb = c.AttachedRigidbody;
            if (cRb != null && !PhysicsLayerMask.Includes(cRb.CollisionLayerMask, lt)) return false;
            return true;
        }

        static void DispatchEvents()
        {
            s_dispatching = true;
            try
            {
                s_collisionSnapshot.Clear();
                s_collisionSnapshot.AddRange(s_curCollisions);
                foreach (var (key, rec) in s_collisionSnapshot)
                {
                    var phase = s_prevCollisions.ContainsKey(key) ? ContactPhase.Stay : ContactPhase.Enter;
                    DispatchCollision(rec, phase, requireActive: true);
                }
                s_collisionSnapshot.Clear();
                foreach (var kv in s_prevCollisions)
                    if (!s_curCollisions.ContainsKey(kv.Key)) s_collisionSnapshot.Add(kv);
                foreach (var (_, rec) in s_collisionSnapshot)
                    DispatchCollision(rec, ContactPhase.Exit, requireActive: false);

                s_triggerSnapshot.Clear();
                s_triggerSnapshot.AddRange(s_curTriggers);
                foreach (var (key, rec) in s_triggerSnapshot)
                {
                    var phase = s_prevTriggers.ContainsKey(key) ? ContactPhase.Stay : ContactPhase.Enter;
                    DispatchTrigger(rec, phase, requireActive: true);
                }
                s_triggerSnapshot.Clear();
                foreach (var kv in s_prevTriggers)
                    if (!s_curTriggers.ContainsKey(kv.Key)) s_triggerSnapshot.Add(kv);
                foreach (var (_, rec) in s_triggerSnapshot)
                    DispatchTrigger(rec, ContactPhase.Exit, requireActive: false);
            }
            finally
            {
                s_dispatching = false;
                s_collisionSnapshot.Clear();
                s_triggerSnapshot.Clear();
            }

            (s_prevCollisions, s_curCollisions) = (s_curCollisions, s_prevCollisions);
            s_curCollisions.Clear();
            (s_prevTriggers, s_curTriggers) = (s_curTriggers, s_prevTriggers);
            s_curTriggers.Clear();

            if (s_disabledDuringDispatch.Count > 0)
            {
                var pending = s_disabledDuringDispatch.ToArray();
                s_disabledDuringDispatch.Clear();
                foreach (var c in pending)
                    if (!c.IsActiveAndEnabled) NotifyColliderDisabled(c);
            }
        }

        static void DispatchCollision(ContactRecord rec, ContactPhase phase, bool requireActive)
        {
            TriggerDispatcher.DispatchCollision2D(rec.GoA, rec.ForA(), phase, requireActive);
            if (rec.GoB != null && !ReferenceEquals(rec.GoB, rec.GoA))
                TriggerDispatcher.DispatchCollision2D(rec.GoB, rec.ForB(), phase, requireActive);
        }

        static void DispatchTrigger(TriggerRecord rec, ContactPhase phase, bool requireActive)
        {
            if (rec.A.gameObject is { } ga) TriggerDispatcher.DispatchTrigger2D(ga, rec.B, phase, requireActive);
            if (rec.B.gameObject is { } gb) TriggerDispatcher.DispatchTrigger2D(gb, rec.A, phase, requireActive);
        }

        /// <summary>Raises Exit for every tracked pair involving <paramref name="c"/> (called from <see cref="Collider2D.OnDisable"/>).</summary>
        internal static void NotifyColliderDisabled(Collider2D c)
        {
            if (s_dispatching)
            {
                if (!s_disabledDuringDispatch.Contains(c)) s_disabledDuringDispatch.Add(c);
                return;
            }

            List<ContactRecord>? collisions = null;
            foreach (var kv in s_prevCollisions)
                if (kv.Key.Involves(c)) (collisions ??= new()).Add(kv.Value);
            List<TriggerRecord>? triggers = null;
            foreach (var kv in s_prevTriggers)
                if (kv.Key.Involves(c)) (triggers ??= new()).Add(kv.Value);
            if (collisions == null && triggers == null) return;

            if (collisions != null)
                foreach (var rec in collisions)
                    s_prevCollisions.Remove(new PairKey(rec.A, (object?)rec.Map ?? rec.B!));
            if (triggers != null)
                foreach (var rec in triggers)
                    s_prevTriggers.Remove(new PairKey(rec.A, rec.B));

            s_dispatching = true;
            try
            {
                if (collisions != null)
                    foreach (var rec in collisions) DispatchCollision(rec, ContactPhase.Exit, requireActive: true);
                if (triggers != null)
                    foreach (var rec in triggers) DispatchTrigger(rec, ContactPhase.Exit, requireActive: true);
            }
            finally { s_dispatching = false; }

            if (s_disabledDuringDispatch.Count > 0)
            {
                var pending = s_disabledDuringDispatch.ToArray();
                s_disabledDuringDispatch.Clear();
                foreach (var p in pending)
                    if (!p.IsActiveAndEnabled) NotifyColliderDisabled(p);
            }
        }

        // ─────────────────────────────────────────────────────────────── Queries

        /// <summary>True if any solid collider or tilemap collision tile overlaps the AABB.</summary>
        public static bool OverlapAabb(float minX, float minY, float maxX, float maxY, int layerMask = -1)
            => CheckShape(Shape2D.Box(minX, minY, maxX, maxY), layerMask, QueryTriggerInteraction.Ignore);

        /// <summary>
        /// Casts a ray on the XY plane against box/circle colliders and tilemap collision tiles.
        /// Returns the closest hit; the result converts to <c>false</c> when nothing was hit.
        /// </summary>
        public static RaycastHit2D Raycast(SN.Vector2 origin, SN.Vector2 direction, float distance = float.PositiveInfinity,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            var hits = RaycastAll(origin, direction, distance, layerMask, queryTriggers);
            return hits.Length > 0 ? hits[0] : default;
        }

        /// <summary>All hits along the ray sorted by distance (at most one per collider / tilemap).</summary>
        public static RaycastHit2D[] RaycastAll(SN.Vector2 origin, SN.Vector2 direction, float distance = float.PositiveInfinity,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            float len = direction.Length();
            if (len < 1e-8f || distance < 0f || float.IsNaN(distance)) return Array.Empty<RaycastHit2D>();
            var dir = direction / len;
            var hits = new List<RaycastHit2D>(4);

            foreach (var c in Collider2D.All)
            {
                if (!PassesQuery(c, layerMask, queryTriggers)) continue;
                var shape = c.GetShape();
                if (!shape.Raycast(origin, dir, distance, out float t, out var n)) continue;
                hits.Add(MakeHit(c, null, c.gameObject, origin + dir * t, n, t, distance));
            }

            foreach (var map in Tilemap.All)
            {
                if (map == null || !map.IsActiveAndEnabled) continue;
                if (!PhysicsLayerMask.Includes(layerMask, map.gameObject?.Layer ?? 0)) continue;
                if (RaycastTilemap(map, origin, dir, distance, out float t, out var n))
                    hits.Add(MakeHit(null, map, map.gameObject, origin + dir * t, n, t, distance));
            }

            hits.Sort(static (a, b) => a.distance.CompareTo(b.distance));
            return hits.ToArray();
        }

        static RaycastHit2D MakeHit(Collider2D? c, Tilemap? map, GameObject? go, SN.Vector2 point, SN.Vector2 normal, float t, float maxDist)
            => new()
            {
                collider = c,
                tilemap = map,
                gameObject = go,
                point = point,
                normal = normal,
                distance = t,
                fraction = float.IsInfinity(maxDist) || maxDist <= 0f ? 0f : t / maxDist,
                Hit = true,
            };

        /// <summary>First collider overlapping the box (tilemaps are not colliders; use <see cref="CheckBox"/> or the non-alloc overload).</summary>
        public static Collider2D? OverlapBox(SN.Vector2 center, SN.Vector2 size, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
            => FirstOverlap(BoxShape(center, size), layerMask, queryTriggers);

        public static List<Collider2D> OverlapBoxAll(SN.Vector2 center, SN.Vector2 size, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            var results = new List<Collider2D>();
            CollectOverlaps(BoxShape(center, size), layerMask, queryTriggers, results, null);
            return results;
        }

        /// <summary>Fills <paramref name="results"/> with colliders and optionally <paramref name="tilemaps"/> with tilemaps whose collision tiles overlap. Returns the total count.</summary>
        public static int OverlapBoxNonAlloc(SN.Vector2 center, SN.Vector2 size, List<Collider2D> results, List<Tilemap>? tilemaps = null,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
            => CollectOverlaps(BoxShape(center, size), layerMask, queryTriggers, results, tilemaps);

        /// <summary>True if any collider or tilemap collision tile overlaps the box.</summary>
        public static bool CheckBox(SN.Vector2 center, SN.Vector2 size, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
            => CheckShape(BoxShape(center, size), layerMask, queryTriggers);

        public static Collider2D? OverlapCircle(SN.Vector2 center, float radius, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
            => FirstOverlap(Shape2D.Circle(center.X, center.Y, MathF.Max(0f, radius)), layerMask, queryTriggers);

        public static List<Collider2D> OverlapCircleAll(SN.Vector2 center, float radius, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
        {
            var results = new List<Collider2D>();
            CollectOverlaps(Shape2D.Circle(center.X, center.Y, MathF.Max(0f, radius)), layerMask, queryTriggers, results, null);
            return results;
        }

        public static int OverlapCircleNonAlloc(SN.Vector2 center, float radius, List<Collider2D> results, List<Tilemap>? tilemaps = null,
            int layerMask = -1, QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
            => CollectOverlaps(Shape2D.Circle(center.X, center.Y, MathF.Max(0f, radius)), layerMask, queryTriggers, results, tilemaps);

        /// <summary>True if any collider or tilemap collision tile overlaps the circle.</summary>
        public static bool CheckCircle(SN.Vector2 center, float radius, int layerMask = -1,
            QueryTriggerInteraction queryTriggers = QueryTriggerInteraction.Ignore)
            => CheckShape(Shape2D.Circle(center.X, center.Y, MathF.Max(0f, radius)), layerMask, queryTriggers);

        static Shape2D BoxShape(SN.Vector2 center, SN.Vector2 size)
        {
            float hx = MathF.Abs(size.X) * 0.5f, hy = MathF.Abs(size.Y) * 0.5f;
            return Shape2D.Box(center.X - hx, center.Y - hy, center.X + hx, center.Y + hy);
        }

        static bool PassesQuery(Collider2D? c, int layerMask, QueryTriggerInteraction queryTriggers)
        {
            if (c == null || !c.IsActiveAndEnabled) return false;
            if (c.IsTrigger && queryTriggers == QueryTriggerInteraction.Ignore) return false;
            return PhysicsLayerMask.Includes(layerMask, c.gameObject?.Layer ?? 0);
        }

        static Collider2D? FirstOverlap(in Shape2D shape, int layerMask, QueryTriggerInteraction queryTriggers)
        {
            foreach (var c in Collider2D.All)
            {
                if (!PassesQuery(c, layerMask, queryTriggers)) continue;
                if (Shape2D.Overlaps(shape, c.GetShape())) return c;
            }
            return null;
        }

        static int CollectOverlaps(in Shape2D shape, int layerMask, QueryTriggerInteraction queryTriggers,
            List<Collider2D> results, List<Tilemap>? tilemaps)
        {
            results.Clear();
            tilemaps?.Clear();
            foreach (var c in Collider2D.All)
            {
                if (!PassesQuery(c, layerMask, queryTriggers)) continue;
                if (Shape2D.Overlaps(shape, c.GetShape())) results.Add(c);
            }
            if (tilemaps != null)
            {
                foreach (var map in Tilemap.All)
                {
                    if (map == null || !map.IsActiveAndEnabled) continue;
                    if (!PhysicsLayerMask.Includes(layerMask, map.gameObject?.Layer ?? 0)) continue;
                    if (DeepestTile(map, shape, out _, out _, out _)) tilemaps.Add(map);
                }
            }
            return results.Count + (tilemaps?.Count ?? 0);
        }

        static bool CheckShape(in Shape2D shape, int layerMask, QueryTriggerInteraction queryTriggers)
        {
            foreach (var map in Tilemap.All)
            {
                if (map == null || !map.IsActiveAndEnabled) continue;
                if (!PhysicsLayerMask.Includes(layerMask, map.gameObject?.Layer ?? 0)) continue;
                if (DeepestTile(map, shape, out _, out _, out _)) return true;
            }
            return FirstOverlap(shape, layerMask, queryTriggers) != null;
        }

        /// <summary>Grid traversal (Amanatides–Woo) over the tilemap's Width×Height cells.</summary>
        static bool RaycastTilemap(Tilemap map, SN.Vector2 origin, SN.Vector2 dir, float maxDist, out float hitDist, out SN.Vector2 hitNormal)
        {
            hitDist = 0f;
            hitNormal = default;
            if (map.Width <= 0 || map.Height <= 0) return false;
            var mp = map.Transform.Position;
            float cell = map.CellSize <= 0.001f ? 1f : map.CellSize;
            var gridMin = new SN.Vector2((float)mp.X, (float)mp.Y);
            var grid = Shape2D.Box(gridMin.X, gridMin.Y, gridMin.X + map.Width * cell, gridMin.Y + map.Height * cell);

            float tStart;
            SN.Vector2 normal;
            if (!grid.Raycast(origin, dir, maxDist, out tStart, out normal)) return false;
            bool startedInside = tStart == 0f && normal == -dir;

            var local = (origin + dir * tStart - gridMin) / cell;
            int cx = Math.Clamp((int)MathF.Floor(local.X), 0, map.Width - 1);
            int cy = Math.Clamp((int)MathF.Floor(local.Y), 0, map.Height - 1);

            int stepX = dir.X > 0f ? 1 : (dir.X < 0f ? -1 : 0);
            int stepY = dir.Y > 0f ? 1 : (dir.Y < 0f ? -1 : 0);
            float tDeltaX = stepX != 0 ? 1f / MathF.Abs(dir.X) : float.PositiveInfinity;
            float tDeltaY = stepY != 0 ? 1f / MathF.Abs(dir.Y) : float.PositiveInfinity;
            float tMaxX = stepX > 0 ? (cx + 1 - local.X) / dir.X : stepX < 0 ? (cx - local.X) / dir.X : float.PositiveInfinity;
            float tMaxY = stepY > 0 ? (cy + 1 - local.Y) / dir.Y : stepY < 0 ? (cy - local.Y) / dir.Y : float.PositiveInfinity;
            float tLocal = 0f;

            while (true)
            {
                float tWorld = tStart + tLocal * cell;
                if (tWorld > maxDist) return false;
                if (map.HasCollisionAt(cx, cy))
                {
                    hitDist = tWorld;
                    hitNormal = startedInside && tLocal == 0f ? -dir : normal;
                    return true;
                }

                if (tMaxX < tMaxY)
                {
                    tLocal = tMaxX;
                    tMaxX += tDeltaX;
                    cx += stepX;
                    normal = new SN.Vector2(-stepX, 0f);
                }
                else
                {
                    if (float.IsPositiveInfinity(tMaxY)) return false;
                    tLocal = tMaxY;
                    tMaxY += tDeltaY;
                    cy += stepY;
                    normal = new SN.Vector2(0f, -stepY);
                }
                if (cx < 0 || cy < 0 || cx >= map.Width || cy >= map.Height) return false;
            }
        }
    }
}
