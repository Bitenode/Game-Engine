#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Physics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Circle on the XY plane. World radius is <see cref="Radius"/> times the larger of |scale.X| and |scale.Y|.
    /// Resolved by <see cref="Physics2D"/> against boxes, circles and tilemap collision tiles.
    /// </summary>
    [ComponentCategory("2D")]
    public sealed class CircleCollider2D : Collider2D
    {
        [Persist] public float Radius { get; set; } = 0.5f;

        /// <summary>Radius after transform scale.</summary>
        public float WorldRadius
        {
            get
            {
                var s = Transform?.Scale ?? new Vector3(1, 1, 1);
                float scale = MathF.Max(MathF.Abs((float)s.X), MathF.Abs((float)s.Y));
                return MathF.Max(0.001f, Radius * scale);
            }
        }

        public override void GetWorldAabbAt(float worldX, float worldY, out float minX, out float minY, out float maxX, out float maxY)
        {
            float r = WorldRadius;
            float cx = worldX + OffsetX;
            float cy = worldY + OffsetY;
            minX = cx - r; maxX = cx + r;
            minY = cy - r; maxY = cy + r;
        }

        internal override Shape2D GetShapeAt(float worldX, float worldY)
            => Shape2D.Circle(worldX + OffsetX, worldY + OffsetY, WorldRadius);
    }
}
