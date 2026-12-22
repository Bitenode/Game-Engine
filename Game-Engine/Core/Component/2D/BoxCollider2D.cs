#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// 2D box on the XY plane. Follows the world Z rotation: at multiples of 90° it is an axis-aligned box,
    /// otherwise an oriented box resolved with SAT. Used by <see cref="Physics.Physics2D"/>.
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class BoxCollider2D : Collider2D
    {
        [Persist] public float SizeX { get; set; } = 1f;
        [Persist] public float SizeY { get; set; } = 1f;

        static readonly List<BoxCollider2D> s_all = new(32);

        /// <summary>Enabled box colliders only. Use <see cref="Collider2D.All"/> for every 2D shape.</summary>
        public static new IReadOnlyList<BoxCollider2D> All => s_all;

        public override void OnEnable()
        {
            base.OnEnable();
            if (!s_all.Contains(this)) s_all.Add(this);
        }

        public override void OnDisable()
        {
            s_all.Remove(this);
            base.OnDisable();
        }

        void HalfExtents(in Pose2D pose, out float hw, out float hh)
        {
            hw = MathF.Max(0.001f, SizeX * 0.5f * pose.Scale.X);
            hh = MathF.Max(0.001f, SizeY * 0.5f * pose.Scale.Y);
        }

        internal override Shape2D BuildShape(in Pose2D pose)
        {
            HalfExtents(pose, out float hw, out float hh);
            var offset = new SN.Vector2(OffsetX, OffsetY);
            if (pose.IsAxisAligned)
            {
                var c = pose.TransformPoint(offset);
                if (MathF.Abs(pose.Cos) < 1e-4f) (hw, hh) = (hh, hw);
                return Shape2D.Box(c.X - hw, c.Y - hh, c.X + hw, c.Y + hh);
            }
            Span<SN.Vector2> local = stackalloc SN.Vector2[4];
            local[0] = offset + new SN.Vector2(-hw, -hh);
            local[1] = offset + new SN.Vector2(hw, -hh);
            local[2] = offset + new SN.Vector2(hw, hh);
            local[3] = offset + new SN.Vector2(-hw, hh);
            return Shape2D.Polygon(ToWorld(pose, local));
        }

        internal override float UnitInertia()
        {
            var pose = GetPose();
            HalfExtents(pose, out float hw, out float hh);
            return (hw * hw + hh * hh) / 3f + OffsetX * OffsetX + OffsetY * OffsetY;
        }
    }
}
