#nullable enable
using System;
using System.Linq;
using System.Numerics;

namespace Game_Engine.Core.Component.UI
{
    public enum UILayoutAxis { Vertical, Horizontal }

    /// <summary>
    /// Stacks child <see cref="RectTransform"/>s in a column or row with padding and spacing.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class UILayoutGroup : Behavior
    {
        [Persist] public UILayoutAxis Axis { get; set; } = UILayoutAxis.Vertical;
        [Persist] public float Spacing { get; set; } = 8f;
        [Persist] public float Padding { get; set; } = 8f;
        [Persist] public bool ChildControlWidth { get; set; } = true;
        [Persist] public bool ChildControlHeight { get; set; } = false;
        [Persist] public float ChildHeight { get; set; } = 40f;
        [Persist] public float ChildWidth { get; set; } = 160f;

        public override void LateUpdate() => ApplyLayout();

        public override void OnEnable()
        {
            base.OnEnable();
            ApplyLayout();
        }

        /// <summary>
        /// Size the stacked children need, including padding. The cross axis uses the given current size
        /// when children stretch to fill it (Child Control Width in a column, Child Control Height in a row).
        /// </summary>
        public Vector2 GetPreferredSize(float currentWidth, float currentHeight)
        {
            var go = gameObject;
            if (go == null) return new Vector2(Padding * 2f, Padding * 2f);
            float along = 0f, cross = 0f;
            int n = 0;
            for (int i = 0; i < go.Children.Count; i++)
            {
                var child = go.Children[i];
                if (!child.Enabled) continue;
                var rt = RectTransform.FindOn(child);
                if (rt == null) continue;
                if (Axis == UILayoutAxis.Vertical)
                {
                    along += !ChildControlHeight && ChildHeight > 0f ? ChildHeight : rt.SizeDeltaY;
                    if (!ChildControlWidth) cross = Math.Max(cross, ChildWidth);
                }
                else
                {
                    along += !ChildControlWidth && ChildWidth > 0f ? ChildWidth : rt.SizeDeltaX;
                    if (!ChildControlHeight) cross = Math.Max(cross, ChildHeight);
                }
                n++;
            }
            along += Padding * 2f + Spacing * Math.Max(0, n - 1);
            if (Axis == UILayoutAxis.Vertical)
                return new Vector2(ChildControlWidth ? currentWidth : cross + Padding * 2f, along);
            return new Vector2(along, ChildControlHeight ? currentHeight : cross + Padding * 2f);
        }

        /// <summary>Position enabled children. Safe to call from tests without a player loop.</summary>
        public void ApplyLayout()
        {
            var go = gameObject;
            if (go == null) return;
            var self = RectTransform.FindOn(go);
            if (self == null) return;

            float cursor = Padding;
            for (int i = 0; i < go.Children.Count; i++)
            {
                var child = go.Children[i];
                if (!child.Enabled) continue;
                var rt = RectTransform.FindOn(child);
                if (rt == null) continue;

                if (Axis == UILayoutAxis.Vertical)
                {
                    rt.AnchorMinX = 0f;
                    rt.AnchorMaxX = ChildControlWidth ? 1f : 0f;
                    rt.AnchorMinY = 1f;
                    rt.AnchorMaxY = 1f;
                    rt.PivotX = ChildControlWidth ? 0.5f : 0f;
                    rt.PivotY = 1f;
                    if (ChildControlWidth)
                    {
                        rt.SizeDeltaX = -Padding * 2f;
                        rt.AnchoredPositionX = 0f;
                    }
                    else
                    {
                        rt.SizeDeltaX = ChildWidth;
                        rt.AnchoredPositionX = Padding;
                    }
                    if (!ChildControlHeight)
                        rt.SizeDeltaY = ChildHeight > 0f ? ChildHeight : rt.SizeDeltaY;
                    rt.AnchoredPositionY = -cursor;
                    cursor += rt.SizeDeltaY + Spacing;
                }
                else
                {
                    rt.AnchorMinX = 0f;
                    rt.AnchorMaxX = 0f;
                    rt.AnchorMinY = 0f;
                    rt.AnchorMaxY = ChildControlHeight ? 1f : 0f;
                    rt.PivotX = 0f;
                    rt.PivotY = ChildControlHeight ? 0.5f : 0f;
                    if (ChildControlHeight)
                    {
                        rt.SizeDeltaY = -Padding * 2f;
                        rt.AnchoredPositionY = 0f;
                    }
                    else
                    {
                        rt.SizeDeltaY = ChildHeight;
                        rt.AnchoredPositionY = Padding;
                    }
                    if (!ChildControlWidth)
                        rt.SizeDeltaX = ChildWidth > 0f ? ChildWidth : rt.SizeDeltaX;
                    rt.AnchoredPositionX = cursor;
                    cursor += rt.SizeDeltaX + Spacing;
                }
            }
        }
    }
}
