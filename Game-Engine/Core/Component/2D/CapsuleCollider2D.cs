#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    public enum CapsuleDirection2D
    {
        Vertical,
        Horizontal,
    }

    /// <summary>
    /// Capsule on the XY plane: <see cref="SizeX"/>×<see cref="SizeY"/> box with fully rounded ends along
    /// <see cref="Direction"/>. Scales with the transform and rotates with its world Z angle.
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class CapsuleCollider2D : Collider2D
    {
        [Persist] public float SizeX { get; set; } = 0.5f;
        [Persist] public float SizeY { get; set; } = 1f;
        [Persist] public CapsuleDirection2D Direction { get; set; } = CapsuleDirection2D.Vertical;

        void Extents(in Pose2D pose, out float hw, out float hh)
        {
            hw = MathF.Max(0.001f, SizeX * 0.5f * pose.Scale.X);
            hh = MathF.Max(0.001f, SizeY * 0.5f * pose.Scale.Y);
        }

        internal override Shape2D BuildShape(in Pose2D pose)
        {
            Extents(pose, out float hw, out float hh);
            var offset = new SN.Vector2(OffsetX, OffsetY);
            float r;
            SN.Vector2 half;
            if (Direction == CapsuleDirection2D.Vertical)
            {
                r = hw;
                half = new SN.Vector2(0f, MathF.Max(0f, hh - r));
            }
            else
            {
                r = hh;
                half = new SN.Vector2(MathF.Max(0f, hw - r), 0f);
            }
            Span<SN.Vector2> local = stackalloc SN.Vector2[2];
            local[0] = offset - half;
            local[1] = offset + half;
            return Shape2D.Polygon(ToWorld(pose, local), r);
        }

        internal override float UnitInertia()
        {
            Extents(GetPose(), out float hw, out float hh);
            return (hw * hw + hh * hh) / 3f + OffsetX * OffsetX + OffsetY * OffsetY;
        }
    }
}
