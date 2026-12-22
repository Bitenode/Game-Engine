#nullable enable
using System;
using System.Numerics;

namespace Game_Engine.Core.Component.UI
{
    public enum UIFitMode { Unconstrained, PreferredSize }

    /// <summary>
    /// Resizes this <see cref="RectTransform"/> to its content: the preferred size of a
    /// <see cref="UILayoutGroup"/> / <see cref="UIGridLayoutGroup"/> on the same object, a <see cref="UIText"/>'s
    /// measured text, or else the bounds of its children.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class UIContentSizeFitter : Behavior
    {
        [Persist] public UIFitMode HorizontalFit { get; set; } = UIFitMode.Unconstrained;
        [Persist] public UIFitMode VerticalFit { get; set; } = UIFitMode.PreferredSize;

        public override void LateUpdate() => ApplyFit();

        public override void OnEnable()
        {
            base.OnEnable();
            ApplyFit();
        }

        /// <summary>Resize now. Safe to call from tests without a player loop.</summary>
        public void ApplyFit()
        {
            if (HorizontalFit == UIFitMode.Unconstrained && VerticalFit == UIFitMode.Unconstrained) return;
            var go = gameObject;
            var rt = RectTransform.FindOn(go);
            if (go == null || rt == null) return;

            var parentRect = UILayoutUtil.ResolveParentRect(rt);
            var self = rt.GetRect(in parentRect);
            Vector2 preferred = UILayoutUtil.GetPreferredSize(go, in self);
            if (HorizontalFit == UIFitMode.PreferredSize)
                UILayoutUtil.SetWidth(rt, preferred.X, parentRect.Width);
            if (VerticalFit == UIFitMode.PreferredSize)
                UILayoutUtil.SetHeight(rt, preferred.Y, parentRect.Height);
        }
    }
}
