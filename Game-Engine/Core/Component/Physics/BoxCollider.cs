using System;
using Game_Engine.Core.Physics;
using SN = System.Numerics;
using CoreVec3 = Game_Engine.Core.Vector3;

namespace Game_Engine.Core.Component
{
    /// Box in LOCAL space (Center/Size), oriented by the GameObject's world rotation and scaled by its lossy scale.
    [ComponentCategory("Physics")]
    public sealed class BoxCollider : Collider
    {
        [Persist] public CoreVec3 Center { get; set; } = new CoreVec3(0, 0, 0);
        [Persist] public CoreVec3 Size { get; set; } = new CoreVec3(1, 1, 1);

        /// <summary>World-space oriented box: local Center through the world matrix, Size*0.5 scaled per axis, world rotation.</summary>
        public OrientedBox GetWorldBox()
        {
            var tr = gameObject.Transform;
            var W = tr.LocalToWorldMatrix;
            var c = SN.Vector3.Transform(new SN.Vector3((float)Center.X, (float)Center.Y, (float)Center.Z), W);
            var half = new SN.Vector3(
                (float)Math.Max(1e-6, Math.Abs(Size.X)),
                (float)Math.Max(1e-6, Math.Abs(Size.Y)),
                (float)Math.Max(1e-6, Math.Abs(Size.Z))) * 0.5f;
            return new OrientedBox(c, half * tr.LossyScale, tr.WorldRotation);
        }

        public override AABB GetWorldAABB()
        {
            GetWorldBox().GetAabb(out var min, out var max);
            return new AABB(min, max);
        }

        public override SN.Vector3 ClosestPoint(SN.Vector3 worldPoint) => GetWorldBox().ClosestPoint(worldPoint);
    }
}
