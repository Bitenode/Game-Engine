#nullable enable
using System;
using System.Numerics;
using Avalonia.Media;
using Game_Engine.Core.Input;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Clips its content to this element's rect and scrolls it with the mouse wheel, drag or touch.
    /// Scrolls one content container: a child named <c>Content</c>, else the only child. When several loose
    /// children exist (or a layout group sits on the scroll view itself) a <c>Content</c> child is created at
    /// runtime and they move into it.
    /// </summary>
    [ComponentCategory("UI")]
    [Require(typeof(RectTransform))]
    public sealed class UIScrollView : UIElement
    {
        public const string ContentObjectName = "Content";

        [Persist] public float ScrollSensitivity { get; set; } = 32f;
        [Persist] public bool Horizontal { get; set; }
        /// <summary>Content length in canvas pixels when <see cref="AutoContentSize"/> is off.</summary>
        [Persist] public float ContentSize { get; set; } = 400f;
        /// <summary>Measure the content (layout group preferred size or child bounds) instead of using <see cref="ContentSize"/>.</summary>
        [Persist] public bool AutoContentSize { get; set; } = true;
        /// <summary>Wrap loose children in a <c>Content</c> object at runtime so they scroll as one.</summary>
        [Persist] public bool AutoCreateContent { get; set; } = true;
        /// <summary>Keep moving after a drag is released.</summary>
        [Persist] public bool Inertia { get; set; } = true;
        /// <summary>Fraction of velocity kept per second while coasting.</summary>
        [Persist, Range(0f, 1f)] public float DecelerationRate { get; set; } = 0.135f;
        /// <summary>Allow dragging past the ends and spring back.</summary>
        [Persist] public bool Elastic { get; set; } = true;
        /// <summary>Spring-back time in seconds.</summary>
        [Persist] public float Elasticity { get; set; } = 0.1f;
        [Persist] public bool ShowScrollbar { get; set; } = true;
        [Persist] public float ScrollbarWidth { get; set; } = 6f;
        [Persist] public Color ScrollbarColor { get; set; } = Color.FromArgb(150, 255, 255, 255);

        /// <summary>Current scroll offset in canvas pixels (positive = content moved up / left).</summary>
        public float Offset { get; private set; }

        /// <summary>Scroll speed in canvas pixels per second (inertia).</summary>
        [HideInInspector] public float Velocity { get; private set; }

        /// <summary>Content length used for clamping this frame (measured or <see cref="ContentSize"/>).</summary>
        [HideInInspector] public float EffectiveContentSize { get; private set; }

        /// <summary>Visible length of the viewport in canvas pixels.</summary>
        [HideInInspector] public float ViewSize { get; private set; } = 100f;

        [HideInInspector] public float MaxOffset => Math.Max(0f, EffectiveContentSize - ViewSize);

        /// <summary>The object that scrolls. Assign to use a specific child; otherwise resolved automatically.</summary>
        [HideInInspector]
        public GameObject? Content
        {
            get => ResolveContent(allowCreate: false);
            set => _content = value;
        }

        GameObject? _content;
        bool _dragging;
        float _rawDragOffset;
        float _dragAccum;

        public override void OnEnable()
        {
            base.OnEnable();
            Raycastable = true;
        }

        public override void Update()
        {
            if (IsPointerInside())
            {
                float wheel = Input.Input.MouseScrollY;
                if (Math.Abs(wheel) > 0.001f)
                {
                    Velocity = 0f;
                    SetOffset(Offset - wheel * ScrollSensitivity);
                }
            }
            Step(Time.unscaledDeltaTime);
        }

        public override void LateUpdate() => ApplyOffset();

        public override void OnDrag(Vector2 delta)
        {
            // delta is in viewport pixels with Y down. Content follows the pointer.
            float scale = UILayoutUtil.GetCanvasScale(gameObject);
            float d = -(Horizontal ? delta.X : delta.Y) / scale;
            if (!_dragging)
            {
                _dragging = true;
                _rawDragOffset = Offset;
                Velocity = 0f;
            }
            _rawDragOffset += d;
            _dragAccum += d;
            Offset = Elastic ? RubberBand(_rawDragOffset, MaxOffset, ViewSize) : Math.Clamp(_rawDragOffset, 0f, MaxOffset);
            ApplyOffset();
        }

        public override void OnEndDrag() => _dragging = false;

        /// <summary>Jump to <paramref name="value"/> (clamped to the content) and stop any motion.</summary>
        public void SetOffset(float value)
        {
            Offset = Math.Clamp(value, 0f, MaxOffset);
            ApplyOffset();
        }

        /// <summary>Scroll so 0 = start (top / left) and 1 = end.</summary>
        public void SetNormalizedPosition(float t)
        {
            Velocity = 0f;
            SetOffset(Math.Clamp(t, 0f, 1f) * MaxOffset);
        }

        public float NormalizedPosition => MaxOffset > 0f ? Math.Clamp(Offset / MaxOffset, 0f, 1f) : 0f;

        /// <summary>
        /// Measure content, then advance drag velocity, inertia and elastic spring-back by <paramref name="dt"/> seconds.
        /// Called from <see cref="Update"/>; tests may call it directly.
        /// </summary>
        public void Step(float dt)
        {
            Refresh(allowCreate: true);
            dt = Math.Max(1e-4f, dt);
            float max = MaxOffset;

            if (_dragging && !Input.Input.GetMouse(MouseButton.Left))
                _dragging = false;

            if (_dragging)
            {
                float inst = _dragAccum / dt;
                Velocity += (inst - Velocity) * Math.Min(1f, dt * 10f);
                _dragAccum = 0f;
            }
            else
            {
                _dragAccum = 0f;
                float over = Overflow(Offset, max);
                if (Elastic && over != 0f)
                {
                    float target = Offset - over;
                    float vel = Velocity;
                    Offset = SmoothDamp(Offset, target, ref vel, Math.Max(0.01f, Elasticity), dt);
                    Velocity = vel;
                    if (Math.Abs(Offset - target) < 0.5f)
                    {
                        Offset = target;
                        Velocity = 0f;
                    }
                }
                else if (Inertia && Math.Abs(Velocity) > 1f)
                {
                    Velocity *= MathF.Pow(Math.Clamp(DecelerationRate, 0f, 1f), dt);
                    Offset += Velocity * dt;
                    if (!Elastic && Overflow(Offset, max) != 0f)
                    {
                        Offset = Math.Clamp(Offset, 0f, max);
                        Velocity = 0f;
                    }
                    if (Math.Abs(Velocity) < 1f) Velocity = 0f;
                }
                else
                {
                    Velocity = 0f;
                    Offset = Math.Clamp(Offset, 0f, max);
                }
            }
            ApplyOffset();
        }

        static float Overflow(float offset, float max)
        {
            if (offset < 0f) return offset;
            if (offset > max) return offset - max;
            return 0f;
        }

        static float RubberBand(float raw, float max, float view)
        {
            if (raw < 0f) return -Rubber(-raw, view);
            if (raw > max) return max + Rubber(raw - max, view);
            return raw;
        }

        static float Rubber(float overStretch, float view)
        {
            view = Math.Max(1f, view);
            return (1f - 1f / (overStretch * 0.55f / view + 1f)) * view;
        }

        static float SmoothDamp(float current, float target, ref float velocity, float smoothTime, float dt)
        {
            float omega = 2f / smoothTime;
            float x = omega * dt;
            float exp = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
            float change = current - target;
            float temp = (velocity + omega * change) * dt;
            velocity = (velocity - omega * temp) * exp;
            return target + (change + temp) * exp;
        }

        bool IsPointerInside()
        {
            if (IsPointerOver) return true;
            var hovered = Game_Engine.Core.Rendering.UI.UIEventSystem.HoveredElement?.gameObject;
            var self = gameObject;
            while (hovered != null && self != null)
            {
                if (hovered == self) return true;
                hovered = hovered.Parent;
            }
            return false;
        }

        // ── Content ──

        /// <summary>Find (and at runtime, optionally create) the content container.</summary>
        GameObject? ResolveContent(bool allowCreate)
        {
            var go = gameObject;
            if (go == null) return null;
            if (_content != null && _content.Parent == go) return _content;
            _content = null;

            int withRect = 0;
            GameObject? only = null;
            for (int i = 0; i < go.Children.Count; i++)
            {
                var c = go.Children[i];
                if (RectTransform.FindOn(c) == null) continue;
                if (c.Name == ContentObjectName) return _content = c;
                withRect++;
                only = c;
            }

            bool layoutOnSelf = FindLayoutOnSelf() != null;
            if (withRect == 1 && !layoutOnSelf) return _content = only;
            if (allowCreate && AutoCreateContent && (withRect > 1 || (withRect == 1 && layoutOnSelf)))
                return _content = CreateContent(go);
            return null;
        }

        Behavior? FindLayoutOnSelf()
        {
            var behaviors = gameObject?.Behaviors;
            if (behaviors == null) return null;
            for (int i = 0; i < behaviors.Count; i++)
                if (behaviors[i] is UILayoutGroup || behaviors[i] is UIGridLayoutGroup) return behaviors[i];
            return null;
        }

        GameObject CreateContent(GameObject go)
        {
            var self = GetRectTransform();
            var view = self != null ? UILayoutUtil.ResolveRect(self) : default;
            var content = new GameObject(ContentObjectName);
            var crt = new RectTransform();
            if (Horizontal)
            {
                crt.AnchorMinX = 0f; crt.AnchorMaxX = 0f; crt.AnchorMinY = 0f; crt.AnchorMaxY = 1f;
                crt.PivotX = 0f; crt.PivotY = 0.5f;
                crt.SizeDeltaX = Math.Max(1f, view.Width); crt.SizeDeltaY = 0f;
            }
            else
            {
                crt.AnchorMinX = 0f; crt.AnchorMaxX = 1f; crt.AnchorMinY = 1f; crt.AnchorMaxY = 1f;
                crt.PivotX = 0.5f; crt.PivotY = 1f;
                crt.SizeDeltaX = 0f; crt.SizeDeltaY = Math.Max(1f, view.Height);
            }
            crt.AnchoredPositionX = 0f;
            crt.AnchoredPositionY = 0f;
            content.AddBehavior(crt);

            var loose = new GameObject[go.Children.Count];
            go.Children.CopyTo(loose, 0);
            go.InsertChild(0, content);
            foreach (var child in loose)
                if (RectTransform.FindOn(child) != null) content.AddChild(child);

            // A layout group on the scroll view used to stack the loose children; it now belongs on Content.
            var layout = FindLayoutOnSelf();
            if (layout != null)
            {
                go.RemoveBehavior(layout);
                content.AddBehavior(layout);
            }
            return content;
        }

        /// <summary>Resolve content and measure view / content sizes for this frame.</summary>
        void Refresh(bool allowCreate)
        {
            var self = GetRectTransform();
            RectTransform.Rect viewRect = self != null && UILayoutUtil.FindCanvas(gameObject) != null
                ? UILayoutUtil.ResolveRect(self)
                : new RectTransform.Rect(0, 0, Math.Abs(self?.SizeDeltaX ?? 100f), Math.Abs(self?.SizeDeltaY ?? 100f));
            ViewSize = Math.Max(1f, Horizontal ? viewRect.Width : viewRect.Height);

            var content = ResolveContent(allowCreate);
            if (!AutoContentSize || content == null)
            {
                EffectiveContentSize = ContentSize;
                return;
            }

            var crt = RectTransform.FindOn(content);
            if (crt == null)
            {
                EffectiveContentSize = ContentSize;
                return;
            }

            // Measure in viewport-local space at offset 0 so the result does not depend on the scroll position.
            var local = new RectTransform.Rect(0, 0, viewRect.Width, viewRect.Height);
            var contentRect = UnscrolledRect(crt, in local);
            bool container = content.Children.Count > 0;
            bool fitted = HasEnabled<UIContentSizeFitter>(content);
            float size;
            if (container && !fitted)
            {
                var pref = UILayoutUtil.GetPreferredSize(content, in contentRect);
                size = Horizontal ? pref.X : pref.Y;
                if (Horizontal) UILayoutUtil.SetWidth(crt, size, local.Width);
                else UILayoutUtil.SetHeight(crt, size, local.Height);
            }
            else
            {
                size = Horizontal ? contentRect.Width : contentRect.Height;
            }
            EffectiveContentSize = Math.Max(0f, size);
        }

        RectTransform.Rect UnscrolledRect(RectTransform crt, in RectTransform.Rect local)
        {
            float saved = Horizontal ? crt.AnchoredPositionX : crt.AnchoredPositionY;
            if (Horizontal) crt.AnchoredPositionX = 0f; else crt.AnchoredPositionY = 0f;
            var r = crt.GetRect(in local);
            if (Horizontal) crt.AnchoredPositionX = saved; else crt.AnchoredPositionY = saved;
            return r;
        }

        static bool HasEnabled<T>(GameObject go) where T : Behavior
        {
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
                if (behaviors[i] is T t && t.Enabled) return true;
            return false;
        }

        void ApplyOffset()
        {
            var content = ResolveContent(allowCreate: false);
            var rt = RectTransform.FindOn(content);
            if (rt == null) return;
            if (Horizontal)
                rt.AnchoredPositionX = -Offset;
            else
                rt.AnchoredPositionY = Offset;
        }

        /// <summary>Thin scrollbar thumb along the right (or bottom) edge while the content overflows.</summary>
        public override UIDrawData GetDrawData(in RectTransform.Rect rect)
        {
            float content = EffectiveContentSize, view = ViewSize;
            if (!ShowScrollbar || content <= view + 0.5f || ScrollbarWidth <= 0f) return UIDrawData.Empty;
            float a = ScrollbarColor.A / 255f * Opacity;
            if (a <= 0f) return UIDrawData.Empty;

            float t = NormalizedPosition;
            float frac = Math.Clamp(view / content, 0.05f, 1f);
            float w = ScrollbarWidth;
            UIQuad q;
            if (Horizontal)
            {
                float track = rect.Width;
                float thumb = Math.Max(w * 2f, track * frac);
                float x0 = rect.X + t * (track - thumb);
                q = new UIQuad { X0 = x0, Y0 = rect.Y + 1f, X1 = x0 + thumb, Y1 = rect.Y + 1f + w };
            }
            else
            {
                float track = rect.Height;
                float thumb = Math.Max(w * 2f, track * frac);
                float top = rect.Y + rect.Height - t * (track - thumb);
                float x1 = rect.X + rect.Width - 1f;
                q = new UIQuad { X0 = x1 - w, Y0 = top - thumb, X1 = x1, Y1 = top };
            }
            q.U0 = 0f; q.V0 = 0f; q.U1 = 1f; q.V1 = 1f;
            q.R = ScrollbarColor.R / 255f; q.G = ScrollbarColor.G / 255f; q.B = ScrollbarColor.B / 255f; q.A = a;
            if (_quadBuffer.Length < 1) _quadBuffer = new UIQuad[1];
            _quadBuffer[0] = q;
            return new UIDrawData { QuadCount = 1, Quads = _quadBuffer };
        }

        /// <summary>True when <paramref name="point"/> is inside this scroll view's world rect.</summary>
        public bool ContainsPoint(Vector2 point, in RectTransform.Rect canvasRect)
        {
            var rt = GetRectTransform();
            return rt != null && rt.ContainsScreenPoint(point, in canvasRect);
        }
    }
}
