#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// <summary>Velocity state of one body while <see cref="Joint2DSolver"/> iterates (angles in radians).</summary>
    internal sealed class SolverBody2D
    {
        public Rigidbody2D? Rb;
        public SN.Vector2 P;
        public float Angle;
        public SN.Vector2 V;
        public float W;
        public float InvMass, InvI;

        public void Load(Rigidbody2D? rb)
        {
            Rb = rb;
            if (rb == null)
            {
                P = default; Angle = 0f; V = default; W = 0f; InvMass = 0f; InvI = 0f;
                return;
            }
            P = rb.Position;
            Angle = rb.Rotation * (MathF.PI / 180f);
            V = rb.Velocity;
            W = rb.AngularVelocity * (MathF.PI / 180f);
            InvMass = rb.InverseMass;
            InvI = rb.InverseInertia;
        }
    }

    /// <summary>Sequential-impulse solver for <see cref="Joint2D"/>s, run by <see cref="Physics2D.Step"/> after velocity integration.</summary>
    internal static class Joint2DSolver
    {
        const int Iterations = 10;

        static readonly Dictionary<Rigidbody2D, SolverBody2D> s_bodies = new(ReferenceEqualityComparer.Instance);
        static readonly List<SolverBody2D> s_pool = new();
        static readonly List<Joint2D> s_active = new();
        static readonly List<Joint2D> s_breaking = new();
        static readonly SolverBody2D s_world = new();

        /// <summary>True when the joint should be solved this step; outputs its two bodies (connected may be null = world).</summary>
        internal static bool TryGetBodies(Joint2D j, out Rigidbody2D body, out Rigidbody2D? connected)
        {
            body = null!;
            connected = null;
            if (j == null || j.IsBroken || !j.IsActiveAndEnabled) return false;
            var a = j.AttachedRigidbody;
            if (a == null || !a.IsActiveAndEnabled) return false;
            var b = j.ConnectedBody;
            if (b != null && (!b.IsActiveAndEnabled || ReferenceEquals(a, b))) return false;
            body = a;
            connected = b;
            return true;
        }

        public static void Solve(float dt)
        {
            if (Joint2D.All.Count == 0) return;
            s_active.Clear();
            s_bodies.Clear();
            int used = 0;
            s_world.Load(null);

            foreach (var j in Joint2D.All)
            {
                if (!TryGetBodies(j, out var ra, out var rb)) continue;
                var a = Get(ra, ref used);
                var b = rb != null ? Get(rb, ref used) : s_world;
                if (a.InvMass == 0f && a.InvI == 0f && b.InvMass == 0f && b.InvI == 0f) continue;
                j.Prepare(a, b, dt);
                s_active.Add(j);
            }
            if (s_active.Count == 0) return;

            for (int it = 0; it < Iterations; it++)
                for (int i = 0; i < s_active.Count; i++)
                    s_active[i].SolveVelocity(dt);

            foreach (var (rb, s) in s_bodies)
            {
                if (rb.IsKinematic) continue;
                rb.Velocity = s.V;
                if (!rb.FreezeRotation) rb.AngularVelocity = s.W * (180f / MathF.PI);
            }

            s_breaking.Clear();
            for (int i = 0; i < s_active.Count; i++)
            {
                var j = s_active[i];
                j.StoreReaction(dt);
                if (j.ExceedsBreakLimits) s_breaking.Add(j);
            }
            for (int i = 0; i < s_breaking.Count; i++)
                s_breaking[i].Break();
            s_breaking.Clear();
            s_active.Clear();
        }

        static SolverBody2D Get(Rigidbody2D rb, ref int used)
        {
            if (s_bodies.TryGetValue(rb, out var s)) return s;
            if (used == s_pool.Count) s_pool.Add(new SolverBody2D());
            s = s_pool[used++];
            s.Load(rb);
            s_bodies[rb] = s;
            return s;
        }
    }
}
