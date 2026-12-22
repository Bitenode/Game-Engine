#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>How the Canvas is rendered.</summary>
    public enum CanvasRenderMode
    {
        /// <summary>Drawn after post-processing, always on top. Coordinates in pixels.</summary>
        ScreenSpaceOverlay,
        /// <summary>Rendered relative to a specific Camera, affected by post-processing.</summary>
        ScreenSpaceCamera,
        /// <summary>Lives in 3D world space on a GameObject.</summary>
        WorldSpace
    }

    /// <summary>How the Canvas scales to fit different screen sizes.</summary>
    public enum CanvasScaleMode
    {
        /// <summary>UI elements retain their pixel size regardless of screen size.</summary>
        ConstantPixelSize,
        /// <summary>UI scales with screen size based on a reference resolution.</summary>
        ScaleWithScreenSize,
        /// <summary>UI elements retain their physical size (DPI-aware).</summary>
        ConstantPhysicalSize
    }

    /// <summary>
    /// Root component for runtime UI rendering. Attach to a GameObject to enable
    /// UI rendering for this object and all children that have RectTransform + UIElement.
    /// Similar to Unity's Canvas component.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class Canvas : Behavior
    {
        // ── Render Mode ──
        [Persist] public CanvasRenderMode RenderMode { get; set; } = CanvasRenderMode.ScreenSpaceOverlay;

        /// <summary>Drawing priority among canvases (higher = drawn later / on top).</summary>
        [Persist] public int SortOrder { get; set; } = 0;

        /// <summary>Snap to pixel grid for crisp edges.</summary>
        [Persist] public bool PixelPerfect { get; set; } = true;

        // ── Scaler ──
        [Persist] public CanvasScaleMode ScaleMode { get; set; } = CanvasScaleMode.ScaleWithScreenSize;

        /// <summary>Design resolution width for ScaleWithScreenSize mode.</summary>
        [Persist] public float ReferenceResolutionX { get; set; } = 1920f;
        /// <summary>Design resolution height for ScaleWithScreenSize mode.</summary>
        [Persist] public float ReferenceResolutionY { get; set; } = 1080f;

        /// <summary>0 = match width, 1 = match height, 0.5 = balanced.</summary>
        [Persist] public float MatchWidthOrHeight { get; set; } = 0.5f;

        // ── World-Space settings ──
        /// <summary>Width in world units for WorldSpace mode.</summary>
        [Persist] public float WorldSizeX { get; set; } = 5f;
        /// <summary>Height in world units for WorldSpace mode.</summary>
        [Persist] public float WorldSizeY { get; set; } = 3f;

        // ── Static registry ──
        private static readonly List<Canvas> _all = new(8);
        public static IReadOnlyList<Canvas> All => _all;

        private static readonly List<Canvas> _screenScratch = new(8);
        private static readonly List<Canvas> _worldScratch = new(4);

        /// <summary>
        /// Active Screen Space Overlay / Camera canvases sorted by <see cref="SortOrder"/> (ascending, ties keep
        /// registration order). The list is reused: read it this frame, do not keep it.
        /// </summary>
        public static IReadOnlyList<Canvas> GetScreenSpaceCanvases()
        {
            Collect(_screenScratch, worldSpace: false);
            return _screenScratch;
        }

        /// <summary>
        /// Active World Space canvases sorted by <see cref="SortOrder"/> (ascending). Allocation-free; the list
        /// is reused by the next call, so iterate it immediately.
        /// </summary>
        public static IReadOnlyList<Canvas> GetWorldSpaceCanvases()
        {
            Collect(_worldScratch, worldSpace: true);
            return _worldScratch;
        }

        private static void Collect(List<Canvas> dst, bool worldSpace)
        {
            dst.Clear();
            for (int i = 0; i < _all.Count; i++)
            {
                var c = _all[i];
                if (!c.IsActiveAndEnabled) continue;
                if (worldSpace ? c.RenderMode == CanvasRenderMode.WorldSpace : c.IsScreenSpace)
                    dst.Add(c);
            }
            // Insertion sort: stable and allocation-free for the handful of canvases a scene has.
            for (int i = 1; i < dst.Count; i++)
            {
                var item = dst[i];
                int j = i - 1;
                while (j >= 0 && dst[j].SortOrder > item.SortOrder)
                {
                    dst[j + 1] = dst[j];
                    j--;
                }
                dst[j + 1] = item;
            }
        }

        public override void OnEnable()
        {
            base.OnEnable();
            if (!_all.Contains(this)) _all.Add(this);
        }

        public override void OnDisable()
        {
            _all.Remove(this);
            base.OnDisable();
        }

        /// <summary>Clear all registered canvases. Call during scene teardown to prevent stale entries.</summary>
        public static void ClearAll() => _all.Clear();

        /// <summary>
        /// Overlay and Screen Space Camera currently share the 2D overlay draw/hit path
        /// (camera-relative post-process compositing is not a separate pass yet).
        /// </summary>
        public bool IsScreenSpace =>
            RenderMode == CanvasRenderMode.ScreenSpaceOverlay
            || RenderMode == CanvasRenderMode.ScreenSpaceCamera;

        /// <summary>
        /// Compute the root canvas rect for the current frame given the screen/viewport size.
        /// For ScreenSpaceOverlay this is the full viewport in pixels.
        /// </summary>
        public RectTransform.Rect GetCanvasRect(float viewportWidth, float viewportHeight)
        {
            switch (ScaleMode)
            {
                case CanvasScaleMode.ScaleWithScreenSize:
                {
                    float logWidth = MathF.Log2(viewportWidth / ReferenceResolutionX);
                    float logHeight = MathF.Log2(viewportHeight / ReferenceResolutionY);
                    float logScale = logWidth * (1f - MatchWidthOrHeight) + logHeight * MatchWidthOrHeight;
                    float scale = MathF.Pow(2f, logScale);
                    float w = viewportWidth / scale;
                    float h = viewportHeight / scale;
                    return new RectTransform.Rect(0, 0, w, h);
                }
                case CanvasScaleMode.ConstantPhysicalSize:
                case CanvasScaleMode.ConstantPixelSize:
                default:
                    return new RectTransform.Rect(0, 0, viewportWidth, viewportHeight);
            }
        }

        /// <summary>
        /// Returns the scale factor used to convert canvas coordinates to screen pixels.
        /// </summary>
        public float GetScaleFactor(float viewportWidth, float viewportHeight)
        {
            if (ScaleMode != CanvasScaleMode.ScaleWithScreenSize)
                return 1f;

            float logWidth = MathF.Log2(viewportWidth / ReferenceResolutionX);
            float logHeight = MathF.Log2(viewportHeight / ReferenceResolutionY);
            float logScale = logWidth * (1f - MatchWidthOrHeight) + logHeight * MatchWidthOrHeight;
            return MathF.Pow(2f, logScale);
        }

        /// <summary>Canvas-pixel rect of a World Space canvas: (0, 0, ReferenceResolutionX, ReferenceResolutionY).</summary>
        public RectTransform.Rect WorldCanvasRect => new(0, 0, ReferenceResolutionX, ReferenceResolutionY);

        /// <summary>
        /// Model matrix of a World Space canvas: canvas pixels (origin bottom-left, Y up, Z = 0) to world units.
        /// Must stay identical to the matrix <c>CanvasRenderer.RenderWorldCanvas</c> draws with.
        /// </summary>
        public Matrix4x4 GetWorldSpaceModelMatrix()
        {
            var go = gameObject;
            if (go == null) return Matrix4x4.Identity;
            var tr = go.Transform;
            float scaleX = WorldSizeX / ReferenceResolutionX;
            float scaleY = WorldSizeY / ReferenceResolutionY;
            static float Deg2Rad(double d) => (float)(Math.PI / 180.0 * d);
            return Matrix4x4.CreateScale(scaleX, scaleY, 1f)
                 * Matrix4x4.CreateFromYawPitchRoll(
                       Deg2Rad(tr.Rotation.Y), Deg2Rad(tr.Rotation.X), Deg2Rad(tr.Rotation.Z))
                 * Matrix4x4.CreateTranslation((float)tr.Position.X, (float)tr.Position.Y, (float)tr.Position.Z);
        }

        /// <summary>
        /// Intersect a world ray with this World Space canvas. On a hit inside the canvas returns the canvas-pixel
        /// point (same space as <see cref="WorldCanvasRect"/>) and the world distance along the ray. Both faces hit.
        /// </summary>
        public bool TryRaycastWorld(System.Numerics.Vector3 rayOrigin, System.Numerics.Vector3 rayDirection,
            out Vector2 canvasPoint, out float distance)
            => TryRaycastCanvasPlane(GetWorldSpaceModelMatrix(), ReferenceResolutionX, ReferenceResolutionY,
                rayOrigin, rayDirection, out canvasPoint, out distance);

        /// <summary>Ray vs. the Z = 0 plane of <paramref name="model"/>, limited to 0..width × 0..height in local units.</summary>
        public static bool TryRaycastCanvasPlane(in Matrix4x4 model, float width, float height,
            System.Numerics.Vector3 rayOrigin, System.Numerics.Vector3 rayDirection,
            out Vector2 canvasPoint, out float distance)
        {
            canvasPoint = default;
            distance = 0f;
            if (width <= 0f || height <= 0f || !Matrix4x4.Invert(model, out var inv)) return false;
            var o = System.Numerics.Vector3.Transform(rayOrigin, inv);
            var d = System.Numerics.Vector3.TransformNormal(rayDirection, inv);
            if (MathF.Abs(d.Z) < 1e-9f) return false;
            float s = -o.Z / d.Z;
            if (s < 0f) return false;
            var p = o + d * s;
            if (p.X < 0f || p.X > width || p.Y < 0f || p.Y > height) return false;
            canvasPoint = new Vector2(p.X, p.Y);
            distance = s * rayDirection.Length();
            return true;
        }
    }
}
