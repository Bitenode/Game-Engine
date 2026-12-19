#nullable enable
using System;
using System.Linq;
using System.Numerics;
using Game_Engine.Core.Input;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Clips children to this element's rect and scrolls them with the mouse wheel or drag.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class UIScrollView : UIElement
    {
        [Persist] public float ScrollSensitivity { get; set; } = 32f;
        [Persist] public bool Horizontal { get; set; }
        [Persist] public float ContentSize { get; set; } = 400f;

        /// <summary>Current scroll offset in canvas pixels (positive = content moved up / left).</summary>
        public float Offset { get; private set; }

        public override void OnEnable()
        {
            base.OnEnable();
            Raycastable = true;
        }

        public override void Update()
        {
            if (!IsPointerOver) return;
            float wheel = Input.Input.MouseScrollY;
            if (Math.Abs(wheel) > 0.001f)
                SetOffset(Offset - wheel * ScrollSensitivity);
        }

        public override void OnDrag(Vector2 delta)
        {
            // Pointer delta is screen pixels, Y grows down in Avalonia; canvas Y grows up.
            float d = Horizontal ? delta.X : -delta.Y;
            SetOffset(Offset - d);
        }

        public override void LateUpdate() => ApplyOffset();

        public void SetOffset(float value)
        {
            Offset = value;
            Clamp();
            ApplyOffset();
        }

        void Clamp()
        {
            var rt = GetRectTransform();
            float view = 100f;
            if (rt != null)
            {
                // SizeDelta is a reasonable viewport size when anchors are together.
                view = Horizontal ? Math.Max(1f, Math.Abs(rt.SizeDeltaX)) : Math.Max(1f, Math.Abs(rt.SizeDeltaY));
            }
            float max = Math.Max(0f, ContentSize - view);
            if (Offset < 0f) Offset = 0f;
            if (Offset > max) Offset = max;
        }

        void ApplyOffset()
        {
            var go = gameObject;
            if (go == null) return;
            for (int i = 0; i < go.Children.Count; i++)
            {
                var rt = go.Children[i].Behaviors.OfType<RectTransform>().FirstOrDefault();
                if (rt == null) continue;
                if (Horizontal)
                    rt.AnchoredPositionX = -Offset;
                else
                    rt.AnchoredPositionY = Offset;
            }
        }

        public override UIDrawData GetDrawData(in RectTransform.Rect rect) => UIDrawData.Empty;

        /// <summary>True when <paramref name="point"/> is inside this scroll view's world rect.</summary>
        public bool ContainsPoint(Vector2 point, in RectTransform.Rect canvasRect)
        {
            var rt = GetRectTransform();
            return rt != null && rt.ContainsScreenPoint(point, in canvasRect);
        }
    }
}
