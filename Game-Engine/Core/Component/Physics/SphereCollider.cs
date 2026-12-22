using System;
using SN = System.Numerics;
using CoreVec3 = Game_Engine.Core.Vector3;

namespace Game_Engine.Core.Component
{
    /// Sphere in LOCAL space. The world radius uses the largest absolute lossy-scale axis.
    [ComponentCategory("Physics")]
    public sealed class SphereCollider : Collider
    {
        [Persist] public CoreVec3 Center { get; set; } = new CoreVec3(0, 0, 0);
        [Persist] public float Radius { get; set; } = 0.5f;

        public void GetWorldSphere(out SN.Vector3 center, out float radius)
        {
            var tr = gameObject.Transform;
            center = SN.Vector3.Transform(new SN.Vector3((float)Center.X, (float)Center.Y, (float)Center.Z), tr.LocalToWorldMatrix);
            var s = SN.Vector3.Abs(tr.LossyScale);
            radius = MathF.Max(1e-4f, MathF.Abs(Radius)) * MathF.Max(s.X, MathF.Max(s.Y, s.Z));
        }

        public override AABB GetWorldAABB()
        {
            GetWorldSphere(out var c, out var r);
            var e = new SN.Vector3(r);
            return new AABB(c - e, c + e);
        }

        public override SN.Vector3 ClosestPoint(SN.Vector3 worldPoint)
        {
            GetWorldSphere(out var c, out var r);
            var d = worldPoint - c;
            float len2 = d.LengthSquared();
            if (len2 <= r * r) return worldPoint;
            return c + d * (r / MathF.Sqrt(len2));
        }
    }
}
