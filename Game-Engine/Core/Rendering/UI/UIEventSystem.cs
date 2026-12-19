#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Input;

namespace Game_Engine.Core.Rendering.UI
{
    /// <summary>
    /// Processes pointer, keyboard, and gamepad input each frame and delivers events to UI elements.
    /// Handles raycasting against RectTransforms in screen-space canvases (overlay and Screen Space Camera).
    /// Call ProcessEvents() once per frame before Update().
    /// </summary>
    public static class UIEventSystem
    {
        private static UIElement? _hoveredElement;
        private static UIElement? _pressedElement;
        private static UIElement? _focusedElement;
        private static Vector2 _pressPosition;
        private static bool _isDragging;
        private static bool _wasMouseDown;
        private static ushort _wasPadButtons;
        private static readonly List<UIElement> _focusables = new(32);

        /// <summary>The element currently under the pointer (null if none).</summary>
        public static UIElement? HoveredElement => _hoveredElement;

        /// <summary>Keyboard / gamepad selected element.</summary>
        public static UIElement? FocusedElement => _focusedElement;

        /// <summary>
        /// Returns true if the UI consumed a click this frame (the game should ignore it).
        /// </summary>
        public static bool PointerOverUI => _hoveredElement != null;

        /// <summary>
        /// Process pointer, Tab/arrows/Enter, and D-pad/A for all active screen-space canvases.
        /// <paramref name="viewportWidth"/> and <paramref name="viewportHeight"/> must
        /// be in the same coordinate space as <see cref="Input.Input.MousePosition"/>
        /// (logical / DIP pixels).
        /// </summary>
        public static void ProcessEvents(float viewportWidth, float viewportHeight)
        {
            var mousePos = Input.Input.MousePosition;
            var canvasMousePos = new Vector2(mousePos.X, viewportHeight - mousePos.Y);

            UIElement? hit = null;

            var canvases = Canvas.All
                .Where(c => c.IsActiveAndEnabled && c.IsScreenSpace)
                .OrderByDescending(c => c.SortOrder)
                .ToList();

            foreach (var canvas in canvases)
            {
                var canvasRect = canvas.GetCanvasRect(viewportWidth, viewportHeight);
                float scale = canvas.GetScaleFactor(viewportWidth, viewportHeight);
                var canvasPoint = new Vector2(canvasMousePos.X / scale, canvasMousePos.Y / scale);
                hit = RaycastCanvas(canvas, canvasPoint, in canvasRect);
                if (hit != null)
                    break;
            }

            hit = RetargetInputField(hit);

            if (hit != _hoveredElement)
            {
                _hoveredElement?.SyncPointerHover(false);
                _hoveredElement?.OnPointerExit();
                _hoveredElement = hit;
                _hoveredElement?.SyncPointerHover(true);
                _hoveredElement?.OnPointerEnter();
            }

            bool mouseIsDown = Input.Input.GetMouse(MouseButton.Left);
            bool mouseDown = mouseIsDown && !_wasMouseDown;
            bool mouseUp = !mouseIsDown && _wasMouseDown;
            _wasMouseDown = mouseIsDown;

            if (mouseDown)
            {
                UIInputField.ApplyDeselectOnPointerDown(hit);

                if (hit != null)
                {
                    _pressedElement = hit;
                    _pressPosition = canvasMousePos;
                    _isDragging = false;
                    hit.SyncPointerPressed(true);
                    hit.OnPointerDown();
                    SetFocused(hit.Focusable ? hit : FindFocusableAncestor(hit));
                }
            }

            if (mouseUp)
            {
                if (_pressedElement != null)
                {
                    _pressedElement.SyncPointerPressed(false);
                    _pressedElement.OnPointerUp();

                    if (_pressedElement == hit && !_isDragging)
                        _pressedElement.OnPointerClick();

                    _pressedElement = null;
                    _isDragging = false;
                }
            }

            if (_pressedElement != null && mouseIsDown)
            {
                float dist = Vector2.Distance(canvasMousePos, _pressPosition);
                if (dist > 3f)
                {
                    _isDragging = true;
                    var delta = Input.Input.MouseDelta;
                    _pressedElement.OnDrag(new Vector2(delta.X, delta.Y));
                }
            }

            ProcessFocusNavigation();
        }

        static void ProcessFocusNavigation()
        {
            CollectFocusables();
            ushort pad = Gamepad.MergedButtons();
            ushort padDown = (ushort)(pad & ~_wasPadButtons);
            _wasPadButtons = pad;

            bool typing = UIInputField.AnyFocused;
            bool tab = Input.Input.GetKeyDown(KeyCode.Tab);
            bool shift = Input.Input.GetKey(KeyCode.LeftShift) || Input.Input.GetKey(KeyCode.RightShift);

            if (tab)
            {
                MoveFocus(shift ? -1 : 1);
                return;
            }

            if (!typing)
            {
                if (Input.Input.GetKeyDown(KeyCode.DownArrow) || Input.Input.GetKeyDown(KeyCode.RightArrow)
                    || PadDown(padDown, GamepadButton.DPadDown) || PadDown(padDown, GamepadButton.DPadRight))
                    MoveFocus(1);
                else if (Input.Input.GetKeyDown(KeyCode.UpArrow) || Input.Input.GetKeyDown(KeyCode.LeftArrow)
                    || PadDown(padDown, GamepadButton.DPadUp) || PadDown(padDown, GamepadButton.DPadLeft))
                    MoveFocus(-1);
            }

            bool submit = Input.Input.GetKeyDown(KeyCode.Enter) || Input.Input.GetKeyDown(KeyCode.Space)
                || PadDown(padDown, GamepadButton.A);
            if (submit && _focusedElement != null && _focusedElement.IsActiveAndEnabled && !typing)
            {
                if (_focusedElement is UIDropdown drop)
                    drop.Cycle(1);
                else if (_focusedElement is UIToggle tog && tog.Interactable)
                    tog.IsOn = !tog.IsOn;
                else
                    _focusedElement.OnPointerClick();
            }

            if (_focusedElement is UIDropdown focusedDrop && focusedDrop.IsActiveAndEnabled && !typing)
            {
                if (Input.Input.GetKeyDown(KeyCode.UpArrow) || PadDown(padDown, GamepadButton.DPadUp))
                    focusedDrop.Cycle(-1);
                if (Input.Input.GetKeyDown(KeyCode.DownArrow) || PadDown(padDown, GamepadButton.DPadDown))
                    focusedDrop.Cycle(1);
            }

            if (_focusedElement is UISlider slider && slider.Interactable && !typing)
            {
                float step = slider.StepSize > 0f ? slider.StepSize : (slider.MaxValue - slider.MinValue) * 0.05f;
                if (Input.Input.GetKeyDown(KeyCode.LeftArrow) || PadDown(padDown, GamepadButton.DPadLeft))
                    slider.Value -= step;
                if (Input.Input.GetKeyDown(KeyCode.RightArrow) || PadDown(padDown, GamepadButton.DPadRight))
                    slider.Value += step;
            }
        }

        static bool PadDown(ushort downBits, GamepadButton button)
            => Gamepad.ButtonBit(downBits, button);

        static void MoveFocus(int delta)
        {
            if (_focusables.Count == 0) return;
            int idx = _focusedElement != null ? _focusables.IndexOf(_focusedElement) : -1;
            if (idx < 0) idx = delta > 0 ? -1 : 0;
            idx = (idx + delta) % _focusables.Count;
            if (idx < 0) idx += _focusables.Count;
            SetFocused(_focusables[idx]);
        }

        static void SetFocused(UIElement? el)
        {
            if (el != null && (!el.Focusable || !el.IsActiveAndEnabled))
                el = null;
            if (_focusedElement == el) return;
            if (_focusedElement != null)
            {
                _focusedElement.SyncPointerHover(false);
                _focusedElement.OnPointerExit();
            }
            _focusedElement = el;
            if (_focusedElement != null)
            {
                _focusedElement.SyncPointerHover(true);
                _focusedElement.OnPointerEnter();
                if (_focusedElement is UIInputField field && !field.ReadOnly)
                    field.Focus();
            }
        }

        static UIElement? FindFocusableAncestor(UIElement hit)
        {
            var go = hit.gameObject;
            while (go != null)
            {
                foreach (var b in go.Behaviors)
                    if (b is UIElement e && e.Focusable && e.IsActiveAndEnabled)
                        return e;
                go = go.Parent;
            }
            return null;
        }

        static void CollectFocusables()
        {
            _focusables.Clear();
            var canvases = Canvas.All
                .Where(c => c.IsActiveAndEnabled && c.IsScreenSpace)
                .OrderBy(c => c.SortOrder);
            foreach (var canvas in canvases)
            {
                if (canvas.gameObject != null)
                    CollectFocusablesRecursive(canvas.gameObject);
            }
            if (_focusedElement != null && !_focusables.Contains(_focusedElement))
                SetFocused(null);
        }

        static void CollectFocusablesRecursive(GameObject go)
        {
            if (!go.Enabled) return;
            foreach (var b in go.Behaviors)
            {
                if (b is UIElement e && e.Enabled && e.Focusable && e.IsActiveAndEnabled)
                    _focusables.Add(e);
            }
            for (int i = 0; i < go.Children.Count; i++)
                CollectFocusablesRecursive(go.Children[i]);
        }

        private static UIElement? RaycastCanvas(Canvas canvas, Vector2 point, in RectTransform.Rect canvasRect)
        {
            var go = canvas.gameObject;
            if (go == null) return null;
            return RaycastHierarchy(go, point, in canvasRect, clipActive: false, default);
        }

        public static bool TryFocusInput(float viewportWidth, float viewportHeight)
        {
            var mousePos = Input.Input.MousePosition;
            var canvasMousePos = new Vector2(mousePos.X, viewportHeight - mousePos.Y);
            UIElement? hit = null;

            var canvases = Canvas.All
                .Where(c => c.IsActiveAndEnabled && c.IsScreenSpace)
                .OrderByDescending(c => c.SortOrder)
                .ToList();

            foreach (var canvas in canvases)
            {
                var canvasRect = canvas.GetCanvasRect(viewportWidth, viewportHeight);
                float scale = canvas.GetScaleFactor(viewportWidth, viewportHeight);
                var canvasPoint = new Vector2(canvasMousePos.X / scale, canvasMousePos.Y / scale);
                hit = RaycastCanvas(canvas, canvasPoint, in canvasRect);
                if (hit != null) break;
            }

            hit = RetargetInputField(hit);
            if (hit is UIInputField field && !field.ReadOnly)
            {
                field.Focus();
                SetFocused(field);
                return true;
            }
            return false;
        }

        static UIElement? RetargetInputField(UIElement? hit)
        {
            if (hit == null || hit is UIInputField) return hit;
            var go = hit.gameObject;
            while (go != null)
            {
                foreach (var b in go.Behaviors)
                {
                    if (b is UIInputField field && field.IsActiveAndEnabled)
                        return field;
                }
                go = go.Parent;
            }
            return hit;
        }

        private static UIElement? RaycastHierarchy(
            GameObject go, Vector2 point, in RectTransform.Rect canvasRect,
            bool clipActive, RectTransform.Rect clip)
        {
            if (!go.Enabled) return null;

            UIScrollView? scroll = null;
            RectTransform? selfRt = go.Behaviors.OfType<RectTransform>().FirstOrDefault();
            foreach (var b in go.Behaviors)
                if (b is UIScrollView sv && sv.Enabled) scroll = sv;

            if (scroll != null && selfRt != null)
            {
                var r = selfRt.GetWorldRect(in canvasRect);
                if (clipActive)
                    r = Intersect(clip, r);
                clip = r;
                clipActive = true;
                if (point.X < r.X || point.X > r.X + r.Width || point.Y < r.Y || point.Y > r.Y + r.Height)
                    return null;
            }
            else if (clipActive)
            {
                // Still allow testing this node only if inside clip; children outside were skipped by parent.
            }

            for (int i = go.Children.Count - 1; i >= 0; i--)
            {
                var result = RaycastHierarchy(go.Children[i], point, in canvasRect, clipActive, clip);
                if (result != null) return result;
            }

            foreach (var b in go.Behaviors)
            {
                if (b is UIElement element && element.Enabled && element.Raycastable)
                {
                    var rt = go.Behaviors.OfType<RectTransform>().FirstOrDefault();
                    if (rt != null && rt.ContainsScreenPoint(point, in canvasRect))
                    {
                        if (clipActive)
                        {
                            if (point.X < clip.X || point.X > clip.X + clip.Width
                                || point.Y < clip.Y || point.Y > clip.Y + clip.Height)
                                continue;
                        }
                        return element;
                    }
                }
            }

            return null;
        }

        static RectTransform.Rect Intersect(in RectTransform.Rect a, in RectTransform.Rect b)
        {
            float x0 = Math.Max(a.X, b.X);
            float y0 = Math.Max(a.Y, b.Y);
            float x1 = Math.Min(a.X + a.Width, b.X + b.Width);
            float y1 = Math.Min(a.Y + a.Height, b.Y + b.Height);
            return new RectTransform.Rect(x0, y0, Math.Max(0f, x1 - x0), Math.Max(0f, y1 - y0));
        }

        /// <summary>Reset event system state (e.g., when switching scenes or stopping play mode).</summary>
        public static void Reset()
        {
            _hoveredElement?.SyncPointerHover(false);
            _pressedElement?.SyncPointerPressed(false);
            if (_focusedElement != null)
            {
                _focusedElement.SyncPointerHover(false);
                _focusedElement.OnPointerExit();
            }
            _hoveredElement = null;
            _pressedElement = null;
            _focusedElement = null;
            _isDragging = false;
            _wasMouseDown = false;
            _wasPadButtons = 0;
            _focusables.Clear();
        }
    }
}
