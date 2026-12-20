#nullable enable
using System.Collections.Generic;
using Game_Engine.Core;

namespace Game_Engine.Core.Component
{
    /// <summary>Axis-aligned 2D box on the XY plane. Used by <see cref="Physics.Physics2D"/>.</summary>
    [ComponentCategory("2D")]
    public sealed class BoxCollider2D : Behavior
    {
        [Persist] public float OffsetX { get; set; }
        [Persist] public float OffsetY { get; set; }
        [Persist] public float SizeX { get; set; } = 1f;
        [Persist] public float SizeY { get; set; } = 1f;
        [Persist] public bool IsTrigger { get; set; }

        static readonly List<BoxCollider2D> s_all = new(32);
        public static IReadOnlyList<BoxCollider2D> All => s_all;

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

        public void GetWorldAabb(out float minX, out float minY, out float maxX, out float maxY)
        {
            var p = Transform?.Position ?? default;
            GetWorldAabbAt((float)p.X, (float)p.Y, out minX, out minY, out maxX, out maxY);
        }

        public void GetWorldAabbAt(float worldX, float worldY, out float minX, out float minY, out float maxX, out float maxY)
        {
            var s = Transform?.Scale ?? new Vector3(1, 1, 1);
            float hw = MathF.Max(0.001f, SizeX * 0.5f * MathF.Abs((float)s.X));
            float hh = MathF.Max(0.001f, SizeY * 0.5f * MathF.Abs((float)s.Y));
            float cx = worldX + OffsetX;
            float cy = worldY + OffsetY;
            minX = cx - hw; maxX = cx + hw;
            minY = cy - hh; maxY = cy + hh;
        }
    }
}
