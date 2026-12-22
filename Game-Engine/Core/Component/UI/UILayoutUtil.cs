#nullable enable
using System;
using System.Numerics;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>Shared helpers for layout components (rect resolution without a render pass).</summary>
    public static class UILayoutUtil
    {
        /// <summary>Nearest enabled <see cref="Canvas"/> on <paramref name="go"/> or an ancestor.</summary>
        public static Canvas? FindCanvas(GameObject? go)
        {
            while (go != null)
            {
                var behaviors = go.Behaviors;
                for (int i = 0; i < behaviors.Count; i++)
                    if (behaviors[i] is Canvas c && c.Enabled) return c;
                go = go.Parent;
            }
            return null;
        }

        /// <summary>
        /// Root rect the canvas lays out against: the scaled viewport for screen-space canvases
        /// (from <see cref="Input.Input.ViewportSize"/>), the reference resolution for world space,
        /// and an empty rect when there is no canvas (rects then come from SizeDelta alone).
        /// </summary>
        public static RectTransform.Rect GetCanvasRect(Canvas? canvas)
        {
            if (canvas == null) return default;
            if (canvas.RenderMode == CanvasRenderMode.WorldSpace) return canvas.WorldCanvasRect;
            var vp = Input.Input.ViewportSize;
            if (vp.X >= 1f && vp.Y >= 1f) return canvas.GetCanvasRect(vp.X, vp.Y);
            return canvas.WorldCanvasRect;
        }

        /// <summary>Canvas-space rect of <paramref name="rt"/> as the renderer would compute it this frame.</summary>
        public static RectTransform.Rect ResolveRect(RectTransform rt)
        {
            var canvasRect = GetCanvasRect(FindCanvas(rt.gameObject));
            return rt.GetWorldRect(in canvasRect);
        }

        /// <summary>Viewport pixels per canvas unit for the canvas that owns <paramref name="go"/> (1 without a canvas).</summary>
        public static float GetCanvasScale(GameObject? go)
        {
            var canvas = FindCanvas(go);
            if (canvas == null || canvas.RenderMode == CanvasRenderMode.WorldSpace) return 1f;
            var vp = Input.Input.ViewportSize;
            if (vp.X < 1f || vp.Y < 1f) return 1f;
            float s = canvas.GetScaleFactor(vp.X, vp.Y);
            return s > 1e-4f ? s : 1f;
        }

        /// <summary>
        /// Size the content of <paramref name="go"/> wants: a layout group's preferred size, a text's measured
        /// size, otherwise the bounding box of enabled child rects (relative to <paramref name="selfRect"/>).
        /// </summary>
        public static Vector2 GetPreferredSize(GameObject go, in RectTransform.Rect selfRect)
        {
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
            {
                switch (behaviors[i])
                {
                    case UILayoutGroup lg when lg.Enabled:
                        return lg.GetPreferredSize(selfRect.Width, selfRect.Height);
                    case UIGridLayoutGroup grid when grid.Enabled:
                        return grid.GetPreferredSize(selfRect.Width);
                }
            }
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is UIText text && text.Enabled)
                {
                    var (w, h) = text.GetPreferredSize(text.WordWrap ? selfRect.Width : 0f);
                    return new Vector2(w, h);
                }
            }
            return GetChildBounds(go, in selfRect, out _);
        }

        /// <summary>
        /// Bounding size of enabled child rects laid out in <paramref name="selfRect"/>, measured from the
        /// rect's top-left corner (so content that starts below the top still counts its offset).
        /// </summary>
        public static Vector2 GetChildBounds(GameObject go, in RectTransform.Rect selfRect, out int count)
        {
            count = 0;
            float top = selfRect.Y + selfRect.Height;
            float left = selfRect.X;
            float maxW = 0f, maxH = 0f;
            var children = go.Children;
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (!child.Enabled) continue;
                var rt = RectTransform.FindOn(child);
                if (rt == null) continue;
                var r = rt.GetRect(in selfRect);
                maxW = Math.Max(maxW, r.X + r.Width - left);
                maxH = Math.Max(maxH, top - r.Y);
                count++;
            }
            return new Vector2(Math.Max(0f, maxW), Math.Max(0f, maxH));
        }

        /// <summary>Set <paramref name="rt"/>'s width so its final rect is <paramref name="size"/> wide inside <paramref name="parentWidth"/>.</summary>
        public static void SetWidth(RectTransform rt, float size, float parentWidth)
            => rt.SizeDeltaX = size - (rt.AnchorMaxX - rt.AnchorMinX) * parentWidth;

        public static void SetHeight(RectTransform rt, float size, float parentHeight)
            => rt.SizeDeltaY = size - (rt.AnchorMaxY - rt.AnchorMinY) * parentHeight;

        /// <summary>Rect of <paramref name="rt"/>'s parent (or the canvas root) used to resolve stretched anchors.</summary>
        public static RectTransform.Rect ResolveParentRect(RectTransform rt)
        {
            var parent = RectTransform.FindOn(rt.gameObject?.Parent);
            if (parent != null) return ResolveRect(parent);
            return GetCanvasRect(FindCanvas(rt.gameObject));
        }
    }
}
