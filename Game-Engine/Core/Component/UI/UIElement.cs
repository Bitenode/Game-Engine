#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using Avalonia.Media;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>A single textured/colored quad emitted by a UIElement for batched rendering.</summary>
    public struct UIQuad
    {
        // Positions (screen/canvas space)
        public float X0, Y0, X1, Y1;
        // UVs
        public float U0, V0, U1, V1;
        /// <summary>Clockwise quarter-turns of the texture inside the quad. 0 leaves UVs unchanged.</summary>
        public int UvTurns;
        // Vertex color (premultiplied with element tint and opacity)
        public float R, G, B, A;
        // GPU texture handle (0 = use white/solid). Set by CanvasRenderer from Texture field.
        public uint TextureHandle;
        // Engine texture to resolve to a GPU handle via ResourceCache (optional).
        public Texture2D? Texture;
        // True if this quad uses an SDF text shader
        public bool IsSDF;
        /// <summary>Horizontal shear (dx per unit of y) for fake italics. Each vertex moves by (y - SkewOriginY) * SkewX.</summary>
        public float SkewX;
        /// <summary>Canvas y where <see cref="SkewX"/> leaves vertices in place (usually the text baseline).</summary>
        public float SkewOriginY;
    }

    /// <summary>Draw data returned by a UIElement for the CanvasRenderer to batch.</summary>
    public struct UIDrawData
    {
        public int QuadCount;
        public UIQuad[] Quads;

        public static readonly UIDrawData Empty = new() { QuadCount = 0, Quads = Array.Empty<UIQuad>() };
    }

    /// <summary>
    /// Abstract base class for all UI elements (Text, Image, Button, Panel, etc.).
    /// Requires a RectTransform for layout. Provides pointer-event callbacks and
    /// common visual properties.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public abstract class UIElement : Behavior
    {
        /// <summary>Whether this element can receive pointer events.</summary>
        [Persist, HideInInspector] public bool Raycastable { get; set; } = true;

        /// <summary>Base tint color.</summary>
        [Persist, HideInInspector] public Color Color { get; set; } = Colors.White;

        /// <summary>Opacity (0 = fully transparent, 1 = fully opaque).</summary>
        [Persist, HideInInspector, Range(0f, 1f)] public float Opacity { get; set; } = 1f;

        /// <summary>When true, this element may participate in focus routing (e.g. input fields).</summary>
        [Persist, HideInInspector] public bool Focusable { get; set; }

        /// <summary>Seconds to ease opacity toward target when <see cref="TargetOpacity"/> differs (0 = instant).</summary>
        [Persist, HideInInspector] public float OpacityTransitionSpeed { get; set; }

        /// <summary>When true, <see cref="Opacity"/> eases toward <see cref="OpacityTarget"/> each frame.</summary>
        [Persist, HideInInspector] public bool OpacityTargetEnabled { get; set; }

        /// <summary>Opacity to ease toward when <see cref="OpacityTargetEnabled"/> is true (clamped 0–1).</summary>
        [Persist, HideInInspector, Range(0f, 1f)] public float OpacityTarget { get; set; } = 1f;

        /// <summary>True while the pointer is over this element (updated by <see cref="Game_Engine.Core.Rendering.UI.UIEventSystem"/>).</summary>
        [HideInInspector]
        public bool IsPointerOver { get; private set; }

        /// <summary>True while the primary button is held down after a press started on this element.</summary>
        [HideInInspector]
        public bool IsPointerPressed { get; private set; }

        /// <summary>Called by the UI event system before <see cref="OnPointerEnter"/> / <see cref="OnPointerExit"/>.</summary>
        internal void SyncPointerHover(bool over) => IsPointerOver = over;

        /// <summary>Called by the UI event system around press/release.</summary>
        internal void SyncPointerPressed(bool pressed) => IsPointerPressed = pressed;

        /// <summary>Advance optional opacity transition (invoked by <see cref="Game_Engine.Core.Rendering.UI.CanvasRenderer"/> before draw).</summary>
        internal void AdvanceOpacityTransition(float deltaTime)
        {
            if (!OpacityTargetEnabled || OpacityTransitionSpeed <= 0f) return;
            float tgt = Math.Clamp(OpacityTarget, 0f, 1f);
            float t = Math.Min(1f, deltaTime / Math.Max(0.0001f, OpacityTransitionSpeed));
            Opacity = Math.Clamp(Opacity + (tgt - Opacity) * t, 0f, 1f);
        }

        // ── Pointer event callbacks (virtual so concrete elements can react) ──

        /// <summary>Called when the pointer enters this element's rect.</summary>
        public virtual void OnPointerEnter() { }

        /// <summary>Called when the pointer leaves this element's rect.</summary>
        public virtual void OnPointerExit() { }

        /// <summary>Called when a pointer button is pressed over this element.</summary>
        public virtual void OnPointerDown() { }

        /// <summary>Called when a pointer button is released over this element.</summary>
        public virtual void OnPointerUp() { }

        /// <summary>Called when a click (press + release) occurs on this element.</summary>
        public virtual void OnPointerClick() { }

        /// <summary>
        /// Called each frame while the pointer drags after pressing this element.
        /// <paramref name="delta"/> is the pointer movement in viewport pixels (Y down).
        /// </summary>
        public virtual void OnDrag(Vector2 delta) { }

        /// <summary>Called when the pointer is released after a drag that this element received.</summary>
        public virtual void OnEndDrag() { }

        // ── Keyboard / gamepad navigation overrides (GameObject names of focusable elements) ──

        /// <summary>Element focused when Up is pressed on this one. Empty = pick the nearest element above.</summary>
        [Persist, HideInInspector] public string NavigateUp { get; set; } = "";
        [Persist, HideInInspector] public string NavigateDown { get; set; } = "";
        [Persist, HideInInspector] public string NavigateLeft { get; set; } = "";
        [Persist, HideInInspector] public string NavigateRight { get; set; } = "";

        // ── Helpers for concrete element implementations ──

        /// <summary>Resolve the RectTransform on this GameObject.</summary>
        protected RectTransform? GetRectTransform()
            => GetComponent<RectTransform>();

        /// <summary>Walk up the hierarchy to find the owning Canvas.</summary>
        protected Canvas? GetCanvas()
        {
            var go = gameObject;
            while (go != null)
            {
                foreach (var b in go.Behaviors.Each())
                    if (b is Canvas c && c.Enabled) return c;
                go = go.Parent;
            }
            return null;
        }

        /// <summary>
        /// Compute the final color with opacity applied.
        /// Returns (r, g, b, a) as 0-1 floats.
        /// </summary>
        public (float R, float G, float B, float A) GetFinalColor()
        {
            float a = (Color.A / 255f) * Opacity;
            return (Color.R / 255f, Color.G / 255f, Color.B / 255f, a);
        }

        // ── Draw data generation (override in concrete elements) ──

        /// <summary>Reusable quad buffer to avoid per-frame allocations.</summary>
        protected UIQuad[] _quadBuffer = new UIQuad[1];

        /// <summary>
        /// Generate draw data for the CanvasRenderer. Override in concrete elements
        /// to emit textured/multi-quad geometry. Default emits a single solid-color quad.
        /// </summary>
        public virtual UIDrawData GetDrawData(in RectTransform.Rect rect)
        {
            var (r, g, b, a) = GetFinalColor();
            if (a <= 0f) return UIDrawData.Empty;

            if (_quadBuffer.Length < 1) _quadBuffer = new UIQuad[1];
            _quadBuffer[0] = new UIQuad
            {
                X0 = rect.X, Y0 = rect.Y,
                X1 = rect.X + rect.Width, Y1 = rect.Y + rect.Height,
                U0 = 0f, V0 = 0f, U1 = 1f, V1 = 1f,
                R = r, G = g, B = b, A = a,
                TextureHandle = 0,
                IsSDF = false
            };
            return new UIDrawData { QuadCount = 1, Quads = _quadBuffer };
        }
    }
}
