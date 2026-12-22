#nullable enable
using System;
using System.Numerics;

namespace Game_Engine.Core.Component.UI
{
    public enum UIGridConstraint { Flexible, FixedColumnCount, FixedRowCount }

    public enum UIGridCorner { UpperLeft, UpperRight, LowerLeft, LowerRight }

    /// <summary>
    /// Places child <see cref="RectTransform"/>s in a grid of equal cells. Flexible fits as many columns as the
    /// rect is wide; Fixed Column / Row Count uses <see cref="ConstraintCount"/>.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class UIGridLayoutGroup : Behavior
    {
        [Persist] public float CellWidth { get; set; } = 100f;
        [Persist] public float CellHeight { get; set; } = 100f;
        [Persist] public float SpacingX { get; set; } = 8f;
        [Persist] public float SpacingY { get; set; } = 8f;
        [Persist] public float Padding { get; set; } = 8f;
        [Persist] public UIGridConstraint Constraint { get; set; } = UIGridConstraint.Flexible;
        [Persist] public int ConstraintCount { get; set; } = 2;
        [Persist] public UIGridCorner StartCorner { get; set; } = UIGridCorner.UpperLeft;
        /// <summary>Horizontal fills a row before starting the next; Vertical fills a column first.</summary>
        [Persist] public UILayoutAxis StartAxis { get; set; } = UILayoutAxis.Horizontal;

        public override void LateUpdate() => ApplyLayout();

        public override void OnEnable()
        {
            base.OnEnable();
            ApplyLayout();
        }

        /// <summary>Columns and rows used for <paramref name="childCount"/> cells in a rect <paramref name="width"/> wide.</summary>
        public (int Columns, int Rows) GetGridSize(int childCount, float width)
        {
            int n = Math.Max(0, childCount);
            int cols, rows;
            switch (Constraint)
            {
                case UIGridConstraint.FixedColumnCount:
                    cols = Math.Max(1, ConstraintCount);
                    rows = Math.Max(1, (n + cols - 1) / cols);
                    break;
                case UIGridConstraint.FixedRowCount:
                    rows = Math.Max(1, ConstraintCount);
                    cols = Math.Max(1, (n + rows - 1) / rows);
                    break;
                default:
                    float inner = width - Padding * 2f + SpacingX;
                    cols = Math.Max(1, (int)MathF.Floor(inner / Math.Max(1f, CellWidth + SpacingX)));
                    if (n > 0) cols = Math.Min(cols, n);
                    rows = Math.Max(1, (n + cols - 1) / cols);
                    break;
            }
            if (n == 0) rows = cols = 0;
            return (cols, rows);
        }

        /// <summary>Size of the filled grid including padding. <paramref name="width"/> only matters for Flexible.</summary>
        public Vector2 GetPreferredSize(float width)
        {
            var (cols, rows) = GetGridSize(CountChildren(), width);
            float w = Padding * 2f + cols * CellWidth + Math.Max(0, cols - 1) * SpacingX;
            float h = Padding * 2f + rows * CellHeight + Math.Max(0, rows - 1) * SpacingY;
            return new Vector2(w, h);
        }

        int CountChildren()
        {
            var go = gameObject;
            if (go == null) return 0;
            int n = 0;
            for (int i = 0; i < go.Children.Count; i++)
            {
                var c = go.Children[i];
                if (c.Enabled && RectTransform.FindOn(c) != null) n++;
            }
            return n;
        }

        /// <summary>Position and size enabled children. Safe to call from tests without a player loop.</summary>
        public void ApplyLayout()
        {
            var go = gameObject;
            if (go == null) return;
            var self = RectTransform.FindOn(go);
            if (self == null) return;

            float width = Constraint == UIGridConstraint.Flexible ? UILayoutUtil.ResolveRect(self).Width : 0f;
            var (cols, rows) = GetGridSize(CountChildren(), width);
            if (cols == 0) return;

            bool right = StartCorner == UIGridCorner.UpperRight || StartCorner == UIGridCorner.LowerRight;
            bool lower = StartCorner == UIGridCorner.LowerLeft || StartCorner == UIGridCorner.LowerRight;
            float ax = right ? 1f : 0f;
            float ay = lower ? 0f : 1f;

            int index = 0;
            for (int i = 0; i < go.Children.Count; i++)
            {
                var child = go.Children[i];
                if (!child.Enabled) continue;
                var rt = RectTransform.FindOn(child);
                if (rt == null) continue;

                int col, row;
                if (StartAxis == UILayoutAxis.Horizontal) { col = index % cols; row = index / cols; }
                else { row = index % rows; col = index / rows; }
                index++;

                rt.AnchorMinX = rt.AnchorMaxX = ax;
                rt.AnchorMinY = rt.AnchorMaxY = ay;
                rt.PivotX = ax;
                rt.PivotY = ay;
                rt.SizeDeltaX = CellWidth;
                rt.SizeDeltaY = CellHeight;
                float x = Padding + col * (CellWidth + SpacingX);
                float y = Padding + row * (CellHeight + SpacingY);
                rt.AnchoredPositionX = right ? -x : x;
                rt.AnchoredPositionY = lower ? y : -y;
            }
        }
    }
}
