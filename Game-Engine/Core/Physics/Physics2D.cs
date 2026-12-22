#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// <summary>
    /// XY-plane physics for <see cref="Rigidbody2D"/>, every <see cref="Collider2D"/> shape, <see cref="Joint2D"/>s
    /// and <see cref="Tilemap"/> collision tiles. <see cref="Step"/> is the single per-fixed-step entry point:
    /// integrate velocities → solve joints → move and resolve each body (impulses with friction/bounciness, mass-split
    /// correction between dynamic bodies) → detect trigger overlaps → raise Enter/Stay/Exit callbacks on both GameObjects.
    /// Honors <see cref="Time.IsFrozen"/>, GameObject layers, body masks and the physics collision matrix.
    /// </summary>
    public static class Physics2D
    {
        public static SN.Vector2 Gravity { get; set; } = new SN.Vector2(0f, -18f);

        /// <summary>Contacts approaching slower than this (u/s) do not bounce, so resting bodies settle.</summary>
        public static float BounceThreshold { get; set; } = 1f;

        /// <summary>A contact from the previous step stays alive (OnCollisionStay2D) while the shapes are within this gap.</summary>
        const float ContactSkin = 0.01f;
        const int MaxTileIterations = 8;
        const float Deg2Rad = MathF.PI / 180f;
        const float Rad2Deg = 180f / MathF.PI;

        static readonly List<Rigidbody2D> s_bodies = new(16);
        static readonly List<Collider2D> s_colliders = new(32);
        static readonly List<Collider2D> s_triggers = new(8);
        static readonly List<Contact2D> s_contactScratch = new(8);
        static readonly HashSet<PairKey> s_jointIgnoredPairs = new();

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
                IntegrateVelocity(s_bodies[i], dt);

            Joint2DSolver.Solve(dt);
            CollectJointIgnoredPairs();

            for (int i = 0; i < s_bodies.Count; i++)
                MoveAndResolve(s_bodies[i], dt);

            DetectTriggers();
            DispatchEvents();
        }

        /// <summary>Move a kinematic/transform-driven collider and resolve collisions. Returns the final world XY.</summary>
        public static SN.Vector2 MoveAndSlide(Collider2D self, SN.Vector2 delta, int collisionMask = -1)
        {
            if (self?.gameObject == null) return SN.Vector2.Zero;
            var t = self.gameObject.Transform;
            var p = t.WorldPosition;
            float x = p.X + delta.X;
            float y = p.Y + delta.Y;
            ResolveBody(self, ref x, ref y, collisionMask, null, null);
            SetWorldXY(t, x, y);
            return new SN.Vector2(x, y);
        }

        /// <summary>Sets the world XY of <paramref name="t"/>; root objects keep their exact (double) Z.</summary>
        internal static void SetWorldXY(Transform t, float x, float y)
        {
            if (t.Parent == null)
            {
                var p = t.Position;
                t.Position = new Vector3(x, y, p.Z);
                return;
            }
            var w = t.WorldPosition;
            t.WorldPosition = new SN.Vector3(x, y, w.Z);
        }

        static Collider2D? SimulatedCollider(Rigidbody2D body)
        {
            if (body.gameObject == null) return null;
            var col = body.Collider;
            return col != null && col.IsActiveAndEnabled ? col : null;
        }

        static void IntegrateVelocity(Rigidbody2D body, float dt)
        {
            if (SimulatedCollider(body) == null) return;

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

                if (!body.FreezeRotation)
                {
                    float invI = 1f / body.Inertia;
                    float w = body.AngularVelocity * Deg2Rad;
                    w += body.PendingTorque * invI * dt + body.PendingAngularImpulse * invI;
                    w *= 1f - Math.Clamp(body.AngularDrag, 0f, 1f) * dt;
                    body.AngularVelocity = w * Rad2Deg;
                }
            }
            body.PendingForce = SN.Vector2.Zero;
            body.PendingImpulse = SN.Vector2.Zero;
            body.PendingTorque = 0f;
            body.PendingAngularImpulse = 0f;
            body.StepVelocity = body.Velocity;
        }

        static void MoveAndResolve(Rigidbody2D body, float dt)
        {
            var col = SimulatedCollider(body);
            if (col == null) return;
            var go = body.gameObject!;
            var t = go.Transform;

            if (!body.FreezeRotation && body.AngularVelocity != 0f)
                Rigidbody2D.SetWorldAngle(t, body.Rotation + body.AngularVelocity * dt);

            var preVelocity = body.StepVelocity;
            var p = t.WorldPosition;
            float x = p.X + body.VelocityX * dt;
            float y = p.Y + body.VelocityY * dt;

            body.IsGrounded = false;
            body.IsTouchingCeiling = false;
            body.IsTouchingWall = false;

            if (!col.IsTrigger)
            {
                s_contactScratch.Clear();
                ResolveBody(col, ref x, ref y, body.CollisionLayerMask, s_contactScratch, body);
                KeepAlivePreviousContacts(col, x, y, body.CollisionLayerMask, s_contactScratch, body);

                for (int i = 0; i < s_contactScratch.Count; i++)
                {
                    var n = s_contactScratch[i].Normal;
                    if (n.Y > 0.5f) body.IsGrounded = true;
                    else if (n.Y < -0.5f) body.IsTouchingCeiling = true;
                    if (MathF.Abs(n.X) > 0.5f) body.IsTouchingWall = true;
                    RecordCollision(col, go, preVelocity, s_contactScratch[i]);
                }

                var pivot = new SN.Vector2(x, y);
                for (int i = 0; i < s_contactScratch.Count; i++)
                    ApplyContactImpulse(body, col, pivot, s_contactScratch[i]);
            }

            SetWorldXY(t, x, y);
        }

        static void CollectJointIgnoredPairs()
        {
            s_jointIgnoredPairs.Clear();
            foreach (var j in Joint2D.All)
            {
                if (j.EnableCollision || !Joint2DSolver.TryGetBodies(j, out var a, out var b) || b == null) continue;
                if (a.gameObject is { } ga && b.gameObject is { } gb)
                    s_jointIgnoredPairs.Add(new PairKey(ga, gb));
            }
        }

        static bool IgnoredByJoint(GameObject? a, GameObject? b)
            => s_jointIgnoredPairs.Count > 0 && a != null && b != null && s_jointIgnoredPairs.Contains(new PairKey(a, b));

        // ─────────────────────────────────────────────────────────────── Contact response

        static float Cross(SN.Vector2 a, SN.Vector2 b) => a.X * b.Y - a.Y * b.X;
        static SN.Vector2 Perp(float w, SN.Vector2 r) => new(-w * r.Y, w * r.X);

        /// <summary>
        /// Removes the approaching normal velocity (with restitution) and applies Coulomb friction. Static/kinematic
        /// contacts only change this body; dynamic pairs exchange momentum by inverse mass (and inertia when rotating).
        /// </summary>
        static void ApplyContactImpulse(Rigidbody2D body, Collider2D col, SN.Vector2 pivot, in Contact2D c)
        {
            var n = c.Normal;
            var otherMat = c.Other != null ? c.Other.Material : PhysicsMaterial2D.On(c.Map?.gameObject);
            PhysicsMaterial2D.Combine(col.Material, otherMat, out float mu, out float e);

            var vA = body.Velocity;
            float wA = body.AngularVelocity * Deg2Rad;
            var rA = c.Point - pivot;
            float invMA = body.InverseMass, invIA = body.InverseInertia;

            var other = c.OtherBody;
            SN.Vector2 vB = default, rB = default;
            float wB = 0f, invMB = 0f, invIB = 0f;
            if (other != null)
            {
                vB = other.Velocity;
                wB = other.AngularVelocity * Deg2Rad;
                rB = c.Point - other.Position;
                invMB = other.InverseMass;
                invIB = other.InverseInertia;
            }

            var vrel = vA + Perp(wA, rA) - vB - Perp(wB, rB);
            float vn = SN.Vector2.Dot(vrel, n);
            if (vn >= 0f) return;
            float bounce = -vn > BounceThreshold ? e : 0f;

            if (other == null && invIA == 0f)
            {
                // Static contact without rotation: direct velocity change (kinematic bodies too). With no material
                // this is exactly the legacy "remove the normal component" rule.
                var v = vA - (1f + bounce) * vn * n;
                if (mu > 0f)
                {
                    var vt = v - SN.Vector2.Dot(v, n) * n;
                    float vtl = vt.Length();
                    if (vtl > 1e-6f) v -= vt / vtl * MathF.Min(vtl, mu * (1f + bounce) * -vn);
                }
                body.Velocity = v;
                return;
            }

            float rnA = Cross(rA, n), rnB = Cross(rB, n);
            float k = invMA + invMB + invIA * rnA * rnA + invIB * rnB * rnB;
            if (k <= 1e-12f) return;
            float j = -(1f + bounce) * vn / k;
            vA += n * (j * invMA);
            wA += invIA * rnA * j;
            vB -= n * (j * invMB);
            wB -= invIB * rnB * j;

            if (mu > 0f)
            {
                vrel = vA + Perp(wA, rA) - vB - Perp(wB, rB);
                var vt = vrel - SN.Vector2.Dot(vrel, n) * n;
                float vtl = vt.Length();
                if (vtl > 1e-6f)
                {
                    var tan = vt / vtl;
                    float rtA = Cross(rA, tan), rtB = Cross(rB, tan);
                    float kt = invMA + invMB + invIA * rtA * rtA + invIB * rtB * rtB;
                    if (kt > 1e-12f)
                    {
                        float jt = MathF.Max(-vtl / kt, -mu * j);
                        vA += tan * (jt * invMA);
                        wA += invIA * rtA * jt;
                        vB -= tan * (jt * invMB);
                        wB -= invIB * rtB * jt;
                    }
                }
            }

            body.Velocity = vA;
            if (invIA > 0f) body.AngularVelocity = wA * Rad2Deg;
            if (other != null)
            {
                other.Velocity = vB;
                if (invIB > 0f) other.AngularVelocity = wB * Rad2Deg;
            }
        }

        // ─────────────────────────────────────────────────────────────── Resolution

        struct Contact2D
        {
            public Collider2D? Other;
            /// <summary>Set when the other side is a dynamic body that shares the response (mass-based).</summary>
            public Rigidbody2D? OtherBody;
            public Tilemap? Map;
            public SN.Vector2 Normal;
            public SN.Vector2 Point;
        }

        /// <summary>The other collider's body when both sides are dynamic and it is that body's simulated collider.</summary>
        static Rigidbody2D? DynamicPartner(Rigidbody2D? self, Collider2D other)
        {
            if (self == null || self.IsKinematic) return null;
            var rb = other.AttachedRigidbody;
            if (rb == null || ReferenceEquals(rb, self) || !rb.IsDynamic) return null;
            return ReferenceEquals(rb.Collider, other) ? rb : null;
        }

        static void ResolveBody(Collider2D self, ref float x, ref float y, int mask, List<Contact2D>? contacts, Rigidbody2D? body)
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
                if (IgnoredByJoint(selfGo, other.gameObject)) continue;

                var os = other.GetShape();
                var partner = DynamicPartner(body, other);
                int iterations = os.Kind == Shape2DKind.Chain ? MaxTileIterations : 1;
                for (int iter = 0; iter < iterations; iter++)
                {
                    if (!Shape2D.Penetration(shape, os, out var n, out float depth)) break;
                    if (partner != null)
                    {
                        float invA = body!.InverseMass, invB = partner.InverseMass;
                        float share = invA / (invA + invB);
                        x += n.X * depth * share;
                        y += n.Y * depth * share;
                        var pt = partner.Transform;
                        var op = pt.WorldPosition;
                        float pushB = depth * (1f - share);
                        SetWorldXY(pt, op.X - n.X * pushB, op.Y - n.Y * pushB);
                        os = other.GetShape();
                    }
                    else
                    {
                        x += n.X * depth;
                        y += n.Y * depth;
                    }
                    shape = self.GetShapeAt(x, y);
                    contacts?.Add(new Contact2D { Other = other, OtherBody = partner, Normal = n, Point = os.ClosestPoint(shape.SupportPoint(-n)) });
                }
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
                contacts?.Add(new Contact2D { Map = map, Normal = n, Point = tile.ClosestPoint(shape.SupportPoint(-n)) });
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
            point = tile.ClosestPoint(shape.SupportPoint(-normal));
            return true;
        }

        /// <summary>Contacts from the last step that are still touching (within <see cref="ContactSkin"/>) stay alive without penetration.</summary>
        static void KeepAlivePreviousContacts(Collider2D col, float x, float y, int mask, List<Contact2D> contacts, Rigidbody2D? body)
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
                    if (IgnoredByJoint(col.gameObject, other.gameObject)) continue;
                    var os = other.GetShape();
                    if (Shape2D.Penetration(inflated, os, out var n, out _))
                        contacts.Add(new Contact2D
                        {
                            Other = other,
                            OtherBody = DynamicPartner(body, other),
                            Normal = n,
                            Point = os.ClosestPoint(inflated.SupportPoint(-n)),
                        });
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
        /// Casts a ray on the XY plane against every 2D collider shape (rotated boxes, polygons, capsules, edges
        /// included) and tilemap collision tiles.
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
