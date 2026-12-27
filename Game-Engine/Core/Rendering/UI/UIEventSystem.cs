#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Input;

namespace Game_Engine.Core.Rendering.UI
{
    /// <summary>How arrow keys / D-pad move focus between focusable UI elements.</summary>
    public enum UINavigationMode
    {
        /// <summary>Nearest element in the pressed direction (explicit NavigateUp/Down/Left/Right first).</summary>
        Spatial,
        /// <summary>Hierarchy order: Down/Right = next, Up/Left = previous (wraps).</summary>
        Sequential
    }

    /// <summary>
    /// Processes pointer, keyboard, and gamepad input each frame and delivers events to UI elements.
    /// Raycasts screen-space canvases (overlay and Screen Space Camera) first, then World Space canvases
    /// through the game camera. Call ProcessEvents() once per frame before Update().
    /// </summary>
    public static class UIEventSystem
    {
        private static UIElement? _hoveredElement;
        private static UIElement? _pressedElement;
        private static UIElement? _focusedElement;
        private static UIElement? _dragTarget;
        private static Vector2 _pressPosition;
        private static Vector2 _lastPointer;
        private static bool _isDragging;
        private static bool _wasMouseDown;
        private static ushort _wasPadButtons;
        private static readonly List<UIElement> _focusables = new(32);
        private static readonly List<Canvas> _focusableCanvas = new(32);
        private static readonly List<Vector2> _centres = new(32);

        /// <summary>Arrow / D-pad focus movement. Spatial by default.</summary>
        public static UINavigationMode NavigationMode { get; set; } = UINavigationMode.Spatial;

        /// <summary>In Spatial mode, step through hierarchy order when nothing lies in the pressed direction.</summary>
        public static bool SpatialFallbackToSequential { get; set; } = true;

        /// <summary>Perpendicular distance weight when choosing the nearest element (higher = prefer straight lines).</summary>
        public static float SpatialPerpendicularWeight { get; set; } = 2f;

        /// <summary>The element currently under the pointer (null if none).</summary>
        public static UIElement? HoveredElement => _hoveredElement;

        /// <summary>Keyboard / gamepad selected element.</summary>
        public static UIElement? FocusedElement => _focusedElement;

        /// <summary>
        /// Returns true if the UI consumed a click this frame (the game should ignore it).
        /// </summary>
        public static bool PointerOverUI => _hoveredElement != null;

        /// <summary>
        /// Process pointer, Tab/arrows/Enter, and D-pad/A for all active canvases.
        /// <paramref name="viewportWidth"/> and <paramref name="viewportHeight"/> must
        /// be in the same coordinate space as <see cref="Input.Input.MousePosition"/>
        /// (logical / DIP pixels).
        /// </summary>
        public static void ProcessEvents(float viewportWidth, float viewportHeight)
        {
            var mousePos = Input.Input.MousePosition;
            var canvasMousePos = new Vector2(mousePos.X, viewportHeight - mousePos.Y);

            UIElement? hit = RaycastAll(mousePos, viewportWidth, viewportHeight);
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
                    _lastPointer = mousePos;
                    _isDragging = false;
                    _dragTarget = null;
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

                    if (_isDragging)
                        _dragTarget?.OnEndDrag();

                    _pressedElement = null;
                    _dragTarget = null;
                    _isDragging = false;
                }
            }

            if (_pressedElement != null && mouseIsDown)
            {
                float dist = Vector2.Distance(canvasMousePos, _pressPosition);
                if (_isDragging || dist > 3f)
                {
                    if (!_isDragging)
                    {
                        _isDragging = true;
                        _dragTarget = ResolveDragTarget(_pressedElement);
                    }
                    var delta = mousePos - _lastPointer;
                    if (delta != Vector2.Zero)
                        _dragTarget?.OnDrag(delta);
                }
                _lastPointer = mousePos;
            }

            ProcessFocusNavigation();
        }

        /// <summary>
        /// Elements that ignore drags (buttons, images, …) pass them to the nearest enclosing scroll view so
        /// lists scroll by dragging anywhere on them, including on touch screens.
        /// </summary>
        static UIElement ResolveDragTarget(UIElement pressed)
        {
            if (pressed is UIScrollView || HandlesDrag(pressed)) return pressed;
            var go = pressed.gameObject?.Parent;
            while (go != null)
            {
                var behaviors = go.Behaviors;
                for (int i = 0; i < behaviors.Count; i++)
                    if (behaviors[i] is UIScrollView sv && sv.IsActiveAndEnabled) return sv;
                go = go.Parent;
            }
            return pressed;
        }

        static readonly Dictionary<Type, bool> s_handlesDrag = new();

        static bool HandlesDrag(UIElement e)
        {
            var t = e.GetType();
            if (!s_handlesDrag.TryGetValue(t, out bool handles))
            {
                var m = t.GetMethod(nameof(UIElement.OnDrag), new[] { typeof(Vector2) });
                handles = m != null && m.DeclaringType != typeof(UIElement);
                s_handlesDrag[t] = handles;
            }
            return handles;
        }

        // ── Raycasting ──

        /// <summary>Topmost element under the pointer: screen-space canvases first, then the nearest World Space canvas.</summary>
        static UIElement? RaycastAll(Vector2 mousePos, float viewportWidth, float viewportHeight)
        {
            var canvasMousePos = new Vector2(mousePos.X, viewportHeight - mousePos.Y);
            var screen = Canvas.GetScreenSpaceCanvases();
            for (int i = screen.Count - 1; i >= 0; i--)
            {
                var canvas = screen[i];
                var canvasRect = canvas.GetCanvasRect(viewportWidth, viewportHeight);
                float scale = canvas.GetScaleFactor(viewportWidth, viewportHeight);
                var canvasPoint = new Vector2(canvasMousePos.X / scale, canvasMousePos.Y / scale);
                var hit = RaycastCanvas(canvas, canvasPoint, in canvasRect);
                if (hit != null) return hit;
            }

            var world = Canvas.GetWorldSpaceCanvases();
            if (world.Count == 0) return null;
            var cam = PlayViewUtil.ResolveCamera(CameraService.All);
            if (cam == null || !cam.TryGetWorldScreenRay(mousePos.X, mousePos.Y, viewportWidth, viewportHeight,
                    out var origin, out var dir))
                return null;
            return RaycastWorldCanvases(world, origin, dir, out _);
        }

        /// <summary>
        /// Nearest element hit on any of <paramref name="canvases"/> by a world ray (camera ray through the pointer).
        /// <paramref name="distance"/> is the world distance to the hit canvas plane.
        /// </summary>
        public static UIElement? RaycastWorldCanvases(IReadOnlyList<Canvas> canvases, System.Numerics.Vector3 rayOrigin,
            System.Numerics.Vector3 rayDirection, out float distance)
        {
            UIElement? best = null;
            distance = float.MaxValue;
            for (int i = 0; i < canvases.Count; i++)
            {
                var canvas = canvases[i];
                if (!canvas.TryRaycastWorld(rayOrigin, rayDirection, out var point, out float t) || t >= distance)
                    continue;
                var rect = canvas.WorldCanvasRect;
                var hit = RaycastCanvas(canvas, point, in rect);
                if (hit == null) continue;
                best = hit;
                distance = t;
            }
            return best;
        }

        public static bool TryFocusInput(float viewportWidth, float viewportHeight)
        {
            var hit = RetargetInputField(RaycastAll(Input.Input.MousePosition, viewportWidth, viewportHeight));
            if (hit is UIInputField field && !field.ReadOnly)
            {
                field.Focus();
                SetFocused(field);
                return true;
            }
            return false;
        }

        // ── Focus navigation ──

        static void ProcessFocusNavigation()
        {
            CollectFocusables();
            ushort pad = Gamepad.MergedButtons();
            ushort padDown = (ushort)(pad & ~_wasPadButtons);
            _wasPadButtons = pad;

            // A rebind prompt is waiting for a key; Enter / arrows must not also drive the menu.
            if (InputRebinder.BlocksActions) return;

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
                int dx = 0, dy = 0;
                if (Input.Input.GetKeyDown(KeyCode.UpArrow) || PadDown(padDown, GamepadButton.DPadUp)) dy = 1;
                else if (Input.Input.GetKeyDown(KeyCode.DownArrow) || PadDown(padDown, GamepadButton.DPadDown)) dy = -1;
                else if (Input.Input.GetKeyDown(KeyCode.LeftArrow) || PadDown(padDown, GamepadButton.DPadLeft)) dx = -1;
                else if (Input.Input.GetKeyDown(KeyCode.RightArrow) || PadDown(padDown, GamepadButton.DPadRight)) dx = 1;

                // Left / Right adjust a focused slider or dropdown instead of moving focus.
                if (dx != 0 && _focusedElement is UISlider slider && slider.Interactable && slider.IsActiveAndEnabled)
                {
                    float step = slider.StepSize > 0f ? slider.StepSize : (slider.MaxValue - slider.MinValue) * 0.05f;
                    slider.Value += dx * step;
                    dx = 0;
                }
                else if (dx != 0 && _focusedElement is UIDropdown drop && drop.IsActiveAndEnabled)
                {
                    drop.Cycle(dx);
                    dx = 0;
                }

                if (dx != 0 || dy != 0)
                    Navigate(dx, dy);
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
        }

        static bool PadDown(ushort downBits, GamepadButton button)
            => Gamepad.ButtonBit(downBits, button);

        /// <summary>Move focus one step in a direction (<paramref name="dy"/> = +1 is up).</summary>
        static void Navigate(int dx, int dy)
        {
            if (_focusables.Count == 0) return;
            int sequentialDelta = (dy < 0 || dx > 0) ? 1 : -1;
            int current = _focusedElement != null ? _focusables.IndexOf(_focusedElement) : -1;
            if (current < 0 || NavigationMode == UINavigationMode.Sequential)
            {
                MoveFocus(sequentialDelta);
                return;
            }

            var explicitTarget = ResolveExplicit(_focusedElement!, dx, dy);
            if (explicitTarget != null)
            {
                SetFocused(explicitTarget);
                return;
            }

            ComputeCentres();
            int next = FindSpatialNeighbor(_centres, current, new Vector2(dx, dy), SpatialPerpendicularWeight);
            if (next >= 0) SetFocused(_focusables[next]);
            else if (SpatialFallbackToSequential) MoveFocus(sequentialDelta);
        }

        static UIElement? ResolveExplicit(UIElement from, int dx, int dy)
        {
            string name = dy > 0 ? from.NavigateUp
                : dy < 0 ? from.NavigateDown
                : dx < 0 ? from.NavigateLeft
                : from.NavigateRight;
            if (string.IsNullOrWhiteSpace(name)) return null;
            for (int i = 0; i < _focusables.Count; i++)
            {
                var e = _focusables[i];
                if (e != from && string.Equals(e.gameObject?.Name, name, StringComparison.Ordinal))
                    return e;
            }
            return null;
        }

        /// <summary>
        /// Index of the best element from <paramref name="current"/> toward <paramref name="direction"/>
        /// (canvas space, Y up), or −1. Candidates must lie ahead (positive projection); the score is
        /// distance along the direction plus <paramref name="perpendicularWeight"/> × sideways distance.
        /// </summary>
        public static int FindSpatialNeighbor(IReadOnlyList<Vector2> centres, int current, Vector2 direction,
            float perpendicularWeight = 2f)
        {
            if ((uint)current >= (uint)centres.Count || direction == Vector2.Zero) return -1;
            var dir = Vector2.Normalize(direction);
            var from = centres[current];
            int best = -1;
            float bestScore = float.MaxValue;
            for (int i = 0; i < centres.Count; i++)
            {
                if (i == current) continue;
                var v = centres[i] - from;
                float along = Vector2.Dot(v, dir);
                if (along <= 0.5f) continue;
                float perp = MathF.Abs(v.X * dir.Y - v.Y * dir.X);
                float score = along + perp * perpendicularWeight;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }
            return best;
        }

        static void ComputeCentres()
        {
            _centres.Clear();
            var vp = Input.Input.ViewportSize;
            float vw = Math.Max(1f, vp.X), vh = Math.Max(1f, vp.Y);
            for (int i = 0; i < _focusables.Count; i++)
            {
                var canvas = _focusableCanvas[i];
                var rt = RectTransform.FindOn(_focusables[i].gameObject);
                if (rt == null)
                {
                    _centres.Add(new Vector2(float.NaN, float.NaN));
                    continue;
                }
                var canvasRect = canvas.GetCanvasRect(vw, vh);
                float scale = canvas.GetScaleFactor(vw, vh);
                var r = rt.GetWorldRect(in canvasRect);
                _centres.Add(new Vector2(r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f) * scale);
            }
        }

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

        /// <summary>Give keyboard / gamepad focus to <paramref name="element"/> (null clears focus).</summary>
        public static void Focus(UIElement? element) => SetFocused(element);

        static UIElement? FindFocusableAncestor(UIElement hit)
        {
            var go = hit.gameObject;
            while (go != null)
            {
                foreach (var b in go.Behaviors.Each())
                    if (b is UIElement e && e.Focusable && e.IsActiveAndEnabled)
                        return e;
                go = go.Parent;
            }
            return null;
        }

        static void CollectFocusables()
        {
            _focusables.Clear();
            _focusableCanvas.Clear();
            var canvases = Canvas.GetScreenSpaceCanvases();
            for (int i = 0; i < canvases.Count; i++)
            {
                var canvas = canvases[i];
                if (canvas.gameObject != null)
                    CollectFocusablesRecursive(canvas.gameObject, canvas);
            }
            if (_focusedElement != null && !_focusables.Contains(_focusedElement))
                SetFocused(null);
        }

        static void CollectFocusablesRecursive(GameObject go, Canvas canvas)
        {
            if (!go.Enabled) return;
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is UIElement e && e.Enabled && e.Focusable && e.IsActiveAndEnabled)
                {
                    _focusables.Add(e);
                    _focusableCanvas.Add(canvas);
                }
            }
            for (int i = 0; i < go.Children.Count; i++)
                CollectFocusablesRecursive(go.Children[i], canvas);
        }

        private static UIElement? RaycastCanvas(Canvas canvas, Vector2 point, in RectTransform.Rect canvasRect)
        {
            var go = canvas.gameObject;
            if (go == null) return null;
            return RaycastHierarchy(go, point, in canvasRect, clipActive: false, default);
        }

        static UIElement? RetargetInputField(UIElement? hit)
        {
            if (hit == null || hit is UIInputField) return hit;
            var go = hit.gameObject;
            while (go != null)
            {
                foreach (var b in go.Behaviors.Each())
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
            RectTransform? selfRt = null;
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
            {
                var b = behaviors[i];
                if (b is UIScrollView sv && sv.Enabled) scroll = sv;
                else if (selfRt == null && b is RectTransform rtb) selfRt = rtb;
            }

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

            for (int i = go.Children.Count - 1; i >= 0; i--)
            {
                var result = RaycastHierarchy(go.Children[i], point, in canvasRect, clipActive, clip);
                if (result != null) return result;
            }

            if (selfRt == null) return null;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is UIElement element && element.Enabled && element.Raycastable)
                {
                    if (selfRt.ContainsScreenPoint(point, in canvasRect))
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
            if (_isDragging) _dragTarget?.OnEndDrag();
            if (_focusedElement != null)
            {
                _focusedElement.SyncPointerHover(false);
                _focusedElement.OnPointerExit();
            }
            _hoveredElement = null;
            _pressedElement = null;
            _focusedElement = null;
            _dragTarget = null;
            _isDragging = false;
            _wasMouseDown = false;
            _wasPadButtons = 0;
            _focusables.Clear();
            _focusableCanvas.Clear();
            _centres.Clear();
        }
    }
}
