#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Physics;

namespace Game_Engine.Core.Component
{
    /// <summary>Axis-aligned 2D box on the XY plane. Used by <see cref="Physics.Physics2D"/>.</summary>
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

        public override void GetWorldAabbAt(float worldX, float worldY, out float minX, out float minY, out float maxX, out float maxY)
        {
            var s = Transform?.Scale ?? new Vector3(1, 1, 1);
            float hw = MathF.Max(0.001f, SizeX * 0.5f * MathF.Abs((float)s.X));
            float hh = MathF.Max(0.001f, SizeY * 0.5f * MathF.Abs((float)s.Y));
            float cx = worldX + OffsetX;
            float cy = worldY + OffsetY;
            minX = cx - hw; maxX = cx + hw;
            minY = cy - hh; maxY = cy + hh;
        }

        internal override Shape2D GetShapeAt(float worldX, float worldY)
        {
            GetWorldAabbAt(worldX, worldY, out float minX, out float minY, out float maxX, out float maxY);
            return Shape2D.Box(minX, minY, maxX, maxY);
        }
    }
}
