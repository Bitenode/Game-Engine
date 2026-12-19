#nullable enable
using System;
using System.Linq;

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

        /// <summary>Position enabled children. Safe to call from tests without a player loop.</summary>
        public void ApplyLayout()
        {
            var go = gameObject;
            if (go == null) return;
            var self = go.Behaviors.OfType<RectTransform>().FirstOrDefault();
            if (self == null) return;

            float cursor = Padding;
            for (int i = 0; i < go.Children.Count; i++)
            {
                var child = go.Children[i];
                if (!child.Enabled) continue;
                var rt = child.Behaviors.OfType<RectTransform>().FirstOrDefault();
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
