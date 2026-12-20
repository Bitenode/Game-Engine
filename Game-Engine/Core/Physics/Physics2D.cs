#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// <summary>
    /// Simple XY-plane physics: <see cref="Rigidbody2D"/> integration, AABB vs AABB,
    /// and <see cref="Tilemap"/> collision tiles. Honors <see cref="Time"/> pause/timeScale
    /// (caller should skip when <see cref="Time.IsFrozen"/>), GameObject layers, and the
    /// physics collision matrix.
    /// </summary>
    public static class Physics2D
    {
        static readonly List<BoxCollider2D> s_colliders = new(32);
        static readonly List<Rigidbody2D> s_bodies = new(16);

        public static SN.Vector2 Gravity { get; set; } = new SN.Vector2(0f, -18f);

        public static void Step(float dt)
        {
            if (dt <= 0f || Game_Engine.Core.Time.IsFrozen) return;

            s_colliders.Clear();
            s_bodies.Clear();
            foreach (var c in BoxCollider2D.All)
            {
                if (c != null && c.IsActiveAndEnabled)
                    s_colliders.Add(c);
            }
            foreach (var b in Rigidbody2D.All)
            {
                if (b != null && b.IsActiveAndEnabled)
                    s_bodies.Add(b);
            }

            for (int i = 0; i < s_bodies.Count; i++)
                Integrate(s_bodies[i], dt);
        }

        /// <summary>Move a kinematic/transform-driven body and resolve collisions. Returns the final world XY.</summary>
        public static SN.Vector2 MoveAndSlide(BoxCollider2D self, SN.Vector2 delta, int collisionMask = -1)
        {
            if (self?.gameObject == null) return SN.Vector2.Zero;
            var p = self.gameObject.Transform.Position;
            float x = (float)p.X + delta.X;
            float y = (float)p.Y + delta.Y;
            ResolveBody(self, ref x, ref y, collisionMask, out _, out _);
            self.gameObject.Transform.Position = new Vector3(x, y, p.Z);
            return new SN.Vector2(x, y);
        }

        public static bool OverlapAabb(float minX, float minY, float maxX, float maxY, int layerMask = -1)
        {
            foreach (var map in Tilemap.All)
            {
                if (map == null || !map.IsActiveAndEnabled) continue;
                if (map.gameObject != null && !PhysicsLayerMask.Includes(layerMask, map.gameObject.Layer))
                    continue;
                if (map.CheckCollision(minX, minY, maxX, maxY))
                    return true;
            }

            foreach (var c in BoxCollider2D.All)
            {
                if (c == null || !c.IsActiveAndEnabled || c.IsTrigger) continue;
                if (c.gameObject != null && !PhysicsLayerMask.Includes(layerMask, c.gameObject.Layer))
                    continue;
                c.GetWorldAabb(out float a0, out float b0, out float a1, out float b1);
                if (maxX > a0 && minX < a1 && maxY > b0 && minY < b1)
                    return true;
            }
            return false;
        }

        static void Integrate(Rigidbody2D body, float dt)
        {
            if (body.gameObject == null) return;
            BoxCollider2D? col = null;
            foreach (var c in body.gameObject.Behaviors)
                if (c is BoxCollider2D b) { col = b; break; }
            if (col == null || !col.IsActiveAndEnabled) return;

            var p = body.gameObject.Transform.Position;
            float x = (float)p.X;
            float y = (float)p.Y;

            if (!body.IsKinematic)
            {
                if (body.UseGravity)
                {
                    body.VelocityX += Gravity.X * body.GravityScale * dt;
                    body.VelocityY += Gravity.Y * body.GravityScale * dt;
                }
                float drag = Math.Clamp(body.Drag, 0f, 1f);
                body.VelocityX *= 1f - drag * dt;
                body.VelocityY *= 1f - drag * dt;
            }

            x += body.VelocityX * dt;
            y += body.VelocityY * dt;

            bool grounded = false;
            ResolveBody(col, ref x, ref y, body.CollisionLayerMask, out grounded, out var hitNormalY);
            if (grounded && body.VelocityY < 0f) body.VelocityY = 0f;
            if (hitNormalY > 0.5f) body.IsGrounded = true;
            else body.IsGrounded = grounded;

            body.gameObject.Transform.Position = new Vector3(x, y, p.Z);
        }

        static void ResolveBody(BoxCollider2D self, ref float x, ref float y, int mask, out bool grounded, out float hitNormalY)
        {
            grounded = false;
            hitNormalY = 0f;
            self.GetWorldAabbAt(x, y, out float minX, out float minY, out float maxX, out float maxY);
            int myLayer = self.gameObject?.Layer ?? 0;

            // Tilemaps
            foreach (var map in Tilemap.All)
            {
                if (map == null || !map.IsActiveAndEnabled) continue;
                int otherLayer = map.gameObject?.Layer ?? 0;
                if (!PhysicsLayerMask.PassesCollision(mask, myLayer, otherLayer)) continue;
                ResolveAgainstTilemap(self, map, ref x, ref y, ref minX, ref minY, ref maxX, ref maxY, ref grounded, ref hitNormalY);
            }

            // Other 2D boxes
            foreach (var other in BoxCollider2D.All)
            {
                if (other == null || other == self || !other.IsActiveAndEnabled || other.IsTrigger) continue;
                int otherLayer = other.gameObject?.Layer ?? 0;
                if (!PhysicsLayerMask.PassesCollision(mask, myLayer, otherLayer)) continue;
                other.GetWorldAabb(out float oMinX, out float oMinY, out float oMaxX, out float oMaxY);
                if (!(maxX > oMinX && minX < oMaxX && maxY > oMinY && minY < oMaxY)) continue;

                float overlapL = maxX - oMinX;
                float overlapR = oMaxX - minX;
                float overlapB = maxY - oMinY;
                float overlapT = oMaxY - minY;
                float minOverlap = Math.Min(Math.Min(overlapL, overlapR), Math.Min(overlapB, overlapT));
                if (minOverlap == overlapT)
                {
                    y += overlapT;
                    grounded = true;
                    hitNormalY = 1f;
                }
                else if (minOverlap == overlapB)
                {
                    y -= overlapB;
                    hitNormalY = -1f;
                }
                else if (minOverlap == overlapL)
                    x -= overlapL;
                else
                    x += overlapR;

                self.GetWorldAabbAt(x, y, out minX, out minY, out maxX, out maxY);
            }
        }

        static void ResolveAgainstTilemap(BoxCollider2D self, Tilemap map, ref float x, ref float y,
            ref float minX, ref float minY, ref float maxX, ref float maxY,
            ref bool grounded, ref float hitNormalY)
        {
            var origin = map.Transform.Position;
            float cell = map.CellSize <= 0.001f ? 1f : map.CellSize;
            var (gMinX, gMinY) = map.WorldToGrid(minX, minY);
            var (gMaxX, gMaxY) = map.WorldToGrid(maxX - 1e-4f, maxY - 1e-4f);

            for (int gy = gMinY; gy <= gMaxY; gy++)
            {
                for (int gx = gMinX; gx <= gMaxX; gx++)
                {
                    if (!map.HasCollisionAt(gx, gy)) continue;
                    float tMinX = (float)origin.X + gx * cell;
                    float tMinY = (float)origin.Y + gy * cell;
                    float tMaxX = tMinX + cell;
                    float tMaxY = tMinY + cell;
                    if (!(maxX > tMinX && minX < tMaxX && maxY > tMinY && minY < tMaxY))
                        continue;

                    float overlapL = maxX - tMinX;
                    float overlapR = tMaxX - minX;
                    float overlapB = maxY - tMinY;
                    float overlapT = tMaxY - minY;
                    float minOverlap = Math.Min(Math.Min(overlapL, overlapR), Math.Min(overlapB, overlapT));
                    if (minOverlap == overlapT)
                    {
                        y += overlapT;
                        grounded = true;
                        hitNormalY = 1f;
                    }
                    else if (minOverlap == overlapB)
                    {
                        y -= overlapB;
                        hitNormalY = -1f;
                    }
                    else if (minOverlap == overlapL)
                        x -= overlapL;
                    else
                        x += overlapR;

                    self.GetWorldAabbAt(x, y, out minX, out minY, out maxX, out maxY);
                }
            }
        }
    }
}
