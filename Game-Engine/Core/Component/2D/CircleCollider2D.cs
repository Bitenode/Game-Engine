#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Circle on the XY plane. World radius is <see cref="Radius"/> times the larger of the world |scale.X| and |scale.Y|.
    /// Resolved by <see cref="Physics2D"/> against every 2D shape and tilemap collision tiles.
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class CircleCollider2D : Collider2D
    {
        [Persist] public float Radius { get; set; } = 0.5f;

        /// <summary>Radius after transform scale.</summary>
        public float WorldRadius => RadiusFor(GetPose());

        float RadiusFor(in Pose2D pose)
            => MathF.Max(0.001f, Radius * MathF.Max(pose.Scale.X, pose.Scale.Y));

        internal override Shape2D BuildShape(in Pose2D pose)
        {
            var c = pose.TransformPoint(new SN.Vector2(OffsetX, OffsetY));
            return Shape2D.Circle(c.X, c.Y, RadiusFor(pose));
        }

        internal override float UnitInertia()
        {
            float r = WorldRadius;
            return 0.5f * r * r + OffsetX * OffsetX + OffsetY * OffsetY;
        }
    }
}
